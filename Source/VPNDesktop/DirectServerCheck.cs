using System.Diagnostics;
using System.IO;

namespace VPNDesktop;

internal static class DirectServerCheck
{
    internal const string Argument = "--linkway-direct-server-check";
    internal const string ExecutableName = "Linkway.ServerCheck.exe";
    internal const int BatchSize = 4;

    internal static void Validate(ServerEndpoint[]? endpoints)
    {
        if (endpoints is null || endpoints.Length is < 1 or > BatchSize || endpoints.Any(endpoint =>
            endpoint is null || !endpoint.Tcp || string.IsNullOrWhiteSpace(endpoint.Host) ||
            ServerEndpoint.Create(endpoint.Host, endpoint.Port.ToString(), "tcp") is null))
            throw new IOException("Некорректный запрос проверки серверов.");
    }

    // This short-lived child only reads one batch from its parent's private stdin pipe.
    // It has no network listener, TUN, system proxy or UI. A job kills it if the host exits.
    internal static async Task RunWorkerAsync(Stream input, Stream output, CancellationToken token)
    {
        var endpoints = await HostProtocol.ReadAsync<ServerEndpoint[]>(input, token);
        Validate(endpoints);
        var paths = WindowsDirectProbe.GetPaths();
        var delays = await Task.WhenAll(endpoints.Select(endpoint => WindowsDirectProbe.MeasureAsync(endpoint, paths, token)));
        await HostProtocol.WriteAsync(output, delays, token);
    }

    internal static async Task<int?[]> MeasureAsync(string runtime, ServerEndpoint[] endpoints,
        Func<string, IDisposable?> permit, CancellationToken token)
    {
        Validate(endpoints);
        token.ThrowIfCancellationRequested();
        string executable = Path.Combine(runtime, ExecutableName);
        using var permission = permit(executable);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var job = new ProcessJob();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = runtime, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Argument);
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить DIRECT-проверку серверов.");
        try
        {
            job.Attach(process);
            process.BeginErrorReadLine();
            await HostProtocol.WriteAsync(process.StandardInput.BaseStream, endpoints, deadline.Token);
            await process.StandardInput.BaseStream.FlushAsync(deadline.Token);
            process.StandardInput.Close();
            var delays = await HostProtocol.ReadAsync<int?[]>(process.StandardOutput.BaseStream, deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0 || delays.Length != endpoints.Length)
                throw new IOException("Не удалось завершить DIRECT-проверку серверов.");
            return delays;
        }
        finally
        {
            // End the child before revoking the temporary application permission, even on cancellation.
            job.Dispose();
            await Mihomo.StopAsync(process);
        }
    }
}
