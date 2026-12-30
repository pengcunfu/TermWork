# -*- coding: utf-8 -*-
"""Generate SigxorWorkbench app icon (SigxorWorkbench/Resources/icon.ico) with Pillow.

图形与 DevEnv 的 logo 一致（64 单位坐标系：圆角盒体 + 提示符 >_），盒体改为黑色。
"""
import os
import struct
from io import BytesIO
from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, 'SigxorWorkbench', 'Resources', 'icon.ico')
os.makedirs(os.path.dirname(OUT), exist_ok=True)

# ---- 调色板（与 DevEnv logo 一致，盒体由青色改为黑色）----
BOX_BLACK = (0, 0, 0, 255)        # 盒体
AMBER = (0xFB, 0xBF, 0x24, 255)   # 提示符下划线
PAPER = (0xF0, 0xFD, 0xFA, 255)   # 提示符箭头


def draw_logo(size, compact):
    """按 64 单位坐标系绘制，超采样后缩放，保证边缘抗锯齿。"""
    ss = 8
    s = size * ss
    img = Image.new('RGBA', (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    k = s / 64.0

    def p(x, y):
        return (x * k, y * k)

    # 圆角盒体铺满画布
    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=15 * k, fill=BOX_BLACK)

    width = 7.5 if compact else 6.2
    w = width * k
    if compact:
        arrow = [(14, 19), (30, 32), (14, 45)]
        under = [(36, 45), (50, 45)]
    else:
        arrow = [(16, 20), (30, 32), (16, 44)]
        under = [(36, 44), (48, 44)]

    def stroke(points, color):
        pts = [p(x, y) for x, y in points]
        d.line(pts, fill=color, width=int(round(w)), joint='curve')
        r = w / 2
        for x, y in pts:
            d.ellipse([x - r, y - r, x + r, y + r], fill=color)

    stroke(arrow, PAPER)
    stroke(under, AMBER)

    return img.resize((size, size), Image.LANCZOS)


def write_ico(frames, dest):
    header = struct.pack('<HHH', 0, 1, len(frames))
    entries = b''
    data = b''
    offset = 6 + 16 * len(frames)
    for size, png in frames:
        dim = 0 if size >= 256 else size
        entries += struct.pack('<BBBBHHII', dim, dim, 0, 0, 1, 32, len(png), offset)
        offset += len(png)
        data += png
    with open(dest, 'wb') as f:
        f.write(header + entries + data)


frames = []
for size in (16, 24, 32, 48, 64, 128, 256):
    bmp = draw_logo(size, compact=size <= 24)
    buf = BytesIO()
    bmp.save(buf, format='PNG')
    frames.append((size, buf.getvalue()))

write_ico(frames, OUT)
print('wrote', OUT, os.path.getsize(OUT), 'bytes')
