import json
import os
import socket
import subprocess
import sys
import time
import urllib.request

ENGINE_EXE = r"C:\Users\Mohammad\Documents\GitHub\DirectPass\engine\bin\Release\net10.0-windows\DirectPassEngine.exe"
PORT = 41991
BASE = f"http://127.0.0.1:{PORT}"


def api(path, method="GET", body=None):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    headers = {"Content-Type": "application/json"} if data else {}
    req = urllib.request.Request(BASE + path, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=10) as r:
        return json.loads(r.read().decode("utf-8"))


def main():
    proc = subprocess.Popen(
        [ENGINE_EXE, "--port", str(PORT), "--parent-pid", str(os.getpid())],
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
    )
    try:
        line = proc.stdout.readline().strip()
        assert line.startswith("READY"), f"Unexpected startup line: {line}"
        print("[OK] Engine started:", line)

        nets = api("/networks")
        assert nets["ok"], nets
        print(f"[OK] Physicals ({len(nets['physicals'])}):", [(p["name"], p["ifIndex"], p["ipAddress"]) for p in nets["physicals"]])
        print(f"[OK] VPNs ({len(nets['vpns'])}):", [(v["name"], v["kind"], v["ifIndex"], v["isUp"]) for v in nets["vpns"]])
        assert len(nets["physicals"]) >= 1
        assert len(nets["vpns"]) >= 1

        phys = nets["physicals"][0]
        apps_res = api("/apps")
        assert apps_res["ok"]
        apps = apps_res["apps"]
        print(f"[OK] Discovered apps: {len(apps)} (running: {sum(1 for a in apps if a['isRunning'])}, with icons: {sum(1 for a in apps if a['iconBase64'])})")
        assert len(apps) > 5

        tip = api(f"/test-ip?ifIdx={phys['ifIndex']}&ip={phys['ipAddress']}")
        print("[OK] /test-ip:", tip)
        vpn_ip = tip["vpn"]["ip"]
        direct_ip = tip["direct"]["ip"]
        assert vpn_ip and direct_ip and vpn_ip != direct_ip, f"Expected distinct VPN ({vpn_ip}) and Direct ({direct_ip}) IPs"

        # Enable bypass ONLY for python3.exe (hermes python) - NOT curl.exe!
        py_exe = sys.executable
        cfg = {
            "enabled": True,
            "physicalIfIndex": phys["ifIndex"],
            "physicalIp": phys["ipAddress"],
            "physicalDns": phys["dnsServers"].split(",")[0].strip() if phys["dnsServers"] else "1.1.1.1",
            "vpnMode": "auto",
            "selectedVpnIfIndex": None,
            "proxyPorts": [10808, 41998],
            "bypassedExes": [py_exe],
            "uiPid": os.getpid(),  # Note: test script itself won't be bypassed, so spawn a sub-interpreter or don't pass uiPid!
        }
        # Don't pass uiPid so spawned python.exe IS bypassed!
        cfg["uiPid"] = 0
        res = api("/config", "POST", cfg)
        assert res["ok"] and res["stats"]["running"] is True

        # 1. Non-bypassed curl.exe -> must stay on VPN IP
        curl_ip = subprocess.check_output(["curl.exe", "-s", "--max-time", "8", "http://ifconfig.io/ip"], text=True).strip()
        print("[CHECK] Non-bypassed curl.exe IP:", curl_ip)
        assert curl_ip == vpn_ip, f"curl.exe should use VPN IP {vpn_ip}, got {curl_ip}"

        # 2. Bypassed python.exe -> must use Direct Wi-Fi IP + HTTPS tgju.org
        py_out = subprocess.check_output(
            [py_exe, "-c", "import urllib.request; print(urllib.request.urlopen('https://tgju.org', timeout=8).status); print(urllib.request.urlopen('http://ifconfig.io/ip', timeout=8).read().decode().strip())"],
            text=True,
        ).strip().splitlines()
        print("[CHECK] Bypassed python.exe ->", py_out)
        assert py_out[0] == "200"
        assert py_out[1] == direct_ip, f"Bypassed python should use Direct IP {direct_ip}, got {py_out[1]}"

        # 3. Local HTTP Proxy bypass test (simulate System Proxy on 127.0.0.1:41998 that would fail/block, bypassed app goes direct!)
        proxy_out = subprocess.check_output(
            [py_exe, "-c",
             "import urllib.request; "
             "op = urllib.request.build_opener(urllib.request.ProxyHandler({'http': 'http://127.0.0.1:41998', 'https': 'http://127.0.0.1:41998'})); "
             "print(op.open('http://ifconfig.io/ip', timeout=8).read().decode().strip())"],
            text=True,
        ).strip()
        print("[CHECK] Bypassed System-Proxy (127.0.0.1:41998) IP:", proxy_out)
        assert proxy_out == direct_ip, f"Bypassed proxy request should use Direct IP {direct_ip}, got {proxy_out}"

        # 4. UDP STUN bypass test (verifies reflected public UDP IP == direct_ip!)
        udp_out = subprocess.check_output(
            [py_exe, "-c",
             "import socket, struct; "
             "ip = socket.gethostbyname('stun.l.google.com'); "
             "s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.settimeout(4); "
             "q = b'\\x00\\x01\\x00\\x00\\x21\\x12\\xa4\\x42' + b'\\x01'*12; "
             "s.sendto(q, (ip, 19302)); d,_ = s.recvfrom(512); "
             "# Parse XOR-MAPPED-ADDRESS (0x0020)\n"
             "i = 20; out_ip = ''\n"
             "while i + 4 <= len(d):\n"
             "  t, l = struct.unpack('!HH', d[i:i+4])\n"
             "  if t == 0x0020 and l >= 8:\n"
             "    x = struct.unpack('!I', d[i+8:i+12])[0] ^ 0x2112A442\n"
             "    out_ip = socket.inet_ntoa(struct.pack('!I', x)); break\n"
             "  i += 4 + ((l + 3) & ~3)\n"
             "print(out_ip)"],
            text=True,
        ).strip()
        print("[CHECK] Bypassed UDP STUN reflected IP:", udp_out)
        assert udp_out == direct_ip, f"Bypassed UDP should reflect Direct IP {direct_ip}, got {udp_out}"

        stats = api("/stats")["stats"]
        print("[OK] Final Engine Stats:", stats)
        assert stats["totalBytesBypassed"] > 0
        assert stats["totalConnectionsBypassed"] >= 3

        # 5. Remove python.exe from bypassedExes while keeping engine enabled for a dummy exe -> python.exe MUST return to VPN IP!
        cfg["bypassedExes"] = [r"C:\NonExistent\dummy_bypass_app.exe"]
        res2 = api("/config", "POST", cfg)
        assert res2["ok"] and res2["stats"]["running"] is True
        py_reverted = subprocess.check_output(
            [py_exe, "-c", "import urllib.request; print(urllib.request.urlopen('http://ifconfig.io/ip', timeout=8).read().decode().strip())"],
            text=True,
        ).strip()
        print("[CHECK] Un-bypassed python.exe reverted IP:", py_reverted)
        assert py_reverted == vpn_ip, f"Un-bypassed python should revert to VPN IP {vpn_ip}, got {py_reverted}"

        api("/shutdown", "POST")
        proc.wait(timeout=5)
        print("\nALL ENGINE TESTS PASSED (FAILURES: 0)")
    finally:
        if proc.poll() is None:
            proc.terminate()
        if proc.stdout:
            rest = proc.stdout.read()
            if rest.strip():
                print("--- ENGINE LOG ---\n" + rest)


if __name__ == "__main__":
    main()
