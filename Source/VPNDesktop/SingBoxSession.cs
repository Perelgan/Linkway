using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace VPNDesktop;

internal sealed class SingBoxSession(Process process, ProcessJob job, HttpClient api, string configPath, int port) : IAsyncDisposable
{
    public bool Exited => process.HasExited;
    public int Port => port;

    public static async Task<SingBoxSession> StartAsync(HostedConfiguration config, string runtimeDirectory, CancellationToken token)
    {
        string executable = Path.Combine(runtimeDirectory, SingBoxInstallation.ExecutableName);
        if (!SingBoxInstallation.Verified(executable))
            throw new IOException("Фоновый процесс не нашёл проверенное ядро sing-box.");
        var (port, controller) = Mihomo.GetPorts();
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string payload = SingBoxConfig.Build(config, port, controller, secret);
        string path = Path.Combine(runtimeDirectory, "sing-box-" + Guid.NewGuid().ToString("N") + ".json");
        var job = new ProcessJob();
        Process? process = null;
        HttpClient? client = null;
        try
        {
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
            var session = new SingBoxSession(process, job, client, path, port);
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
                                return session;
                            await Task.Delay(200, deadline.Token);
                        }
                        throw new IOException("Windows не подтвердила адаптер sing-box TUN.");
                    }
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
            finally { File.Delete(path); }
            throw;
        }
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
        api.Dispose();
        job.Dispose();
        try { await Mihomo.StopAsync(process); }
        finally { File.Delete(configPath); }
    }
}
