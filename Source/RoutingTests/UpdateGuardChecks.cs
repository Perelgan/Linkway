using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows.Threading;
using VPNDesktop;

internal static class UpdateGuardChecks
{
    internal static async Task RunAsync(bool native)
    {
        foreach (bool rollback in new[] { false, true })
        {
            using var origin = new TcpListener(IPAddress.Loopback, 0);
            origin.Start();
            int port = ((IPEndPoint)origin.LocalEndpoint).Port;
            var operations = new Operations(port, native, rollback);
            var source = HostedSource.From(new Profile(Guid.NewGuid(), "Fixture", null, "", [new("Fixture", "Http")], "Fixture"));
            var configuration = new HostedConfiguration(source, "Fixture", [source], null, null, false, false, false);
            var previous = new RuntimeStamp("old", "old-runtime", "1.6.2");
            int beats = 0;
            try
            {
                await OnDispatcher(async () =>
                {
                    var heartbeat = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Normal,
                        (_, _) => beats++, Dispatcher.CurrentDispatcher);
                    heartbeat.Start();
                    try
                    {
                        var result = await RuntimeReplacement.RunAsync(previous, configuration, operations, CancellationToken.None);
                        Require(rollback ? result.RolledBack : result.Updated, "handoff result");
                        Require(result.RetainedGuard is null && operations.Active == 0, "all temporary guards released before completion");
                        Require(beats >= 5, "UI dispatcher must continue processing while waiting for guard acknowledgement");
                        Require(await Connect(port), "connection must recover without restarting the application");
                    }
                    finally { heartbeat.Stop(); }
                });
                await Task.WhenAll(operations.Servers).WaitAsync(TimeSpan.FromSeconds(5));
                Require(operations.Released == (rollback ? 2 : 1), "each independent guard confirms release");
                Console.WriteLine($"PASS {(native ? "real WFP" : "pipe")} {(rollback ? "rollback" : "forward update")}: WPF dispatcher stays responsive, temporary guard released, connection recovers without restart");
            }
            finally { operations.Cleanup(); }
        }
    }

    private static async Task OnDispatcher(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await action(); completion.TrySetResult(); }
                catch (Exception error) { completion.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Update release UI regression" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Require(thread.Join(1000), "dispatcher thread must exit cleanly");
    }

    private static async Task<bool> Connect(int port)
    {
        using var socket = new TcpClient();
        try { await socket.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(1)); return true; }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.AccessDenied) { return false; }
    }

    private sealed class Operations(int port, bool native, bool rollback) : IRuntimeReplacementOperations
    {
        internal int Active, Released;
        internal readonly List<Task> Servers = [];
        private readonly List<IDisposable> guards = [];
        private readonly List<string> directories = [];
        public Task<RuntimeStamp> PrepareAsync(RuntimeStamp previous, HostedConfiguration configuration, CancellationToken token) =>
            Task.FromResult(new RuntimeStamp("new", "new-runtime", "1.6.3"));
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        public Task<HostedAttachment> StartAsync(RuntimeStamp runtime, HostedConfiguration config, CancellationToken token)
        {
            if (rollback && runtime.Fingerprint == "new") throw new IOException("Injected new runtime failure");
            return Task.FromResult(new HostedAttachment(new(true, false), new(config.Source, config.Node, false,
                12345, DateTimeOffset.UtcNow, "fixture", Core: config.Core, LocalProxy: config.LocalProxy, Runtime: runtime)));
        }
        public async Task VerifyConnectivityAsync(HostedAttachment attachment, CancellationToken token)
        {
            Require(Active > 0, "bridge must remain armed until connectivity is confirmed");
            if (native) Require(!await Connect(port), "temporary WFP block must actually prevent connection before release");
        }
        public async Task<IAsyncDisposable> ArmGuardAsync(string executable, CancellationToken token)
        {
            string directory = Path.Combine(Path.GetTempPath(), "linkway-ui-guard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            directories.Add(directory);
            string pipe = "Linkway.UI.Guard.Test." + Guid.NewGuid().ToString("N");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Servers.Add(Task.Run(() => UpdateGuardServer.RunAsync(directory, "fixture", pipe, _ =>
            {
                IDisposable? policy = native ? WindowsKillSwitch.ProtectLocalPorts([port], []) : null;
                var guard = new Release(() => { Thread.Sleep(180); policy?.Dispose(); Interlocked.Decrement(ref Active); Interlocked.Increment(ref Released); });
                guards.Add(guard);
                Interlocked.Increment(ref Active);
                ready.SetResult();
                return guard;
            })));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            return new UpdateGuardClient(pipe);
        }
        internal void Cleanup()
        {
            foreach (var guard in guards) guard.Dispose();
            foreach (string directory in directories)
                try { File.Delete(Path.Combine(directory, "update-guard.lock")); Directory.Delete(directory); } catch (IOException) { }
        }
    }

    private sealed class Release(Action release) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) release(); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
