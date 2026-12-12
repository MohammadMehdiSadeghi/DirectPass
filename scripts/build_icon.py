"""Build ui/logo.png + ui/icon.ico from ui/icon.svg.

The icon is drawn as SVG (crisp at every size, no baked glow or fringe), then
rasterised by headless Chrome — which renders with a transparent background
when asked — and composited per size. Chrome is used instead of a Python SVG
library so the gradients and antialiasing match what a browser shows.

    python scripts/build_icon.py

Chrome path can be overridden with the CHROME env var.
"""
import os
import shutil
import subprocess
import sys
import tempfile

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
UI = os.path.join(ROOT, "ui")
SVG = os.path.join(UI, "icon.svg")
SVG_SMALL = os.path.join(UI, "icon-small.svg")
# Frames up to this size come from the simplified mark: at 16-32px the detailed
# globe/orbit turns to mush, so small sizes get the bolder silhouette instead.
SMALL_UPTO = 32
ICO_SIZES = [16, 24, 32, 48, 64, 128, 256]
CHROME = os.environ.get("CHROME") or r"C:\Program Files\Google\Chrome\Application\chrome.exe"


def chrome_shot(html_path, out_png, size):
    subprocess.run(
        [
            CHROME,
            "--headless",
            "--disable-gpu",
            "--hide-scrollbars",
            "--default-background-color=00000000",
            f"--window-size={size},{size}",
            "--force-device-scale-factor=1",
            f"--screenshot={out_png}",
            "file:///" + html_path.replace("\\", "/"),
        ],
        check=True,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )


def master(tmp, svg_path):
    """1024px render of the SVG, used as the single source for every size."""
    wrap = os.path.join(tmp, "wrap_" + os.path.basename(svg_path) + ".html")
    with open(wrap, "w", encoding="utf-8") as f:
        f.write(
            "<!doctype html><meta charset='utf-8'>"
            "<style>html,body{margin:0;background:transparent}"
            "img{display:block;width:100vw;height:100vh}</style>"
            f"<img src='file:///{svg_path.replace(os.sep, '/')}'>"
        )
    out = os.path.join(tmp, "master_" + os.path.basename(svg_path) + ".png")
    chrome_shot(wrap, out, 1024)
    return Image.open(out).convert("RGBA")


def trim(im):
    """Crop to the alpha silhouette and re-centre on a square."""
    box = im.split()[-1].getbbox()
    if box:
        im = im.crop(box)
    w, h = im.size
    side = max(w, h)
    out = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    out.paste(im, ((side - w) // 2, (side - h) // 2), im)
    return out


def render(mst, size):
    """Downscale with premultiplied alpha so the edge stays clean on any bg.

    Resampling straight RGBA averages colour across fully transparent pixels,
    which is where the pale fringe on light backgrounds comes from. Multiplying
    RGB by alpha first removes it.
    """
    if mst.size == (size, size):
        return mst.copy()
    pm = mst.convert("RGBa")  # premultiplied
    pm = pm.resize((size, size), getattr(getattr(Image, "Resampling", Image), "LANCZOS", 1))
    return pm.convert("RGBA")


def main():
    tmp = tempfile.mkdtemp(prefix="dpicon-")
    try:
        big = trim(master(tmp, SVG))
        small = trim(master(tmp, SVG_SMALL))

        logo = render(big, 512)
        logo.save(os.path.join(UI, "logo.png"), optimize=True)

        frames = [render(small if s <= SMALL_UPTO else big, s) for s in ICO_SIZES]
        frames[-1].save(
            os.path.join(UI, "icon.ico"),
            sizes=[(s, s) for s in ICO_SIZES],
            append_images=frames[:-1],
        )
        print("wrote", os.path.join(UI, "logo.png"), logo.size)
        print("wrote", os.path.join(UI, "icon.ico"), ICO_SIZES)
        print(f"frames <= {SMALL_UPTO}px from icon-small.svg")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
