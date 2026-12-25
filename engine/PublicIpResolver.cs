using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace DirectPassEngine;

internal sealed record IpEndpoint(
    string Host,
    string Path,
    int Port = 80,
    bool UseTls = false,
    IPAddress? IpLiteral = null,
    bool IsTrace = false
);

internal static class PublicIpResolver
{
    private const int PerEndpointTimeoutMs = 2500;
    private const int TotalTimeoutMs = 9000;
    private const int DnsTimeoutMs = 600;

    internal static readonly IReadOnlyList<IpEndpoint> DefaultEndpoints =
    [
        new IpEndpoint("1.1.1.1", "/cdn-cgi/trace", 443, UseTls: true, IpLiteral: IPAddress.Parse("1.1.1.1"), IsTrace: true),
        new IpEndpoint("1.1.1.1", "/cdn-cgi/trace", 80, UseTls: false, IpLiteral: IPAddress.Parse("1.1.1.1"), IsTrace: true),
        new IpEndpoint("1.0.0.1", "/cdn-cgi/trace", 443, UseTls: true, IpLiteral: IPAddress.Parse("1.0.0.1"), IsTrace: true),
        new IpEndpoint("api.ipify.org", "/", 80),
        new IpEndpoint("icanhazip.com", "/", 80),
        new IpEndpoint("ifconfig.io", "/ip", 80),
        new IpEndpoint("checkip.amazonaws.com", "/", 80),
    ];

    public static Task<(string Ip, string? Error)> FetchPublicIpAsync(
        int? bindIfIdx,
        IPAddress? bindIp,
        IPAddress? preferredDns = null)
    {
        return FetchFromEndpointsAsync(DefaultEndpoints, bindIfIdx, bindIp, preferredDns, CancellationToken.None);
    }

    internal static async Task<(string Ip, string? Error)> FetchFromEndpointsAsync(
        IReadOnlyList<IpEndpoint> endpoints,
        int? bindIfIdx,
        IPAddress? bindIp,
        IPAddress? preferredDns,
        CancellationToken outerCt)
    {
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        totalCts.CancelAfter(TotalTimeoutMs);

        string lastError = "No IP endpoint configured";
        foreach (var ep in endpoints)
        {
            if (totalCts.IsCancellationRequested)
            {
                lastError = "Timed out";
                break;
            }

            using var epCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
            epCts.CancelAfter(PerEndpointTimeoutMs);

            try
            {
                string? ip = await QueryEndpointAsync(ep, bindIfIdx, bindIp, preferredDns, epCts.Token);
                if (!string.IsNullOrEmpty(ip))
                    return (ip, null);
                lastError = $"Invalid response from {ep.Host}";
            }
            catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
            {
                lastError = $"Timeout contacting {ep.Host}";
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        return ("", lastError);
    }

    private static async Task<string?> QueryEndpointAsync(
        IpEndpoint ep,
        int? bindIfIdx,
        IPAddress? bindIp,
        IPAddress? preferredDns,
        CancellationToken ct)
    {
        IPAddress? targetIp = ep.IpLiteral;
        if (targetIp == null)
        {
            if (bindIfIdx.HasValue && bindIp != null)
            {
                targetIp = await ResolveDirectIpv4Async(ep.Host, bindIfIdx.Value, bindIp, preferredDns, ct);
            }
            if (targetIp == null)
            {
                var addrs = await Dns.GetHostAddressesAsync(ep.Host, ct);
                targetIp = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            if (targetIp == null)
                throw new SocketException((int)SocketError.HostNotFound);
        }

        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (bindIfIdx.HasValue && bindIp != null)
            BindSocketToInterface(sock, bindIfIdx.Value, bindIp);

        await sock.ConnectAsync(new IPEndPoint(targetIp, ep.Port), ct);

        using Stream netStream = new NetworkStream(sock, ownsSocket: false);
        Stream io = netStream;
        SslStream? ssl = null;
        try
        {
            if (ep.UseTls)
            {
                ssl = new SslStream(netStream, leaveInnerStreamOpen: true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = ep.Host,
                }, ct);
                io = ssl;
            }

            string reqText =
                $"GET {ep.Path} HTTP/1.1\r\n" +
                $"Host: {ep.Host}\r\n" +
                "User-Agent: curl/8.0\r\n" +
                "Accept: text/plain\r\n" +
                "Connection: close\r\n\r\n";
            byte[] req = Encoding.ASCII.GetBytes(reqText);
            await io.WriteAsync(req, ct);
            await io.FlushAsync(ct);

            using var ms = new MemoryStream();
            var buf = new byte[4096];
            while (ms.Length < 65536)
            {
                int n = await io.ReadAsync(buf, ct);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
            }

            string raw = Encoding.UTF8.GetString(ms.ToArray());
            return TryExtractPublicIpv4(raw, ep.IsTrace, out string ip) ? ip : null;
        }
        finally
        {
            if (ssl != null) await ssl.DisposeAsync();
        }
    }

    private static void BindSocketToInterface(Socket sock, int ifIdx, IPAddress bindIp)
    {
        uint ifNet = (uint)IPAddress.HostToNetworkOrder(ifIdx);
        sock.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31 /* IP_UNICAST_IF */, BitConverter.GetBytes(ifNet));
        sock.Bind(new IPEndPoint(bindIp, 0));
    }

    internal static async Task<IPAddress?> ResolveDirectIpv4Async(
        string host,
        int bindIfIdx,
        IPAddress bindIp,
        IPAddress? preferredDns,
        CancellationToken ct)
    {
        var servers = new List<IPAddress>();
        if (SystemDiscovery.IsUsablePhysicalDns(preferredDns))
            servers.Add(preferredDns!);
        foreach (var fallback in new[] { IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8") })
        {
            if (!servers.Contains(fallback))
                servers.Add(fallback);
        }

        foreach (var dnsServer in servers)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                ushort txId = (ushort)Random.Shared.Next(1, 65535);
                byte[] query = BuildDnsQueryPacket(host, txId);

                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                BindSocketToInterface(sock, bindIfIdx, bindIp);

                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(DnsTimeoutMs);

                var target = new IPEndPoint(dnsServer, 53);
                await sock.SendToAsync(query, SocketFlags.None, target, dnsCts.Token);

                var recvBuf = new byte[1500];
                var res = await sock.ReceiveFromAsync(recvBuf, SocketFlags.None, target, dnsCts.Token);
                var addrs = ParseDnsARecordResponse(recvBuf, res.ReceivedBytes, txId);
                var first = addrs.FirstOrDefault(IsPublicIpv4);
                if (first != null)
                    return first;
            }
            catch
            {
                // Try next DNS server
            }
        }

        return null;
    }

    internal static byte[] BuildDnsQueryPacket(string host, ushort txId)
    {
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(txId >> 8));
        ms.WriteByte((byte)(txId & 0xFF));
        // Flags: standard query, recursion desired (0x0100)
        ms.WriteByte(0x01);
        ms.WriteByte(0x00);
        // QDCOUNT = 1, ANCOUNT = 0, NSCOUNT = 0, ARCOUNT = 0
        ms.WriteByte(0x00); ms.WriteByte(0x01);
        ms.WriteByte(0x00); ms.WriteByte(0x00);
        ms.WriteByte(0x00); ms.WriteByte(0x00);
        ms.WriteByte(0x00); ms.WriteByte(0x00);

        foreach (var label in host.Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            byte[] lb = Encoding.ASCII.GetBytes(label);
            if (lb.Length > 63) throw new ArgumentException($"DNS label too long: {label}", nameof(host));
            ms.WriteByte((byte)lb.Length);
            ms.Write(lb, 0, lb.Length);
        }
        ms.WriteByte(0x00); // root terminator
        // QTYPE = A (1), QCLASS = IN (1)
        ms.WriteByte(0x00); ms.WriteByte(0x01);
        ms.WriteByte(0x00); ms.WriteByte(0x01);
        return ms.ToArray();
    }

    internal static List<IPAddress> ParseDnsARecordResponse(byte[] buf, int len, ushort expectedTxId)
    {
        var results = new List<IPAddress>();
        if (len < 12) return results;

        ushort txId = (ushort)((buf[0] << 8) | buf[1]);
        if (txId != expectedTxId) return results;

        byte flags0 = buf[2];
        byte flags1 = buf[3];
        bool isResponse = (flags0 & 0x80) != 0;
        int rcode = flags1 & 0x0F;
        if (!isResponse || rcode != 0) return results;

        int qdCount = (buf[4] << 8) | buf[5];
        int anCount = (buf[6] << 8) | buf[7];
        int pos = 12;

        for (int q = 0; q < qdCount; q++)
        {
            if (!SkipDnsName(buf, len, ref pos)) return results;
            if (pos + 4 > len) return results;
            pos += 4;
        }

        for (int a = 0; a < anCount; a++)
        {
            if (!SkipDnsName(buf, len, ref pos)) return results;
            if (pos + 10 > len) return results;
            int type = (buf[pos] << 8) | buf[pos + 1];
            int cls = (buf[pos + 2] << 8) | buf[pos + 3];
            int rdLen = (buf[pos + 8] << 8) | buf[pos + 9];
            pos += 10;
            if (pos + rdLen > len) return results;
            if (type == 1 && cls == 1 && rdLen == 4)
            {
                results.Add(new IPAddress(new ReadOnlySpan<byte>(buf, pos, 4)));
            }
            pos += rdLen;
        }

        return results;
    }

    private static bool SkipDnsName(byte[] buf, int len, ref int pos)
    {
        int jumps = 0;
        while (pos < len)
        {
            byte labelLen = buf[pos];
            if (labelLen == 0)
            {
                pos++;
                return true;
            }
            if ((labelLen & 0xC0) == 0xC0)
            {
                if (pos + 2 > len) return false;
                pos += 2;
                return true;
            }
            if ((labelLen & 0xC0) != 0) return false;
            pos += 1 + labelLen;
            if (++jumps > 128) return false;
        }
        return false;
    }

    internal static bool TryExtractPublicIpv4(string rawHttpResponse, bool isTrace, out string ip)
    {
        ip = "";
        if (string.IsNullOrEmpty(rawHttpResponse)) return false;

        int sepIdx = rawHttpResponse.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        int sepLen = 4;
        if (sepIdx < 0)
        {
            sepIdx = rawHttpResponse.IndexOf("\n\n", StringComparison.Ordinal);
            sepLen = 2;
        }
        if (sepIdx < 0) return false;

        string headerBlock = rawHttpResponse[..sepIdx];
        string body = rawHttpResponse[(sepIdx + sepLen)..];

        string[] headerLines = headerBlock.Split(["\r\n", "\n"], StringSplitOptions.None);
        if (headerLines.Length == 0) return false;

        // Require HTTP 2xx status
        string statusLine = headerLines[0].Trim();
        string[] statusParts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (statusParts.Length < 2 || !statusParts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!int.TryParse(statusParts[1], out int statusCode) || statusCode < 200 || statusCode >= 300)
            return false;

        bool isChunked = headerLines.Any(h =>
            h.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) &&
            h.Contains("chunked", StringComparison.OrdinalIgnoreCase));
        if (isChunked)
            body = DecodeChunkedBody(body);

        if (isTrace)
        {
            foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("ip=", StringComparison.OrdinalIgnoreCase)) continue;
                string cand = line[3..].Trim();
                if (IPAddress.TryParse(cand, out var parsed) && IsPublicIpv4(parsed))
                {
                    ip = parsed.ToString();
                    return true;
                }
            }
            return false;
        }

        foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string cand = rawLine.Trim();
            if (IPAddress.TryParse(cand, out var parsed) && IsPublicIpv4(parsed))
            {
                ip = parsed.ToString();
                return true;
            }
        }
        return false;
    }

    internal static string DecodeChunkedBody(string body)
    {
        var sb = new StringBuilder();
        int pos = 0;
        while (pos < body.Length)
        {
            int lineEnd = body.IndexOf("\r\n", pos, StringComparison.Ordinal);
            int nlLen = 2;
            if (lineEnd < 0)
            {
                lineEnd = body.IndexOf('\n', pos);
                nlLen = 1;
            }
            if (lineEnd < 0) break;

            string sizeLine = body[pos..lineEnd].Split(';', 2)[0].Trim();
            if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, null, out int chunkSize))
                break;
            if (chunkSize == 0) break;

            pos = lineEnd + nlLen;
            if (pos + chunkSize > body.Length)
            {
                sb.Append(body.AsSpan(pos));
                break;
            }
            sb.Append(body.AsSpan(pos, chunkSize));
            pos += chunkSize;
            if (pos + 2 <= body.Length && body[pos] == '\r' && body[pos + 1] == '\n') pos += 2;
            else if (pos + 1 <= body.Length && body[pos] == '\n') pos += 1;
        }
        return sb.ToString();
    }

    internal static bool IsPublicIpv4(IPAddress? ip)
    {
        if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        if (b[0] == 0) return false;                                 // 0.0.0.0/8
        if (b[0] == 10) return false;                                // RFC 1918
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;  // RFC 6598 CGNAT
        if (b[0] == 127) return false;                               // loopback
        if (b[0] == 169 && b[1] == 254) return false;                // link-local
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;   // RFC 1918
        if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) return false; // IETF / TEST-NET-1
        if (b[0] == 192 && b[1] == 168) return false;                // RFC 1918
        if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false; // FakeIP / benchmarking
        if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;  // TEST-NET-2
        if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;   // TEST-NET-3
        if (b[0] >= 224) return false;                               // multicast/broadcast
        return true;
    }
}
