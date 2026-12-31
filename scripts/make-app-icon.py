"""生成 GUI 的 exe / 窗口图标：白色圆角方底 + 内嵌黑环 + 近黑几何 CI。

产物（相对仓库根目录，重跑覆盖）：
    gui/assets/app.png   512×512
    gui/assets/app.ico   16/32/48/64/128/256 六档

依赖 Pillow ≥ 8.1.0（ICO 多档写入使用 append_images）。用法：python scripts/make-app-icon.py
"""

import math
import sys
from pathlib import Path

import PIL
from PIL import Image, ImageChops, ImageDraw

BG = (0xFF, 0xFF, 0xFF)      # 白底
FG = (0x1A, 0x1A, 0x1A)      # 近黑字形与圆环
SS = 4                       # 超采样倍率（绘制后按块平均降采样）
HEIGHT_RATIO = 0.64          # 字形外接高度 / 画布边长
CORNER_RATIO = 0.1855        # 外圆角半径 / 画布边长
RING_MARGIN_RATIO = 0.07     # 黑环外侧白边 / 画布边长
RING_WIDTH_RATIO = 0.055     # 黑环厚度 / 画布边长
RING_OUTER_R_RATIO = 0.14    # 黑环外圆角半径 / 画布边长
RING_INNER_R_RATIO = 0.085   # 黑环内圆角半径 / 画布边长
BAR_RATIO = 0.10             # 笔画厚度 / 画布边长（C 环厚与 I 竖条宽同值）
C_DIAMETER_RATIO = 0.44      # C 外径 / 画布边长
C_OFFSET_RATIO = 0.03        # C 圆心相对画布中心上移 / 画布边长（补偿顶部开口）
OPEN_DEG = 38                # C 开口半角（度），绕正上方
MIN_GAP = 1                  # 小尺寸下环内白底的保底留边（像素）
PNG_SIZE = 512
ICO_SIZES = (16, 32, 48, 64, 128, 256)
MIN_PILLOW = (8, 1)          # ICO 多档写入依赖 append_images，低于此版本会被静默忽略
ROOT = Path(__file__).resolve().parent.parent


def layout(size):
    """把画布边长换算成各部件尺寸与坐标，取整到像素网格"""
    h = round(HEIGHT_RATIO * size)
    y0 = round((size - h) / 2)
    y1 = y0 + h
    bar = max(2, round(BAR_RATIO * size))
    c_dia = max(bar * 2, round(C_DIAMETER_RATIO * size))
    c_cx = size / 2
    c_cy = round(size / 2 - C_OFFSET_RATIO * size)
    m = max(1, round(RING_MARGIN_RATIO * size))
    t = max(1, round(RING_WIDTH_RATIO * size))
    r1 = round(RING_OUTER_R_RATIO * size)
    r2 = max(1, round(RING_INNER_R_RATIO * size))
    return {
        "y0": y0, "y1": y1, "bar": bar,
        "c_dia": c_dia, "c_cx": c_cx, "c_cy": c_cy,
        "ring_margin": m, "ring_width": t, "ring_r1": r1, "ring_r2": r2,
    }


def _box(x0, y0, x1, y1):
    """连续坐标的矩形（右/下边为开区间）→ 像素闭区间，保证整像素对齐"""
    return [x0 * SS, y0 * SS, x1 * SS - 1, y1 * SS - 1]


def glyph_mask(size):
    """CI 字形的覆盖掩码（L）：C 开口圆环朝上 + I 圆角竖条竖直插入"""
    p = layout(size)
    r_out = p["c_dia"] / 2
    r_in = r_out - p["bar"]
    cx, cy = p["c_cx"], p["c_cy"]
    i_w = p["bar"]
    i_x0 = size / 2 - i_w / 2

    layer = Image.new("L", (size * SS, size * SS), 0)
    d = ImageDraw.Draw(layer)

    # C：外圆挖内圆，再沿正上方切出开口
    d.ellipse(_box(cx - r_out, cy - r_out, cx + r_out, cy + r_out), fill=255)
    d.ellipse(_box(cx - r_in, cy - r_in, cx + r_in, cy + r_in), fill=0)
    a = math.radians(OPEN_DEG)
    reach = 2 * r_out
    d.polygon([
        (cx * SS, cy * SS),
        ((cx + reach * math.cos(-math.pi / 2 - a)) * SS, (cy + reach * math.sin(-math.pi / 2 - a)) * SS),
        ((cx + reach * math.cos(-math.pi / 2 + a)) * SS, (cy + reach * math.sin(-math.pi / 2 + a)) * SS),
    ], fill=0)

    # I：圆角竖条，上下以画布中心对称
    d.rounded_rectangle(_box(i_x0, p["y0"], i_x0 + i_w, p["y1"]),
                        radius=i_w / 4 * SS, fill=255)
    return layer.reduce(SS)


def tile_mask(size):
    """白色圆角方底的覆盖掩码（L）"""
    r = round(CORNER_RATIO * size) * SS
    layer = Image.new("L", (size * SS, size * SS), 0)
    ImageDraw.Draw(layer).rounded_rectangle(
        [0, 0, size * SS - 1, size * SS - 1], radius=r, fill=255)
    return layer.reduce(SS)


def ring_mask(size):
    """内嵌黑环的覆盖掩码（L）：外圆角矩形挖去内圆角矩形"""
    p = layout(size)
    m, t = p["ring_margin"], p["ring_width"]
    layer = Image.new("L", (size * SS, size * SS), 0)
    d = ImageDraw.Draw(layer)
    d.rounded_rectangle(_box(m, m, size - m, size - m),
                        radius=p["ring_r1"] * SS, fill=255)
    d.rounded_rectangle(_box(m + t, m + t, size - (m + t), size - (m + t)),
                        radius=p["ring_r2"] * SS, fill=0)
    return layer.reduce(SS)


def icon(size):
    """按边长生成一张 RGBA 图标：白色圆角方底 + 黑环 + 近黑字形

    颜色与 alpha 分开合成：paste 带 mask 时 RGB 也会被乘上 mask（透明画布上是黑），
    半透明边缘因此被压暗，缩到 16px 就是四角黑边。改用 putalpha + alpha_composite。
    """
    tile = Image.new("RGBA", (size, size), BG + (0,))
    tile.putalpha(tile_mask(size))
    ink = Image.new("RGBA", (size, size), FG + (0,))
    ink.putalpha(ImageChops.lighter(ring_mask(size), glyph_mask(size)))
    return Image.alpha_composite(tile, ink)


def require_pillow():
    """Pillow 版本过低时退出：旧版忽略 append_images，ICO 各档会退化成 256 缩略图"""
    major, minor = (int(n) for n in PIL.__version__.split(".")[:2])
    if (major, minor) < MIN_PILLOW:
        print(f"错误：需要 Pillow ≥ {MIN_PILLOW[0]}.{MIN_PILLOW[1]}，当前 {PIL.__version__}",
              file=sys.stderr)
        sys.exit(1)


def save_image(img, path, **kwargs):
    """写盘；目录缺失或无写权限时打印路径并以退出码 1 结束"""
    try:
        img.save(path, **kwargs)
    except OSError:
        print(f"无法写入 {path}", file=sys.stderr)
        sys.exit(1)


def main():
    require_pillow()
    png = ROOT / "gui" / "assets" / "app.png"
    ico = ROOT / "gui" / "assets" / "app.ico"
    save_image(icon(PNG_SIZE), png)

    frames = [icon(s) for s in ICO_SIZES]
    largest = frames[-1]
    save_image(largest, ico, format="ICO", sizes=[(s, s) for s in ICO_SIZES],
               append_images=frames[:-1])
    print(f"saved {png.relative_to(ROOT)} ({PNG_SIZE}x{PNG_SIZE})")
    print(f"saved {ico.relative_to(ROOT)} ({'/'.join(str(s) for s in ICO_SIZES)})")


if __name__ == "__main__":
    main()
