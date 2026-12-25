using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DirectPassEngine;

public record NetworkAdapterInfo(
    string Id,
    string Name,
    string Description,
    string Kind,        // "physical" | "vpn_adapter" | "system_proxy" | "vpn_app"
    int IfIndex,
    string IpAddress,
    string Gateway,
    string DnsServers,
    bool IsUp,
    bool HasDefaultRoute,
    int? ProxyPort,
    string? RelatedApp
);

public record AppEntry(
    string Id,          // lowercased full exe path
    string Name,
    string ExeName,
    string ExePath,
    string Category,    // "running" | "installed" | "custom"
    bool IsRunning,
    int ProcessCount,
    int ActiveConnections,
    string? IconBase64
);

public static class SystemDiscovery
{
    private static readonly ConcurrentDictionary<string, string?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] VpnAdapterKeywords =
    {
        "tap", "tun", "wintun", "wireguard", "openvpn", "dco", "sing-box", "sing-tun",
        "hiddify", "v2ray", "nekoray", "clash", "warp", "cloudflare", "proton", "mullvad",
        "windscribe", "nordlynx", "tailscale", "zerotier", "radmin", "hamachi", "cisco",
        "anyconnect", "fortinet", "forticlient", "juniper", "pulse", "pan-gp", "globalprotect",
        "checkpoint", "softether", "expressvpn", "surfshark", "cyberghost", "tehvpn",
        "outline", "amnezia", "psiphon", "pdanet", "kerio", "sstp", "l2tp", "pptp", "ikev2", "wan miniport",
        "hotspot shield", "hotspotshield", "hotspot", "anchorfree", "pango", "hssstore", "hss store",
        "hssadapter", "catapult", "hydravpn"
    };

    private static readonly Regex HotspotNameRegex = new(
        @"(hotspot\s*shield|hotspotshield|hotspot|anchorfree|pango|hssstore|hss\s+store|hssadapter|catapult|hydravpn|\bhss[-_ ]?\d*\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] VirtualIgnoreKeywords =
    {
        "loopback", "vmware", "virtualbox", "vbox", "hyper-v", "vethernet", "bluetooth",
        "wi-fi direct", "teredo", "6to4", "isatap", "kernel debug", "qos packet",
        "lightweight filter", "wfp native", "wfp 802.3", "winpkfilter", "ip-https"
    };

    private static readonly HashSet<string> VpnProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "OpenVPNConnect", "openvpn", "openvpn-gui", "ovpnconnector",
        "Hiddify", "HiddifyCli", "v2rayN", "v2ray", "xray", "sing-box",
        "nekoray", "nekobox", "nekobox_core", "clash", "clash-verge", "mihomo",
        "TehVPN", "wireguard", "wg", "warp-svc", "Cloudflare WARP",
        "ProtonVPN", "Mullvad VPN", "Electro", "Roboping", "PacketRaft",
        "psiphon3", "Outline", "AmneziaVPN", "Tailscale", "tailscaled"
    };

    private static readonly HashSet<string> HiddenSystemExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "svchost.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe", "lsass.exe",
        "smss.exe", "dwm.exe", "fontdrvhost.exe", "sihost.exe", "ctfmon.exe", "taskhostw.exe",
        "RuntimeBroker.exe", "SearchHost.exe", "StartMenuExperienceHost.exe", "ShellExperienceHost.exe",
        "ApplicationFrameHost.exe", "SystemSettings.exe", "TextInputHost.exe", "LockApp.exe",
        "SecurityHealthSystray.exe", "SecurityHealthService.exe", "MsMpEng.exe", "NisSrv.exe",
        "WmiPrvSE.exe", "audiodg.exe", "spoolsv.exe", "dllhost.exe", "conhost.exe",
        "smartscreen.exe", "dasHost.exe", "AggregatorHost.exe", "CompPkgSrv.exe",
        "UserOOBEBroker.exe", "WidgetService.exe", "Widgets.exe", "backgroundTaskHost.exe",
        "DirectPassEngine.exe", "WinDivert64.sys"
    };

    public static (List<NetworkAdapterInfo> Physicals, List<NetworkAdapterInfo> Vpns) DiscoverNetworks()
    {
        var physicals = new List<NetworkAdapterInfo>();
        var vpns = new List<NetworkAdapterInfo>();

        var defaultRouteIfs = GetDefaultRouteInterfaces();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel && nic.Description.Contains("Teredo", StringComparison.OrdinalIgnoreCase))
                continue;

            string combined = $"{nic.Name} {nic.Description}".ToLowerInvariant();
            if (VirtualIgnoreKeywords.Any(k => combined.Contains(k)))
                continue;

            var ipProps = nic.GetIPProperties();
            int ifIdx = 0;
            try
            {
                var v4Props = ipProps.GetIPv4Properties();
                if (v4Props != null) ifIdx = v4Props.Index;
            }
            catch { }

            string ipv4 = ipProps.UnicastAddresses
                .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";

            string gw = ipProps.GatewayAddresses
                .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";

            string dns = string.Join(", ", ipProps.DnsAddresses
                .Where(d => d.AddressFamily == AddressFamily.InterNetwork)
                .Select(d => d.ToString()));

            bool isUp = nic.OperationalStatus == OperationalStatus.Up;
            bool hasDefaultRoute = ifIdx != 0 && defaultRouteIfs.Contains(ifIdx);

            bool isVpn = IsVpnAdapter(nic.Name, nic.Description, nic.NetworkInterfaceType);

            if (isVpn)
            {
                if (ifIdx == 0 && Regex.IsMatch(nic.Name, @"^Local Area Connection\* \d+$"))
                    continue;
                vpns.Add(new NetworkAdapterInfo(
                    Id: $"nic:{ifIdx}:{nic.Id}",
                    Name: nic.Name,
                    Description: nic.Description,
                    Kind: "vpn_adapter",
                    IfIndex: ifIdx,
                    IpAddress: ipv4,
                    Gateway: gw,
                    DnsServers: dns,
                    IsUp: isUp,
                    HasDefaultRoute: hasDefaultRoute,
                    ProxyPort: null,
                    RelatedApp: GuessVpnAppName(combined)
                ));
            }
            else if (ifIdx != 0 && !string.IsNullOrEmpty(ipv4) && !ipv4.StartsWith("169.254."))
            {
                physicals.Add(new NetworkAdapterInfo(
                    Id: $"phys:{ifIdx}:{nic.Id}",
                    Name: nic.Name,
                    Description: nic.Description,
                    Kind: "physical",
                    IfIndex: ifIdx,
                    IpAddress: ipv4,
                    Gateway: gw,
                    DnsServers: dns,
                    IsUp: isUp,
                    HasDefaultRoute: hasDefaultRoute,
                    ProxyPort: null,
                    RelatedApp: null
                ));
            }
        }

        // Sort physicals: Up + has gateway first
        physicals = physicals
            .OrderByDescending(p => p.IsUp)
            .ThenByDescending(p => !string.IsNullOrEmpty(p.Gateway))
            .ThenBy(p => p.IfIndex)
            .ToList();

        // System Proxy detection (v2rayN / Hiddify / Clash)
        var (proxyEnabled, proxyServer) = ReadSystemProxy();
        var listeningPorts = GetListeningTcpPortsByPid();

        if (!string.IsNullOrEmpty(proxyServer))
        {
            var m = Regex.Match(proxyServer, @"(?:127\.0\.0\.1|localhost):(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int pPort))
            {
                string owner = listeningPorts.TryGetValue(pPort, out var info) ? info.ProcName : "System Proxy";
                vpns.Add(new NetworkAdapterInfo(
                    Id: $"proxy:{pPort}",
                    Name: $"System Proxy ({owner})",
                    Description: $"127.0.0.1:{pPort} (HTTP/SOCKS5)",
                    Kind: "system_proxy",
                    IfIndex: 0,
                    IpAddress: "127.0.0.1",
                    Gateway: "",
                    DnsServers: "",
                    IsUp: proxyEnabled && listeningPorts.ContainsKey(pPort),
                    HasDefaultRoute: proxyEnabled,
                    ProxyPort: pPort,
                    RelatedApp: owner
                ));
            }
        }

        // Running VPN apps with local proxy ports not already listed
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (!VpnProcessNames.Contains(proc.ProcessName)) continue;
                var procPorts = listeningPorts
                    .Where(kv => kv.Value.Pid == (uint)proc.Id && kv.Key is >= 1080 and <= 65000)
                    .Select(kv => kv.Key)
                    .OrderBy(p => p)
                    .ToList();

                foreach (int port in procPorts.Take(2))
                {
                    if (vpns.Any(v => v.ProxyPort == port)) continue;
                    vpns.Add(new NetworkAdapterInfo(
                        Id: $"proxy:{port}",
                        Name: $"{proc.ProcessName} Proxy",
                        Description: $"127.0.0.1:{port} ({proc.ProcessName}.exe)",
                        Kind: "system_proxy",
                        IfIndex: 0,
                        IpAddress: "127.0.0.1",
                        Gateway: "",
                        DnsServers: "",
                        IsUp: true,
                        HasDefaultRoute: false,
                        ProxyPort: port,
                        RelatedApp: proc.ProcessName
                    ));
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        // Also show installed VPN apps (even if disconnected) if not matched by adapter/proxy
        var installedVpnMarkers = new (string Name, string ExePath)[]
        {
            ("OpenVPN Connect", @"C:\Program Files\OpenVPN Connect\OpenVPNConnect.exe"),
            ("Hiddify", @"C:\Program Files\Hiddify\Hiddify.exe"),
            ("TehVPN", @"C:\Program Files (x86)\TehVPN\TehVPN.exe"),
            ("Electro", @"C:\Program Files\Electro\Electro.exe"),
            ("WireGuard", @"C:\Program Files\WireGuard\wireguard.exe"),
            ("Cloudflare WARP", @"C:\Program Files\Cloudflare\Cloudflare WARP\Cloudflare WARP.exe"),
        };

        foreach (var (name, path) in installedVpnMarkers)
        {
            if (File.Exists(path) && !vpns.Any(v => string.Equals(v.RelatedApp, name, StringComparison.OrdinalIgnoreCase) ||
                                                   v.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
            {
                bool running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)).Length > 0;
                vpns.Add(new NetworkAdapterInfo(
                    Id: $"app:{name.ToLowerInvariant()}",
                    Name: name,
                    Description: Path.GetFileName(path),
                    Kind: "vpn_app",
                    IfIndex: 0,
                    IpAddress: "",
                    Gateway: "",
                    DnsServers: "",
                    IsUp: running,
                    HasDefaultRoute: false,
                    ProxyPort: null,
                    RelatedApp: name
                ));
            }
        }

        // Hotspot Shield: desktop installs under a versioned folder (hsscp.exe),
        // while the Microsoft Store app runs as Hss.Store.Client.exe (adapter: HssStore N).
        try
        {
            bool hasHotspot = vpns.Any(v => IsHotspotShieldName(v.Name) ||
                                            IsHotspotShieldName(v.Description) ||
                                            string.Equals(v.RelatedApp, "Hotspot Shield", StringComparison.OrdinalIgnoreCase));
            if (!hasHotspot)
            {
                bool storeRunning = Process.GetProcessesByName("Hss.Store.Client").Length > 0;
                if (storeRunning)
                {
                    vpns.Add(new NetworkAdapterInfo(
                        Id: "app:hotspot shield",
                        Name: "Hotspot Shield",
                        Description: "Hss.Store.Client.exe",
                        Kind: "vpn_app",
                        IfIndex: 0,
                        IpAddress: "",
                        Gateway: "",
                        DnsServers: "",
                        IsUp: true,
                        HasDefaultRoute: false,
                        ProxyPort: null,
                        RelatedApp: "Hotspot Shield"
                    ));
                    hasHotspot = true;
                }
            }
            if (!hasHotspot)
            {
                foreach (var root in new[]
                         {
                             Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                             Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         })
                {
                    string hsDir = Path.Combine(root, "Hotspot Shield");
                    if (!Directory.Exists(hsDir)) continue;
                    string? exe = Directory.GetFiles(hsDir, "hsscp.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (exe == null) continue;
                    bool running = Process.GetProcessesByName("hsscp").Length > 0;
                    vpns.Add(new NetworkAdapterInfo(
                        Id: "app:hotspot shield",
                        Name: "Hotspot Shield",
                        Description: Path.GetFileName(exe),
                        Kind: "vpn_app",
                        IfIndex: 0,
                        IpAddress: "",
                        Gateway: "",
                        DnsServers: "",
                        IsUp: running,
                        HasDefaultRoute: false,
                        ProxyPort: null,
                        RelatedApp: "Hotspot Shield"
                    ));
                    break;
                }
            }
        }
        catch { }

        vpns = vpns
            .OrderByDescending(v => v.IsUp)
            .ThenByDescending(v => v.HasDefaultRoute)
            .ThenBy(v => v.Kind)
            .ToList();

        return (physicals, vpns);
    }

    internal static bool IsHotspotShieldName(string? text)
    {
        return !string.IsNullOrWhiteSpace(text) && HotspotNameRegex.IsMatch(text);
    }

    internal static bool IsVpnAdapter(string name, string description, NetworkInterfaceType type)
    {
        if (type == NetworkInterfaceType.Ppp || type == NetworkInterfaceType.Tunnel)
            return true;
        string combined = $"{name} {description}".ToLowerInvariant();
        return VpnAdapterKeywords.Any(k => combined.Contains(k)) || IsHotspotShieldName(combined);
    }

    internal static bool IsUsablePhysicalDns(IPAddress? ip)
    {
        if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        if (b[0] == 0) return false;                               // 0.0.0.0/8
        if (b[0] == 127) return false;                             // loopback
        if (b[0] == 169 && b[1] == 254) return false;              // link-local
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;// RFC 6598 CGNAT (tunnel-only)
        if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;// FakeIP (tunnel-only)
        if (b[0] >= 224) return false;                             // multicast/broadcast
        return true;
    }

    internal static string? GuessVpnAppName(string descLower)
    {
        if (descLower.Contains("openvpn")) return "OpenVPN Connect";
        if (descLower.Contains("wireguard")) return "WireGuard";
        if (descLower.Contains("hiddify") || descLower.Contains("sing")) return "Hiddify";
        if (descLower.Contains("v2ray")) return "v2rayN";
        if (descLower.Contains("warp") || descLower.Contains("cloudflare")) return "Cloudflare WARP";
        if (descLower.Contains("proton")) return "ProtonVPN";
        if (descLower.Contains("mullvad")) return "Mullvad";
        if (descLower.Contains("tailscale")) return "Tailscale";
        if (IsHotspotShieldName(descLower)) return "Hotspot Shield";
        return null;
    }

    public static (bool Enabled, string Server) ReadSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (key == null) return (false, "");
            int en = Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0);
            string srv = Convert.ToString(key.GetValue("ProxyServer") ?? "") ?? "";
            return (en == 1, srv);
        }
        catch { return (false, ""); }
    }

    private static HashSet<int> GetDefaultRouteInterfaces()
    {
        var result = new HashSet<int>();
        try
        {
            var table = GetIpForwardTableEntries();
            foreach (var row in table)
            {
                // 0.0.0.0/0, 0.0.0.0/1 (0x80000000 in host/net), 128.0.0.0/1
                if (row.dwForwardDest == 0 || row.dwForwardDest == 0x00000080)
                {
                    result.Add((int)row.dwForwardIfIndex);
                }
            }
        }
        catch { }
        return result;
    }

    public static List<AppEntry> DiscoverApps(IEnumerable<string> savedBypassedPaths, bool includeSystemTools = false)
    {
        var byPath = new Dictionary<string, (string Name, string ExeName, string ExePath, bool Running, int ProcCount, int Conns, string Category)>(StringComparer.OrdinalIgnoreCase);
        var connCounts = GetTcpConnectionCountByPid();

        // 1. Running processes
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                string? exePath = WinDivertNative.GetProcessExePath((uint)proc.Id);
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) continue;

                string exeName = Path.GetFileName(exePath);
                if (!includeSystemTools && HiddenSystemExes.Contains(exeName)) continue;
                if (!includeSystemTools && IsCoreWindowsSystemPath(exePath)) continue;

                string key = exePath.ToLowerInvariant();
                connCounts.TryGetValue((uint)proc.Id, out int c);

                if (byPath.TryGetValue(key, out var existing))
                {
                    byPath[key] = (existing.Name, exeName, exePath, true, existing.ProcCount + 1, existing.Conns + c, "running");
                }
                else
                {
                    string friendly = GetFriendlyProductName(exePath);
                    byPath[key] = (friendly, exeName, exePath, true, 1, c, "running");
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        // 2. Saved custom / bypassed paths (ensure always visible even when closed)
        foreach (string p in savedBypassedPaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string key = p.ToLowerInvariant();
            if (!byPath.ContainsKey(key) && File.Exists(p))
            {
                string exeName = Path.GetFileName(p);
                byPath[key] = (GetFriendlyProductName(p), exeName, p, false, 0, 0, "custom");
            }
        }

        // 3. Installed desktop apps from Uninstall Registry & Start Menu
        foreach (var (name, exePath) in ScanInstalledAppExes())
        {
            string exeName = Path.GetFileName(exePath);
            if (HiddenSystemExes.Contains(exeName)) continue;
            if (exeName.Contains("unins", StringComparison.OrdinalIgnoreCase) ||
                exeName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                exeName.Contains("updater", StringComparison.OrdinalIgnoreCase)) continue;

            string key = exePath.ToLowerInvariant();
            if (!byPath.ContainsKey(key))
            {
                byPath[key] = (name, exeName, exePath, false, 0, 0, "installed");
            }
        }

        var list = new List<AppEntry>(byPath.Count);
        foreach (var kv in byPath)
        {
            var v = kv.Value;
            list.Add(new AppEntry(
                Id: kv.Key,
                Name: v.Name,
                ExeName: v.ExeName,
                ExePath: v.ExePath,
                Category: v.Category,
                IsRunning: v.Running,
                ProcessCount: v.ProcCount,
                ActiveConnections: v.Conns,
                IconBase64: GetIconBase64(v.ExePath)
            ));
        }

        return list
            .OrderByDescending(a => a.IsRunning)
            .ThenByDescending(a => a.ActiveConnections)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsCoreWindowsSystemPath(string exePath)
    {
        string low = exePath.ToLowerInvariant();
        if (low.Contains(@"\windows\systemapps\") || low.Contains(@"\windows\immersivecontrolpanel\"))
            return true;
        if (low.StartsWith(@"c:\windows\system32\") || low.StartsWith(@"c:\windows\syswow64\"))
        {
            string name = Path.GetFileName(low);
            return name is not ("curl.exe" or "ssh.exe" or "winget.exe" or "windowspowershell" or "powershell.exe" or "cmd.exe" or "mstsc.exe");
        }
        return false;
    }

    private static string GetFriendlyProductName(string exePath)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(fvi.FileDescription) && fvi.FileDescription.Length <= 48)
                return fvi.FileDescription.Trim();
            if (!string.IsNullOrWhiteSpace(fvi.ProductName) && fvi.ProductName.Length <= 48)
                return fvi.ProductName.Trim();
        }
        catch { }
        return Path.GetFileNameWithoutExtension(exePath);
    }

    public static string? GetIconBase64(string exePath)
    {
        if (_iconCache.TryGetValue(exePath, out var cached)) return cached;
        string? result = null;
        try
        {
            if (File.Exists(exePath))
            {
                using var icon = Icon.ExtractAssociatedIcon(exePath);
                if (icon != null)
                {
                    using var bmp = icon.ToBitmap();
                    using var ms = new MemoryStream();
                    bmp.Save(ms, ImageFormat.Png);
                    result = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                }
            }
        }
        catch { }
        _iconCache[exePath] = result;
        return result;
    }

    private static IEnumerable<(string Name, string ExePath)> ScanInstalledAppExes()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<(string, string)>();

        void TryAdd(string? name, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            path = path.Trim().Trim('"');
            int comma = path.IndexOf(',');
            if (comma > 0) path = path[..comma].Trim('"');
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
            if (!File.Exists(path)) return;
            if (!seen.Add(path)) return;
            string finalName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : GetFriendlyProductName(path);
            results.Add((finalName, path));
        }

        // Well-known popular apps (fast direct probe)
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var known = new (string, string)[]
        {
            ("Google Chrome", Path.Combine(pf, @"Google\Chrome\Application\chrome.exe")),
            ("Microsoft Edge", Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe")),
            ("Mozilla Firefox", Path.Combine(pf, @"Mozilla Firefox\firefox.exe")),
            ("Brave Browser", Path.Combine(pf, @"BraveSoftware\Brave-Browser\Application\brave.exe")),
            ("Telegram Desktop", Path.Combine(roaming, @"Telegram Desktop\Telegram.exe")),
            ("Discord", Path.Combine(local, @"Discord\Update.exe")),
            ("Steam", Path.Combine(pf86, @"Steam\steam.exe")),
            ("Internet Download Manager", Path.Combine(pf86, @"Internet Download Manager\IDMan.exe")),
            ("Visual Studio Code", Path.Combine(local, @"Programs\Microsoft VS Code\Code.exe")),
            ("Visual Studio Code", Path.Combine(pf, @"Microsoft VS Code\Code.exe")),
            ("qBittorrent", Path.Combine(pf, @"qBittorrent\qbittorrent.exe")),
            ("Spotify", Path.Combine(roaming, @"Spotify\Spotify.exe")),
            ("DorsanDesk", Path.Combine(pf, @"dorsandesk\dorsandesk.exe")),
            ("AnyDesk", Path.Combine(pf86, @"AnyDesk\AnyDesk.exe")),
            ("Git / curl", Path.Combine(pf, @"Git\mingw64\bin\curl.exe")),
        };
        foreach (var (n, p) in known) TryAdd(n, p);

        // Discord real app-*.exe
        try
        {
            string discordDir = Path.Combine(local, "Discord");
            if (Directory.Exists(discordDir))
            {
                foreach (var d in Directory.GetDirectories(discordDir, "app-*"))
                {
                    TryAdd("Discord", Path.Combine(d, "Discord.exe"));
                }
            }
        }
        catch { }

        // Registry Uninstall keys
        var roots = new (RegistryHive Hive, string SubKey)[]
        {
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, sub) in roots)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var uninstall = baseKey.OpenSubKey(sub);
                if (uninstall == null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var appKey = uninstall.OpenSubKey(name);
                    if (appKey == null) continue;
                    string? dispName = appKey.GetValue("DisplayName") as string;
                    string? dispIcon = appKey.GetValue("DisplayIcon") as string;
                    TryAdd(dispName, dispIcon);
                }
            }
            catch { }
        }

        // App Paths registry
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var ap = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths");
                if (ap == null) continue;
                foreach (var k in ap.GetSubKeyNames())
                {
                    using var sub = ap.OpenSubKey(k);
                    string? p = sub?.GetValue(null) as string;
                    TryAdd(null, p);
                }
            }
            catch { }
        }

        return results;
    }

    // --- IPHelper P/Invoke for TCP listening ports & active connections & routes ---
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPFORWARDROW
    {
        public uint dwForwardDest;
        public uint dwForwardMask;
        public uint dwForwardPolicy;
        public uint dwForwardNextHop;
        public uint dwForwardIfIndex;
        public uint dwForwardType;
        public uint dwForwardProto;
        public uint dwForwardAge;
        public uint dwForwardNextHopAS;
        public uint dwForwardMetric1;
        public uint dwForwardMetric2;
        public uint dwForwardMetric3;
        public uint dwForwardMetric4;
        public uint dwForwardMetric5;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    public static uint LookupUdpPortPid(ushort hostPort)
    {
        int size = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref size, false, 2 /* AF_INET */, 1 /* UDP_TABLE_OWNER_PID */, 0);
        if (size <= 0) return 0;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, 2, 1, 0) == 0)
            {
                int count = Marshal.ReadInt32(buf);
                IntPtr rowPtr = buf + 4;
                int rowSize = Marshal.SizeOf<MIB_UDPROW_OWNER_PID>();
                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(rowPtr + i * rowSize);
                    ushort lp = (ushort)(IPAddress.NetworkToHostOrder((short)(row.localPort & 0xFFFF)) & 0xFFFF);
                    if (lp == hostPort && row.owningPid > 4)
                        return row.owningPid;
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return 0;
    }

    public static uint LookupTcpPortPid(ushort hostPort)
    {
        foreach (var row in ReadTcpTable())
        {
            ushort lp = (ushort)(IPAddress.NetworkToHostOrder((short)(row.localPort & 0xFFFF)) & 0xFFFF);
            if (lp == hostPort && row.owningPid > 4)
                return row.owningPid;
        }
        return 0;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetIpForwardTable(IntPtr pIpForwardTable, ref int pdwSize, bool bOrder);

    private static List<MIB_IPFORWARDROW> GetIpForwardTableEntries()
    {
        var list = new List<MIB_IPFORWARDROW>();
        int size = 0;
        GetIpForwardTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return list;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpForwardTable(buf, ref size, false) == 0)
            {
                int count = Marshal.ReadInt32(buf);
                IntPtr rowPtr = buf + 4;
                int rowSize = Marshal.SizeOf<MIB_IPFORWARDROW>();
                for (int i = 0; i < count; i++)
                {
                    list.Add(Marshal.PtrToStructure<MIB_IPFORWARDROW>(rowPtr + i * rowSize));
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    public static Dictionary<int, (uint Pid, string ProcName)> GetListeningTcpPortsByPid()
    {
        var map = new Dictionary<int, (uint, string)>();
        foreach (var row in ReadTcpTable())
        {
            if (row.state != 2) continue; // MIB_TCP_STATE_LISTEN
            int port = IPAddress.NetworkToHostOrder((short)(row.localPort & 0xFFFF)) & 0xFFFF;
            if (!map.ContainsKey(port))
            {
                string pname = "";
                try { using var p = Process.GetProcessById((int)row.owningPid); pname = p.ProcessName; } catch { }
                map[port] = (row.owningPid, pname);
            }
        }
        return map;
    }

    public static Dictionary<uint, int> GetTcpConnectionCountByPid()
    {
        var map = new Dictionary<uint, int>();
        foreach (var row in ReadTcpTable())
        {
            if (row.state == 5) // ESTABLISHED
            {
                map[row.owningPid] = map.GetValueOrDefault(row.owningPid) + 1;
            }
        }
        return map;
    }

    public static Dictionary<ushort, uint> SnapshotEstablishedTcpPorts()
    {
        var map = new Dictionary<ushort, uint>();
        foreach (var row in ReadTcpTable())
        {
            ushort lp = (ushort)(IPAddress.NetworkToHostOrder((short)(row.localPort & 0xFFFF)) & 0xFFFF);
            if (lp != 0 && row.owningPid > 4)
                map[lp] = row.owningPid;
        }
        return map;
    }

    private static List<MIB_TCPROW_OWNER_PID> ReadTcpTable()
    {
        var list = new List<MIB_TCPROW_OWNER_PID>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2 /* AF_INET */, 5 /* TCP_TABLE_OWNER_PID_ALL */, 0);
        if (size <= 0) return list;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, 2, 5, 0) == 0)
            {
                int count = Marshal.ReadInt32(buf);
                IntPtr rowPtr = buf + 4;
                int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                for (int i = 0; i < count; i++)
                {
                    list.Add(Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr + i * rowSize));
                }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }
}
