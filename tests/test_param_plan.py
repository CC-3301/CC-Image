"""参数解析与校验：经 iu_plan_run 只读查询面直接断言计划与错误（不加载模型权重、不探测 GPU）

iu_plan_run 与 iu_run 共用同一份解析、校验与计划（含读取模型清单），只是不进入执行编排；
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
    """直调 iu_plan_run；返回 (退出码, stdout 行列表, stderr 行列表)。"""
    lib = ctypes.CDLL(str(DLL))
    lib.iu_plan_run.argtypes = [ctypes.c_int, ctypes.POINTER(ctypes.c_wchar_p), LINE_CB, LINE_CB, ctypes.c_void_p]
    lib.iu_plan_run.restype = ctypes.c_int
    out_lines, err_lines = [], []

    def on_out(line, _user):
        out_lines.append(line.decode("utf-8", "replace"))

    def on_err(line, _user):
        err_lines.append(line.decode("utf-8", "replace"))

    cb_out = LINE_CB(on_out)
    cb_err = LINE_CB(on_err)
    argv = (ctypes.c_wchar_p * (len(args) + 1))("ImageUpscale", *[str(a) for a in args])
    rc = lib.iu_plan_run(len(argv), argv, cb_out, cb_err, None)
    return rc, out_lines, err_lines


def ok_plan(args):
    rc, out, err = plan(args)
    assert rc == 0, (rc, err)
    assert err == []
    assert len(out) == 1
    return json.loads(out[0])


def err_text(args):
    rc, out, err = plan(args)
    assert rc == 1, (rc, out, err)
    return "".join(err), "".join(out)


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
    err, _ = err_text(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "-s", "3"])
    assert err == "unsupported scale 3 for model full (native: 2x 4x)\n"


@needs_dll
def test_target_size_mode(models_dir):
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "--width", "128"])
    assert (p["target_mode"], p["target_value"], p["target_is_width"], p["run_scale"], p["scale_seg"]) == (
        True, 128, True, 4, "128x")
    p = ok_plan(["-i", "in.png", "-m", "full", "--models-dir", models_dir, "--height", "64"])
    assert (p["target_value"], p["target_is_width"], p["scale_seg"]) == (64, False, "64x")


@needs_dll
@pytest.mark.parametrize("args, expected", [
    (["-m", "full"], "missing -i input path\n"),
    (["-i", "in.png", "-s", "2", "--width", "10"], "-s, --width and --height are mutually exclusive\n"),
    (["-i", "in.png", "--width", "10", "--height", "20"], "-s, --width and --height are mutually exclusive\n"),
    (["-i", "in.png", "--width", "0"], "invalid target size (must be > 0)\n"),
    (["-i", "in.png", "-f", "bmp"], "invalid format argument (jpg/png/webp/same)\n"),
    (["-i", "in.png", "-q", "101"], "invalid quality argument (0-100)\n"),
    (["-i", "in.png", "-q", "-1"], "invalid quality argument (0-100)\n"),
    (["-i", "in.png", "-t", "16"], "invalid tilesize argument (>=32 or 0=auto)\n"),
    (["-i", "in.png", "--denoise", "x"], "invalid --denoise level (auto/none/low/mid/high)\n"),
    (["-i", "in.png", "--down-filter", "x"], "invalid --down-filter (lanczos/catmullrom/bicubic/box)\n"),
    (["-i", "in.png", "--suffix", "x"], "invalid --suffix value (both/folder/file/none)\n"),
    (["-i", "in.png", "--subsampling", "411"], "invalid --subsampling value (444/422/420)\n"),
    (["-i", "in.png", "--png-alpha", "x"], "invalid --png-alpha value (keep/white)\n"),
    (["-i", "in.png", "--on-exist", "x"], "invalid --on-exist value (skip/replace/rename)\n"),
    (["-i", "in.png", "--bogus"], "unknown or incomplete argument: --bogus\n"),
])
def test_invalid_args_error_text(args, expected):
    err, _ = err_text(args)
    assert err == expected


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
    rc, out, err = plan(["-h"])
    assert rc == 0
    assert err == []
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
    err, _ = err_text(["-i", "in.png", "-m", "ghost", "--models-dir", md])
    assert err == "unknown model id: ghost\n"
    err, _ = err_text(["-i", "in.png", "-m", "full", "--models-dir", tmp_path / "missing"])
    assert err == "cannot read models/manifest.conf (searched CWD/models, engine-dir/models, engine-dir/../models)\n"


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
    err, _ = err_text(["-i", "in.png", "-m", "partial", "--models-dir", models_dir, "--denoise", "auto"])
    assert err == "model partial has no full denoise ladder (AUTO requires none/low/mid/high)\n"
    err, _ = err_text(["-i", "in.png", "-m", "partial", "--models-dir", models_dir, "--denoise", "mid"])
    assert err == "model partial does not support denoise level 2\n"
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
    err, _ = err_text(["-i", "in.png", "-m", "none", "-s", "0"])
    assert err == "invalid scale for -m none: 0\n"
    for dn in ("low", "auto"):
        err, _ = err_text(["-i", "in.png", "-m", "none", "--denoise", dn])
        assert err == "no-model mode only supports --denoise none\n"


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
    err, _ = err_text(["-i", "in.png", "--convert-only", "-f", "same"])
    assert err == "--convert-only requires -f jpg/png/webp\n"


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
