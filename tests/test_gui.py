import ctypes
import json
import os
import subprocess
import sys
import tempfile
import time

# Tests must never touch the user's real config.json
os.environ.setdefault("DP_CONFIG", os.path.join(tempfile.gettempdir(), "directpass_test_config.json"))

import webview

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)
import app as dp_app

UI_ERR_LOG = os.path.join(ROOT, "logs", "ui-errors.log")


import threading
SHOWN_EV = threading.Event()


def run_gui_checks(win):
    failures = []

    def check(name, cond, detail=""):
        if not cond:
            failures.append(f"FAIL {name}: {detail}")
            print(f"[FAIL] {name}: {detail}", flush=True)
        else:
            print(f"[PASS] {name}", flush=True)

    try:
        SHOWN_EV.wait(10.0)
        time.sleep(0.8)

        deadline = time.time() + 15.0
        booted = False
        app_count = 0
        while time.time() < deadline:
            res = win.evaluate_js(
                "({booted: STATE.BOOTED, apps: document.querySelectorAll('.rowa').length, vpns: document.querySelectorAll('#vpnSel .opt').length})"
            )
            if isinstance(res, dict) and res.get("booted") and res.get("apps", 0) > 10:
                booted = True
                app_count = res["apps"]
                break
            time.sleep(0.25)

        check("booted_and_apps_rendered", booted, f"apps={app_count}")
        if not booted:
            return

        dom = win.evaluate_js("""(() => {
          const h = document.documentElement;
          const fonts = [...document.fonts].filter(f => f.status === 'loaded').map(f => f.family);
          const vpns = document.querySelectorAll('.menu[data-owner="vpnSel"] .opt').length;
          const phys = document.querySelectorAll('.menu[data-owner="ifSel"] .opt').length;
          const apps = document.querySelectorAll('.rowa').length;
          const imgs = document.querySelectorAll('.rowa img').length;
          const title = document.querySelector('#pTitle').innerText;
          const overflow = h.scrollWidth > window.innerWidth;
          const bodyClass = document.body.className;
          return {
            dir: h.dir,
            lang: h.lang,
            fonts,
            vpns,
            phys,
            apps,
            imgs,
            hasPersian: /[\\u0600-\\u06FF]/.test(title),
            overflow,
            bodyClass,
            sparkD: document.getElementById('sparkL').getAttribute('d') || ''
          };
        })()""")
        check("rtl_default", dom["dir"] == "rtl" and dom["lang"] == "fa", dom)
        check("persian_text_rendered", dom["hasPersian"], dom)
        check("vazirmatn_loaded", any("Vazirmatn" in f for f in dom["fonts"]), dom["fonts"])
        check("vpn_options_present", dom["vpns"] >= 2, dom["vpns"])
        check("phys_options_present", dom["phys"] >= 1, dom["phys"])
        check("apps_and_icons_rendered", dom["apps"] > 20 and dom["imgs"] > 15, dom)
        check("no_horizontal_overflow", dom["overflow"] is False, dom)
        check("aurora_sparkline_rendered", dom["bodyClass"] in ("on", "off") and dom["sparkD"].startswith("M"), dom)
        no_island = win.evaluate_js("document.getElementById('island') === null && document.querySelectorAll('.rz').length === 8")
        check("no_island_and_8_resize_handles", no_island is True, no_island)
        logo_ok = win.evaluate_js("(() => { const i = document.querySelector('.logo img'); return i ? { complete: i.complete, w: i.naturalWidth, h: i.naturalHeight } : { complete: false, w: 0 }; })()")
        check("brand_logo_loaded", logo_ok.get("complete") and logo_ok.get("w", 0) > 0, logo_ok)
        power_h = win.evaluate_js("document.querySelector('.power').getBoundingClientRect().height")
        check("power_card_not_collapsed", power_h >= 240, power_h)

        # Verify responsive layout at narrow width (700x580)
        win.resize(700, 580)
        time.sleep(0.35)
        narrow_overflow = win.evaluate_js("document.documentElement.scrollWidth > window.innerWidth")
        check("responsive_narrow_no_overflow", narrow_overflow is False, narrow_overflow)
        win.resize(1120, 790)
        time.sleep(0.25)

        win.evaluate_js("document.querySelector('#vpnSel .sel-btn').click()")
        time.sleep(0.15)
        is_open = win.evaluate_js("document.getElementById('vpnSel').classList.contains('open')")
        check("custom_dropdown_opens", is_open is True, is_open)
        menu_fit = win.evaluate_js("""(() => {
          const m = document.querySelector('.menu.open');
          if (!m) return { ok: false, why: 'no open menu' };
          const r = m.getBoundingClientRect();
          const card = document.querySelector('#vpnSel').closest('.glass').getBoundingClientRect();
          return {
            ok: m.parentNode === document.body && r.bottom <= window.innerHeight + 1 && r.top >= -1 && r.left >= -1 && r.bottom > card.bottom - 4,
            rect: [Math.round(r.left), Math.round(r.top), Math.round(r.right), Math.round(r.bottom)],
            cardBottom: Math.round(card.bottom),
            inBody: m.parentNode === document.body
          };
        })()""")
        check("dropdown_escapes_card_clipping", menu_fit.get("ok") is True, menu_fit)
        scroll_inside = win.evaluate_js("""(() => {
          const m = document.querySelector('.menu.open');
          if (!m) return { ok: false, why: 'no menu' };
          m.scrollTop = 40;
          m.dispatchEvent(new Event('scroll', { bubbles: false }));
          return { ok: m.classList.contains('open'), scrollTop: m.scrollTop, scrollH: m.scrollHeight, clientH: m.clientHeight };
        })()""")
        check("menu_survives_inner_scroll", scroll_inside.get("ok") is True, scroll_inside)
        closes_on_page_scroll = win.evaluate_js("""(() => {
          const m = document.querySelector('.menu.open');
          if (!m) return { ok: false, why: 'no menu' };
          const list = document.querySelector('.list');
          list.scrollTop = 60;
          list.dispatchEvent(new Event('scroll'));
          return { ok: !document.querySelector('.menu.open') };
        })()""")
        check("menu_closes_on_list_scroll", closes_on_page_scroll.get("ok") is True, closes_on_page_scroll)
        win.evaluate_js("document.body.click()")

        win.evaluate_js("""(() => {
          const inp = document.getElementById('q');
          inp.value = 'chrome';
          inp.dispatchEvent(new Event('input'));
        })()""")
        time.sleep(0.2)
        chrome_cnt = win.evaluate_js("document.querySelectorAll('.rowa').length")
        check("search_filter_works", chrome_cnt >= 0 and chrome_cnt < dom["apps"], f"chrome_cnt={chrome_cnt}")

        win.evaluate_js("""(() => {
          const inp = document.getElementById('q');
          inp.value = '';
          inp.dispatchEvent(new Event('input'));
        })()""")
        time.sleep(0.2)
        toggled = False
        after_toggle = {}
        for _ in range(8):
            win.evaluate_js("""(() => {
              const first = document.querySelector('.rowa:not(.by)');
              window.__toggledId = first ? first.dataset.id : null;
              if (first) first.click();
            })()""")
            time.sleep(0.35)
            after_toggle = win.evaluate_js("({cnt: STATE.config.bypassedExes.length, hasClass: !!document.querySelector(`.rowa[data-id='${CSS.escape(window.__toggledId)}']`)?.classList.contains('by')})")
            if after_toggle.get("cnt", 0) >= 1 and after_toggle.get("hasClass"):
                toggled = True
                break
        check("toggle_app_on", toggled, after_toggle)

        sys_box = win.evaluate_js("""(() => {
          const sys = (document.getElementById('sSys') || {}).textContent.trim();
          const app = (document.getElementById('sApp') || {}).textContent.trim();
          const total = (STATE.stats && STATE.stats.systemBytes) || 0;
          return { sys, app, total };
        })()""")
        check("system_usage_box", bool(sys_box.get("sys")) and sys_box.get("total", 0) > 0 and sys_box["sys"] != "0B", sys_box)

        picker = win.evaluate_js("""(() => {
          document.getElementById('appStat').click();
          const m = document.querySelector('.menu[data-owner="appPick"]');
          if (!m) return { ok: false, why: 'no picker' };
          const opts = m.querySelectorAll('.opt');
          return { ok: opts.length >= 2, opts: opts.length };
        })()""")
        check("app_usage_picker_opens", picker.get("ok") is True, picker)
        picked = win.evaluate_js("""(() => {
          const m = document.querySelector('.menu[data-owner="appPick"]');
          const opts = [...m.querySelectorAll('.opt')];
          const target = opts.find(o => o.dataset.val);
          const label = target ? target.querySelector('b').textContent : '';
          target.click();
          return { label, shown: document.getElementById('appStatName').textContent.trim(), bytes: document.getElementById('sApp').textContent.trim() };
        })()""")
        check("app_usage_picker_selects", bool(picked.get("shown")) and picked["shown"] != "All apps" and picked["shown"] == picked.get("label"), picked)

        win.evaluate_js("document.querySelector(`.rowa[data-id='${CSS.escape(window.__toggledId)}']`)?.click()")
        time.sleep(0.4)

        import re
        ip_re = re.compile(r"^\d+\.\d+\.\d+\.\d+$")
        win.evaluate_js("document.getElementById('ipTest').click()")
        ip_ok = False
        st = None
        for _ in range(40):
            st = win.evaluate_js("({vpn: document.getElementById('vpnIpCode').textContent.trim(), dir: document.getElementById('dirIpCode').textContent.trim()})")
            if st and ip_re.match(st["vpn"]) and ip_re.match(st["dir"]):
                ip_ok = True
                print(f"[INFO] Live IP Check in UI: VPN={st['vpn']} Direct={st['dir']}", flush=True)
                break
            time.sleep(0.25)
        check("live_ip_test_in_ui", ip_ok, st)

        win.evaluate_js("document.querySelector('#lang button[data-l=\"en\"]').click()")
        time.sleep(0.2)
        en_dom = win.evaluate_js("({dir: document.documentElement.dir, lang: document.documentElement.lang, sub: document.querySelector('.brand p').textContent})")
        check("switch_to_en_ltr", en_dom["dir"] == "ltr" and en_dom["lang"] == "en" and "Windows" in en_dom["sub"], en_dom)
        win.evaluate_js("document.querySelector('#lang button[data-l=\"fa\"]').click()")
        time.sleep(0.2)

        err_lines = ""
        if os.path.exists(UI_ERR_LOG):
            with open(UI_ERR_LOG, "r", encoding="utf-8") as f:
                err_lines = f.read().strip()
        check("zero_js_errors", err_lines == "", err_lines)

        print(f"\nGUI CHECKS COMPLETE — FAILURES: {len(failures)}", flush=True)
    except Exception as ex:
        import traceback
        traceback.print_exc()
        failures.append(str(ex))
    finally:
        dp_app.ENGINE.stop()
        try:
            win.destroy()
        except Exception:
            pass
        if failures:
            os._exit(1)


def main():
    orig_cfg = None
    if os.path.exists(dp_app.CONFIG_PATH):
        with open(dp_app.CONFIG_PATH, "r", encoding="utf-8") as f:
            orig_cfg = f.read()
    try:
        _run_gui_tests()
    finally:
        if orig_cfg is not None:
            with open(dp_app.CONFIG_PATH, "w", encoding="utf-8") as f:
                f.write(orig_cfg)
        elif os.path.exists(dp_app.CONFIG_PATH):
            os.remove(dp_app.CONFIG_PATH)


def _run_gui_tests():
    if os.path.exists(UI_ERR_LOG):
        os.remove(UI_ERR_LOG)
    if os.path.exists(dp_app.CONFIG_PATH):
        os.remove(dp_app.CONFIG_PATH)
    dp_app.STATE["config"] = dict(dp_app.DEFAULT_CONFIG)

    try:
        ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID("Mohammad.DirectPass")
    except Exception:
        pass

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
    win.events.closing += dp_app.on_closing
    webview.start(run_gui_checks, win, http_server=True, icon=dp_app.ICO_PATH)
    dp_app.ENGINE.stop()
    # Clean test config so user starts fresh
    if os.path.exists(dp_app.CONFIG_PATH):
        os.remove(dp_app.CONFIG_PATH)
    os._exit(0)


if __name__ == "__main__":
    main()
