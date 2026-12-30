"""输出已存在时（--on-exist）：替换 / 跳过 / 重命名 在转换模式下的行为。
判据落在文件系统、产物字节与日志行上（引擎 CLI 是唯一测试缝）。
"""
import pytest
from PIL import Image
from conftest import make_jpg, make_png, needs_engine, run_engine


@needs_engine
def test_replace_is_default(workdir):
    """默认替换：已存在的产物被覆盖，日志无跳过行"""
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    out = workdir / "A-conv.png"
    out.write_bytes(b"OLD")
    p = run_engine(["-i", inp, "--convert-only", "-f", "png"])
    assert p.returncode == 0, p.stderr
    assert out.read_bytes()[:8] == b"\x89PNG\r\n\x1a\n"
    assert "skipped" not in p.stdout


@needs_engine
def test_skip_keeps_existing_output_and_input(workdir):
    """跳过：产物原样保留、输入不删、不计失败；逐文件跳过行与汇总行写进 stdout"""
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    out = workdir / "A-conv.png"
    out.write_bytes(b"OLD")
    p = run_engine(["-i", inp, "--convert-only", "-f", "png", "--on-exist", "skip", "--delete-input"])
    assert p.returncode == 0, p.stderr
    assert out.read_bytes() == b"OLD"
    assert inp.exists()  # 跳过不删输入
    assert "progress 1/1" in p.stdout
    assert "skipped (exists)" in p.stdout
    assert "skipped 1 (output exists)" in p.stdout
    assert "done" in p.stdout


@needs_engine
def test_rename_picks_first_free_suffix(workdir):
    """重命名：同目录取第一个不存在的 名_1/名_2；已有产物不动，成功行指向新名字"""
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    out = workdir / "A-conv.png"
    out.write_bytes(b"OLD")
    (workdir / "A-conv_1.png").write_bytes(b"OLD1")
    p = run_engine(["-i", inp, "--convert-only", "-f", "png", "--on-exist", "rename"])
    assert p.returncode == 0, p.stderr
    assert Image.open(workdir / "A-conv_2.png").format == "PNG"
    assert out.read_bytes() == b"OLD"
    assert (workdir / "A-conv_1.png").read_bytes() == b"OLD1"
    assert "A-conv_2.png done" in p.stdout
    assert "skipped" not in p.stdout


@needs_engine
def test_skip_inplace_same_format_does_nothing(workdir):
    """原地覆盖（同格式重编码）按跳过处理：文件逐字节不变"""
    inp = workdir / "A.jpg"
    make_jpg(inp, size=(24, 16))
    before = inp.read_bytes()
    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "--suffix", "none", "--on-exist", "skip"])
    assert p.returncode == 0, p.stderr
    assert inp.read_bytes() == before
    assert "skipped (exists)" in p.stdout
    assert not (workdir / "A-conv.jpg").exists()


@needs_engine
def test_rename_inplace_same_format_keeps_source(workdir):
    """原地覆盖按重命名处理：源文件保留，产物落 A_1.jpg"""
    inp = workdir / "A.jpg"
    make_jpg(inp, size=(24, 16))
    before = inp.read_bytes()
    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "--suffix", "none", "--on-exist", "rename"])
    assert p.returncode == 0, p.stderr
    assert inp.read_bytes() == before
    assert Image.open(workdir / "A_1.jpg").format == "JPEG"
    assert "A_1.jpg done" in p.stdout


@needs_engine
def test_rename_with_delete_input(workdir):
    """重命名下删除输入文件照常生效"""
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    (workdir / "A-conv.png").write_bytes(b"OLD")
    p = run_engine(["-i", inp, "--convert-only", "-f", "png", "--on-exist", "rename", "--delete-input"])
    assert p.returncode == 0, p.stderr
    assert not inp.exists()
    assert Image.open(workdir / "A-conv_1.png").format == "PNG"


@needs_engine
def test_skip_disables_collision_guard(workdir):
    """跳过下产物撞同批输入不报错：a.png 的产物 a.jpg 已存在 → 跳过，原有 a.jpg 不动"""
    src = workdir / "a.png"
    other = workdir / "a.jpg"
    make_png(src, size=(24, 16))
    make_jpg(other, size=(24, 16))
    before = other.read_bytes()
    p = run_engine(["-i", workdir, "--convert-only", "-f", "jpg", "--suffix", "none", "--on-exist", "skip"])
    assert p.returncode == 0, p.stderr
    assert other.read_bytes() == before
    assert "output path is another input file" not in p.stderr


@needs_engine
def test_invalid_on_exist_value(workdir):
    """非法取值按参数错误退出，不处理任何文件"""
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    p = run_engine(["-i", inp, "--convert-only", "-f", "png", "--on-exist", "nope"])
    assert p.returncode == 1
    assert "--on-exist" in p.stderr
