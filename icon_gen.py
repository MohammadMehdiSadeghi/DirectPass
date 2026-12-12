import os
import subprocess
import sys
from PIL import Image

ROOT = os.path.dirname(os.path.abspath(__file__))
UI_DIR = os.path.join(ROOT, "ui")
SVG_PATH = os.path.join(UI_DIR, "icon.svg")
PNG_PATH = os.path.join(UI_DIR, "icon_raw.png")
ICO_PATH = os.path.join(UI_DIR, "icon.ico")

SVG = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <defs>
    <linearGradient id="bg" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#0F172A"/>
      <stop offset="100%" stop-color="#060B14"/>
    </linearGradient>
    <linearGradient id="accent" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#34D399"/>
      <stop offset="100%" stop-color="#059669"/>
    </linearGradient>
    <linearGradient id="vpn" x1="0" y1="0" x2="1" y2="1">
      <stop offset="0%" stop-color="#38BDF8"/>
      <stop offset="100%" stop-color="#0284C7"/>
    </linearGradient>
  </defs>
  <!-- Rounded squircle background -->
  <rect x="8" y="8" width="240" height="240" rx="56" fill="url(#bg)" stroke="#1E293B" stroke-width="6"/>
  <!-- Subtle inner highlight -->
  <rect x="14" y="14" width="228" height="228" rx="50" fill="none" stroke="#10B981" stroke-opacity="0.22" stroke-width="2"/>

  <!-- VPN tunnel block / node (left-bottom) -->
  <rect x="44" y="138" width="52" height="52" rx="14" fill="url(#vpn)" fill-opacity="0.22" stroke="#38BDF8" stroke-width="6"/>
  <circle cx="70" cy="164" r="10" fill="#38BDF8"/>

  <!-- Direct bypass bold path (sweeping from bottom-left up-right cleanly around VPN) -->
  <path d="M 52 92 C 52 58, 92 52, 134 52 L 194 52" fill="none" stroke="url(#accent)" stroke-width="22" stroke-linecap="round"/>
  <!-- Arrowhead -->
  <path d="M 164 26 L 208 52 L 164 78" fill="none" stroke="url(#accent)" stroke-width="22" stroke-linecap="round" stroke-linejoin="round"/>

  <!-- Lower split branch continuing forward -->
  <path d="M 102 164 L 196 164" fill="none" stroke="#34D399" stroke-opacity="0.38" stroke-width="14" stroke-linecap="round" stroke-dasharray="14 14"/>
  <circle cx="194" cy="164" r="13" fill="#10B981"/>
</svg>
"""


def find_edge():
    candidates = [
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
    ]
    for c in candidates:
        if os.path.exists(c):
            return c
    return None


def main():
    os.makedirs(UI_DIR, exist_ok=True)
    with open(SVG_PATH, "w", encoding="utf-8") as f:
        f.write(SVG)

    edge = find_edge()
    if edge:
        url = "file:///" + SVG_PATH.replace("\\", "/")
        subprocess.run([
            edge,
            "--headless=new",
            "--disable-gpu",
            "--default-background-color=00000000",
            "--window-size=256,256",
            f"--screenshot={PNG_PATH}",
            url,
        ], check=True)
        img = Image.open(PNG_PATH).convert("RGBA")
        # Ensure exact 256x256 centered
        bbox = img.getbbox()
        if bbox:
            cropped = img.crop(bbox)
            canvas = Image.new("RGBA", (256, 256), (0, 0, 0, 0))
            cropped.thumbnail((248, 248), Image.LANCZOS)
            ox = (256 - cropped.width) // 2
            oy = (256 - cropped.height) // 2
            canvas.paste(cropped, (ox, oy), cropped)
            img = canvas
        sizes = [(256, 256), (128, 128), (96, 96), (64, 64), (48, 48), (40, 40), (32, 32), (24, 24), (20, 20), (16, 16)]
        img.save(ICO_PATH, format="ICO", sizes=sizes)
        try:
            os.remove(PNG_PATH)
        except OSError:
            pass
        print("Generated:", ICO_PATH, "bbox=", bbox)
    else:
        print("Edge not found!", file=sys.stderr)
        sys.exit(1)


if __name__ == "__main__":
    main()
