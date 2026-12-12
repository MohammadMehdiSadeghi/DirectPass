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


def run(win):
    SHOWN_EV.wait(20)
    time.sleep(1.2)
    for _ in range(50):
        r = win.evaluate_js("({b: STATE.BOOTED, a: document.querySelectorAll('.rowa').length})")
        if isinstance(r, dict) and r.get("b") and r.get("a", 0) > 5:
            break
        time.sleep(0.3)
    time.sleep(0.8)
    print("rows:", win.evaluate_js("document.querySelectorAll('.rowa').length"), flush=True)
    print("not-by rows:", win.evaluate_js("document.querySelectorAll('.rowa:not(.by)').length"), flush=True)
    info = win.evaluate_js("""(() => {
      const r = document.querySelector('.rowa:not(.by)');
      if (!r) return { ok: false };
      const path = r.dataset.path;
      r.click();
      return { ok: true, path, after: STATE.config.bypassedExes.length };
    })()""")
    print("clicked:", info, flush=True)
    time.sleep(1.2)
    print("state after:", win.evaluate_js("({n: STATE.config.bypassedExes.length, rowsBy: document.querySelectorAll('.rowa.by').length, sApp: document.getElementById('sApp').textContent, sSys: document.getElementById('sSys').textContent, err: window.__err || null})"), flush=True)
    print("STATS:", win.evaluate_js("({sys: STATE.stats.systemBytes, perAppKeys: Object.keys(STATE.stats.perApp || {}).length})"), flush=True)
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
