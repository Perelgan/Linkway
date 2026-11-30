using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace VPNDesktop;

internal sealed class XraySession(Process process, ProcessJob job, HttpClient metrics, HttpClient browser, string path, int port) : IAlternativeCore
{
    private WindowsKillSwitch? localProxyGuard;
    public bool Exited => process.HasExited;
    public int Port => port;
    public CoreKind Kind => CoreKind.Xray;
    public string Version => AlternativeCoreVersions.RuntimeVersion(CoreKind.Xray, Path.GetDirectoryName(path)!)
        ?? XrayInstallation.Version;

    public static async Task<XraySession> StartAsync(HostedConfiguration config, string runtime, CancellationToken token)
    {
        if (!XrayInstallation.Verified(runtime))
            throw new IOException("Файлы ядра Xray повреждены или недоступны.");
        var (port, controller) = Mihomo.GetPorts();
        var plan = UnifiedRoutingPlan.Build(port, controller, "", config.Source.Restore(), config.Node,
            config.Sources.Select(source => source.Restore()), config.Routing, config.BypassLan, config.Network);
        var sets = config.PreparedRuleSets ?? await UnifiedRuleSets.LoadAsync(plan, token);
        string payload = XrayConfig.Build(config, port, controller, sets);
        string path = Path.Combine(runtime, "xray-" + Guid.NewGuid().ToString("N") + ".json");
        var job = new ProcessJob();
        Process? process = null;
        WindowsKillSwitch? localGuard = null;
        HttpClient? metrics = null, browser = null;
        try
        {
            if (config.Tun)
                localGuard = WindowsKillSwitch.ProtectLocalPorts([port, controller], [Environment.ProcessPath!, config.ClientExecutable ?? Environment.ProcessPath!]);
            await File.WriteAllTextAsync(path, payload, token);
            var start = new ProcessStartInfo(Path.Combine(runtime, XrayInstallation.ExecutableName))
            {
                WorkingDirectory = runtime, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in new[] { "run", "-c", path })
                start.ArgumentList.Add(argument);
            start.Environment["XRAY_LOCATION_ASSET"] = runtime;
            process = Process.Start(start) ?? throw new IOException("Не удалось запустить Xray.");
            job.Attach(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            metrics = new(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{controller}/"), Timeout = TimeSpan.FromSeconds(4)
            };
            browser = new(new HttpClientHandler { Proxy = config.LocalProxy.Proxy(port), UseProxy = true })
                { Timeout = TimeSpan.FromSeconds(7) };
            var result = new XraySession(process, job, metrics, browser, path, port) { localProxyGuard = localGuard };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(18));
            while (!result.Exited)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    using var response = await metrics.GetAsync("debug/vars", deadline.Token);
                    response.EnsureSuccessStatusCode();
                    using var socket = new TcpClient();
                    await socket.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                    if (!config.Tun || NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                        adapter.Name == RoutingConfig.TunDevice && adapter.OperationalStatus == OperationalStatus.Up))
                        return result;
                }
                catch (Exception error) when (error is HttpRequestException or SocketException) { }
                await Task.Delay(150, deadline.Token);
            }
            throw new IOException("Xray отклонил настройки сервера или маршрутизации.");
        }
        catch
        {
            metrics?.Dispose();
            browser?.Dispose();
            job.Dispose();
            try { if (process is not null) await Mihomo.StopAsync(process); }
            finally { localGuard?.Dispose(); File.Delete(path); }
            throw;
        }
    }

    public async Task<(long Download, long Upload, ActiveConnection[] Connections)> GetTrafficAsync(CancellationToken token)
    {
        using var response = await metrics.GetAsync("debug/vars", token);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        long down = 0, up = 0;
        if (document.RootElement.TryGetProperty("stats", out var stats) && stats.TryGetProperty("inbound", out var inbound))
            foreach (var entry in inbound.EnumerateObject())
                if (entry.Name is "Linkway-HTTP" or "Linkway-TUN")
                {
                    if (entry.Value.TryGetProperty("downlink", out var download))
                        down += download.GetInt64();
                    if (entry.Value.TryGetProperty("uplink", out var upload))
                        up += upload.GetInt64();
                }
        return (down, up, []);
    }

    public async Task<int?> CheckMainRouteAsync(CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await browser.GetAsync("https://www.gstatic.com/generate_204", HttpCompletionOption.ResponseHeadersRead, token);
            return response.IsSuccessStatusCode ? Math.Max(1, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds) : null;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        metrics.Dispose();
        browser.Dispose();
        job.Dispose();
        try { await Mihomo.StopAsync(process); }
        finally { localProxyGuard?.Dispose(); File.Delete(path); }
    }
}
