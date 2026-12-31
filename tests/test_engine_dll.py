"""引擎动态库的 P/Invoke 面冒烟（ctypes 直调，锁住 GUI 依赖的导出契约）

GUI（ImageUpscale.exe）经 DllImport 调用 iu_run_events(argc, argv, out_cb, err_cb, event_cb, user)；
本测试用同一签名直调，验证退出码、结构化事件字段与产物落盘。
"""
import ctypes
import json
import os
from pathlib import Path

import pytest
from PIL import Image

from conftest import ENGINE_LIB, MODELS_DIR, REPO, make_png, needs_engine, run_engine

DLL = Path(os.environ.get("IU_ENGINE_DLL", REPO / "bld" / ENGINE_LIB))
MODELS = MODELS_DIR  # 统一从 conftest 取（IU_MODELS 可覆盖）

needs_dll = pytest.mark.skipif(not DLL.exists(), reason="engine library not built")

LINE_CB = ctypes.CFUNCTYPE(None, ctypes.c_char_p, ctypes.c_void_p)


def run_dll(args):
    """直调 iu_run_events；返回 (退出码, 事件列表, stdout行列表, stderr行列表)。

    回调行含结尾换行；事件行是 UTF-8 JSON，解析为字典。
    """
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
def test_dll_single_file_success(workdir):
    inp = workdir / "in.png"
    make_png(inp, size=(48, 32))
    rc, events, out_lines, err_lines = run_dll(
        ["-i", inp, "-m", "waifu2x_upconv_7_art", "-s", "2", "-f", "png", "-g", "-1",
         "--models-dir", MODELS])
    assert rc == 0, err_lines
    # 结构化事件：逐文件完成 / 进度 / 收尾，字段固定
    assert [e["kind"] for e in events] == ["file_done", "progress", "task_done"]
    out = workdir / "in-(waifu2x_upconv_7_art)-n0-2.0x.png"
    assert Path(events[0]["input"]) == inp
    assert Path(events[0]["output"]) == out
    assert out.exists()
    assert Image.open(out).size == (96, 64)
    assert events[1] == {"kind": "progress", "done": 1, "total": 1}
    # 事件模式：结果行不经行回调输出
    assert out_lines == []


@needs_dll
def test_dll_param_error_exit_code(workdir):
    rc, events, out_lines, err_lines = run_dll(
        ["-i", workdir / "no-such.png", "-m", "no-such-model", "--models-dir", MODELS])
    assert rc == 1
    assert events == [{"kind": "error", "code": "unknown_model", "exit_code": 1}]
    assert any("unknown model id" in l for l in err_lines)
