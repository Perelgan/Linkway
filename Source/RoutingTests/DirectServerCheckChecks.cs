using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using VPNDesktop;

internal static class DirectServerCheckChecks
{
    internal static async Task RunAsync(string appDirectory, bool wfp)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = limit.Token;
        string scratch = Path.Combine(Path.GetTempPath(), "Linkway-direct-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (string file in Directory.EnumerateFiles(appDirectory))
                File.Copy(file, Path.Combine(scratch, Path.GetFileName(file)));
            string app = File.Exists(Path.Combine(scratch, "VPNDesktop.App.exe")) ? "VPNDesktop.App.exe" : "VPNDesktop.exe";
            File.Copy(Path.Combine(scratch, app), Path.Combine(scratch, DirectServerCheck.ExecutableName));
            using var origin = new TcpListener(IPAddress.Loopback, 0);
            origin.Start();
            int port = ((IPEndPoint)origin.LocalEndpoint).Port;
            int closed;
            using (var reserved = new TcpListener(IPAddress.Loopback, 0))
            {
                reserved.Start();
                closed = ((IPEndPoint)reserved.LocalEndpoint).Port;
            }
            ServerEndpoint[] endpoints = [new("127.0.0.1", port, true), new("127.0.0.1", closed, true)];
            int?[] delays = await DirectServerCheck.MeasureAsync(scratch, endpoints, _ => null, token);
            Require(delays is [> 0, null], "worker distinguishes actual TCP acceptance from refusal without application data");
            Require(!Alive(), "completed worker exited");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    _ = await DirectServerCheck.MeasureAsync(scratch, endpoints, _ => throw new Exception("must not permit"), cancelled.Token);
                    throw new Exception("cancelled probe was accepted");
                }
                catch (OperationCanceledException) { }
            }
            try
            {
                _ = await DirectServerCheck.MeasureAsync(scratch, [new("127.0.0.1\r\n", port, true)], _ => null, token);
                throw new Exception("invalid host was accepted");
            }
            catch (IOException) { }
            Console.WriteLine("PASS real worker: accepted/refused TCP, validation, pre-cancellation and process cleanup");

            foreach (var kind in Enum.GetValues<CoreKind>())
                await VerifyHostAsync(kind);

            if (wfp)
            {
                Require(HostProtocol.Elevated, "WFP fixture requires elevation");
                // Only our random loopback origin port is blocked. No internet/TUN policy is installed.
                using var protection = WindowsKillSwitch.ProtectLocalPorts([port], [Environment.ProcessPath!]);
                Require((await DirectServerCheck.MeasureAsync(scratch, [endpoints[0]], _ => null, token))[0] is null,
                    "test port blocks unpermitted worker");
                Require((await DirectServerCheck.MeasureAsync(scratch, [endpoints[0]], protection.AllowServerProbe, token))[0] is > 0,
                    "temporary application permission allows worker");
                Require((await DirectServerCheck.MeasureAsync(scratch, [endpoints[0]], _ => null, token))[0] is null,
                    "temporary permission revoked after success");
                Console.WriteLine("PASS real WFP: loopback-port block remains, only worker permitted temporarily, permission revoked");
            }

            bool Alive() => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(DirectServerCheck.ExecutableName))
                .Any(process => { using (process) return string.Equals(process.MainModule?.FileName,
                    Path.Combine(scratch, DirectServerCheck.ExecutableName), StringComparison.OrdinalIgnoreCase); });

            async Task VerifyHostAsync(CoreKind kind)
            {
                string pipeName = "Linkway.Direct.Check." + Guid.NewGuid().ToString("N");
                var guard = new FakeGuard();
                var core = new FakeCore(kind);
                var host = new VpnSessionHost(pipeName, scratch, _ => { }, () => { }, _ => guard,
                    () => { }, (_, _, _) => Task.FromResult<IAlternativeCore>(core),
                    readRuntime: (_, _) => new("fixture", scratch, "test"));
                var serving = host.ServeAsync();
                var source = HostedSource.From(new Profile(Guid.NewGuid(), "Fixture", null, "",
                    [new Node("Fixture", "Http")], "Fixture"));
                // Fake alternative startup exercises common protected-host logic for either alternative core.
                // Mihomo uses the same direct-check dispatch, tested with a fake alternative owner here.
                var config = new HostedConfiguration(source, "Fixture", [source], null, null, false, true, true,
                    kind == CoreKind.Mihomo ? CoreKind.SingBox : kind);
                try
                {
                    using (var pipe = await Open(new(kind == CoreKind.Xray ? "start-xray" : "start-sing-box", config)))
                    {
                        Require((await HostProtocol.ReadAsync<HostReply>(pipe, token)).Prepared, "start prepared");
                        await HostProtocol.WriteAsync(pipe, true, token);
                        _ = HostProtocol.Result<HostedAttachment>(await HostProtocol.ReadAsync<HostReply>(pipe, token));
                    }
                    using (var pipe = await Open(new("check-servers-direct", Endpoints: endpoints)))
                        Require(HostProtocol.Result<int?[]>(await HostProtocol.ReadAsync<HostReply>(pipe, token)) is [> 0, null],
                            "protected host dispatches real worker");
                    Require(guard.Granted == 1 && guard.Released == 1 && !guard.Disposed && !core.Exited,
                        "successful probe only revokes its own permission and preserves VPN protection");
                    using (var pipe = await Open(new("check-servers-direct", Endpoints: [endpoints[0]])))
                        for (int attempt = 0; attempt < 50 && guard.Granted == 1; attempt++)
                            await Task.Delay(1, token);
                    for (int attempt = 0; attempt < 50 && guard.Released < guard.Granted; attempt++)
                        await Task.Delay(30, token);
                    Require(guard.Granted == guard.Released && !Alive() && !guard.Disposed && !core.Exited,
                        "abandoned UI request kills worker and revokes permission without disconnecting VPN");
                    string worker = Path.Combine(scratch, DirectServerCheck.ExecutableName);
                    File.Move(worker, worker + ".disabled");
                    try
                    {
                        using var pipe = await Open(new("check-servers-direct", Endpoints: [endpoints[0]]));
                        Require((await HostProtocol.ReadAsync<HostReply>(pipe, token)).Error is not null,
                            "worker startup failure is returned to UI");
                        Require(guard.Granted == guard.Released && !guard.Disposed && !core.Exited,
                            "worker startup failure revokes only temporary permission");
                    }
                    finally { File.Move(worker + ".disabled", worker); }
                    Console.WriteLine($"PASS {kind} owner: protected-host check, temporary permission, abandoned IPC cleanup; VPN unchanged (fake guard/core)");
                }
                finally
                {
                    using var pipe = await Open(new("stop"));
                    _ = HostProtocol.Result<HostedStatus>(await HostProtocol.ReadAsync<HostReply>(pipe, token));
                    await serving.WaitAsync(token);
                }

                async Task<NamedPipeClientStream> Open(HostRequest request)
                {
                    var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, HostProtocol.PipeFlags,
                        TokenImpersonationLevel.Identification);
                    await pipe.ConnectAsync(3000, token);
                    await HostProtocol.WriteAsync(pipe, request, token);
                    return pipe;
                }
            }
        }
        finally
        {
            // Only the uniquely created fixture directory is removed.
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed class FakeGuard : ISessionGuard
    {
        public void SetLanAccess(bool enabled) { }
        public int Granted, Released;
        public bool Disposed;
        public void AllowTunAdapter() { }
        public void BlockTunAdapter() { }
        public void Dispose() => Disposed = true;
        public IDisposable AllowServerProbe(string executable)
        {
            Require(Path.GetFileName(executable) == DirectServerCheck.ExecutableName, "only dedicated worker is permitted");
            Granted++;
            return new Permission(this);
        }
        private sealed class Permission(FakeGuard owner) : IDisposable
        {
            public void Dispose() => owner.Released++;
        }
    }

    private sealed class FakeCore(CoreKind kind) : IAlternativeCore
    {
        public bool Exited { get; private set; }
        public int Port => 32123;
        public CoreKind Kind => kind;
        public string Version => "fixture";
        public Task<(long Download, long Upload, ActiveConnection[] Connections)> GetTrafficAsync(CancellationToken token) =>
            Task.FromResult((0L, 0L, Array.Empty<ActiveConnection>()));
        public Task<int?> CheckMainRouteAsync(CancellationToken token) => Task.FromResult<int?>(1);
        public ValueTask DisposeAsync() { Exited = true; return ValueTask.CompletedTask; }
    }
}
