import os
import sys
import tempfile
import threading
import time

os.environ.setdefault("DP_CONFIG", os.path.join(tempfile.gettempdir(), "directpass_audit_config.json"))

import webview

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)
import app as dp_app

SHOWN_EV = threading.Event()

JS = r"""
(() => {
  const sel = '.glass, .card, .power, .apps, .apps-h > .row > *, .card-h, .select, .chips, .chip, .stats, .stat, .ips, .ip, .seg, .search, .mini, .btn, .list-head, .list';
  const els = [...document.querySelectorAll(sel)].filter(e => {
    const cs = getComputedStyle(e);
    const r = e.getBoundingClientRect();
    return cs.display !== 'none' && cs.visibility !== 'hidden' && r.width > 2 && r.height > 2;
  });
  const name = e => e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + (typeof e.className === 'string' && e.className ? '.' + e.className.trim().split(/\s+/).slice(0, 2).join('.') : '');
  const hits = [];
  for (let i = 0; i < els.length; i++) {
    for (let j = i + 1; j < els.length; j++) {
      const a = els[i], b = els[j];
      if (a.contains(b) || b.contains(a)) continue;
      const ra = a.getBoundingClientRect(), rb = b.getBoundingClientRect();
      const ox = Math.min(ra.right, rb.right) - Math.max(ra.left, rb.left);
      const oy = Math.min(ra.bottom, rb.bottom) - Math.max(ra.top, rb.top);
      if (ox > 2 && oy > 2) {
        hits.push({ a: name(a), b: name(b), ox: Math.round(ox), oy: Math.round(oy) });
      }
    }
  }
  return { count: hits.length, hits: hits.slice(0, 15) };
})()
"""


def run(win):
    SHOWN_EV.wait(20)
    time.sleep(1.2)
    for _ in range(50):
        r = win.evaluate_js("({b: STATE.BOOTED, a: document.querySelectorAll('.rowa').length})")
        if isinstance(r, dict) and r.get("b") and r.get("a", 0) > 5:
            break
        time.sleep(0.3)
    time.sleep(0.8)
    for (w, h) in [(1120, 790), (1104, 751), (900, 640)]:
        win.resize(w, h)
        time.sleep(0.6)
        res = win.evaluate_js(JS)
        print(f"=== {w}x{h} overlaps={res['count']}", flush=True)
        for hit in res["hits"]:
            print("   ", hit["a"], "×", hit["b"], hit["ox"], hit["oy"], flush=True)
    # also with a dropdown open
    win.resize(1120, 790)
    time.sleep(0.5)
    win.evaluate_js("document.querySelector('#vpnSel .sel-btn').click()")
    time.sleep(0.5)
    res = win.evaluate_js(JS)
    print(f"=== dropdown open overlaps={res['count']}", flush=True)
    for hit in res["hits"][:10]:
        print("   ", hit["a"], "×", hit["b"], hit["ox"], hit["oy"], flush=True)
    print("DONE", flush=True)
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
