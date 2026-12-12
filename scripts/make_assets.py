"""Build ui/logo.png and ui/icon.ico from a source logo image.

Usage: python scripts/make_assets.py <source.png>
"""
import os
import sys

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
UI = os.path.join(ROOT, "ui")


def square(im, size, pad=0.04):
    resample = getattr(getattr(Image, "Resampling", Image), "LANCZOS", 1)
    bbox = im.split()[-1].getbbox()
    if bbox:
        im = im.crop(bbox)
    w, h = im.size
    side = max(w, h)
    canvas = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    canvas.paste(im, ((side - w) // 2, (side - h) // 2), im)
    inner = int(side * (1 - pad * 2))
    canvas = canvas.resize((inner, inner), resample)
    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    off = (size - inner) // 2
    out.paste(canvas, (off, off), canvas)
    return out


def main():
    src = sys.argv[1] if len(sys.argv) > 1 else os.path.join(UI, "logo_source.png")
    im = Image.open(src).convert("RGBA")

    logo = square(im, 512)
    logo.save(os.path.join(UI, "logo.png"), optimize=True)

    icon = square(im, 256, pad=0.02)
    icon.save(os.path.join(UI, "icon.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])

    print("wrote", os.path.join(UI, "logo.png"), logo.size)
    print("wrote", os.path.join(UI, "icon.ico"))


if __name__ == "__main__":
    main()
