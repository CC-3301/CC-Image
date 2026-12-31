"""参数解析与校验：经 iu_plan_run 只读查询面断言计划、错误行与稳定错误码（不加载模型权重、不探测 GPU）

iu_plan_run 与 iu_run 共用同一份解析、校验与计划（含读取模型清单），只是不进入执行编排；
参数错误同时给出错误行（err 回调）与稳定错误码（事件回调）；
每个用例只写一份最小 manifest.conf，模型目录指向空目录即可。
"""
import ctypes
import json
import os
from pathlib import Path

import pytest

from conftest import ENGINE_LIB, REPO

DLL = Path(os.environ.get("IU_ENGINE_DLL", REPO / "bld" / ENGINE_LIB))

needs_dll = pytest.mark.skipif(not DLL.exists(), reason="engine library not built")

LINE_CB = ctypes.CFUNCTYPE(None, ctypes.c_char_p, ctypes.c_void_p)


def plan(args):
    """直调 iu_plan_run；返回 (退出码, stdout 行列表, stderr 行列表, 事件列表)。"""
    lib = ctypes.CDLL(str(DLL))
    lib.iu_plan_run.argtypes = [ctypes.c_int, ctypes.POINTER(ctypes.c_wchar_p),
                                LINE_CB, LINE_CB, LINE_CB, ctypes.c_void_p]
    lib.iu_plan_run.restype = ctypes.c_int
    out_lines, err_lines, events = [], [], []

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
    rc = lib.iu_plan_run(len(argv), argv, cb_out, cb_err, cb_ev, None)
    return rc, out_lines, err_lines, events


def ok_plan(args):
    rc, out, err, events = plan(args)
    assert rc == 0, (rc, err)
    assert err == []
    assert events == []
    assert len(out) == 1
    return json.loads(out[0])


def err_text(args):
    rc, out, err, _events = plan(args)
    assert rc == 1, (rc, out, err)
    return "".join(err), "".join(out)


def err_code(args):
    """参数错误的首条稳定错误码（经事件回调给出，与错误行同时出现）。"""
    rc, out, err, events = plan(args)
    assert rc == 1, (rc, out, err)
    assert len(events) == 1
    assert events[0]["kind"] == "error" and events[0]["exit_code"] == 1
    return events[0]["code"]


@pytest.fixture
def models_dir(tmp_path):
    """最小模型清单：full 四档齐备、两个原生倍率；partial 只有 无/高 两档。"""
    md = tmp_path / "models"
    md.mkdir()
    (md / "manifest.conf").write_text(
        "model full\ndisplay Full Model\ngroup manga\narch waifu2x\ndir ghost\n"
        "scale 2\nscale 4\nprepad 2\nin in0\nout out0\n"
        "denoise none 0\ndenoise low 1\ndenoise mid 2\ndenoise high 3\n"
        "model partial\ndisplay partial\ngroup manga\narch waifu2x\ndir ghost\n"
        "scale 2\nprepad 2\nin in0\nout out0\n"
        "denoise none no-denoise\ndenoise high denoise3x\n",
        encoding="utf-8")
    return md


@needs_dll
def test_default_plan_full_matrix(models_dir):
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir])
    assert p == {
        "input": "in.png",
        "models_dir": str(models_dir),
        "model_id": "full",
        "model": "full",
        "format": "jpg",
        "format_same": False,
        "quality": 90,
        "run_scale": 2,
        "scale_arg": 2,
        "target_mode": False,
        "target_value": 0,
        "target_is_width": True,
        "down_filter": "lanczos",
        "tilesize_arg": 0,
        "gpuid_arg": -1000,
        "denoise_level": 0,
        "denoise_auto": False,
        "verbose": False,
        "suffix": "both",
        "delete_input": False,
        "sequence": False,
        "convert_only": False,
        "on_exist": "replace",
        "no_model": False,
        "jpg_subsampling": 2,
        "png_keep_alpha": True,
        "webp_lossless": False,
        "display": "Full Model",
        "denoise_seg": "-n0",
        "scale_seg": "2.0x",
    }


@needs_dll
def test_ratio_mode_reads_native_multiplier(models_dir):
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "-s", "4"])
    assert (p["scale_arg"], p["run_scale"], p["scale_seg"]) == (4, 4, "4.0x")
    bad = ["-i", "in.png", "-m", "full", "--models-dir", models_dir, "-s", "3"]
    err, _ = err_text(bad)
    assert err == "unsupported scale 3 for model full (native: 2x 4x)\n"
    assert err_code(bad) == "unsupported_scale"


@needs_dll
def test_target_size_mode(models_dir):
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "--width", "128"])
    assert (p["target_mode"], p["target_value"], p["target_is_width"], p["run_scale"], p["scale_seg"]) == (
        True, 128, True, 4, "128x")
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "--height", "64"])
    assert (p["target_value"], p["target_is_width"], p["scale_seg"]) == (64, False, "64x")


@needs_dll
@pytest.mark.parametrize("args, expected, expected_code", [
    (["-m", "full"], "missing -i input path\n", "missing_input"),
    (["-i", "in.png", "-s", "2", "--width", "10"], "-s, --width and --height are mutually exclusive\n", "size_mode_conflict"),
    (["-i", "in.png", "--width", "10", "--height", "20"], "-s, --width and --height are mutually exclusive\n", "size_mode_conflict"),
    (["-i", "in.png", "--width", "0"], "invalid target size (must be > 0)\n", "invalid_target_size"),
    (["-i", "in.png", "-f", "bmp"], "invalid format argument (jpg/png/webp/same)\n", "invalid_format"),
    (["-i", "in.png", "-q", "101"], "invalid quality argument (0-100)\n", "invalid_quality"),
    (["-i", "in.png", "-q", "-1"], "invalid quality argument (0-100)\n", "invalid_quality"),
    (["-i", "in.png", "-t", "16"], "invalid tilesize argument (>=32 or 0=auto)\n", "invalid_tilesize"),
    (["-i", "in.png", "--denoise", "x"], "invalid --denoise level (auto/none/low/mid/high)\n", "invalid_denoise"),
    (["-i", "in.png", "--down-filter", "x"], "invalid --down-filter (lanczos/catmullrom/bicubic/box)\n", "invalid_down_filter"),
    (["-i", "in.png", "--suffix", "x"], "invalid --suffix value (both/folder/file/none)\n", "invalid_suffix"),
    (["-i", "in.png", "--subsampling", "411"], "invalid --subsampling value (444/422/420)\n", "invalid_subsampling"),
    (["-i", "in.png", "--png-alpha", "x"], "invalid --png-alpha value (keep/white)\n", "invalid_png_alpha"),
    (["-i", "in.png", "--on-exist", "x"], "invalid --on-exist value (skip/replace/rename)\n", "invalid_on_exist"),
    (["-i", "in.png", "--bogus"], "unknown or incomplete argument: --bogus\n", "unknown_argument"),
])
def test_invalid_args_error_text(args, expected, expected_code):
    err, _ = err_text(args)
    assert err == expected
    assert err_code(args) == expected_code


@needs_dll
def test_usage_follows_param_errors():
    for args in (["-m", "full"], ["-i", "in.png", "--bogus"]):
        _, out = err_text(args)
        assert out.startswith("Usage: image-upscale -i input-path [options]...\n")
    # 取值非法只在 stderr 报错，不附用法
    _, out = err_text(["-i", "in.png", "-q", "101"])
    assert out == ""


@needs_dll
def test_help_prints_usage_and_exits_ok():
    rc, out, err, events = plan(["-h"])
    assert rc == 0
    assert err == []
    assert events == []
    assert out[0].startswith("Usage: image-upscale -i input-path [options]...\n")


@needs_dll
def test_model_lookup_errors(tmp_path):
    md = tmp_path / "models"
    md.mkdir()
    (md / "manifest.conf").write_text(
        "model full\ndisplay full\ngroup manga\narch waifu2x\ndir ghost\n"
        "scale 2\nprepad 2\nin in0\nout out0\n"
        "denoise none 0\n",
        encoding="utf-8")
    bad = ["-i", "in.png", "-m", "ghost", "--models-dir", md]
    err, _ = err_text(bad)
    assert err == "unknown model id: ghost\n"
    assert err_code(bad) == "unknown_model"
    bad = ["-i", "in.png", "-m", "full", "--models-dir", tmp_path / "missing"]
    err, _ = err_text(bad)
    assert err == "cannot read models/manifest.conf (searched CWD/models, engine-dir/models, engine-dir/../models)\n"
    assert err_code(bad) == "models_manifest_unreadable"


@needs_dll
def test_denoise_rules(models_dir):
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "--denoise", "high"])
    assert (p["denoise_level"], p["denoise_seg"], p["denoise_auto"]) == (3, "-n3", False)
    # AUTO 在四档齐备的模型上通过，档位归零（按文件估计）
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "--denoise", "auto"])
    assert (p["denoise_level"], p["denoise_seg"], p["denoise_auto"]) == (0, "-n0", True)
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "--denoise", "high", "--denoise", "auto"])
    assert (p["denoise_level"], p["denoise_auto"]) == (0, True)
    # 档位不连续：AUTO 不合法、未列出的档位不合法
    bad = ["-i", "in.png", "-m", "partial", "--models-dir", models_dir, "--denoise", "auto"]
    err, _ = err_text(bad)
    assert err == "model partial has no full denoise ladder (AUTO requires none/low/mid/high)\n"
    assert err_code(bad) == "denoise_auto_requires_full_ladder"
    bad = ["-i", "in.png", "-m", "partial", "--models-dir", models_dir, "--denoise", "mid"]
    err, _ = err_text(bad)
    assert err == "model partial does not support denoise level 2\n"
    assert err_code(bad) == "denoise_unsupported"
    p = ok_plan(["-i", "in.png", "-m", "partial", "--models-dir", models_dir, "--denoise", "high"])
    assert (p["denoise_level"], p["denoise_seg"]) == (3, "-n3")


@needs_dll
def test_no_model_plan():
    p = ok_plan(["-i", "in.png", "-m", "none"])
    assert (p["no_model"], p["model"], p["display"], p["run_scale"], p["scale_seg"], p["denoise_seg"]) == (
        True, "", "Resize", 1, "2.0x", "-n0")
    p = ok_plan(["-i", "in.png", "-m", "none", "-s", "1.5"])
    assert (p["scale_arg"], p["run_scale"], p["scale_seg"]) == (1.5, 1, "1.5x")
    p = ok_plan(["-i", "in.png", "-m", "none", "--width", "300"])
    assert (p["target_mode"], p["run_scale"], p["scale_seg"]) == (True, 1, "300x")
    bad = ["-i", "in.png", "-m", "none", "-s", "0"]
    err, _ = err_text(bad)
    assert err == "invalid scale for -m none: 0\n"
    assert err_code(bad) == "invalid_scale_no_model"
    for dn in ("low", "auto"):
        bad = ["-i", "in.png", "-m", "none", "--denoise", dn]
        err, _ = err_text(bad)
        assert err == "no-model mode only supports --denoise none\n"
        assert err_code(bad) == "no_model_requires_denoise_none"


@needs_dll
def test_convert_only_plan():
    p = ok_plan(["-i", "in.png", "--convert-only", "-f", "png", "--subsampling", "444",
                 "--png-alpha", "white", "--webp-lossless", "--on-exist", "skip",
                 "-q", "80", "-v"])
    assert (p["convert_only"], p["no_model"], p["model"], p["format"], p["quality"],
            p["jpg_subsampling"], p["png_keep_alpha"], p["webp_lossless"], p["on_exist"],
            p["verbose"], p["run_scale"]) == (True, False, "", "png", 80, 0, False, True, "skip", True, 2)
    # 转换模式不参与尺寸规划：目标值保留，但不算目标尺寸模式
    p = ok_plan(["-i", "in.png", "--convert-only", "--width", "100"])
    assert (p["target_mode"], p["target_value"], p["run_scale"], p["scale_seg"]) == (False, 100, 2, "2.0x")
    # 转换模式跳过模型校验与清单读取
    p = ok_plan(["-i", "in.png", "--convert-only", "-m", "not-a-model", "--models-dir", "no-such-dir"])
    assert (p["convert_only"], p["model"]) == (True, "")
    # 转换模式忽略 AUTO（不按文件估计档位）
    p = ok_plan(["-i", "in.png", "--convert-only", "--denoise", "auto"])
    assert (p["denoise_auto"], p["denoise_level"]) == (False, 0)
    bad = ["-i", "in.png", "--convert-only", "-f", "same"]
    err, _ = err_text(bad)
    assert err == "--convert-only requires -f jpg/png/webp\n"
    assert err_code(bad) == "convert_requires_format"


@needs_dll
@pytest.mark.parametrize("tail, expected_code", [
    (["--width", ""], "invalid_target_size"),
    (["--height", "0"], "invalid_target_size"),
    (["-s", ""], "unsupported_scale"),
])
def test_gui_precheck_error_codes(tail, expected_code, models_dir):
    """GUI 预检走同一段引擎校验：非法目标宽高与空倍率各有稳定错误码"""
    args = ["-i", "in.png", "-m", "full", "--models-dir", models_dir] + tail
    assert err_code(args) == expected_code


@needs_dll
@pytest.mark.parametrize("tail", [
    ["--width", "12.5"],
    ["--height", "12.5"],
    ["--width", "1,000"],
    ["--width", "12abc"],
    ["--width", "1e2"],
    ["--height", "0x10"],
    ["--width", "1 2"],
    ["--height", "   "],
    ["--width", "2147483648"],
    ["--height", "99999999999999999999"],
])
def test_target_size_rejects_non_integer_text(tail, models_dir):
    """目标宽高只接受整数文本：非数字后缀、小数、千分位、进制前缀与越界值都判非法"""
    args = ["-i", "in.png", "-m", "full", "--models-dir", models_dir] + tail
    err, _ = err_text(args)
    assert err == "invalid target size (must be > 0)\n"
    assert err_code(args) == "invalid_target_size"


@needs_dll
@pytest.mark.parametrize("tail, expected", [
    (["--width", "128"], 128),
    (["--width", " 128 "], 128),
    (["--height", "+64"], 64),
    (["--height", "2147483647"], 2147483647),
])
def test_target_size_accepts_integer_text(tail, expected, models_dir):
    """整数文本允许首尾空白与正负号，接受旧界面 int.TryParse 认可的全部输入"""
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir] + tail)
    assert (p["target_mode"], p["target_value"]) == (True, expected)


@needs_dll
def test_last_value_wins(models_dir):
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir,
                 "-f", "same", "-f", "png", "--suffix", "folder", "--no-rename", "--denoise", "high", "--denoise", "none"])
    assert (p["format"], p["format_same"], p["suffix"], p["denoise_level"]) == ("png", False, "none", 0)
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir,
                 "-f", "bmp", "-f", "same", "--no-rename", "--suffix", "file", "--width", "10", "--width", "20"])
    assert (p["format"], p["format_same"], p["suffix"], p["target_value"]) == ("jpg", True, "file", 20)


@needs_dll
def test_verbose_and_flags_plan(models_dir):
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "-v",
                 "--delete-input", "--sequence", "--down-filter", "box",
                 "-t", "64", "-g", "0", "--subsampling", "422", "--png-alpha", "keep", "--on-exist", "rename"])
    assert (p["verbose"], p["delete_input"], p["sequence"], p["down_filter"],
            p["tilesize_arg"], p["gpuid_arg"], p["jpg_subsampling"], p["on_exist"]) == (
        True, True, True, "box", 64, 0, 1, "rename")
