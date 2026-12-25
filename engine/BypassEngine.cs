using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using static DirectPassEngine.WinDivertNative;

namespace DirectPassEngine;

public sealed class BypassEngine : IDisposable
{
    private ushort _proxyPort = 0;

    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private uint _uiPid = 0;

    private readonly object _cfgLock = new();
    private bool _running = false;
    private int _physicalIfIndex = 0;
    private IPAddress _physicalIp = IPAddress.Any;
    private IPAddress _physicalDns = IPAddress.Parse("1.1.1.1");
    private string _vpnMode = "auto"; // "auto" | "adapter" | "proxy"
    private int? _selectedVpnIfIndex = null;
    private HashSet<int> _proxyPorts = new();
    private HashSet<string> _bypassedExes = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<uint, (string ExePath, bool Bypassed)> _pidCache = new();
    private readonly ConcurrentDictionary<ushort, uint> _tcpPortPid = new();
    private readonly ConcurrentDictionary<ushort, uint> _udpPortPid = new();
    private readonly ConcurrentDictionary<ushort, NatEntry> _nat = new();
    private readonly ConcurrentDictionary<ushort, UdpSession> _udpSessions = new();
    private readonly ConcurrentDictionary<string, AppTrafficStat> _appStats = new(StringComparer.OrdinalIgnoreCase);

    // Packet-level DNS NAT. Some VPNs (Hotspot Shield) install a socket-level firewall that
    // blocks port 53 from the physical adapter, and hand out a CGNAT/TAP DNS address that is
    // unreachable outside the tunnel. Relaying DNS through a normal socket therefore fails.
    // Instead we rewrite DNS packets at the WinDivert IP layer so they never pass through the
    // VPN's socket filter, and translate the replies back.
    private const ushort DnsNatPortMin = 35000;
    private const ushort DnsNatPortMax = 39999;
    private readonly object _dnsNatLock = new();
    private readonly Dictionary<ushort, DnsNatEntry> _dnsNatOutUdp = new();
    private readonly Dictionary<ushort, DnsNatEntry> _dnsNatOutTcp = new();
    private readonly Dictionary<ushort, DnsNatEntry> _dnsNatIn = new();
    private int _dnsNatCursor = DnsNatPortMin + Random.Shared.Next(0, DnsNatPortMax - DnsNatPortMin + 1);

    private sealed class DnsNatEntry
    {
        public byte Proto;
        public uint OrigSrcIp;
        public ushort OrigSrcPort;
        public uint OrigDstIp;
        public ushort OrigDstPort;
        public uint OrigIfIdx;
        public uint OrigSubIfIdx;
        public ushort NatSrcPort;
        public uint TargetDnsIp;
        public long LastActiveTicks;
        public string ExePath = "";
    }

    private long _connSeq = 0;
    private long _totalBytesBypassed = 0;
    private long _totalConnectionsBypassed = 0;

    private string _activeFilterSig = "";
    private TcpListener? _listener;
    private IntPtr _hSock = IntPtr.Zero;
    private IntPtr _hNet = IntPtr.Zero;
    private IntPtr _hIpv6 = IntPtr.Zero;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _sockTask;
    private Task? _netTask;
    private Task? _ipv6Task;
    private Task? _cleanupTask;

    private sealed class NatEntry
    {
        public long ConnId;
        public uint OrigSrcIp;
        public ushort OrigSrcPort;
        public uint OrigDstIp;
        public ushort OrigDstPort;
        public uint OrigIfIdx;
        public uint OrigSubIfIdx;
        public bool OrigLoopback;
        public bool IsLocalProxy;
        public string ExePath = "";
        public TcpClient? Client;
    }

    public sealed class AppTrafficStat
    {
        public long Connections;
        public long Bytes;
        public int Active;
    }

    private sealed class UdpSession : IDisposable
    {
        public ushort OrigSrcPort;
        public uint OrigSrcIp;
        public uint OrigIfIdx;
        public uint OrigSubIfIdx;
        public Socket RelaySocket = null!;
        public long LastActiveTicks;
        public string ExePath = "";
        public ConcurrentDictionary<IPEndPoint, uint> DnsSpoofMap = new();
        public CancellationTokenSource Cts = new();

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            try { RelaySocket.Dispose(); } catch { }
            try { Cts.Dispose(); } catch { }
        }
    }

    public void SetUiPid(uint pid) => _uiPid = pid;

    public void UpdateConfig(
        bool enabled,
        int physicalIfIndex,
        string physicalIp,
        string? physicalDns,
        string vpnMode,
        int? selectedVpnIfIndex,
        IEnumerable<int> proxyPorts,
        IEnumerable<string> bypassedExes)
    {
        lock (_cfgLock)
        {
            _physicalIfIndex = physicalIfIndex;
            _physicalIp = IPAddress.TryParse(physicalIp, out var ip) ? ip : IPAddress.Any;
            _physicalDns = (IPAddress.TryParse(physicalDns, out var dns) && SystemDiscovery.IsUsablePhysicalDns(dns))
                ? dns
                : IPAddress.Parse("1.1.1.1");
            _vpnMode = vpnMode;
            _selectedVpnIfIndex = selectedVpnIfIndex;
            _proxyPorts = new HashSet<int>(proxyPorts.Where(p => p > 0));
            _bypassedExes = new HashSet<string>(
                bypassedExes.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim().ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);

            _pidCache.Clear();

            // Evict any active bypassed TCP/UDP sessions whose exe was removed from _bypassedExes
            foreach (var kv in _nat)
            {
                if (!_bypassedExes.Contains(kv.Value.ExePath))
                {
                    if (_nat.TryRemove(kv.Key, out var removed))
                    {
                        try { removed.Client?.Close(); } catch { }
                    }
                }
            }
            foreach (var kv in _udpSessions)
            {
                if (!_bypassedExes.Contains(kv.Value.ExePath))
                {
                    if (_udpSessions.TryRemove(kv.Key, out var removed))
                    {
                        removed.Dispose();
                    }
                }
            }

            // Seed currently established TCP ports so already-running apps work immediately
            foreach (var kv in SystemDiscovery.SnapshotEstablishedTcpPorts())
            {
                _tcpPortPid[kv.Key] = kv.Value;
            }

            bool shouldRun = enabled && _bypassedExes.Count > 0 && _physicalIfIndex > 0 && !_physicalIp.Equals(IPAddress.Any);
            string filterSig = $"{_vpnMode}:{string.Join(",", _proxyPorts.OrderBy(x => x))}";
            if (shouldRun)
            {
                if (_running && _activeFilterSig != filterSig)
                {
                    StopInternal();
                }
                if (!_running)
                {
                    _activeFilterSig = filterSig;
                    StartInternal();
                }
            }
            else
            {
                if (_running) StopInternal();
            }
        }
    }

    public object GetStats()
    {
        var (sysRx, sysTx) = SystemTraffic();
        return new
        {
            running = _running,
            physicalIfIndex = _physicalIfIndex,
            physicalIp = _physicalIp.ToString(),
            vpnMode = _vpnMode,
            selectedVpnIfIndex = _selectedVpnIfIndex,
            bypassedCount = _bypassedExes.Count,
            totalBytesBypassed = Interlocked.Read(ref _totalBytesBypassed),
            totalConnectionsBypassed = Interlocked.Read(ref _totalConnectionsBypassed),
            systemBytes = sysRx + sysTx,
            systemRx = sysRx,
            systemTx = sysTx,
            activeTcp = _nat.Count,
            activeUdp = _udpSessions.Count,
            perApp = _appStats.ToDictionary(
                kv => kv.Key,
                kv => new { connections = kv.Value.Connections, bytes = kv.Value.Bytes, active = kv.Value.Active }
            )
        };
    }

    private static long _lastSysAt;
    private static long _lastSysRx;
    private static long _lastSysTx;

    /// <summary>System-wide received/sent bytes across physical adapters (1s cache).</summary>
    private static (long rx, long tx) SystemTraffic()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastSysAt) < 1000)
            return (Interlocked.Read(ref _lastSysRx), Interlocked.Read(ref _lastSysTx));

        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                var desc = ((ni.Name + " " + ni.Description) ?? "").ToLowerInvariant();
                if (desc.Contains("teredo") || desc.Contains("isatap")) continue;
                try
                {
                    var st = ni.GetIPStatistics();
                    rx += st.BytesReceived;
                    tx += st.BytesSent;
                }
                catch { }
            }
        }
        catch { }

        Interlocked.Exchange(ref _lastSysRx, rx);
        Interlocked.Exchange(ref _lastSysTx, tx);
        Interlocked.Exchange(ref _lastSysAt, now);
        return (rx, tx);
    }

    private void StartInternal()
    {
        if (_running) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start(256);
        _proxyPort = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;

        _hSock = WinDivertOpen("tcp or udp", WINDIVERT_LAYER_SOCKET, 0, WINDIVERT_FLAG_SNIFF | WINDIVERT_FLAG_RECV_ONLY);
        if (_hSock == IntPtr.Zero || _hSock == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            _listener.Stop();
            throw new InvalidOperationException($"WinDivertOpen(SOCKET) failed with error {err}");
        }

        var loopPorts = new HashSet<int> { _proxyPort };
        if (_vpnMode == "auto" || _vpnMode == "proxy")
        {
            foreach (var pp in _proxyPorts)
            {
                if (pp > 0 && pp <= 65535) loopPorts.Add(pp);
            }
        }
        string loopCond = string.Join(" or ", loopPorts.Select(pp => $"tcp.DstPort == {pp} or tcp.SrcPort == {pp}"));
        string dnsReplyCond = $"(inbound and ((udp and udp.DstPort >= {DnsNatPortMin} and udp.DstPort <= {DnsNatPortMax}) or (tcp and tcp.DstPort >= {DnsNatPortMin} and tcp.DstPort <= {DnsNatPortMax})))";
        string netFilter = $"ip and (tcp or udp) and ((outbound and !loopback) or (loopback and tcp and ({loopCond})) or {dnsReplyCond})";
        _hNet = WinDivertOpen(netFilter, WINDIVERT_LAYER_NETWORK, 0, 0);
        if (_hNet == IntPtr.Zero || _hNet == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            WinDivertClose(_hSock);
            _hSock = IntPtr.Zero;
            _listener.Stop();
            throw new InvalidOperationException($"WinDivertOpen(NETWORK) failed with error {err}");
        }

        _hIpv6 = WinDivertOpen("ipv6 and outbound and !loopback and (tcp or udp)", WINDIVERT_LAYER_NETWORK, -100, 0);
        if (_hIpv6 == new IntPtr(-1)) _hIpv6 = IntPtr.Zero;

        _running = true;
        _acceptTask = Task.Run(() => AcceptLoop(ct), ct);
        _sockTask = Task.Run(() => SockLoop(ct), ct);
        _netTask = Task.Run(() => NetLoop(ct), ct);
        if (_hIpv6 != IntPtr.Zero) _ipv6Task = Task.Run(() => Ipv6Loop(ct), ct);
        _cleanupTask = Task.Run(() => CleanupLoop(ct), ct);
    }

    private void StopInternal()
    {
        if (!_running) return;
        _running = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }

        if (_hSock != IntPtr.Zero) { WinDivertClose(_hSock); _hSock = IntPtr.Zero; }
        if (_hNet != IntPtr.Zero) { WinDivertClose(_hNet); _hNet = IntPtr.Zero; }
        if (_hIpv6 != IntPtr.Zero) { WinDivertClose(_hIpv6); _hIpv6 = IntPtr.Zero; }

        foreach (var s in _udpSessions.Values) s.Dispose();
        _udpSessions.Clear();
        _nat.Clear();
        lock (_dnsNatLock)
        {
            _dnsNatOutUdp.Clear();
            _dnsNatOutTcp.Clear();
            _dnsNatIn.Clear();
        }
    }

    private (string ExePath, bool Bypassed) CheckPid(uint pid)
    {
        if (pid == 0 || pid == 4 || pid == _selfPid || (_uiPid != 0 && pid == _uiPid))
            return ("", false);

        if (_pidCache.TryGetValue(pid, out var cached))
            return cached;

        string exe = GetProcessExePath(pid) ?? "";
        bool bypassed = !string.IsNullOrEmpty(exe) && _bypassedExes.Contains(exe);
        var res = (exe, bypassed);
        _pidCache[pid] = res;
        return res;
    }

    internal static bool IsPrivateOrLan(uint ip)
    {
        byte b0 = (byte)(ip >> 24);
        byte b1 = (byte)(ip >> 16);
        if (b0 == 127) return true;
        if (b0 == 10) return true;
        if (b0 == 172 && b1 >= 16 && b1 <= 31) return true;
        if (b0 == 192 && b1 == 168) return true;
        if (b0 == 169 && b1 == 254) return true;
        if (b0 == 100 && b1 >= 64 && b1 <= 127) return true; // RFC 6598 CGNAT (TAP/TUN tunnel subnets, e.g. Hotspot Shield)
        if (b0 >= 224) return true; // multicast/broadcast
        return false;
    }

    internal static bool IsFakeIp(uint ip)
    {
        byte b0 = (byte)(ip >> 24);
        byte b1 = (byte)(ip >> 16);
        return b0 == 198 && (b1 == 18 || b1 == 19);
    }

    private bool ShouldBypassInterface(uint ifIdx)
    {
        if (_vpnMode == "proxy") return false;
        if (_vpnMode == "adapter")
            return _selectedVpnIfIndex.HasValue ? ifIdx == (uint)_selectedVpnIfIndex.Value : ifIdx != (uint)_physicalIfIndex;
        // "auto": bypass anything not already leaving via the chosen physical interface
        return ifIdx != (uint)_physicalIfIndex;
    }

    private unsafe void SockLoop(CancellationToken ct)
    {
        var buf = new byte[128];
        fixed (byte* p = buf)
        {
            while (!ct.IsCancellationRequested && _hSock != IntPtr.Zero)
            {
                if (!WinDivertRecv(_hSock, p, (uint)buf.Length, out _, out var addr)) break;
                if (addr.LocalPort == 0 || addr.ProcessId == 0) continue;
                if (addr.Event == WINDIVERT_EVENT_SOCKET_BIND || addr.Event == WINDIVERT_EVENT_SOCKET_CONNECT)
                {
                    if (addr.Protocol == 6)
                        _tcpPortPid[addr.LocalPort] = addr.ProcessId;
                    else if (addr.Protocol == 17)
                        _udpPortPid[addr.LocalPort] = addr.ProcessId;
                }
                else if (addr.Event == WINDIVERT_EVENT_SOCKET_CLOSE)
                {
                    if (addr.Protocol == 6 && _tcpPortPid.TryGetValue(addr.LocalPort, out uint curTcpPid) && curTcpPid == addr.ProcessId)
                        _tcpPortPid.TryRemove(addr.LocalPort, out _);
                    else if (addr.Protocol == 17 && _udpPortPid.TryGetValue(addr.LocalPort, out uint curUdpPid) && curUdpPid == addr.ProcessId)
                        _udpPortPid.TryRemove(addr.LocalPort, out _);
                }
            }
        }
    }

    private unsafe void NetLoop(CancellationToken ct)
    {
        var buf = new byte[65535];
        fixed (byte* p = buf)
        {
            while (!ct.IsCancellationRequested && _hNet != IntPtr.Zero)
            {
                if (!WinDivertRecv(_hNet, p, (uint)buf.Length, out uint len, out var addr)) break;

                int ihl = (p[0] & 0x0F) * 4;
                byte proto = p[9];
                if (ihl < 20 || len < ihl + 8)
                {
                    WinDivertSend(_hNet, p, len, out _, ref addr);
                    continue;
                }

                uint srcIp = ReadUInt32Big(p + 12);
                uint dstIp = ReadUInt32Big(p + 16);
                ushort srcPort = ReadUInt16Big(p + ihl);
                ushort dstPort = ReadUInt16Big(p + ihl + 2);

                // 0. Inbound reply for a DNS query we NATed to the physical DNS server
                if (!addr.Outbound && !addr.Loopback && dstPort >= DnsNatPortMin && dstPort <= DnsNatPortMax && (proto == 6 || proto == 17))
                {
                    if (TryHandleDnsNatReply(p, len, ihl, proto, srcPort, dstIp, dstPort, ref addr))
                        continue;
                }

                if (proto == 6 && len >= ihl + 20) // TCP
                {
                    // 1. Reply from our local proxy back to client
                    if (addr.Outbound && srcPort == _proxyPort && _nat.TryGetValue(dstPort, out var entry))
                    {
                        WriteUInt32Big(p + 12, entry.OrigDstIp);
                        WriteUInt32Big(p + 16, entry.OrigSrcIp);
                        WriteUInt16Big(p + ihl, entry.OrigDstPort);
                        WriteUInt16Big(p + ihl + 2, entry.OrigSrcPort);
                        addr.Outbound = entry.OrigLoopback; // Loopback injections must be Outbound=true
                        addr.Loopback = entry.OrigLoopback;
                        addr.IfIdx = entry.OrigIfIdx;
                        addr.SubIfIdx = entry.OrigSubIfIdx;
                        WinDivertHelperCalcChecksums(p, len, ref addr, 0);
                        WinDivertSend(_hNet, p, len, out _, ref addr);
                        continue;
                    }

                    // 2. Outbound from client
                    if (addr.Outbound && srcPort != _proxyPort)
                    {
                        byte tcpFlags = p[ihl + 13];
                        bool isSynOnly = (tcpFlags & 0x12) == 0x02;

                        if (!isSynOnly && _nat.TryGetValue(srcPort, out var existingEntry) && _bypassedExes.Contains(existingEntry.ExePath))
                        {
                            RedirectTcpToProxy(p, len, ihl, ref addr);
                            continue;
                        }

                        if (!_tcpPortPid.TryGetValue(srcPort, out uint pid))
                        {
                            pid = SystemDiscovery.LookupTcpPortPid(srcPort);
                            if (pid != 0) _tcpPortPid[srcPort] = pid;
                        }
                        if (pid != 0)
                        {
                            var (exePath, bypassed) = CheckPid(pid);
                            if (bypassed && isSynOnly)
                            {
                                // Double-check live TCP table on brand-new SYN to defeat SockLoop port-reuse races
                                uint livePid = SystemDiscovery.LookupTcpPortPid(srcPort);
                                if (livePid != 0 && livePid != pid)
                                {
                                    pid = livePid;
                                    _tcpPortPid[srcPort] = pid;
                                    (exePath, bypassed) = CheckPid(pid);
                                }
                            }
                            if (bypassed)
                            {
                                // DNS over TCP: NAT at packet level (some VPN firewalls block port 53 sockets from the physical adapter)
                                if (dstPort == 53 && !addr.Loopback && ShouldBypassInterface(addr.IfIdx) &&
                                    TryNatDnsQuery(p, len, ihl, 6, srcIp, srcPort, dstIp, dstPort, ref addr, exePath))
                                    continue;

                                bool isLocalProxyTarget = addr.Loopback && dstIp == 0x7F000001 &&
                                                          (_vpnMode == "auto" || _vpnMode == "proxy") &&
                                                          _proxyPorts.Contains(dstPort);

                                bool isTunTarget = !addr.Loopback && !IsPrivateOrLan(dstIp) && ShouldBypassInterface(addr.IfIdx);

                                if (isLocalProxyTarget || isTunTarget)
                                {
                                    _nat[srcPort] = new NatEntry
                                    {
                                        ConnId = Interlocked.Increment(ref _connSeq),
                                        OrigSrcIp = srcIp,
                                        OrigSrcPort = srcPort,
                                        OrigDstIp = dstIp,
                                        OrigDstPort = dstPort,
                                        OrigIfIdx = addr.IfIdx,
                                        OrigSubIfIdx = addr.SubIfIdx,
                                        OrigLoopback = addr.Loopback,
                                        IsLocalProxy = isLocalProxyTarget,
                                        ExePath = exePath,
                                    };
                                    RedirectTcpToProxy(p, len, ihl, ref addr);
                                    continue;
                                }
                            }
                        }
                    }
                }
                else if (proto == 17 && addr.Outbound && !addr.Loopback) // UDP
                {
                    if (!_udpPortPid.TryGetValue(srcPort, out uint pid))
                    {
                        pid = SystemDiscovery.LookupUdpPortPid(srcPort);
                        if (pid != 0) _udpPortPid[srcPort] = pid;
                    }
                    if (pid != 0)
                    {
                        var (exePath, bypassed) = CheckPid(pid);
                        if (bypassed && !_udpSessions.ContainsKey(srcPort))
                        {
                            uint livePid = SystemDiscovery.LookupUdpPortPid(srcPort);
                            if (livePid != 0 && livePid != pid)
                            {
                                pid = livePid;
                                _udpPortPid[srcPort] = pid;
                                (exePath, bypassed) = CheckPid(pid);
                            }
                        }
                        if (bypassed && ShouldBypassInterface(addr.IfIdx))
                        {
                            bool isDns = dstPort == 53;
                            // DNS: NAT at packet level so the VPN's socket firewall never sees it
                            if (isDns && TryNatDnsQuery(p, len, ihl, 17, srcIp, srcPort, dstIp, dstPort, ref addr, exePath))
                                continue;
                            if (isDns || !IsPrivateOrLan(dstIp))
                            {
                                HandleOutboundUdp(p, len, ihl, srcIp, srcPort, dstIp, dstPort, addr.IfIdx, addr.SubIfIdx, exePath, isDns);
                                continue; // Drop original VPN-routed UDP packet
                            }
                        }
                    }
                }

                WinDivertSend(_hNet, p, len, out _, ref addr);
            }
        }
    }

    private ushort AllocateDnsNatPortLocked()
    {
        int count = DnsNatPortMax - DnsNatPortMin + 1;
        for (int i = 0; i < count; i++)
        {
            int offset = ((_dnsNatCursor - DnsNatPortMin) + i) % count;
            ushort candidate = (ushort)(DnsNatPortMin + offset);
            if (!_dnsNatIn.ContainsKey(candidate))
            {
                _dnsNatCursor = DnsNatPortMin + ((offset + 1) % count);
                return candidate;
            }
        }
        return 0;
    }

    /// <summary>
    /// Rewrites an outbound DNS query (UDP/TCP port 53) from a bypassed app so it leaves through
    /// the physical adapter as a raw IP packet, bypassing any socket-level firewall the VPN
    /// installed (Hotspot Shield's DNS leak protection blocks port 53 from non-VPN sockets).
    /// </summary>
    private unsafe bool TryNatDnsQuery(
        byte* p, uint len, int ihl, byte proto,
        uint srcIp, ushort srcPort, uint dstIp, ushort dstPort,
        ref WINDIVERT_ADDRESS addr, string exePath)
    {
        if (dstPort != 53 || len < (uint)(ihl + 8)) return false;

        uint physIp = IpToUInt32Big(_physicalIp);
        if (physIp == 0 || _physicalIfIndex <= 0) return false;

        // TAP/TUN DNS servers often live on private/CGNAT/fake addresses that are only valid
        // inside the tunnel, so resolve through the physical adapter's DNS instead.
        IPAddress targetAddr = (IsPrivateOrLan(dstIp) || IsFakeIp(dstIp))
            ? _physicalDns
            : UInt32BigToIp(dstIp);
        uint targetIp = IpToUInt32Big(targetAddr);
        if (targetIp == 0) return false;

        DnsNatEntry? entry;
        lock (_dnsNatLock)
        {
            var outMap = proto == 17 ? _dnsNatOutUdp : _dnsNatOutTcp;
            if (!outMap.TryGetValue(srcPort, out entry))
            {
                ushort natPort = AllocateDnsNatPortLocked();
                if (natPort == 0) return false;
                entry = new DnsNatEntry
                {
                    Proto = proto,
                    OrigSrcPort = srcPort,
                    NatSrcPort = natPort,
                };
                outMap[srcPort] = entry;
                _dnsNatIn[natPort] = entry;
            }
            entry.OrigSrcIp = srcIp;
            entry.OrigDstIp = dstIp;
            entry.OrigDstPort = dstPort;
            entry.OrigIfIdx = addr.IfIdx;
            entry.OrigSubIfIdx = addr.SubIfIdx;
            entry.TargetDnsIp = targetIp;
            entry.ExePath = exePath;
            entry.LastActiveTicks = Environment.TickCount64;
        }

        WriteUInt32Big(p + 12, physIp);
        WriteUInt32Big(p + 16, targetIp);
        WriteUInt16Big(p + ihl, entry.NatSrcPort);
        WriteUInt16Big(p + ihl + 2, 53);
        addr.Outbound = true;
        addr.Loopback = false;
        addr.IfIdx = (uint)_physicalIfIndex;
        addr.SubIfIdx = 0;
        WinDivertHelperCalcChecksums(p, len, ref addr, 0);
        WinDivertSend(_hNet, p, len, out _, ref addr);
        RecordBytes(exePath, (int)Math.Max(0, len - (uint)ihl), false);
        return true;
    }

    /// <summary>Rewrites an inbound DNS reply so it appears to come from the server the app queried, on the VPN interface.</summary>
    private unsafe bool TryHandleDnsNatReply(
        byte* p, uint len, int ihl, byte proto,
        ushort srcPort, uint dstIp, ushort dstPort,
        ref WINDIVERT_ADDRESS addr)
    {
        if (srcPort != 53) return false;

        DnsNatEntry? entry;
        lock (_dnsNatLock)
        {
            if (!_dnsNatIn.TryGetValue(dstPort, out entry) || entry.Proto != proto) return false;
            if (dstIp != IpToUInt32Big(_physicalIp)) return false;
            entry.LastActiveTicks = Environment.TickCount64;
        }

        WriteUInt32Big(p + 12, entry.OrigDstIp);
        WriteUInt16Big(p + ihl, entry.OrigDstPort);
        WriteUInt32Big(p + 16, entry.OrigSrcIp);
        WriteUInt16Big(p + ihl + 2, entry.OrigSrcPort);
        addr.Outbound = false;
        addr.Loopback = false;
        addr.IfIdx = entry.OrigIfIdx;
        addr.SubIfIdx = entry.OrigSubIfIdx;
        WinDivertHelperCalcChecksums(p, len, ref addr, 0);
        WinDivertSend(_hNet, p, len, out _, ref addr);
        RecordBytes(entry.ExePath, (int)Math.Max(0, len - (uint)ihl), false);
        return true;
    }

    private void CleanupDnsNat()
    {
        long now = Environment.TickCount64;
        lock (_dnsNatLock)
        {
            List<ushort>? dead = null;
            foreach (var kv in _dnsNatIn)
            {
                if (now - kv.Value.LastActiveTicks > 120000)
                    (dead ??= new List<ushort>()).Add(kv.Key);
            }
            if (dead == null) return;
            foreach (ushort natPort in dead)
            {
                if (!_dnsNatIn.TryGetValue(natPort, out var e)) continue;
                _dnsNatIn.Remove(natPort);
                var outMap = e.Proto == 17 ? _dnsNatOutUdp : _dnsNatOutTcp;
                if (outMap.TryGetValue(e.OrigSrcPort, out var cur) && ReferenceEquals(cur, e))
                    outMap.Remove(e.OrigSrcPort);
            }
        }
    }

    private unsafe void Ipv6Loop(CancellationToken ct)
    {
        var buf = new byte[4096];
        fixed (byte* p = buf)
        {
            while (!ct.IsCancellationRequested && _hIpv6 != IntPtr.Zero)
            {
                if (!WinDivertRecv(_hIpv6, p, (uint)buf.Length, out uint len, out var addr)) break;
                if (len >= 44)
                {
                    byte nextHdr = p[6];
                    if ((nextHdr == 6 || nextHdr == 17) && addr.IfIdx != (uint)_physicalIfIndex)
                    {
                        ushort srcPort = ReadUInt16Big(p + 40);
                        uint pid = 0;
                        bool found = nextHdr == 6
                            ? _tcpPortPid.TryGetValue(srcPort, out pid)
                            : _udpPortPid.TryGetValue(srcPort, out pid);

                        if (found && CheckPid(pid).Bypassed)
                        {
                            // Drop IPv6 packet routed via VPN so app immediately falls back to direct IPv4
                            continue;
                        }
                    }
                }
                WinDivertSend(_hIpv6, p, len, out _, ref addr);
            }
        }
    }

    private unsafe void RedirectTcpToProxy(byte* p, uint len, int ihl, ref WINDIVERT_ADDRESS addr)
    {
        WriteUInt32Big(p + 12, 0x7F000001);
        WriteUInt32Big(p + 16, 0x7F000001);
        WriteUInt16Big(p + ihl + 2, _proxyPort);
        addr.Outbound = true;
        addr.Loopback = true;
        addr.IfIdx = 1;
        addr.SubIfIdx = 0;
        WinDivertHelperCalcChecksums(p, len, ref addr, 0);
        WinDivertSend(_hNet, p, len, out _, ref addr);
    }

    private unsafe void HandleOutboundUdp(
        byte* p, uint len, int ihl,
        uint srcIp, ushort srcPort, uint dstIp, ushort dstPort,
        uint ifIdx, uint subIfIdx, string exePath, bool isDns)
    {
        int payloadOffset = ihl + 8;
        int payloadLen = (int)len - payloadOffset;
        if (payloadLen <= 0) return;

        var payload = new byte[payloadLen];
        Marshal.Copy((IntPtr)(p + payloadOffset), payload, 0, payloadLen);

        var session = _udpSessions.GetOrAdd(srcPort, sp =>
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            BindSocketToPhysical(sock);
            var s = new UdpSession
            {
                OrigSrcPort = sp,
                OrigSrcIp = srcIp,
                OrigIfIdx = ifIdx,
                OrigSubIfIdx = subIfIdx,
                RelaySocket = sock,
                LastActiveTicks = Environment.TickCount64,
                ExePath = exePath,
            };
            _ = Task.Run(() => UdpRecvLoop(s));
            return s;
        });

        session.LastActiveTicks = Environment.TickCount64;
        IPAddress targetIp = UInt32BigToIp(dstIp);
        if (isDns && (IsPrivateOrLan(dstIp) || IsFakeIp(dstIp)))
        {
            targetIp = _physicalDns;
            session.DnsSpoofMap[new IPEndPoint(targetIp, 53)] = dstIp;
        }

        try
        {
            session.RelaySocket.SendTo(payload, new IPEndPoint(targetIp, dstPort));
            RecordBytes(exePath, payloadLen, isNewConn: false);
        }
        catch { }
    }

    private unsafe void UdpRecvLoop(UdpSession session)
    {
        var recvBuf = new byte[65507];
        var pktBuf = new byte[65535];
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);

        while (!session.Cts.IsCancellationRequested && _running && _hNet != IntPtr.Zero)
        {
            int n;
            try
            {
                n = session.RelaySocket.ReceiveFrom(recvBuf, ref remoteEp);
                if (n <= 0) break;
            }
            catch { break; }

            session.LastActiveTicks = Environment.TickCount64;
            var rep = (IPEndPoint)remoteEp;
            uint replySrcIp = IpToUInt32Big(rep.Address);
            if (rep.Port == 53 && session.DnsSpoofMap.TryGetValue(rep, out uint spoofIp))
            {
                replySrcIp = spoofIp;
            }

            RecordBytes(session.ExePath, n, isNewConn: false);

            int totalLen = 20 + 8 + n;
            if (totalLen > pktBuf.Length) continue;

            Array.Clear(pktBuf, 0, 28);
            pktBuf[0] = 0x45; // IPv4, IHL=5
            pktBuf[2] = (byte)(totalLen >> 8);
            pktBuf[3] = (byte)totalLen;
            pktBuf[8] = 64; // TTL
            pktBuf[9] = 17; // UDP
            // Src IP
            pktBuf[12] = (byte)(replySrcIp >> 24);
            pktBuf[13] = (byte)(replySrcIp >> 16);
            pktBuf[14] = (byte)(replySrcIp >> 8);
            pktBuf[15] = (byte)replySrcIp;
            // Dst IP
            pktBuf[16] = (byte)(session.OrigSrcIp >> 24);
            pktBuf[17] = (byte)(session.OrigSrcIp >> 16);
            pktBuf[18] = (byte)(session.OrigSrcIp >> 8);
            pktBuf[19] = (byte)session.OrigSrcIp;
            // UDP header
            pktBuf[20] = (byte)(rep.Port >> 8);
            pktBuf[21] = (byte)rep.Port;
            pktBuf[22] = (byte)(session.OrigSrcPort >> 8);
            pktBuf[23] = (byte)session.OrigSrcPort;
            int udpLen = 8 + n;
            pktBuf[24] = (byte)(udpLen >> 8);
            pktBuf[25] = (byte)udpLen;

            Buffer.BlockCopy(recvBuf, 0, pktBuf, 28, n);

            var addr = new WINDIVERT_ADDRESS
            {
                Outbound = false,
                Loopback = false,
                IfIdx = session.OrigIfIdx,
                SubIfIdx = session.OrigSubIfIdx,
            };

            fixed (byte* p = pktBuf)
            {
                WinDivertHelperCalcChecksums(p, (uint)totalLen, ref addr, 0);
                WinDivertSend(_hNet, p, (uint)totalLen, out _, ref addr);
            }
        }
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleTcpClient(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch { if (ct.IsCancellationRequested) break; }
        }
    }

    private void BindSocketToPhysical(Socket sock)
    {
        uint ifIdxNet = (uint)IPAddress.HostToNetworkOrder(_physicalIfIndex);
        sock.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31 /* IP_UNICAST_IF */, BitConverter.GetBytes(ifIdxNet));
        sock.Bind(new IPEndPoint(_physicalIp, 0));
    }

    private async Task HandleTcpClient(TcpClient client, CancellationToken ct)
    {
        ushort clientPort = 0;
        long connId = 0;
        string exePath = "";
        AppTrafficStat? stat = null;
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var ep = (IPEndPoint)client.Client.RemoteEndPoint!;
                clientPort = (ushort)ep.Port;
                if (!_nat.TryGetValue(clientPort, out var entry)) return;
                entry.Client = client;
                connId = entry.ConnId;
                exePath = entry.ExePath;

                stat = _appStats.GetOrAdd(exePath, _ => new AppTrafficStat());
                Interlocked.Increment(ref stat.Connections);
                Interlocked.Increment(ref stat.Active);
                Interlocked.Increment(ref _totalConnectionsBypassed);

                using var clientStream = client.GetStream();
                using var remote = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                remote.NoDelay = true;
                BindSocketToPhysical(remote);

                byte[]? initialForward = null;
                if (entry.IsLocalProxy)
                {
                    var (ok, targetHost, targetPort, leftover) = await NegotiateLocalProxy(clientStream, ct);
                    if (!ok || string.IsNullOrEmpty(targetHost) || targetPort <= 0) return;
                    initialForward = leftover;
                    var ips = await ResolveDirectAsync(targetHost);
                    if (ips.Length == 0) return;
                    await remote.ConnectAsync(new IPEndPoint(ips[0], targetPort), ct);
                }
                else
                {
                    var dstIp = UInt32BigToIp(entry.OrigDstIp);
                    await remote.ConnectAsync(new IPEndPoint(dstIp, entry.OrigDstPort), ct);
                }

                using var remoteStream = new NetworkStream(remote, false);
                if (initialForward is { Length: > 0 })
                {
                    await remoteStream.WriteAsync(initialForward, ct);
                    RecordBytes(exePath, initialForward.Length, false);
                }

                var t1 = PumpAsync(clientStream, remoteStream, exePath, ct);
                var t2 = PumpAsync(remoteStream, clientStream, exePath, ct);

                await Task.WhenAll(
                    t1.ContinueWith(_ => { try { remote.Shutdown(SocketShutdown.Send); } catch { } }),
                    t2.ContinueWith(_ => { try { client.Client.Shutdown(SocketShutdown.Send); } catch { } })
                );
            }
        }
        catch { }
        finally
        {
            if (stat != null) Interlocked.Decrement(ref stat.Active);
            if (clientPort != 0 && connId != 0)
            {
                _ = Task.Delay(2000).ContinueWith(_ =>
                {
                    if (_nat.TryGetValue(clientPort, out var cur) && cur.ConnId == connId)
                        _nat.TryRemove(clientPort, out NatEntry? _);
                });
            }
        }
    }

    private async Task PumpAsync(Stream src, Stream dst, string exePath, CancellationToken ct)
    {
        var buf = new byte[32768];
        while (true)
        {
            int n = await src.ReadAsync(buf, ct);
            if (n <= 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            RecordBytes(exePath, n, false);
        }
    }

    private void RecordBytes(string exePath, int bytes, bool isNewConn)
    {
        Interlocked.Add(ref _totalBytesBypassed, bytes);
        if (!string.IsNullOrEmpty(exePath))
        {
            var st = _appStats.GetOrAdd(exePath, _ => new AppTrafficStat());
            Interlocked.Add(ref st.Bytes, bytes);
            if (isNewConn) Interlocked.Increment(ref st.Connections);
        }
    }

    private async Task<IPAddress[]> ResolveDirectAsync(string host)
    {
        if (IPAddress.TryParse(host, out var literal)) return new[] { literal };
        var addrs = await Dns.GetHostAddressesAsync(host);
        return addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
    }

    private static async Task<(bool Ok, string Host, int Port, byte[]? Leftover)> NegotiateLocalProxy(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        int n = await stream.ReadAsync(buf, ct);
        if (n <= 0) return (false, "", 0, null);

        // SOCKS5
        if (buf[0] == 0x05)
        {
            await stream.WriteAsync(new byte[] { 0x05, 0x00 }, ct);
            int r = await stream.ReadAsync(buf, ct);
            if (r < 7 || buf[1] != 0x01) return (false, "", 0, null);
            byte atyp = buf[3];
            string host = "";
            int portOffset = 0;
            if (atyp == 1 && r >= 10)
            {
                host = $"{buf[4]}.{buf[5]}.{buf[6]}.{buf[7]}";
                portOffset = 8;
            }
            else if (atyp == 3 && r >= 7 + buf[4])
            {
                int dlen = buf[4];
                host = Encoding.ASCII.GetString(buf, 5, dlen);
                portOffset = 5 + dlen;
            }
            else return (false, "", 0, null);

            int port = (buf[portOffset] << 8) | buf[portOffset + 1];
            await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
            return (true, host, port, null);
        }

        // HTTP Proxy (CONNECT or GET http://...)
        string text = Encoding.ASCII.GetString(buf, 0, n);
        int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headerEnd < 0) return (false, "", 0, null);

        string headerBlock = text[..headerEnd];
        string[] lines = headerBlock.Split("\r\n");
        if (lines.Length == 0) return (false, "", 0, null);
        string[] parts = lines[0].Split(' ');
        if (parts.Length < 3) return (false, "", 0, null);

        if (parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            var hp = parts[1].Split(':');
            if (hp.Length != 2 || !int.TryParse(hp[1], out int port)) return (false, "", 0, null);
            byte[] okResp = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
            await stream.WriteAsync(okResp, ct);
            int bodyStart = headerEnd + 4;
            byte[]? extra = n > bodyStart ? buf[bodyStart..n] : null;
            return (true, hp[0], port, extra);
        }

        // Plain HTTP proxy request: GET http://example.com/path HTTP/1.1
        if (Uri.TryCreate(parts[1], UriKind.Absolute, out var uri))
        {
            string rewrittenFirst = $"{parts[0]} {uri.PathAndQuery} {parts[2]}";
            var sb = new StringBuilder();
            sb.Append(rewrittenFirst).Append("\r\n");
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append(lines[i]).Append("\r\n");
            }
            sb.Append("\r\n");
            byte[] reqHead = Encoding.ASCII.GetBytes(sb.ToString());
            int bodyStart = headerEnd + 4;
            int extraLen = Math.Max(0, n - bodyStart);
            byte[] combined = new byte[reqHead.Length + extraLen];
            Buffer.BlockCopy(reqHead, 0, combined, 0, reqHead.Length);
            if (extraLen > 0) Buffer.BlockCopy(buf, bodyStart, combined, reqHead.Length, extraLen);
            return (true, uri.Host, uri.Port, combined);
        }

        return (false, "", 0, null);
    }

    private async Task CleanupLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(15000, ct);
                long now = Environment.TickCount64;
                foreach (var kv in _udpSessions)
                {
                    if (now - kv.Value.LastActiveTicks > 60000)
                    {
                        if (_udpSessions.TryRemove(kv.Key, out var s)) s.Dispose();
                    }
                }
                CleanupDnsNat();
                if (_pidCache.Count > 1000) _pidCache.Clear();
            }
            catch { break; }
        }
    }

    public void Dispose()
    {
        StopInternal();
        _cts?.Dispose();
    }
}
