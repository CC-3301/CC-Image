"""无模型仅插值缩放（-m none）"""
import pytest
from PIL import Image

from conftest import make_png, needs_engine, run_engine


@needs_engine
def test_no_model_width_target_interpolation(workdir):
    inp = workdir / "in.png"
    make_png(inp, size=(48, 32))
    p = run_engine(["-i", inp, "-m", "none", "--width", "96", "-f", "png", "-g", "-1"])
    assert p.returncode == 0, p.stderr
    out = workdir / "in-(Resize)-96x.png"
    assert out.exists()
    assert Image.open(out).size == (96, 64)
    # 不走推理：不出现模型名段与降噪段
    assert not (workdir / "in-(waifu2x_upconv_7_art)-n0-96x.png").exists()


@needs_engine
def test_no_model_scale_mode(workdir):
    inp = workdir / "in.png"
    make_png(inp, size=(48, 32))
    p = run_engine(["-i", inp, "-m", "none", "-s", "2", "-f", "png", "-g", "-1"])
    assert p.returncode == 0, p.stderr
    out = workdir / "in-(Resize)-2.0x.png"
    assert out.exists()
    assert Image.open(out).size == (96, 64)


@needs_engine
def test_no_model_rejects_denoise(workdir):
    inp = workdir / "in.png"
    make_png(inp)
    for level in ("high", "auto"):
        p = run_engine(["-i", inp, "-m", "none", "--denoise", level, "-g", "-1"])
        assert p.returncode == 1, f"--denoise {level} should be rejected"
