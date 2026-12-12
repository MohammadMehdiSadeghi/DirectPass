<div align="center">

<img src="ui/logo.png" width="112" alt="DirectPass logo">

# DirectPass

**Per-app split tunneling for Windows — pick an app and it skips the VPN.**

![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0ea5e9?style=flat-square&logo=windows&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![Python](https://img.shields.io/badge/Python-3.11%2B-3776AB?style=flat-square&logo=python&logoColor=white)
![License](https://img.shields.io/badge/License-MIT-22c55e?style=flat-square)

</div>

## What it does

Most VPN clients on Windows work system-wide (a TUN adapter or a local proxy). That breaks apps that must stay on the local network or on the local ISP — banking apps, LAN tools, local services.

DirectPass routes **only the `.exe` files you choose** around the VPN — TCP and UDP — while every other app keeps using the tunnel.

## Features

- Per-app bypass with a live process picker (`.exe` path based)
- Auto-detects every VPN: TUN/TAP/WireGuard adapters and local proxies (xray, v2rayN, Hiddify, OpenVPN, …)
- UDP support: QUIC, DNS, games and STUN are bypassed too
- Live IP test — compare VPN IP with the direct IP
- Usage counters: total network usage and per-app usage of the app you select
- Bilingual UI (Persian RTL / English) with a frameless, resizable window
- C# WinDivert engine + Python/pywebview shell

## Requirements

| Item | Version |
|---|---|
| Windows | 10 / 11 (x64) |
| .NET SDK | 10 (only to build the engine) |
| Python | 3.11+ with `pywebview`, `pillow` |
| Rights | Administrator (WinDivert driver) |

## Run

```bat
git clone https://github.com/MohammadMehdiSadeghi/DirectPass.git
cd DirectPass
run.bat
```

`run.bat` installs the Python dependencies if needed, builds the engine on first launch, and starts the app (UAC prompt is expected).

## How it works

`engine/BypassEngine.cs` opens two WinDivert handles: a **SOCKET** sniffer that maps local ports to process IDs, and a **NETWORK** handle that redirects only the packets of bypassed processes to a private local proxy, which re-sends them through the physical adapter. Non-bypassed traffic is left untouched, so the VPN never sees it.

## Tests

```bat
python tests\test_engine.py   :: real traffic test: VPN IP vs bypassed IP (TCP, proxy, UDP/STUN)
python tests\test_gui.py      :: pywebview UI checks
```

## Author

**Mohammad Mehdi Sadeghi** — Frontend Developer

[![GitHub](https://img.shields.io/badge/GitHub-MohammadMehdiSadeghi-181717?style=flat-square&logo=github)](https://github.com/MohammadMehdiSadeghi)
[![LinkedIn](https://img.shields.io/badge/LinkedIn-mohammad--mehdi--sadeghi-0A66C2?style=flat-square&logo=linkedin&logoColor=white)](https://www.linkedin.com/in/mohammad-mehdi-sadeghi/)

---

<div align="center" dir="rtl">

## دایرکت‌پس — بای‌پس تک‌برنامه‌ای برای ویندوز

**هر برنامه‌ای که انتخاب کنی، از VPN عبور می‌کند و بقیه ترافیک در تونل می‌ماند.**

</div>

<div dir="rtl">

### چی کار می‌کند؟

اکثر کلاینت‌های VPN در ویندوز کل سیستم را می‌گیرند (آداپتر TUN یا پروکسی لوکال). این باعث می‌شود برنامه‌هایی که باید روی شبکه‌ی محلی یا اینترنت داخلی بمانند از کار بیفتند.

دایرکت‌پس **فقط فایل‌های `.exe` انتخابی تو** را از VPN دور می‌زند — هم TCP هم UDP — و بقیه‌ی برنامه‌ها مثل قبل از تونل عبور می‌کنند.

### امکانات

- بای‌پس تک‌برنامه‌ای با انتخاب زنده‌ی پروسه‌ها (بر اساس مسیر `.exe`)
- شناسایی خودکار همه‌ی VPNها: آداپترهای TUN/TAP/WireGuard و پروکسی‌های لوکال (xray، v2rayN، Hiddify، OpenVPN و …)
- پشتیبانی UDP: QUIC، DNS، بازی‌ها و STUN هم از VPN رد می‌شوند
- تست زنده‌ی IP: مقایسه‌ی IP وی‌پی‌ان با IP مستقیم
- شمارنده‌ی مصرف: مصرف کل نت و مصرف برنامه‌ی انتخابی
- رابط دو زبانه (فارسی راست‌به‌چپ / انگلیسی)، پنجره‌ی بدون فریم و قابل تغییر اندازه
- موتور C# با WinDivert + پوسته‌ی Python/pywebview

### پیش‌نیازها

- ویندوز ۱۰ یا ۱۱ (۶۴ بیتی)
- .NET SDK 10 (فقط برای بیلد موتور)
- پایتون ۳.۱۱+ با `pywebview` و `pillow`
- دسترسی Administrator (برای درایور WinDivert)

### اجرا

```bat
git clone https://github.com/MohammadMehdiSadeghi/DirectPass.git
cd DirectPass
run.bat
```

`run.bat` در صورت نیاز وابستگی‌های پایتون را نصب می‌کند، بار اول موتور را بیلد می‌کند و برنامه را اجرا می‌کند (پنجره‌ی UAC طبیعی است).

### تست

```bat
python tests\test_engine.py   :: تست ترافیک واقعی: IP وی‌پی‌ان در برابر IP بای‌پس‌شده (TCP، پروکسی، UDP/STUN)
python tests\test_gui.py      :: بررسی‌های رابط کاربری
```

### نویسنده

**محمد مهدی صادقی** — توسعه‌دهنده فرانت‌اند

- [GitHub](https://github.com/MohammadMehdiSadeghi)
- [LinkedIn](https://www.linkedin.com/in/mohammad-mehdi-sadeghi/)

</div>
