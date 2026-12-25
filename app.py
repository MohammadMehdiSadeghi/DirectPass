import ctypes
import json
import os
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import webbrowser

import webview

ROOT = os.path.dirname(os.path.abspath(__file__))
UI_DIR = os.path.join(ROOT, "ui")
UI_HTML = os.path.join(UI_DIR, "index.html")
ICO_PATH = os.path.join(UI_DIR, "icon.ico")
CONFIG_PATH = os.environ.get("DP_CONFIG") or os.path.join(ROOT, "config.json")
LOG_DIR = os.path.join(ROOT, "logs")
UI_ERR_LOG = os.path.join(LOG_DIR, "ui-errors.log")
ENGINE_EXE = os.path.join(ROOT, "engine", "bin", "Release", "net10.0-windows", "DirectPassEngine.exe")

WINDOW = [None]
STOP_EVENT = threading.Event()
MUTEX_HANDLE = None

DEFAULT_CONFIG = {
    "lang": "fa",
    "enabled": True,
    "vpnId": "auto",
    "physicalIfIndex": 0,
    "bypassedExes": [],
    "includeSystemTools": False,
}


def is_admin() -> bool:
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def elevate_and_exit():
    exe = sys.executable
    # Prefer pythonw.exe so no console flashes
    pyw = os.path.join(os.path.dirname(exe), "pythonw.exe")
    if os.path.exists(pyw):
        exe = pyw
    params = " ".join(f'"{a}"' for a in sys.argv)
    rc = ctypes.windll.shell32.ShellExecuteW(None, "runas", exe, params, ROOT, 1)
    if rc > 32:
        os._exit(0)
    # User cancelled UAC -> exit quietly
    os._exit(1)


def acquire_single_instance() -> bool:
    global MUTEX_HANDLE
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    MUTEX_HANDLE = k32.CreateMutexW(None, False, "Local\\DirectPass")
    err = ctypes.get_last_error()
    if err == 183:  # ERROR_ALREADY_EXISTS
        u32 = ctypes.windll.user32
        for title in ("DirectPass", "DirectPass — دایرکت‌پس"):
            hwnd = u32.FindWindowW(None, title)
            if hwnd:
                u32.ShowWindow(hwnd, 9)  # SW_RESTORE
                u32.SetForegroundWindow(hwnd)
                break
        return False
    return True


def find_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def load_config() -> dict:
    cfg = dict(DEFAULT_CONFIG)
    if os.path.exists(CONFIG_PATH):
        try:
            with open(CONFIG_PATH, "r", encoding="utf-8") as f:
                data = json.load(f)
            if isinstance(data, dict):
                cfg.update(data)
        except Exception:
            pass
    if not isinstance(cfg.get("bypassedExes"), list):
        cfg["bypassedExes"] = []
    return cfg


def save_config(cfg: dict):
    try:
        with open(CONFIG_PATH, "w", encoding="utf-8") as f:
            json.dump(cfg, f, indent=2, ensure_ascii=False)
    except Exception:
        pass


class EngineClient:
    def __init__(self):
        self.port = find_free_port()
        self.base = f"http://127.0.0.1:{self.port}"
        self.proc = None
        self.lock = threading.Lock()
        self.ready = False
        self.last_error = None

    def start(self):
        if not os.path.exists(ENGINE_EXE):
            self.last_error = f"Engine binary missing: {ENGINE_EXE}"
            return
        creation = 0x08000000  # CREATE_NO_WINDOW
        self.proc = subprocess.Popen(
            [ENGINE_EXE, "--port", str(self.port), "--parent-pid", str(os.getpid())],
            cwd=os.path.dirname(ENGINE_EXE),
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            creationflags=creation,
            text=True,
        )
        deadline = time.time() + 10.0
        while time.time() < deadline:
            if self.proc.poll() is not None:
                out = self.proc.stdout.read() if self.proc.stdout else ""
                self.last_error = f"Engine exited early: {out}"
                return
            try:
                res = self.request("/health", timeout=0.6)
                if res.get("ok"):
                    self.ready = True
                    return
            except Exception:
                time.sleep(0.12)
        self.last_error = "Engine startup timeout"

    def request(self, path: str, method: str = "GET", body: dict | None = None, timeout: float = 8.0) -> dict:
        data = json.dumps(body).encode("utf-8") if body is not None else None
        headers = {"Content-Type": "application/json"} if data else {}
        req = urllib.request.Request(self.base + path, data=data, headers=headers, method=method)
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))

    def stop(self):
        try:
            if self.ready:
                self.request("/shutdown", method="POST", timeout=1.2)
        except Exception:
            pass
        if self.proc and self.proc.poll() is None:
            try:
                self.proc.wait(timeout=2.0)
            except Exception:
                try:
                    self.proc.terminate()
                except Exception:
                    pass


ENGINE = EngineClient()
CFG_LOCK = threading.Lock()
STATE = {
    "config": load_config(),
    "networks": {"physicals": [], "vpns": []},
}


def build_engine_payload(cfg: dict, networks: dict) -> dict:
    physicals = networks.get("physicals") or []
    vpns = networks.get("vpns") or []

    phys = None
    wanted_if = cfg.get("physicalIfIndex") or 0
    for p in physicals:
        if p.get("ifIndex") == wanted_if:
            phys = p
            break
    if phys is None and physicals:
        phys = physicals[0]

    phys_if = phys["ifIndex"] if phys else 0
    phys_ip = phys["ipAddress"] if phys else ""
    dns_raw = (phys.get("dnsServers") or "") if phys else ""
    first_dns = dns_raw.split(",")[0].strip() if dns_raw else "1.1.1.1"
    # Avoid pointing DNS at router if router IP == gateway and ISP blocks or doesn't forward; keep physical first DNS if valid else 1.1.1.1
    if not first_dns:
        first_dns = "1.1.1.1"

    vpn_id = cfg.get("vpnId") or "auto"
    vpn_mode = "auto"
    selected_vpn_if = None
    proxy_ports = set()

    # Always gather known local proxy ports for auto mode
    for v in vpns:
        if v.get("kind") == "system_proxy" and v.get("proxyPort"):
            proxy_ports.add(int(v["proxyPort"]))

    if vpn_id != "auto":
        matched = next((v for v in vpns if v.get("id") == vpn_id), None)
        if matched:
            if matched.get("kind") == "vpn_adapter" and matched.get("ifIndex"):
                vpn_mode = "adapter"
                selected_vpn_if = int(matched["ifIndex"])
            elif matched.get("kind") == "system_proxy" and matched.get("proxyPort"):
                vpn_mode = "proxy"
                proxy_ports = {int(matched["proxyPort"])}
            else:
                vpn_mode = "auto"

    return {
        "enabled": bool(cfg.get("enabled", True)),
        "physicalIfIndex": phys_if,
        "physicalIp": phys_ip,
        "physicalDns": first_dns,
        "vpnMode": vpn_mode,
        "selectedVpnIfIndex": selected_vpn_if,
        "proxyPorts": sorted(proxy_ports),
        "bypassedExes": cfg.get("bypassedExes") or [],
        "uiPid": os.getpid(),
    }


def push_config_to_engine() -> dict:
    with CFG_LOCK:
        cfg = dict(STATE["config"])
        nets = STATE["networks"]
    if not ENGINE.ready:
        return {"ok": False, "error": ENGINE.last_error or "Engine not ready"}
    payload = build_engine_payload(cfg, nets)
    return ENGINE.request("/config", method="POST", body=payload)


class Api:
    def dp_bootstrap(self):
        try:
            nets = ENGINE.request("/networks") if ENGINE.ready else {"physicals": [], "vpns": []}
            with CFG_LOCK:
                STATE["networks"] = nets
                cfg = dict(STATE["config"])
            res = push_config_to_engine() if ENGINE.ready else {"stats": {}}
            return {
                "ok": True,
                "engineReady": ENGINE.ready,
                "error": ENGINE.last_error,
                "config": cfg,
                "networks": nets,
                "stats": res.get("stats", {}),
            }
        except Exception as e:
            return {"ok": False, "error": str(e), "engineReady": ENGINE.ready, "config": STATE["config"]}

    def dp_refresh_networks(self):
        try:
            nets = ENGINE.request("/networks")
            with CFG_LOCK:
                STATE["networks"] = nets
            res = push_config_to_engine()
            return {"ok": True, "networks": nets, "stats": res.get("stats", {})}
        except Exception as e:
            return {"ok": False, "error": str(e)}

    def dp_get_apps(self, include_system=False):
        try:
            with CFG_LOCK:
                saved = list(STATE["config"].get("bypassedExes") or [])
            qs = urllib.parse.urlencode({
                "system": "1" if include_system else "0",
                "saved": "|".join(saved),
            })
            return ENGINE.request(f"/apps?{qs}", timeout=12.0)
        except Exception as e:
            return {"ok": False, "error": str(e), "apps": []}

    def dp_stats(self):
        try:
            if not ENGINE.ready:
                return {"ok": False, "stats": {}}
            return ENGINE.request("/stats", timeout=3.0)
        except Exception as e:
            return {"ok": False, "error": str(e)}

    def dp_apply_config(self, patch):
        try:
            with CFG_LOCK:
                cfg = dict(STATE["config"])
                if isinstance(patch, dict):
                    for k in ("lang", "enabled", "vpnId", "physicalIfIndex", "bypassedExes", "includeSystemTools"):
                        if k in patch:
                            cfg[k] = patch[k]
                # Normalize bypassedExes (dedupe preserving order, lowercased for key comparison)
                seen = set()
                cleaned = []
                for p in cfg.get("bypassedExes") or []:
                    if not isinstance(p, str) or not p.strip():
                        continue
                    low = p.strip().lower()
                    if low not in seen:
                        seen.add(low)
                        cleaned.append(p.strip())
                cfg["bypassedExes"] = cleaned
                STATE["config"] = cfg
                save_config(cfg)
            res = push_config_to_engine()
            return {"ok": True, "config": cfg, "stats": res.get("stats", {}), "engineError": res.get("error")}
        except Exception as e:
            return {"ok": False, "error": str(e)}

    def dp_pick_exe(self):
        try:
            win = WINDOW[0]
            if win is None:
                return {"ok": False, "cancelled": True}
            paths = win.create_file_dialog(
                webview.FileDialog.OPEN if hasattr(webview, "FileDialog") else webview.OPEN_DIALOG,
                allow_multiple=False,
                file_types=("Executable (*.exe)", "All files (*.*)"),
            )
            if not paths:
                return {"ok": True, "cancelled": True}
            chosen = paths[0]
            with CFG_LOCK:
                cfg = dict(STATE["config"])
                exes = list(cfg.get("bypassedExes") or [])
                if all(x.lower() != chosen.lower() for x in exes):
                    exes.append(chosen)
                cfg["bypassedExes"] = exes
                STATE["config"] = cfg
                save_config(cfg)
            res = push_config_to_engine()
            return {"ok": True, "cancelled": False, "path": chosen, "config": cfg, "stats": res.get("stats", {})}
        except Exception as e:
            return {"ok": False, "error": str(e)}

    def dp_test_ip(self):
        try:
            with CFG_LOCK:
                cfg = dict(STATE["config"])
                nets = STATE["networks"]
            payload = build_engine_payload(cfg, nets)
            if_idx = payload.get("physicalIfIndex", 0)
            ip = payload.get("physicalIp", "")
            dns = payload.get("physicalDns", "")
            qs = urllib.parse.urlencode({"ifIdx": str(if_idx), "ip": ip, "dns": dns})
            return ENGINE.request(f"/test-ip?{qs}", timeout=12.0)
        except Exception as e:
            return {"ok": False, "error": str(e)}

    def dp_win_min(self):
        try:
            if WINDOW[0]:
                WINDOW[0].minimize()
        except Exception:
            pass
        return {"ok": True}

    def dp_win_max(self):
        try:
            win = WINDOW[0]
            if win:
                if getattr(win, "_dp_max", False):
                    win.restore()
                    win._dp_max = False
                else:
                    win.maximize()
                    win._dp_max = True
        except Exception:
            pass
        return {"ok": True, "maximized": bool(getattr(WINDOW[0], "_dp_max", False)) if WINDOW[0] else False}

    def dp_win_close(self):
        try:
            if WINDOW[0]:
                WINDOW[0].destroy()
        except Exception:
            pass
        return {"ok": True}

    def dp_win_drag_start(self):
        hwnd = get_main_hwnd()
        if not hwnd:
            return {"ok": False}

        def _drag():
            u32 = ctypes.windll.user32
            class POINT(ctypes.Structure):
                _fields_ = [("x", ctypes.c_long), ("y", ctypes.c_long)]
            class RECT(ctypes.Structure):
                _fields_ = [("l", ctypes.c_long), ("t", ctypes.c_long), ("r", ctypes.c_long), ("b", ctypes.c_long)]

            pt0 = POINT()
            wr = RECT()
            u32.GetCursorPos(ctypes.byref(pt0))
            u32.GetWindowRect(hwnd, ctypes.byref(wr))
            moved = False

            while u32.GetAsyncKeyState(0x01) & 0x8000:
                pt = POINT()
                u32.GetCursorPos(ctypes.byref(pt))
                dx = pt.x - pt0.x
                dy = pt.y - pt0.y
                if not moved and (abs(dx) > 3 or abs(dy) > 3):
                    moved = True
                    win = WINDOW[0]
                    if win and getattr(win, "_dp_max", False):
                        try:
                            win.restore()
                            win._dp_max = False
                            time.sleep(0.02)
                            u32.GetWindowRect(hwnd, ctypes.byref(wr))
                            w = wr.r - wr.l
                            wr.l = pt.x - w // 2
                            wr.t = pt.y - 16
                            pt0.x, pt0.y = pt.x, pt.y
                            dx, dy = 0, 0
                        except Exception:
                            pass
                if moved:
                    u32.SetWindowPos(hwnd, 0, wr.l + dx, wr.t + dy, 0, 0, 0x0015)  # SWP_NOSIZE|SWP_NOZORDER|SWP_NOACTIVATE
                time.sleep(0.008)

        threading.Thread(target=_drag, daemon=True).start()
        return {"ok": True}

    def dp_win_resize_start(self, edge):
        hwnd = get_main_hwnd()
        if not hwnd or not edge:
            return {"ok": False}
        win = WINDOW[0]
        if win and getattr(win, "_dp_max", False):
            return {"ok": False}

        def _resize():
            u32 = ctypes.windll.user32
            class POINT(ctypes.Structure):
                _fields_ = [("x", ctypes.c_long), ("y", ctypes.c_long)]
            class RECT(ctypes.Structure):
                _fields_ = [("l", ctypes.c_long), ("t", ctypes.c_long), ("r", ctypes.c_long), ("b", ctypes.c_long)]

            pt0 = POINT()
            wr = RECT()
            u32.GetCursorPos(ctypes.byref(pt0))
            u32.GetWindowRect(hwnd, ctypes.byref(wr))
            min_w, min_h = 540, 480

            has_w = "w" in edge
            has_e = "e" in edge
            has_n = "n" in edge
            has_s = "s" in edge

            while u32.GetAsyncKeyState(0x01) & 0x8000:
                pt = POINT()
                u32.GetCursorPos(ctypes.byref(pt))
                dx = pt.x - pt0.x
                dy = pt.y - pt0.y

                nl, nt, nr, nb = wr.l, wr.t, wr.r, wr.b
                if has_w:
                    nl = min(wr.l + dx, wr.r - min_w)
                elif has_e:
                    nr = max(wr.r + dx, wr.l + min_w)
                if has_n:
                    nt = min(wr.t + dy, wr.b - min_h)
                elif has_s:
                    nb = max(wr.b + dy, wr.t + min_h)

                u32.SetWindowPos(hwnd, 0, nl, nt, nr - nl, nb - nt, 0x0014)  # SWP_NOZORDER|SWP_NOACTIVATE
                time.sleep(0.008)

        threading.Thread(target=_resize, daemon=True).start()
        return {"ok": True}

    def dp_open_url(self, url):
        try:
            if not isinstance(url, str):
                return {"ok": False, "error": "invalid url"}
            u = url.strip()
            if not (u.startswith("https://") or u.startswith("http://")):
                return {"ok": False, "error": "blocked scheme"}
            webbrowser.open(u)
            return {"ok": True}
        except Exception as e:
            return {"ok": False, "error": str(e)}

    def dp_js_error(self, msg):
        try:
            os.makedirs(LOG_DIR, exist_ok=True)
            with open(UI_ERR_LOG, "a", encoding="utf-8") as f:
                f.write(f"[{time.strftime('%Y-%m-%d %H:%M:%S')}] {msg}\n")
        except Exception:
            pass
        return {"ok": True}


def get_main_hwnd():
    try:
        win = WINDOW[0]
        if win is not None and getattr(win, "native", None) is not None:
            h = win.native.Handle
            if h:
                return int(h.ToInt64()) if hasattr(h, "ToInt64") else int(h)
    except Exception:
        pass
    try:
        u32 = ctypes.windll.user32
        for title in ("DirectPass — دایرکت‌پس", "DirectPass"):
            hwnd = u32.FindWindowW(None, title)
            if hwnd:
                return hwnd
    except Exception:
        pass
    return None


def stamp_window_icon():
    hwnd = get_main_hwnd()
    if not hwnd:
        return
    try:
        # Windows 11 rounded corners (DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2)
        pref = ctypes.c_int(2)
        ctypes.windll.dwmapi.DwmSetWindowAttribute(hwnd, 33, ctypes.byref(pref), 4)
    except Exception:
        pass
    if os.environ.get("DP_NO_ICONS") == "1" or not os.path.exists(ICO_PATH):
        return
    try:
        u32 = ctypes.windll.user32
        # LoadImageW(0, path, IMAGE_ICON=1, 0, 0, LR_LOADFROMFILE=0x10)
        h_big = u32.LoadImageW(0, ICO_PATH, 1, 48, 48, 0x10)
        h_small = u32.LoadImageW(0, ICO_PATH, 1, 16, 16, 0x10)
        if not h_big:
            h_big = u32.LoadImageW(0, ICO_PATH, 1, 0, 0, 0x10)
        if not h_small:
            h_small = h_big
        WM_SETICON = 0x0080
        if h_big:
            u32.SendMessageW(hwnd, WM_SETICON, 1, h_big)
            try:
                u32.SetClassLongPtrW(hwnd, -14, h_big)
            except Exception:
                pass
        if h_small:
            u32.SendMessageW(hwnd, WM_SETICON, 0, h_small)
            try:
                u32.SetClassLongPtrW(hwnd, -34, h_small)
            except Exception:
                pass
    except Exception:
        pass


def on_shown():
    stamp_window_icon()


def on_closing():
    STOP_EVENT.set()
    ENGINE.stop()
    return True


def main():
    test_mode = "--test" in sys.argv
    if "--no-elevate" not in sys.argv and not test_mode and not is_admin():
        elevate_and_exit()

    if not test_mode and not acquire_single_instance():
        os._exit(0)

    if os.environ.get("DP_NO_AUMID") != "1":
        try:
            ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID("Mohammad.DirectPass")
        except Exception:
            pass

    ENGINE.start()

    api = Api()
    win = webview.create_window(
        "DirectPass — دایرکت‌پس",
        UI_HTML,
        js_api=api,
        width=1120,
        height=790,
        min_size=(540, 480),
        frameless=True,
        easy_drag=False,
        background_color="#050b1c",
    )
    WINDOW[0] = win
    win.events.shown += on_shown
    win.events.closing += on_closing

    if test_mode:
        def run_self_check():
            time.sleep(1.5)
            # Keep hook for tests or external script
        webview.start(run_self_check, http_server=True, icon=ICO_PATH if os.path.exists(ICO_PATH) else None)
    else:
        webview.start(http_server=True, icon=ICO_PATH if os.path.exists(ICO_PATH) else None)

    ENGINE.stop()
    os._exit(0)


if __name__ == "__main__":
    main()
