using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DirectPassEngine;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ConfigPayload
    {
        public bool Enabled { get; set; }
        public int PhysicalIfIndex { get; set; }
        public string PhysicalIp { get; set; } = "";
        public string? PhysicalDns { get; set; }
        public string VpnMode { get; set; } = "auto";
        public int? SelectedVpnIfIndex { get; set; }
        public List<int> ProxyPorts { get; set; } = new();
        public List<string> BypassedExes { get; set; } = new();
        public uint? UiPid { get; set; }
    }

    public static async Task Main(string[] args)
    {
        int port = 41990;
        int parentPid = 0;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int p)) port = p;
            if (args[i] == "--parent-pid" && i + 1 < args.Length && int.TryParse(args[i + 1], out int pp)) parentPid = pp;
        }

        using var engine = new BypassEngine();
        using var cts = new CancellationTokenSource();

        if (parentPid > 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var parent = Process.GetProcessById(parentPid);
                    await parent.WaitForExitAsync(cts.Token);
                }
                catch { }
                cts.Cancel();
            });
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Console.WriteLine($"READY http://127.0.0.1:{port}/");

        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                var getTask = listener.GetContextAsync();
                var completed = await Task.WhenAny(getTask, Task.Delay(-1, cts.Token));
                if (completed != getTask) break;
                ctx = await getTask;
            }
            catch { break; }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleRequest(ctx, engine, cts);
                }
                catch (Exception ex)
                {
                    try { await WriteJson(ctx.Response, 500, new { ok = false, error = ex.Message }); } catch { }
                }
            });
        }

        engine.Dispose();
    }

    private static async Task HandleRequest(HttpListenerContext ctx, BypassEngine engine, CancellationTokenSource cts)
    {
        string path = ctx.Request.Url?.AbsolutePath ?? "/";
        string method = ctx.Request.HttpMethod;

        if (path == "/health")
        {
            await WriteJson(ctx.Response, 200, new { ok = true, pid = Environment.ProcessId });
            return;
        }

        if (path == "/networks")
        {
            var (physicals, vpns) = SystemDiscovery.DiscoverNetworks();
            await WriteJson(ctx.Response, 200, new { ok = true, physicals, vpns });
            return;
        }

        if (path == "/apps")
        {
            string? includeSys = ctx.Request.QueryString["system"];
            string? savedParam = ctx.Request.QueryString["saved"];
            var saved = string.IsNullOrEmpty(savedParam)
                ? Array.Empty<string>()
                : savedParam.Split('|', StringSplitOptions.RemoveEmptyEntries);
            bool sys = includeSys == "1" || includeSys == "true";
            var apps = SystemDiscovery.DiscoverApps(saved, sys);
            await WriteJson(ctx.Response, 200, new { ok = true, apps });
            return;
        }

        if (path == "/stats")
        {
            await WriteJson(ctx.Response, 200, new { ok = true, stats = engine.GetStats() });
            return;
        }

        if (path == "/config" && method == "POST")
        {
            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            string body = await sr.ReadToEndAsync();
            var cfg = JsonSerializer.Deserialize<ConfigPayload>(body, JsonOpts) ?? new ConfigPayload();
            if (cfg.UiPid.HasValue) engine.SetUiPid(cfg.UiPid.Value);
            engine.UpdateConfig(
                cfg.Enabled,
                cfg.PhysicalIfIndex,
                cfg.PhysicalIp,
                cfg.PhysicalDns,
                cfg.VpnMode,
                cfg.SelectedVpnIfIndex,
                cfg.ProxyPorts,
                cfg.BypassedExes
            );
            await WriteJson(ctx.Response, 200, new { ok = true, stats = engine.GetStats() });
            return;
        }

        if (path == "/test-ip")
        {
            int.TryParse(ctx.Request.QueryString["ifIdx"], out int physIf);
            string physIpStr = ctx.Request.QueryString["ip"] ?? "";
            string physDnsStr = ctx.Request.QueryString["dns"] ?? "";
            IPAddress? physDns = IPAddress.TryParse(physDnsStr, out var parsedDns) && SystemDiscovery.IsUsablePhysicalDns(parsedDns)
                ? parsedDns
                : null;
            var vpnTask = PublicIpResolver.FetchPublicIpAsync(null, null, null);
            var directTask = (physIf > 0 && IPAddress.TryParse(physIpStr, out var pip))
                ? PublicIpResolver.FetchPublicIpAsync(physIf, pip, physDns)
                : Task.FromResult<(string Ip, string? Error)>(("N/A", "No physical interface"));
            await Task.WhenAll(vpnTask, directTask);
            var v = await vpnTask;
            var d = await directTask;
            await WriteJson(ctx.Response, 200, new
            {
                ok = true,
                vpn = new { ip = v.Ip, error = v.Error },
                direct = new { ip = d.Ip, error = d.Error }
            });
            return;
        }

        if (path == "/shutdown" && method == "POST")
        {
            await WriteJson(ctx.Response, 200, new { ok = true });
            cts.Cancel();
            return;
        }

        await WriteJson(ctx.Response, 404, new { ok = false, error = "Not found" });
    }

    private static async Task WriteJson(HttpListenerResponse resp, int status, object data)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, JsonOpts));
        resp.StatusCode = status;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.OutputStream.Close();
    }
}
