"""取消处理：DLL 直调缝验证取消契约

在事件回调收到首个文件的进度事件时调用 iu_request_cancel，断言退出码 4、
已完成文件产物完整保留、剩余文件不再处理、无残留临时文件；再跑一次正常任务验证标志复位。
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

# 目录批处理的产物文件夹名（默认模型 waifu2x_upconv_7_art，2x，降噪 0）
OUT_DIR_NAME = "batch-(waifu2x_upconv_7_art)-n0-2.0x"


def run_dll(args, cancel_on=None):
    """直调 iu_run_events；cancel_on(事件字典) 返回真时在该事件回调内调用 iu_request_cancel。"""
    lib = ctypes.CDLL(str(DLL))
    lib.iu_run_events.argtypes = [ctypes.c_int, ctypes.POINTER(ctypes.c_wchar_p),
                                  LINE_CB, LINE_CB, LINE_CB, ctypes.c_void_p]
    lib.iu_run_events.restype = ctypes.c_int
    lib.iu_request_cancel.argtypes = []
    lib.iu_request_cancel.restype = None

    events, out_lines, err_lines = [], [], []

    def on_event(line, _user):
        ev = json.loads(line.decode("utf-8"))
        events.append(ev)
        if cancel_on is not None and cancel_on(ev):
            lib.iu_request_cancel()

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


def batch_args(folder):
    return ["-i", folder, "-m", "waifu2x_upconv_7_art", "-s", "2", "-f", "png", "-g", "-1",
            "--models-dir", MODELS]


@needs_dll
def test_cancel_after_first_file_done(workdir):
    folder = workdir / "batch"
    for name in ("a.png", "b.png", "c.png"):
        make_png(folder / name, size=(48, 32))

    rc, events, out_lines, err_lines = run_dll(
        batch_args(folder), cancel_on=lambda ev: ev["kind"] == "progress" and ev["done"] == 1)
    assert rc == 4, err_lines

    # 首个文件已完成并保留；后续文件不再处理
    out = workdir / OUT_DIR_NAME
    first = out / "a.png"
    assert first.exists()
    img = Image.open(first)
    img.load()
    assert img.size == (96, 64)
    assert not (out / "b.png").exists()
    assert not (out / "c.png").exists()

    # 无残留临时文件；输入不被删除
    assert list(workdir.rglob("*.iu-tmp")) == []
    for name in ("a.png", "b.png", "c.png"):
        assert (folder / name).exists()

    # 事件：只有首个文件的完成与进度；取消不计失败、无失败事件、无收尾事件
    assert [e["kind"] for e in events] == ["file_done", "progress"]
    assert events[1] == {"kind": "progress", "done": 1, "total": 3}
    assert not any("failed" in l or "failures" in l for l in err_lines), err_lines


@needs_dll
def test_cancel_flag_resets_on_next_run(workdir):
    folder = workdir / "batch"
    for name in ("a.png", "b.png", "c.png"):
        make_png(folder / name, size=(48, 32))

    rc, _, _, _ = run_dll(
        batch_args(folder), cancel_on=lambda ev: ev["kind"] == "progress" and ev["done"] == 1)
    assert rc == 4

    # 同一进程紧接着跑一次正常任务：上次取消不影响本次
    rc, events, out_lines, err_lines = run_dll(batch_args(folder))
    assert rc == 0, err_lines
    assert events[-1] == {"kind": "task_done"}
    out = workdir / OUT_DIR_NAME
    for name in ("a.png", "b.png", "c.png"):
        p = out / name
        assert p.exists()
        assert Image.open(p).size == (96, 64)
