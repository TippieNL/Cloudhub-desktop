#!/usr/bin/env python3
"""Draw the application icon: the mark of CloudHub 2 (its tools/make-icons.php), with soft edges and at the sizes Windows uses.

    python build/make-icon.py        needs Pillow; the results are committed
"""
from pathlib import Path
from PIL import Image, ImageDraw

BRAND, INK, SCALE = (0x14, 0x79, 0xC9, 255), (255, 255, 255, 255), 8
ASSETS = Path(__file__).resolve().parent.parent / "src/CloudHub.Desktop/Assets"


def draw(size: int) -> Image.Image:
    n = size * SCALE
    im = Image.new("RGBA", (n, n), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    d.rounded_rectangle((0, 0, n - 1, n - 1), n * 0.22, BRAND)
    # Larger than on a phone: a taskbar icon has 16 to 32 pixels to be recognised in.
    mark = n * (0.96 if size <= 32 else 0.86)
    ox, oy = (n - mark) / 2 - mark * 0.01, (n - mark) / 2 + mark * 0.01
    p = lambda x, y: (ox + x * mark / 100, oy + y * mark / 100)
    def circle(x, y, diameter):
        (cx, cy), r = p(x, y), diameter * mark / 200
        d.ellipse((cx - r, cy - r, cx + r, cy + r), INK)
    circle(30, 50, 34); circle(52, 40, 46); circle(74, 52, 30)
    d.rectangle((*p(30, 50), *p(74, 67)), INK)
    d.polygon([p(52, 28), p(66, 46), p(38, 46)], BRAND)
    d.rectangle((*p(46, 44), *p(58, 70)), BRAND)
    return im.resize((size, size), Image.LANCZOS)


ASSETS.mkdir(parents=True, exist_ok=True)
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
images = [draw(s) for s in sizes]
images[-1].save(ASSETS / "CloudHub.ico", sizes=[(s, s) for s in sizes], append_images=images[:-1])
images[-1].save(ASSETS / "CloudHub.png", optimize=True)
