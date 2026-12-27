"""格式转换（只转换不超分）：纯转换不改尺寸/像素、目标格式编码参数、透明白底、
`-conv` 命名四态、序列化重命名、删除输入、同格式原地覆盖、无元数据与失败汇总。
判据全部落在文件系统与产物字节上（引擎 CLI 是唯一测试缝）。
"""
import pytest
from PIL import Image, PngImagePlugin
from conftest import make_jpg, make_png, needs_engine, run_engine


def make_rgba(path, size=(32, 24)):
    """左半不透明红、右半全透明蓝"""
    w, h = size
    img = Image.new("RGBA", (w, h))
    px = img.load()
    for y in range(h):
        for x in range(w):
            if x < w // 2:
                px[x, y] = (200, 30, 40, 255)
            else:
                px[x, y] = (10, 20, 220, 0)
    img.save(path)
    return img


def make_gradient_png(path, size=(96, 64)):
    """连续色调渐变（质量/无损判据用；无损还原可逐像素比对）"""
    w, h = size
    img = Image.new("RGB", (w, h))
    px = img.load()
    for y in range(h):
        for x in range(w):
            px[x, y] = (x * 255 // (w - 1), y * 255 // (h - 1), ((x // 8 + y // 8) % 2) * 255)
    img.save(path)
    return img


def jpeg_sampling_factors(data):
    """从 JPEG 帧头（SOF0/SOF1/SOF2）解析亮度分量的采样因子 (h, v)"""
    assert data[:2] == b"\xff\xd8"
    i = 2
    while i + 4 <= len(data):
        if data[i] != 0xFF:
            i += 1
            continue
        marker = data[i + 1]
        if marker in (0xD8, 0xD9) or 0xD0 <= marker <= 0xD7:
            i += 2
            continue
        seglen = int.from_bytes(data[i + 2:i + 4], "big")
        if marker in (0xC0, 0xC1, 0xC2):
            assert data[i + 9] == 3
            hv = data[i + 11]  # 第 1 个分量的采样因子字节：h << 4 | v
            return hv >> 4, hv & 0x0F
        i += 2 + seglen
    raise AssertionError("no SOF marker in jpeg")


@needs_engine
def test_convert_only_keeps_size_and_pixels(workdir):
    """纯转换：产物尺寸与原图一致、像素不改；进度与成功行沿用超分口径"""
    inp = workdir / "A.png"
    make_png(inp, size=(40, 24))
    p = run_engine(["-i", inp, "--convert-only", "-f", "png"])
    assert p.returncode == 0, p.stderr
    out = workdir / "A-conv.png"
    assert out.exists()
    src, dst = Image.open(inp), Image.open(out)
    assert dst.size == (40, 24) == src.size
    assert dst.tobytes() == src.tobytes()
    assert "progress 1/1" in p.stdout
    assert "A.png -> " in p.stdout and p.stdout.strip().endswith("done")


@needs_engine
def test_convert_only_does_not_load_models(workdir):
    """不要求模型：--models-dir 指向空目录也照常完成（不读清单、不初始化推理）"""
    inp = workdir / "A.png"
    make_png(inp, size=(20, 16))
    empty = workdir / "empty-models"
    empty.mkdir()
    p = run_engine(["-i", inp, "--convert-only", "-f", "webp", "--models-dir", empty])
    assert p.returncode == 0, p.stderr
    assert (workdir / "A-conv.webp").exists()


@needs_engine
@pytest.mark.parametrize("value,expected", [
    ("444", (1, 1)),
    ("422", (2, 1)),
    ("420", (2, 2)),
])
def test_convert_jpg_subsampling_encoded_in_frame_header(workdir, value, expected):
    """JPG 二次采样系数写入帧头：4:4:4 / 4:2:2 / 4:2:0 各对应预期采样因子"""
    inp = workdir / "A.png"
    make_gradient_png(inp)
    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "--subsampling", value])
    assert p.returncode == 0, p.stderr
    out = workdir / "A-conv.jpg"
    assert Image.open(out).format == "JPEG"
    assert jpeg_sampling_factors(out.read_bytes()) == expected


@needs_engine
def test_convert_jpg_default_subsampling_is_420_and_default_quality_is_90(workdir):
    """默认二次采样 4:2:0、默认质量 90（不传参数与显式传值产物字节一致）"""
    inp = workdir / "A.png"
    make_gradient_png(inp)
    p1 = run_engine(["-i", inp, "--convert-only", "-f", "jpg"])
    assert p1.returncode == 0, p1.stderr
    default_bytes = (workdir / "A-conv.jpg").read_bytes()
    p2 = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "--subsampling", "420", "-q", "90"])
    assert p2.returncode == 0, p2.stderr
    assert (workdir / "A-conv.jpg").read_bytes() == default_bytes
    assert jpeg_sampling_factors(default_bytes) == (2, 2)


@needs_engine
def test_convert_jpg_quality_affects_size(workdir):
    """JPG 质量参数生效：低质量产物明显更小"""
    inp = workdir / "A.png"
    make_gradient_png(inp)
    p1 = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "-q", "30"])
    assert p1.returncode == 0, p1.stderr
    low = (workdir / "A-conv.jpg").read_bytes()
    p2 = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "-q", "95"])
    assert p2.returncode == 0, p2.stderr
    high = (workdir / "A-conv.jpg").read_bytes()
    assert len(low) < len(high)


@needs_engine
def test_convert_png_keeps_alpha_by_default_and_flattens_when_off(workdir):
    """PNG 保留透明通道（默认开）/ 关时铺白底"""
    inp = workdir / "A.png"
    make_rgba(inp)
    p1 = run_engine(["-i", inp, "--convert-only", "-f", "png"])
    assert p1.returncode == 0, p1.stderr
    kept = Image.open(workdir / "A-conv.png")
    assert kept.mode == "RGBA"
    assert kept.getpixel((2, 2))[3] == 255 and kept.getpixel((30, 2))[3] == 0

    p2 = run_engine(["-i", inp, "--convert-only", "-f", "png", "--png-alpha", "white"])
    assert p2.returncode == 0, p2.stderr
    flat = Image.open(workdir / "A-conv.png")
    assert flat.mode == "RGB"
    r, g, b = flat.getpixel((30, 2))
    assert r >= 250 and g >= 250 and b >= 250


@needs_engine
def test_convert_la_gray_alpha_preserved_or_flattened_by_target(workdir):
    """灰度+透明输入：PNG 保留/铺白、WebP 保留、JPG 铺白"""
    inp = workdir / "L.png"
    img = Image.new("LA", (32, 24))
    px = img.load()
    for y in range(24):
        for x in range(32):
            px[x, y] = (120, 255) if x < 16 else (120, 0)
    img.save(inp)

    p = run_engine(["-i", inp, "--convert-only", "-f", "png"])
    assert p.returncode == 0, p.stderr
    kept = Image.open(workdir / "L-conv.png")
    assert kept.mode == "RGBA"
    assert kept.getpixel((2, 2))[3] == 255 and kept.getpixel((30, 2))[3] == 0

    p = run_engine(["-i", inp, "--convert-only", "-f", "png", "--png-alpha", "white"])
    assert p.returncode == 0, p.stderr
    flat = Image.open(workdir / "L-conv.png")
    assert flat.mode == "RGB"
    assert all(v >= 250 for v in flat.getpixel((30, 2)))

    p = run_engine(["-i", inp, "--convert-only", "-f", "webp"])
    assert p.returncode == 0, p.stderr
    webp = Image.open(workdir / "L-conv.webp")
    assert webp.mode == "RGBA"
    assert webp.getpixel((2, 2))[3] == 255 and webp.getpixel((30, 2))[3] == 0

    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg"])
    assert p.returncode == 0, p.stderr
    jpg = Image.open(workdir / "L-conv.jpg")
    assert all(v >= 245 for v in jpg.getpixel((30, 2)))


@needs_engine
def test_convert_webp_keeps_alpha_and_supports_lossless_and_quality(workdir):
    """WebP 保留输入透明通道；无损可逐像素还原；质量参数影响体积"""
    rgba_in = workdir / "A.png"
    make_rgba(rgba_in)
    p = run_engine(["-i", rgba_in, "--convert-only", "-f", "webp"])
    assert p.returncode == 0, p.stderr
    out = Image.open(workdir / "A-conv.webp")
    assert out.mode == "RGBA"
    assert out.getpixel((2, 2))[3] == 255 and out.getpixel((30, 2))[3] == 0

    grad = workdir / "G.png"
    grad_img = make_gradient_png(grad)
    p = run_engine(["-i", grad, "--convert-only", "-f", "webp", "--webp-lossless", "-q", "10"])
    assert p.returncode == 0, p.stderr
    lossless = Image.open(workdir / "G-conv.webp").convert("RGB")
    assert lossless.tobytes() == grad_img.tobytes()

    p1 = run_engine(["-i", grad, "--convert-only", "-f", "webp", "-q", "30"])
    assert p1.returncode == 0, p1.stderr
    low = (workdir / "G-conv.webp").read_bytes()
    p2 = run_engine(["-i", grad, "--convert-only", "-f", "webp", "-q", "95"])
    assert p2.returncode == 0, p2.stderr
    high = (workdir / "G-conv.webp").read_bytes()
    assert len(low) < len(high)


@needs_engine
def test_convert_alpha_input_to_jpg_flattens_to_white(workdir):
    """带透明通道输入转 JPG 始终铺白底"""
    inp = workdir / "A.png"
    make_rgba(inp)
    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg"])
    assert p.returncode == 0, p.stderr
    out = Image.open(workdir / "A-conv.jpg")
    assert out.mode == "RGB"
    r, g, b = out.getpixel((30, 2))
    assert r >= 250 and g >= 250 and b >= 250
    r, g, b = out.getpixel((2, 2))
    assert r >= 180 and g <= 60 and b <= 70


@needs_engine
def test_convert_products_carry_no_source_metadata(workdir):
    """产物不含源图元数据（JPEG EXIF 与 PNG 文本块都不保留）"""
    exif = Image.Exif()
    exif[0x010E] = "secret-exif"
    src = workdir / "S.jpg"
    make_jpg(src, size=(32, 32))
    Image.open(src).save(src, quality=95, exif=exif)
    assert b"Exif" in src.read_bytes()

    meta = PngImagePlugin.PngInfo()
    meta.add_text("Comment", "secret-png")
    png_src = workdir / "P.png"
    make_png(png_src, size=(32, 32))
    Image.open(png_src).save(png_src, pnginfo=meta)
    assert b"secret-png" in png_src.read_bytes()

    p = run_engine(["-i", src, "--convert-only", "-f", "jpg", "--suffix", "file"])
    assert p.returncode == 0, p.stderr
    jpg_out = (workdir / "S-conv.jpg").read_bytes()
    assert b"Exif" not in jpg_out and b"secret-exif" not in jpg_out

    p = run_engine(["-i", png_src, "--convert-only", "-f", "png", "--suffix", "file"])
    assert p.returncode == 0, p.stderr
    png_out = (workdir / "P-conv.png").read_bytes()
    assert b"secret-png" not in png_out

    p = run_engine(["-i", src, "--convert-only", "-f", "webp", "--suffix", "file"])
    assert p.returncode == 0, p.stderr
    webp_out = (workdir / "S-conv.webp").read_bytes()
    assert b"Exif" not in webp_out and b"secret-exif" not in webp_out


@needs_engine
@pytest.mark.parametrize("mode,expect_dir", [
    ("both", True),
    ("folder", True),
    ("file", False),
    ("none", False),
])
def test_convert_suffix_modes_folder_input(workdir, mode, expect_dir):
    """文件夹输入 × 四态：-conv 段固定；开（两者）/开（文件夹）进 <目录>-conv/ 且产物名干净，
    开（文件）落源目录、文件名带 -conv，关落源目录、原名 + 目标扩展名"""
    folder = workdir / "pics"
    folder.mkdir()
    make_png(folder / "A.png", size=(24, 16))
    make_png(folder / "B.png", size=(24, 16))
    p = run_engine(["-i", folder, "--convert-only", "-f", "jpg", "--suffix", mode])
    assert p.returncode == 0, p.stderr
    if expect_dir:
        outdir = workdir / "pics-conv"
        assert sorted(x.name for x in outdir.iterdir()) == ["A.jpg", "B.jpg"]
    else:
        expected = ["A-conv.jpg", "B-conv.jpg"] if mode == "file" else ["A.jpg", "B.jpg"]
        assert sorted(x.name for x in folder.iterdir() if x.suffix == ".jpg") == expected
    assert sorted(x.name for x in folder.iterdir() if x.suffix == ".png") == ["A.png", "B.png"]


@needs_engine
@pytest.mark.parametrize("mode,expected_name", [
    ("both", "A-conv.jpg"),
    ("file", "A-conv.jpg"),
    ("folder", "A.jpg"),
    ("none", "A.jpg"),
])
def test_convert_suffix_modes_single_file(workdir, mode, expected_name):
    """单文件输入 × 四态：开（两者）/开（文件）产物名带 -conv；
    开（文件夹）/关无目录可挂，产物 = 原名 + 目标扩展名（落源目录）"""
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "--suffix", mode])
    assert p.returncode == 0, p.stderr
    products = sorted(x.name for x in workdir.iterdir() if x.suffix == ".jpg")
    assert products == [expected_name]


@needs_engine
def test_convert_sequence_rename_numbers_products_in_natural_order(workdir):
    """序列化重命名在转换模式照常生效：产物按自然序编号、源文件名不动"""
    folder = workdir / "seq"
    folder.mkdir()
    make_png(folder / "2.png", size=(32, 32))
    make_png(folder / "1.png", size=(40, 40))
    make_png(folder / "10.png", size=(48, 48))
    p = run_engine(["-i", folder, "--convert-only", "-f", "png", "--sequence"])
    assert p.returncode == 0, p.stderr
    outdir = workdir / "seq-conv"
    assert sorted(x.name for x in outdir.iterdir()) == ["001.png", "002.png", "003.png"]
    assert Image.open(outdir / "001.png").size == (40, 40)
    assert Image.open(outdir / "002.png").size == (32, 32)
    assert Image.open(outdir / "003.png").size == (48, 48)
    assert sorted(x.name for x in folder.iterdir()) == ["1.png", "10.png", "2.png"]


@needs_engine
def test_convert_sequence_single_file_product_name(workdir):
    """单文件 + 序列化重命名：产物编号恒为 001，开（两者）时带 -conv"""
    inp = workdir / "A.png"
    make_png(inp, size=(24, 16))
    p = run_engine(["-i", inp, "--convert-only", "-f", "png", "--sequence"])
    assert p.returncode == 0, p.stderr
    assert sorted(x.name for x in workdir.iterdir()) == ["001-conv.png", "A.png"]


@needs_engine
def test_convert_delete_input_deletes_sources_after_write(workdir):
    """删除输入文件在转换模式照常生效：产物写盘后删源"""
    folder = workdir / "manga"
    folder.mkdir()
    make_png(folder / "a.png")
    make_png(folder / "b.png")
    p = run_engine(["-i", folder, "--convert-only", "-f", "jpg", "--delete-input"])
    assert p.returncode == 0, p.stderr
    outdir = workdir / "manga-conv"
    assert sorted(x.name for x in outdir.iterdir()) == ["a.jpg", "b.jpg"]
    assert sorted(x.name for x in folder.iterdir()) == []


@needs_engine
def test_convert_same_format_in_place_reencode(workdir):
    """目标格式等于源格式：关后缀段时原地重新编码覆盖源文件（内容重新编码、文件仍在）"""
    inp = workdir / "A.jpg"
    make_jpg(inp, size=(64, 64))
    before = inp.read_bytes()
    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "--suffix", "none", "-q", "50"])
    assert p.returncode == 0, p.stderr
    assert sorted(x.name for x in workdir.iterdir()) == ["A.jpg"]
    after = inp.read_bytes()
    assert after != before
    assert Image.open(inp).size == (64, 64)


@needs_engine
def test_convert_same_path_skips_delete_input(workdir):
    """产物与输入同路径：跳过删除输入文件，产物保留"""
    inp = workdir / "A.jpg"
    make_jpg(inp, size=(64, 64))
    p = run_engine(["-i", inp, "--convert-only", "-f", "jpg", "--suffix", "folder", "--delete-input"])
    assert p.returncode == 0, p.stderr
    assert sorted(x.name for x in workdir.iterdir()) == ["A.jpg"]
    assert Image.open(inp).format == "JPEG"


@needs_engine
def test_convert_folder_with_corrupt_file_reports_failure_and_continues(workdir):
    """损坏文件按单文件失败计、其余文件照常产出，汇总与退出码沿用超分口径"""
    folder = workdir / "mixed"
    folder.mkdir()
    make_png(folder / "good.png", size=(24, 16))
    (folder / "bad.png").write_bytes(b"not an image at all")
    p = run_engine(["-i", folder, "--convert-only", "-f", "png"])
    assert p.returncode == 3, (p.returncode, p.stderr)
    outdir = workdir / "mixed-conv"
    assert (outdir / "good.png").exists()
    assert not (outdir / "bad.png").exists()
    assert "decode image failed" in p.stderr
    assert "finished with 1 io failures" in p.stderr
    assert "progress 1/2" in p.stdout and "progress 2/2" in p.stdout


@needs_engine
def test_convert_only_rejects_format_same(workdir):
    """转换模式的目标格式必须是 jpg/png/webp，`-f same` 按参数错误拒绝"""
    inp = workdir / "A.png"
    make_png(inp)
    p = run_engine(["-i", inp, "--convert-only", "-f", "same"])
    assert p.returncode == 1, (p.returncode, p.stderr)
