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

SHOWN_EV = threading.Event()

JS = r"""
(() => {
  const L = document.getElementById('list');
  const rows = [...L.querySelectorAll('.rowa')];
  const lr = L.getBoundingClientRect();
  const vis = rows.filter(r => {
    const b = r.getBoundingClientRect();
    return b.top >= lr.top - 1 && b.bottom <= lr.bottom + 1;
  });
  const partial = rows.filter(r => {
    const b = r.getBoundingClientRect();
    return b.bottom > lr.bottom + 1 && b.top < lr.bottom - 1;
  });
  return {
    listH: Math.round(lr.height),
    listMaxH: L.style.maxHeight,
    clientH: L.clientHeight,
    rowH: rows[0] ? Math.round(rows[0].getBoundingClientRect().height) : 0,
    fullRows: vis.length,
    partial: partial.slice(0, 3).map(r => {
      const b = r.getBoundingClientRect();
      return { top: Math.round(b.top - lr.top), bottom: Math.round(b.bottom - lr.top), listBottom: Math.round(lr.height) };
    }),
    toastShown: document.getElementById('toast').classList.contains('show')
  };
})()
"""


def run(win):
    SHOWN_EV.wait(15)
    time.sleep(1.2)
    for _ in range(40):
        r = win.evaluate_js("({b: STATE.BOOTED, a: document.querySelectorAll('.rowa').length})")
        if isinstance(r, dict) and r.get("b") and r.get("a", 0) > 5:
            break
        time.sleep(0.3)
    time.sleep(1.0)
    print("A:", win.evaluate_js(JS), flush=True)
    for (w, h) in [(1104, 751), (1120, 790), (900, 640), (560, 500)]:
        win.resize(w, h)
        time.sleep(0.8)
        print(f"--- {w}x{h}:", win.evaluate_js(JS), flush=True)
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
