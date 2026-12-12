import ctypes
import ctypes.wintypes as wt
import sys

from PIL import Image

u32 = ctypes.windll.user32
g32 = ctypes.windll.gdi32

TITLE = "DirectPass — دایرکت‌پس"


def capture(hwnd, out_path):
    rect = wt.RECT()
    u32.GetWindowRect(hwnd, ctypes.byref(rect))
    w, h = rect.right - rect.left, rect.bottom - rect.top
    if w <= 0 or h <= 0:
        raise RuntimeError(f"bad window rect {w}x{h}")

    hdc = u32.GetWindowDC(hwnd)
    mdc = g32.CreateCompatibleDC(hdc)
    bmp = g32.CreateCompatibleBitmap(hdc, w, h)
    g32.SelectObject(mdc, bmp)

    # PW_RENDERFULLCONTENT = 2 (captures DWM/GPU composited webview content)
    ok = u32.PrintWindow(hwnd, mdc, 2)

    class BITMAPINFOHEADER(ctypes.Structure):
        _fields_ = [
            ("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
            ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
            ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
            ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD),
        ]

    bi = BITMAPINFOHEADER()
    bi.biSize = ctypes.sizeof(BITMAPINFOHEADER)
    bi.biWidth = w
    bi.biHeight = -h
    bi.biPlanes = 1
    bi.biBitCount = 32
    bi.biCompression = 0

    buf = ctypes.create_string_buffer(w * h * 4)
    lines = g32.GetDIBits(mdc, bmp, 0, h, buf, ctypes.byref(bi), 0)

    g32.DeleteObject(bmp)
    g32.DeleteDC(mdc)
    u32.ReleaseDC(hwnd, hdc)

    img = Image.frombuffer("RGB", (w, h), buf, "raw", "BGRX", 0, 1)
    img.save(out_path)
    return ok, lines, (w, h), img


def main():
    out = sys.argv[1] if len(sys.argv) > 1 else r"C:\Users\Mohammad\Desktop\dp-print.png"
    hwnd = u32.FindWindowW(None, TITLE)
    print("hwnd", hwnd)
    ok, lines, size, img = capture(hwnd, out)
    px = img.resize((40, 30)).convert("RGB")
    data = list(px.getdata())
    n = len(data)
    print("PrintWindow ok:", bool(ok), "lines:", lines, "size:", size)
    print("mean:", tuple(round(sum(p[i] for p in data) / n) for i in range(3)))
    print("saved", out)


if __name__ == "__main__":
    main()
