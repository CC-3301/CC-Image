"""结构化事件：DLL 直调缝断言事件字段

iu_run_events 经事件回调输出固定字段的 UTF-8 JSON 事件：
progress / file_done / file_skipped / file_failed / task_done / error。
失败带稳定错误码；事件模式下由事件承载的结果行不再经行回调输出。
"""
import ctypes
import json
import os
from pathlib import Path

import pytest
from PIL import Image

from conftest import ENGINE_LIB, MODELS_DIR, REPO, make_png

DLL = Path(os.environ.get("IU_ENGINE_DLL", REPO / "bld" / ENGINE_LIB))
MODELS = MODELS_DIR

needs_dll = pytest.mark.skipif(not DLL.exists(), reason="engine library not built")

LINE_CB = ctypes.CFUNCTYPE(None, ctypes.c_char_p, ctypes.c_void_p)


def run_events(args):
    """直调 iu_run_events；返回 (退出码, 事件列表, stdout 行列表, stderr 行列表)。"""
    lib = ctypes.CDLL(str(DLL))
    lib.iu_run_events.argtypes = [ctypes.c_int, ctypes.POINTER(ctypes.c_wchar_p),
                                  LINE_CB, LINE_CB, LINE_CB, ctypes.c_void_p]
    lib.iu_run_events.restype = ctypes.c_int
    events, out_lines, err_lines = [], [], []

    def on_event(line, _user):
        events.append(json.loads(line.decode("utf-8")))

    def on_out(line, _user):
        out_lines.append(line.decode("utf-8", "replace"))

    def on_err(line, _user):
        err_lines.append(line.decode("utf-8", "replace"))

    cb_ev = LINE_CB(on_event)
    cb_out = LINE_CB(on_out)
    cb_err = LINE_CB(on_err)
    argv = (ctypes.c_wchar_p * (len(args) + 1))("ImageUpscale", *[str(a) for a in args])
    rc = lib.iu_run_events(len(argv), argv, cb_out, cb_err, cb_ev, None)
    return rc, events, out_lines, err_lines


@needs_dll
def test_success_events_fields(workdir):
    inp = workdir / "in.png"
    make_png(inp, size=(48, 32))
    rc, events, out_lines, err_lines = run_events(
        ["-i", inp, "-m", "waifu2x_upconv_7_art", "-s", "2", "-f", "png", "-g", "-1",
         "--models-dir", MODELS])
    assert rc == 0, err_lines
    assert [e["kind"] for e in events] == ["file_done", "progress", "task_done"]
    assert events[0]["input"] == str(inp)
    out = Path(events[0]["output"])
    assert out.exists() and Image.open(out).size == (96, 64)
    assert events[1] == {"kind": "progress", "done": 1, "total": 1}
    assert events[2] == {"kind": "task_done"}
    # 事件模式：进度、逐文件完成与收尾行不再经行回调输出
    assert out_lines == []


@needs_dll
def test_skipped_event_fields(workdir):
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    out = workdir / "A-conv.png"
    out.write_bytes(b"OLD")
    rc, events, out_lines, err_lines = run_events(
        ["-i", inp, "--convert-only", "-f", "png", "--on-exist", "skip"])
    assert rc == 0, err_lines
    assert [e["kind"] for e in events] == ["file_skipped", "progress", "task_done"]
    assert events[0] == {"kind": "file_skipped", "input": str(inp), "output": str(out)}
    assert events[1] == {"kind": "progress", "done": 1, "total": 1}
    # 跳过汇总行仍是行回调输出的人读明细
    assert any("skipped 1 (output exists)" in l for l in out_lines)


@needs_dll
def test_decode_failure_event_has_code(workdir):
    inp = workdir / "bad.png"
    inp.write_bytes(b"not an image")
    rc, events, out_lines, err_lines = run_events(
        ["-i", inp, "-m", "waifu2x_upconv_7_art", "-s", "2", "-f", "png", "-g", "-1",
         "--models-dir", MODELS])
    assert rc == 3
    assert [e["kind"] for e in events] == ["file_failed", "progress", "task_done"]
    assert events[0] == {
        "kind": "file_failed", "code": "decode_failed", "path": str(inp),
        "message": f"decode image failed: {inp}",
    }
    assert events[1] == {"kind": "progress", "done": 1, "total": 1}
    # 失败行由事件承载；失败汇总行照旧经行回调输出
    assert not any("decode image failed" in l for l in err_lines)
    assert any("finished with 1 io failures" in l for l in err_lines)


@needs_dll
def test_model_load_failure_event_has_code(workdir):
    inp = workdir / "in.png"
    make_png(inp, size=(24, 16))
    md = workdir / "models"
    md.mkdir()
    (md / "manifest.conf").write_text(
        "model full\ndisplay full\ngroup manga\narch waifu2x\ndir ghost\n"
        "scale 2\nprepad 2\nin in0\nout out0\n"
        "denoise none 0\n", encoding="utf-8")
    rc, events, out_lines, err_lines = run_events(
        ["-i", inp, "-m", "full", "-s", "2", "-f", "png", "-g", "-1", "--models-dir", md])
    assert rc == 2
    assert [e for e in events if e["kind"] == "file_failed"] == [
        {"kind": "file_failed", "code": "model_load_failed", "path": str(inp),
         "message": f"model load failed: {inp}"}]
    assert any(e["kind"] == "task_done" for e in events)


@needs_dll
def test_param_error_event_has_code(workdir):
    inp = workdir / "in.png"
    make_png(inp, size=(24, 16))
    # 解析阶段错误：错误行仍走行回调，事件给出稳定错误码
    rc, events, out_lines, err_lines = run_events(["-i", inp, "-q", "101"])
    assert rc == 1
    assert events == [{"kind": "error", "code": "invalid_quality", "exit_code": 1}]
    assert any("invalid quality argument (0-100)" in l for l in err_lines)
    # 计划阶段错误：模型不支持该倍率 → 稳定错误码
    rc, events, out_lines, err_lines = run_events(
        ["-i", inp, "-m", "waifu2x_upconv_7_art", "-s", "3", "--models-dir", MODELS])
    assert rc == 1
    assert events == [{"kind": "error", "code": "unsupported_scale", "exit_code": 1}]
    assert any("unsupported scale 3 for model waifu2x_upconv_7_art" in l for l in err_lines)
