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
  const r2 = (x) => Math.round(x * 10) / 10;
  const box = (el) => { const r = el.getBoundingClientRect(); return [r2(r.left), r2(r.right), r2(r.width)]; };
  const head = document.querySelector('.list-head');
  const hcells = [...head.querySelectorAll('span')].map(s => ({ t: s.textContent.trim().slice(0, 10), b: box(s) }));
  const row = document.querySelector('.rowa');  const rcells = row ? [
    { t: 'who', b: box(row.querySelector('.who')) },
    { t: 'status', b: box(row.querySelector('.status')) },
    { t: 'route', b: box(row.querySelector('.route-tag')) },
    { t: 'sw', b: box(row.querySelector('.sw')) }
  ] : [];
  const cards = [...document.querySelectorAll('main .col > *')].map(c => {
    const r = c.getBoundingClientRect();
    return { c: c.className.split(' ').pop(), top: r2(r.top), bottom: r2(r.bottom), h: r2(r.height) };
  });
  const gaps = [];
  for (let i = 1; i < cards.length; i++) gaps.push(r2(cards[i].top - cards[i - 1].bottom));
  const app = document.querySelector('.app').getBoundingClientRect();
  const main = document.querySelector('main').getBoundingClientRect();
  const appsPanel = document.querySelector('.apps').getBoundingClientRect();
  const vw = window.innerWidth, vh = window.innerHeight;
  const list = document.querySelector('.list');
  return {
    viewport: [vw, vh],
    headers: hcells, rowCells: rcells,
    colGaps: gaps, cards,
    mainPad: { left: r2(main.left), right: r2(vw - main.right), top: r2(main.top), bottom: r2(vh - main.bottom) },
    appsPanel: { left: r2(appsPanel.left), right: r2(vw - appsPanel.right), bottom: r2(vh - appsPanel.bottom) },
    listPad: getComputedStyle(list).padding,
    listHeadPad: getComputedStyle(head).padding,
    rowPad: row ? getComputedStyle(row).padding : null,
    listScrolls: list.scrollHeight - list.clientHeight,
    colScrolls: document.querySelector('.col').scrollHeight - document.querySelector('.col').clientHeight,
    appBorder: getComputedStyle(document.querySelector('.app')).border
  };
})()
"""


def run(win):
    SHOWN_EV.wait(15)
    time.sleep(1.0)
    for _ in range(40):
        r = win.evaluate_js("({b: STATE.BOOTED, a: document.querySelectorAll('.rowa').length})")
        if isinstance(r, dict) and r.get("b") and r.get("a", 0) > 5:
            break
        time.sleep(0.3)
    for (w, h) in [(1120, 790), (1104, 751)]:
        win.resize(w, h)
        time.sleep(0.6)
        res = win.evaluate_js(JS)
        print(f"\n=== {w}x{h}")
        print("headers:", res["headers"])
        print("rowcells:", res["rowCells"])
        for i, hc in enumerate(res["headers"]):
            rc = res["rowCells"][i] if i < len(res["rowCells"]) else None
            if rc:
                print(f"  col{i} head {hc['t']:<10} L={hc['b'][0]:7} R={hc['b'][1]:7} | row {rc['t']:<7} L={rc['b'][0]:7} R={rc['b'][1]:7} | dL={round(hc['b'][0]-rc['b'][0],1):7} dR={round(hc['b'][1]-rc['b'][1],1):7}")
        print("gaps between cards:", res["colGaps"], "cards:", res["cards"])
        print("mainPad:", res["mainPad"], "appsPanel edges:", res["appsPanel"])
        print("pads:", res["listPad"], "/", res["listHeadPad"], "/", res["rowPad"])
        print("scrolls list:", res["listScrolls"], "col:", res["colScrolls"], "appBorder:", res["appBorder"])
    print("\nDONE")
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
