using System.Diagnostics;
using System.IO;
using System.IO.Pipes;

namespace VPNDesktop;

internal sealed class UpdateGuardClient(string pipeName) : IAsyncDisposable
{
    internal const string Executable = "Linkway.UpdateGuard.exe";
    internal const string Argument = "--linkway-update-guard";
    internal static string PipePrefix => HostProtocol.RuntimePrefix.Replace("Linkway.Session.", "Linkway.UpdateGuard.");
    internal static string PresenceName => HostProtocol.PresenceName.Replace("Linkway.Session.", "Linkway.UpdateGuard.");
    private bool released;

    internal static async Task<IAsyncDisposable> ArmAsync(string directory, string corePath, CancellationToken token)
    {
        string pipe = PipePrefix + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(Path.Combine(directory, Executable))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory };
        foreach (string value in new[] { Argument, corePath, pipe }) start.ArgumentList.Add(value);
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить временную защиту обновления.");
        var client = new UpdateGuardClient(pipe);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new IOException("Не удалось включить временную блокировку сети. Прежний VPN сохранён.");
                try { await SendAsync(pipe, "status", deadline.Token); return client; }
                catch (Exception error) when (error is IOException or TimeoutException) { await Task.Delay(100, deadline.Token); }
            }
        }
        catch
        {
            // The original VPN has not stopped yet. A failed arm must not orphan a block.
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            throw;
        }
    }

    internal static async Task SendAsync(string name, string command, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, HostProtocol.PipeFlags);
        await pipe.ConnectAsync(300, token);
        await HostProtocol.WriteAsync(pipe, command, token);
        if (!await HostProtocol.ReadAsync<bool>(pipe, token)) throw new IOException("Временная защита не подтвердила команду.");
    }

    public async ValueTask DisposeAsync()
    {
        if (released) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // The reply may arrive asynchronously. Never block the WPF dispatcher
        // which also owns the continuation completing this exchange.
        await SendAsync(pipeName, "release", deadline.Token);
        released = true;
    }

    internal static bool HasOrphanedGuard()
    {
        foreach (string root in new[] { ProfileStore.DirectoryPath, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            foreach (string directory in Directory.EnumerateDirectories(root, HostProtocol.RuntimePrefix + "*"))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory).AsSpan(HostProtocol.RuntimePrefix.Length), "N", out _) ||
                    (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                string path = Path.Combine(directory, "update-guard.lock");
                if (!File.Exists(path)) continue;
                try { using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); }
                catch (IOException) { return true; }
                catch (UnauthorizedAccessException) { return true; }
            }
        }
        return false;
    }

    internal sealed class Orphaned : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(new IOException("Для снятия оставшейся блокировки используйте «Восстановить сеть» или ярлык восстановления Linkway."));
    }
}

internal static class UpdateGuardServer
{
    internal static bool ValidTarget(string directory, string corePath, string pipe) => HostRuntime.IsSnapshot(directory) &&
        HostRuntime.IsSnapshot(Path.GetDirectoryName(corePath) ?? "") &&
        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 &&
        (File.GetAttributes(corePath) & FileAttributes.ReparsePoint) == 0 &&
        Path.GetFileName(corePath) is "mihomo.exe" or "sing-box.exe" or "xray.exe" &&
        pipe.StartsWith(UpdateGuardClient.PipePrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(pipe.AsSpan(UpdateGuardClient.PipePrefix.Length), "N", out _);

    internal static async Task RunAsync(string directory, string corePath, string pipeName, Func<string, IDisposable>? arm = null)
    {
        using var presence = new Mutex(false, pipeName.StartsWith(UpdateGuardClient.PipePrefix, StringComparison.Ordinal)
            ? UpdateGuardClient.PresenceName : @"Local\" + pipeName + ".presence");
        // Independent of the GUI lifetime; a broken update keeps the block until
        // confirmation or explicit native recovery. Multiple guards may overlap.
        using var snapshotLock = File.Open(Path.Combine(directory, "update-guard.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        var guard = (arm ?? (path => WindowsKillSwitch.Arm(path)))(corePath);
        bool released = false;
        try
        {
            while (true)
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, HostProtocol.PipeFlags);
                await pipe.WaitForConnectionAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    string command = await HostProtocol.ReadAsync<string>(pipe, deadline.Token);
                    if (command == "release")
                    {
                        guard.Dispose();
                        released = true;
                        try { await HostProtocol.WriteAsync(pipe, true, deadline.Token); }
                        catch (IOException) { }
                        return;
                    }
                    await HostProtocol.WriteAsync(pipe, command == "status", deadline.Token);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
        }
        finally { if (!released) guard.Dispose(); }
    }
}
