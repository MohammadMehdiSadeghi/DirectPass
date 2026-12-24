<div align="center">

<img src="ui/logo.png" width="118" alt="DirectPass">

<h1>DirectPass</h1>

**Per-app split tunneling for Windows — send the apps you choose *around* the VPN and keep everything else in the tunnel.**

<p>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0ea5e9?style=flat-square&logo=windows&logoColor=white" alt="Windows">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/Python-3.11%2B-3776AB?style=flat-square&logo=python&logoColor=white" alt="Python">
  <img src="https://img.shields.io/badge/Engine-WinDivert-22c55e?style=flat-square" alt="WinDivert">
  <img src="https://img.shields.io/badge/License-MIT-22c55e?style=flat-square" alt="MIT">
</p>

<p>
  <a href="#-why"><b>Why</b></a> ·
  <a href="#-features"><b>Features</b></a> ·
  <a href="#-quick-start"><b>Quick Start</b></a> ·
  <a href="#-how-it-works"><b>How It Works</b></a> ·
  <a href="#-project-structure"><b>Structure</b></a> ·
  <a href="#فارسی"><b>فارسی</b></a>
</p>

</div>

---

## Why

Most VPN clients on Windows take over the whole machine — a TUN adapter or a system-wide proxy. That breaks every app that has to stay on the local network or on the local ISP: banking apps, LAN tools, local services, game clients with region locks.

DirectPass inverts the model. Instead of routing everything through the tunnel and hunting for exceptions, it routes **only the `.exe` files you pick** past the VPN — TCP *and* UDP — while the rest of the system keeps using the tunnel exactly as before.

```
                  ┌──────────────┐
  Chrome  ───────►│              │──────►  Local ISP   (direct)
                  │  DirectPass  │
  Others  ───────►│   (driver)   │──────►  VPN tunnel  (unchanged)
                  └──────────────┘
```

## Features

| | |
|---|---|
| **Per-app bypass** | Pick any `.exe` from a live process list. The choice is stored by absolute path, so it survives restarts. |
| **TCP + UDP** | QUIC, DNS, STUN and game traffic are bypassed too — not just TCP like most split-tunnel tools. |
| **Any VPN, zero config** | Auto-detects TUN/TAP/WireGuard adapters and local proxies (xray, v2rayN, Hiddify, OpenVPN, …). |
| **Live IP proof** | One click compares your VPN IP against the real direct IP, so you can see the bypass working. |
| **Usage counters** | Total network usage plus per-app usage for the app you select. |
| **Bilingual UI** | Persian (RTL) and English (LTR), frameless resizable window, dark glass theme. |

## Quick Start

```bat
git clone https://github.com/MohammadMehdiSadeghi/DirectPass.git
cd DirectPass
run.bat
```

`run.bat` finds a Python that has `pywebview`, installs the dependencies if they're missing, builds the C# engine on first launch, and starts the app. The UAC prompt is expected — the engine loads a kernel driver.

## Requirements

| Item | Version |
|---|---|
| Windows | 10 / 11 (x64) |
| .NET SDK | 10 — only needed to build the engine |
| Python | 3.11+ with `pywebview` and `pillow` |
| Rights | Administrator (WinDivert driver load) |

## How It Works

The engine (`engine/BypassEngine.cs`) opens **two WinDivert handles**:

1. a **SOCKET** sniffer that maps every local port to its owning process ID;
2. a **NETWORK** handle that intercepts packets and, using that map, redirects only the packets of bypassed processes into a private local relay, which re-sends them through the physical adapter.

Everything else passes through untouched — the VPN never sees the bypassed app's traffic, and the bypassed app never sees the VPN.

```
WinDivert (SOCKET)  ──► PID ↔ port map ──┐
                                         │
WinDivert (NETWORK) ──► packet filter ───┴──► relay ──► physical NIC
                              └───────────────────────► VPN tunnel
```

## Project Structure

```
DirectPass/
├── app.py                       — pywebview shell, config store, engine client, JS bridge
├── ui/
│   ├── index.html               — the entire UI (HTML + CSS + JS, no build step)
│   ├── icon.svg                 — icon sources (full mark + simplified small-size mark)
│   ├── logo.png / icon.ico      — generated assets
│   └── fonts/                   — bundled Vazirmatn, Plus Jakarta Sans, JetBrains Mono
├── engine/
│   ├── BypassEngine.cs          — WinDivert capture, PID mapping, packet relay
│   ├── SystemDiscovery.cs       — VPN adapter + local proxy detection
│   ├── WinDivertNative.cs       — P/Invoke bindings
│   ├── Program.cs               — local HTTP control API
│   └── native/                  — WinDivert.dll + signed driver
├── scripts/build_icon.py        — regenerates logo.png and icon.ico from the SVGs
├── tests/
│   ├── test_engine.py           — real traffic: VPN IP vs bypassed IP (TCP, proxy, UDP/STUN)
│   └── test_gui.py              — pywebview UI checks
└── run.bat                      — one-click launcher
```

## Testing

```bat
python tests\test_engine.py    :: real traffic test — VPN IP vs bypassed IP, TCP, proxy, UDP/STUN
python tests\test_gui.py       :: UI checks, live IP panel, JS error guard
```

`test_engine.py` needs a running VPN and Administrator rights. `test_gui.py` runs against a scratch config and never touches your real `config.json`.

## Tech Stack

| Layer | Technology |
|---|---|
| Engine | C# / .NET 10, WinDivert 2.x |
| Shell | Python 3.11+, pywebview (WebView2) |
| UI | Vanilla HTML / CSS / JS — no framework, no bundler |
| Config | JSON next to the executable |

## Author

**Mohammad Mehdi Sadeghi** — Full-Stack Developer

[![GitHub](https://img.shields.io/badge/GitHub-MohammadMehdiSadeghi-181717?style=flat-square&logo=github&logoColor=white)](https://github.com/MohammadMehdiSadeghi)
[![LinkedIn](https://img.shields.io/badge/LinkedIn-mohammad--mehdi--sadeghi-0A66C2?style=flat-square&logo=linkedin&logoColor=white)](https://www.linkedin.com/in/mohammad-mehdi-sadeghi/)
[![Telegram](https://img.shields.io/badge/Telegram-@Mohammad__sadeghi34-26A5E4?style=flat-square&logo=telegram&logoColor=white)](https://t.me/Mohammad_sadeghi34)

## License

MIT — see [LICENSE](LICENSE).

---

<div align="center" dir="rtl">

<img src="ui/logo.png" width="96" alt="دایرکت‌پس">

<h2 id="فارسی">دایرکت‌پس</h2>

**بای‌پس تک‌برنامه‌ای در ویندوز — هر برنامه‌ای که انتخاب کنی از VPN رد می‌شود و بقیه‌ی ترافیک در تونل می‌ماند.**

</div>

<div dir="rtl">

### چرا؟

اکثر کلاینت‌های VPN در ویندوز کل سیستم را می‌گیرند — یا آداپتر TUN یا پروکسی سراسری. نتیجه‌اش این است که هر برنامه‌ای که باید روی شبکه‌ی محلی یا اینترنت داخلی بماند از کار می‌افتد: اپلیکیشن‌های بانکی، ابزارهای LAN، سرویس‌های داخلی و بازی‌هایی که قفل ریجن دارند.

دایرکت‌پس مدل را برعکس می‌کند. به‌جای اینکه همه‌چیز از تونل برود و دنبال استثنا بگردی، **فقط همان فایل‌های `.exe` که خودت انتخاب می‌کنی** از VPN دور می‌زنند — هم TCP هم UDP — و بقیه‌ی سیستم مثل قبل از تونل عبور می‌کند.

### امکانات

| | |
|---|---|
| **بای‌پس تک‌برنامه‌ای** | هر `.exe` را از لیست زنده‌ی پروسه‌ها انتخاب می‌کنی. انتخاب با مسیر کامل ذخیره می‌شود و بعد از ری‌استارت هم می‌ماند. |
| **TCP و UDP** | QUIC، DNS، STUN و ترافیک بازی‌ها هم بای‌پس می‌شوند — نه فقط TCP مثل اکثر ابزارهای split-tunnel. |
| **هر VPNی، بدون تنظیم** | آداپترهای TUN/TAP/WireGuard و پروکسی‌های لوکال (xray، v2rayN، Hiddify، OpenVPN و …) خودکار شناسایی می‌شوند. |
| **اثبات زنده** | با یک کلیک IP وی‌پی‌ان با IP مستقیم مقایسه می‌شود و می‌بینی که بای‌پس واقعاً کار می‌کند. |
| **شمارنده‌ی مصرف** | مصرف کل شبکه به‌همراه مصرف برنامه‌ی انتخاب‌شده. |
| **رابط دو زبانه** | فارسی (راست‌به‌چپ) و انگلیسی، پنجره‌ی بدون فریم و قابل تغییر اندازه با تم تیره. |

### اجرا

```bat
git clone https://github.com/MohammadMehdiSadeghi/DirectPass.git
cd DirectPass
run.bat
```

`run.bat` یک پایتون با `pywebview` پیدا می‌کند، در صورت نیاز وابستگی‌ها را نصب می‌کند، بار اول موتور C# را بیلد می‌کند و برنامه را بالا می‌آورد. پنجره‌ی UAC طبیعی است — موتور یک درایور کرنل بارگذاری می‌کند.

### پیش‌نیازها

| مورد | نسخه |
|---|---|
| ویندوز | ۱۰ یا ۱۱ (۶۴ بیتی) |
| .NET SDK | 10 — فقط برای بیلد موتور |
| پایتون | ۳.۱۱+ با `pywebview` و `pillow` |
| دسترسی | Administrator (برای بارگذاری درایور WinDivert) |

### چطور کار می‌کند؟

موتور (`engine/BypassEngine.cs`) دو هندل WinDivert باز می‌کند: یکی **SOCKET** که هر پورت لوکال را به PID صاحبش نگاشت می‌کند، و یکی **NETWORK** که با آن نگاشت فقط بسته‌های پروسه‌های بای‌پس‌شده را به یک رله‌ی لوکال خصوصی هدایت می‌کند و رله آن‌ها را از آداپتر فیزیکی می‌فرستد. بقیه‌ی بسته‌ها دست‌نخورده رد می‌شوند، پس VPN ترافیک برنامه‌ی بای‌پس‌شده را نمی‌بیند و آن برنامه هم VPN را نمی‌بیند.

### تست

```bat
python tests\test_engine.py    :: تست ترافیک واقعی — IP وی‌پی‌ان در برابر IP بای‌پس‌شده، TCP، پروکسی، UDP/STUN
python tests\test_gui.py       :: بررسی‌های رابط کاربری، پنل IP زنده، گارد خطای JS
```

`test_engine.py` به VPN فعال و دسترسی Administrator نیاز دارد. `test_gui.py` روی یک کانفیگ موقت اجرا می‌شود و به `config.json` واقعی تو دست نمی‌زند.

### نویسنده

**محمد مهدی صادقی** — توسعه‌دهنده فول‌استک

- [GitHub](https://github.com/MohammadMehdiSadeghi)
- [LinkedIn](https://www.linkedin.com/in/mohammad-mehdi-sadeghi/)
- [Telegram](https://t.me/Mohammad_sadeghi34)

### لایسنس

MIT — فایل [LICENSE](LICENSE) را ببین.

</div>
