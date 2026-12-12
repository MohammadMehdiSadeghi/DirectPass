import os
import sys
import threading
import time

import tempfile

os.environ.setdefault("DP_CONFIG", os.path.join(tempfile.gettempdir(), "directpass_audit_config.json"))

import webview

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)
import app as dp_app
from capture_window import capture

SHOWN_EV = threading.Event()
OUT = r"C:\Users\Mohammad\Desktop\dp-dropdown.png"


def run(win):
    SHOWN_EV.wait(20)
    time.sleep(1.5)
    for _ in range(60):
        r = win.evaluate_js("({b: STATE.BOOTED, a: document.querySelectorAll('.rowa').length})")
        if isinstance(r, dict) and r.get("b") and r.get("a", 0) > 5:
            break
        time.sleep(0.3)
    time.sleep(0.8)
    win.evaluate_js("document.querySelector('#vpnSel .sel-btn').click()")
    time.sleep(0.6)
    info = win.evaluate_js("""(() => {
      const m = document.querySelector('.menu.open');
      if (!m) return { open: false };
      const r = m.getBoundingClientRect();
      return { open: true, rect: [Math.round(r.left), Math.round(r.top), Math.round(r.right), Math.round(r.bottom)],
               opts: m.querySelectorAll('.opt').length, inBody: m.parentNode === document.body };
    })()""")
    print("MENU:", info, flush=True)
    hwnd = win.native.Handle.ToInt64()
    ok, lines, size, img = capture(hwnd, OUT)
    print("captured", ok, size, flush=True)
    time.sleep(0.3)
    os._exit(0)


def main():
    dp_app.ENGINE.start()
    win = webview.create_window(
        "DirectPass — دایرکت‌پس", dp_app.UI_HTML, js_api=dp_app.Api(),
        width=1120, height=790, min_size=(540, 480),
        frameless=True, easy_drag=False, background_color="#070d16",
    )
    dp_app.WINDOW[0] = win
    win.events.shown += lambda: (dp_app.on_shown(), SHOWN_EV.set())
    webview.start(run, win, http_server=True, icon=dp_app.ICO_PATH)
    os._exit(0)


if __name__ == "__main__":
    main()
