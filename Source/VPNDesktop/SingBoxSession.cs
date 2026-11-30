using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace VPNDesktop;

internal sealed class SingBoxSession(Process process, ProcessJob job, HttpClient api, string configPath, int port) : IAlternativeCore
{
    private readonly CancellationTokenSource groupLifetime = new();
    private Task? groupMonitor;
    private WindowsKillSwitch? localProxyGuard;
    public bool Exited => process.HasExited;
    public int Port => port;
    public CoreKind Kind => CoreKind.SingBox;
    public string Version => AlternativeCoreVersions.RuntimeVersion(CoreKind.SingBox, Path.GetDirectoryName(configPath)!)
        ?? SingBoxInstallation.Version;

    public static async Task<SingBoxSession> StartAsync(HostedConfiguration config, string runtimeDirectory, CancellationToken token)
    {
        string executable = Path.Combine(runtimeDirectory, SingBoxInstallation.ExecutableName);
        if (!SingBoxInstallation.Verified(executable))
            throw new IOException("Фоновый процесс не нашёл проверенное ядро sing-box.");
        var (port, controller) = Mihomo.GetPorts();
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var plan = UnifiedRoutingPlan.Build(port, controller, secret, config.Source.Restore(), config.Node,
            config.Sources.Select(source => source.Restore()), config.Routing, config.BypassLan, config.Network);
        var sets = config.PreparedRuleSets ?? await UnifiedRuleSets.LoadAsync(plan, token);
        string payload = SingBoxConfig.Build(config, port, controller, secret, sets);
        string path = Path.Combine(runtimeDirectory, "sing-box-" + Guid.NewGuid().ToString("N") + ".json");
        var job = new ProcessJob();
        Process? process = null;
        WindowsKillSwitch? localGuard = null;
        HttpClient? client = null;
        try
        {
            if (config.Tun)
                localGuard = WindowsKillSwitch.ProtectLocalPorts([port, controller], [Environment.ProcessPath!, config.ClientExecutable ?? Environment.ProcessPath!]);
            await File.WriteAllTextAsync(path, payload, token);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = runtimeDirectory,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("run");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(path);
            process = Process.Start(start) ?? throw new IOException("Не удалось запустить sing-box.");
            job.Attach(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{controller}/"), Timeout = TimeSpan.FromSeconds(8)
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            var session = new SingBoxSession(process, job, client, path, port) { localProxyGuard = localGuard };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            while (!session.Exited)
            {
                try
                {
                    using var version = await session.GetAsync("version", deadline.Token);
                    using var listener = new TcpClient();
                    await listener.ConnectAsync("127.0.0.1", port, deadline.Token);
                    if (config.Tun)
                    {
                        for (int attempt = 0; attempt < 30; attempt++)
                        {
                            if (System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                                adapter.Name == RoutingConfig.TunDevice &&
                                adapter.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up))
                            {
                                session.StartGroupMonitor(plan);
                                return session;
                            }
                            await Task.Delay(200, deadline.Token);
                        }
                        throw new IOException("Windows не подтвердила адаптер sing-box TUN.");
                    }
                    session.StartGroupMonitor(plan);
                    return session;
                }
                catch (Exception error) when (error is HttpRequestException or SocketException)
                {
                    await Task.Delay(120, deadline.Token);
                }
            }
            throw new IOException("sing-box отклонил настройки этого сервера или профиля.");
        }
        catch
        {
            client?.Dispose();
            job.Dispose();
            try
            {
                if (process is not null)
                    await Mihomo.StopAsync(process);
            }
            finally { localGuard?.Dispose(); File.Delete(path); }
            throw;
        }
    }

    private void StartGroupMonitor(UnifiedRoutingPlan plan)
    {
        var groups = plan.Groups.Where(group => group.Strategy == "fallback").ToArray();
        if (groups.Length > 0 && groupMonitor is null)
            groupMonitor = MonitorGroupsAsync(groups, groupLifetime.Token);
    }

    private async Task MonitorGroupsAsync(UnifiedRoutingGroup[] groups, CancellationToken token)
    {
        var next = new Dictionary<string, DateTimeOffset>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                foreach (var group in groups)
                {
                    if (next.GetValueOrDefault(group.Tag) > DateTimeOffset.UtcNow)
                        continue;
                    next[group.Tag] = DateTimeOffset.UtcNow.AddSeconds(Math.Max(10, group.Interval));
                    string url = Uri.EscapeDataString(group.TestUrl ?? "https://www.gstatic.com/generate_204");
                    foreach (string member in group.Members)
                    {
                        try
                        {
                            using var result = await GetAsync($"proxies/{Uri.EscapeDataString(member)}/delay?url={url}&timeout=3000", token);
                            if (!result.RootElement.TryGetProperty("delay", out var delay) || delay.GetInt32() <= 0)
                                continue;
                            using var response = await api.PutAsJsonAsync("proxies/" + Uri.EscapeDataString(group.Tag), new { name = member }, token);
                            response.EnsureSuccessStatusCode();
                            break;
                        }
                        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException && !token.IsCancellationRequested) { }
                    }
                }
                await Task.Delay(1000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async Task<(long Download, long Upload, ActiveConnection[] Connections)> GetTrafficAsync(CancellationToken token)
    {
        using var snapshot = await GetAsync("connections", token);
        return Mihomo.ReadTrafficSnapshot(snapshot.RootElement, null);
    }

    public async Task<int?> CheckMainRouteAsync(CancellationToken token)
    {
        try
        {
            string address = Uri.EscapeDataString("https://www.gstatic.com/generate_204");
            using var result = await GetAsync($"proxies/{SingBoxConfig.Main}/delay?url={address}&timeout=6500", token);
            return result.RootElement.TryGetProperty("delay", out var delay) && delay.TryGetInt32(out int value) ? value : null;
        }
        catch (HttpRequestException) { return null; }
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken token)
    {
        using var result = await api.GetAsync(path, token);
        result.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await result.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    public async ValueTask DisposeAsync()
    {
        groupLifetime.Cancel();
        try
        {
            if (groupMonitor is not null)
                await groupMonitor;
        }
        finally
        {
            groupLifetime.Dispose();
            api.Dispose();
            job.Dispose();
            try { await Mihomo.StopAsync(process); }
            finally { localProxyGuard?.Dispose(); File.Delete(configPath); }
        }
    }
}
