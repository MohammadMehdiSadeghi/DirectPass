import ctypes
import json
import os
import sys
import threading
import time

import webview

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)
import app as dp_app

SHOWN_EV = threading.Event()

AUDIT_JS = r"""
(() => {
  const vw = window.innerWidth, vh = window.innerHeight;
  const out = { viewport: [vw, vh], clipped: [], overflowing: [], tiny: [], overlap: [] };
  const vis = (el) => {
    const cs = getComputedStyle(el);
    if (cs.display === 'none' || cs.visibility === 'hidden' || cs.opacity === '0') return false;
    const r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0;
  };
  const name = (el) => el.tagName.toLowerCase() + (el.id ? '#' + el.id : '') +
    (el.className && typeof el.className === 'string' ? '.' + el.className.trim().split(/\s+/).join('.') : '');

  const all = [...document.querySelectorAll('body *')];
  for (const el of all) {
    if (!vis(el)) continue;
    const cs = getComputedStyle(el);
    const r = el.getBoundingClientRect();
    const scrolls = el.scrollWidth - el.clientWidth > 1;
    const hides = /hidden|clip/.test(cs.overflowX + cs.overflow);
    const ellipsis = cs.textOverflow === 'ellipsis';
    const txt = (el.textContent || '').trim().replace(/\s+/g, ' ');
    if (scrolls && hides && !ellipsis && txt.length > 0 && el.children.length === 0) {
      out.clipped.push({ el: name(el), text: txt.slice(0, 48), sw: el.scrollWidth, cw: el.clientWidth });
    }
    if (txt && el.children.length === 0 && r.height < 10) {
      out.tiny.push({ el: name(el), text: txt.slice(0, 32), h: Math.round(r.height) });
    }
    if (r.right > vw + 1 || r.left < -1 || r.bottom > vh + 2) {
      const inScroller = el.closest('.list, .col, main, .menu');
      if (!inScroller) out.overflowing.push({ el: name(el), rect: [Math.round(r.left), Math.round(r.top), Math.round(r.right), Math.round(r.bottom)] });
      else if (r.right > vw + 1 || r.left < -1) out.overflowing.push({ el: name(el), rect: [Math.round(r.left), Math.round(r.top), Math.round(r.right), Math.round(r.bottom)] });
    }
  }
  // rows: which cells are cramped
  out.rows = [...document.querySelectorAll('.rowa')].slice(0, 3).map(row => {
    const cells = [...row.querySelectorAll('.who b, .who code, .status span, .route-tag, .sw')];
    return {
      row: Math.round(row.getBoundingClientRect().width),
      cells: cells.map(c => ({ t: (c.textContent || '').slice(0, 18), w: Math.round(c.getBoundingClientRect().width), sw: c.scrollWidth, cw: c.clientWidth }))
    };
  });
  out.docOverflowX = document.documentElement.scrollWidth - vw;
  out.truncAll = out.clipped.length; out.overAll = out.overflowing.length;
  out.clipped = out.clipped.slice(0, 14); out.overflowing = out.overflowing.slice(0, 14); out.tiny = out.tiny.slice(0, 8);
  return out;
})()
"""


def audit(win):
    SHOWN_EV.wait(15.0)
    time.sleep(1.0)
    deadline = time.time() + 20
    while time.time() < deadline:
        r = win.evaluate_js("({b: STATE.BOOTED, a: document.querySelectorAll('.rowa').length})")
        if isinstance(r, dict) and r.get("b") and r.get("a", 0) > 5:
            break
        time.sleep(0.3)

    sizes = [(1120, 790), (1104, 751), (1420, 900), (900, 640), (700, 580), (560, 500)]
    for (w, h) in sizes:
        try:
            win.resize(w, h)
        except Exception:
            pass
        time.sleep(0.5)
        try:
            res = win.evaluate_js(AUDIT_JS)
        except Exception as e:
            print(f"--- {w}x{h}: eval error {e}", flush=True)
            continue
        print(f"\n=== {w}x{h} -> viewport {res.get('viewport')} docOverflowX={res.get('docOverflowX')} clipped={res.get('truncAll')} overflowing={res.get('overAll')}", flush=True)
        for c in res.get("clipped", []):
            print("  CLIP:", c["el"], "|", c["text"], f"sw{c['sw']}>cw{c['cw']}", flush=True)
        for c in res.get("overflowing", []):
            print("  OVER:", c["el"], c["rect"], flush=True)
        for c in res.get("tiny", []):
            print("  TINY:", c["el"], "|", c["text"], c["h"], flush=True)
        for row in res.get("rows", []):
            print("  ROW w=%s" % row["row"], [(c["t"], c["w"]) for c in row["cells"]], flush=True)
    print("\nAUDIT DONE", flush=True)
    os._exit(0)


def main():
    dp_app.ENGINE.start()
    api = dp_app.Api()
    win = webview.create_window(
        "DirectPass — دایرکت‌پس",
        dp_app.UI_HTML,
        js_api=api,
        width=1120,
        height=790,
        min_size=(540, 480),
        frameless=True,
        easy_drag=False,
        background_color="#070d16",
    )
    dp_app.WINDOW[0] = win
    win.events.shown += lambda: (dp_app.on_shown(), SHOWN_EV.set())
    webview.start(audit, win, http_server=True, icon=dp_app.ICO_PATH)
    os._exit(0)


if __name__ == "__main__":
    main()
