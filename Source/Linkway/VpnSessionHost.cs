using System.IO;
using System.IO.Pipes;
using Microsoft.Win32;

namespace Linkway;

internal sealed class VpnSessionHost(string pipeName, string runtimeDirectory, Action<int> enableProxy, Action restoreProxy,
    Func<string, ISessionGuard>? createGuard = null, Action? checkTun = null,
    Func<HostedConfiguration, string, CancellationToken, Task<IAlternativeCore>>? startAlternative = null,
    Func<CoreKind, bool, RuntimeStamp>? readRuntime = null)
{
    private readonly SemaphoreSlim change = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private IAsyncDisposable? core;
    private ISessionGuard? guard;
    private DateTimeOffset? guardReleaseAt;
    internal static readonly TimeSpan GuardRecoveryWindow = TimeSpan.FromSeconds(30);
    private HostedConnection? connection;
    private DateTimeOffset idleSince = DateTimeOffset.UtcNow;
    private bool proxyApplied;

    public static void Run() => new VpnSessionHost(HostProtocol.PipeName, AppContext.BaseDirectory,
        WindowsProxy.Enable, WindowsProxy.Restore).ServeAsync().GetAwaiter().GetResult();

    internal async Task ServeAsync()
    {
        using var presence = new Mutex(false, @"Local\" + pipeName, out bool created);
        if (!created)
            return;
        using var snapshotLock = File.Open(Path.Combine(runtimeDirectory, "session-host.lock"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        SystemEvents.SessionEnding += EndWindowsSession;
        var monitor = MonitorAsync();
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 32,
                    PipeTransmissionMode.Byte, HostProtocol.PipeFlags);
                try { await pipe.WaitForConnectionAsync(lifetime.Token); }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
                _ = HandleAsync(pipe);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            SystemEvents.SessionEnding -= EndWindowsSession;
            await monitor;
            await change.WaitAsync();
            try { await StopAsync(preserveGuard: false); }
            finally { change.Release(); }
        }
    }

    private void EndWindowsSession(object sender, SessionEndingEventArgs e) => lifetime.Cancel();

    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token))
            {
                if (!change.Wait(0))
                    continue;
                try
                {
                    if (!CoreRunning && (core is not null || proxyApplied))
                        await StopAsync(preserveGuard: true);
                    if (CoreRunning && connection?.Tun == true && guard is not null)
                    {
                        // Reloading a configuration can recreate TUN with a different interface LUID.
                        // Refresh WFP permissions even when the core process has not exited.
                        try { guard.AllowTunAdapter(); }
                        catch (IOException) { /* Keep the last committed interface filter and retry next tick. */ }
                    }
                    ReleaseExpiredGuard(DateTimeOffset.UtcNow);
                    if (core is null && guard is null && DateTimeOffset.UtcNow - idleSince > TimeSpan.FromSeconds(12))
                        lifetime.Cancel();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    // In case proxy restoration failed, keep the owner alive to allow another attempt.
                }
                finally { change.Release(); }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
        {
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var token = deadline.Token;
            try
            {
                var request = await HostProtocol.ReadAsync<HostRequest>(pipe, token);
                object? result = request.Command == "check-servers-direct"
                    ? await CheckServersDirectAsync(request, pipe, token)
                    : request.Command is "start" or "start-sing-box" or "start-xray" or "apply" or "stop"
                    ? await ChangeAsync(request, pipe, token)
                    : await InspectAsync(request, token);
                await HostProtocol.WriteAsync(pipe, HostProtocol.Success(result), token);
                if (request.Command == "stop" && !request.Flag)
                    lifetime.Cancel();
            }
            catch (Exception error)
            {
                string message = error switch
                {
                    IOException when error.GetType() == typeof(IOException) || error is RoutingRecoveryException => error.Message,
                    OperationCanceledException => "Фоновая операция Linkway превысила время ожидания.",
                    _ => "Фоновый сеанс Linkway не смог выполнить операцию."
                };
                try
                {
                    var reply = HostProtocol.Success() with { Error = message, Recovery = error is RoutingRecoveryException };
                    await HostProtocol.WriteAsync(pipe, reply, token);
                }
                catch (Exception failure) when (failure is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private async Task<object?> ChangeAsync(HostRequest request, Stream pipe, CancellationToken token)
    {
        await change.WaitAsync(token);
        try
        {
            if (request.Command == "stop")
            {
                await StopAsync(request.Flag);
                return Status();
            }

            var config = request.Configuration ?? throw new IOException("Отсутствует конфигурация сеанса.");
            var source = config.Source.Restore();
            var sources = config.Sources.Select(item => item.Restore()).ToArray();
            if (request.Command is "start" or "start-sing-box" or "start-xray")
            {
                if (CoreRunning)
                    throw new IOException("Фоновый VPN уже подключён.");
                string stage = "проверка сетевых адаптеров";
                try
                {
                    if (core is not null || proxyApplied)
                        await StopAsync(preserveGuard: true);
                    void CheckNetwork()
                    {
                        if (config.Tun || config.AutomaticStart)
                            (checkTun ?? TunSafety.EnsureAvailable)();
                        if (config.AutomaticStart && WindowsProxy.HasConfiguredProxy())
                            throw new IOException("Автоподключение пропущено. В Windows уже настроен прокси.");
                    }
                    CheckNetwork();
                    if (guard is not null && !config.Tun)
                        throw new IOException("Снимите блокировку Kill Switch перед подключением через прокси.");
                    // A retry must not reuse permissions for an executable from the previous core.
                    guard?.Dispose();
                    guard = null;
                    guardReleaseAt = null;
                    var runtimeStamp = readRuntime?.Invoke(config.Core, config.Tun) ?? RuntimeCompatibility.Read(runtimeDirectory, config.Core, config.Tun);

                    if (request.Command is "start-sing-box" or "start-xray")
                    {
                        if (config.Core != (request.Command == "start-xray" ? CoreKind.Xray : CoreKind.SingBox))
                            throw new IOException("Невозможно запустить выбранное ядро в текущем режиме.");
                        if (config.Tun && config.Guard)
                        {
                            stage = "включение Kill Switch";
                            guard = CreateGuard(Path.Combine(runtimeDirectory,
                                config.Core == CoreKind.Xray ? XrayInstallation.ExecutableName : SingBoxInstallation.ExecutableName));
                            guard.SetLanAccess(config.BypassLan);
                        }
                        stage = "запуск ядра и адаптера TUN";
                        IAlternativeCore alternate = startAlternative is not null ?
                            await startAlternative(config, runtimeDirectory, token) : config.Core == CoreKind.Xray ?
                            await XraySession.StartAsync(config, runtimeDirectory, token) :
                            await SingBoxSession.StartAsync(config, runtimeDirectory, token);
                        core = alternate;
                        stage = "настройка сети";
                        if (config.Tun)
                            guard?.AllowTunAdapter();
                        else
                        {
                            CheckNetwork();
                            proxyApplied = true;
                            enableProxy(alternate.Port);
                        }
                        stage = "сохранение сеанса";
                        await ConfirmAsync(pipe, token);
                        connection = new(config.Source, config.Node, config.Tun, alternate.Port, DateTimeOffset.Now,
                            alternate.Version, Core: alternate.Kind, LocalProxy: config.LocalProxy, Runtime: runtimeStamp);
                        return new HostedAttachment(Status(), connection);
                    }
                    if (config.Core != CoreKind.Mihomo)
                        throw new IOException("Неизвестное ядро Linkway.");

                    stage = "запуск Mihomo";
                    var candidate = await Mihomo.StartHostedAsync(source, config.Node, sources, config.Routing,
                        config.BypassLan, config.Network, runtimeDirectory, token, config.LocalProxy, config.Tun, config.ClientExecutable,
                        preparedRouting: config.PreparedRouting);
                    core = candidate;
                    string version = await candidate.ReadVersionAsync(token);
                    if (config.Tun)
                    {
                        // Mihomo startup can take seconds. Another VPN may have connected meanwhile.
                        CheckNetwork();
                        if (config.Guard)
                        {
                            stage = "включение Kill Switch";
                            guard = CreateGuard(candidate.ExecutablePath);
                            guard.SetLanAccess(config.BypassLan);
                        }
                        stage = "создание адаптера TUN Mihomo";
                        await candidate.EnableTunAsync(token);
                        stage = "разрешение трафика TUN";
                        guard?.AllowTunAdapter();
                    }
                    else
                    {
                        stage = "включение системного прокси";
                        CheckNetwork();
                        proxyApplied = true;
                        enableProxy(candidate.Port);
                    }
                    stage = "сохранение сеанса";
                    await ConfirmAsync(pipe, token);
                    connection = new(config.Source, config.Node, config.Tun, candidate.Port, DateTimeOffset.Now, version,
                        AutomaticStatusSupported: true, LocalProxy: candidate.LocalProxy, Runtime: runtimeStamp);
                    return new HostedAttachment(Status(), connection);
                }
                catch (Exception error)
                {
                    // Includes failures before a core exists, TUN setup, cancellation and IPC confirmation.
                    await StopAsync(preserveGuard: false);
                    throw new IOException($"Не удалось подключиться ({stage}): {StartupFailure.Describe(error)} Блокировка Kill Switch снята.", error);
                }
            }

            if (core is IAlternativeCore || config.Core != CoreKind.Mihomo)
                throw new IOException("Для смены настроек этого ядра сначала отключите VPN.");
            var current = RequireCore();
            bool previousLan = current.BypassLan;
            try
            {
                await current.ApplyHostedRoutingAsync(source, config.Node, sources, config.Routing, config.BypassLan, async () =>
                {
                    guard?.AllowTunAdapter();
                    guard?.SetLanAccess(config.BypassLan);
                    await ConfirmAsync(pipe, token);
                }, token, config.Network);
            }
            catch
            {
                if (connection?.Tun == true)
                    guard?.AllowTunAdapter();
                guard?.SetLanAccess(previousLan);
                throw;
            }
            connection = connection! with { Source = config.Source, Node = config.Node };
            return connection;
        }
        finally
        {
            idleSince = DateTimeOffset.UtcNow;
            change.Release();
        }
    }

    private static async Task ConfirmAsync(Stream pipe, CancellationToken token)
    {
        await HostProtocol.WriteAsync(pipe, HostProtocol.Success(prepared: true), token);
        if (!await HostProtocol.ReadAsync<bool>(pipe, token))
            throw new IOException("Не удалось сохранить настройки сеанса.");
    }

    private async Task<int?[]> CheckServersDirectAsync(HostRequest request, Stream pipe, CancellationToken token)
    {
        DirectServerCheck.Validate(request.Endpoints);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(token);
        var disconnected = WatchDisconnectAsync();
        try
        {
            await change.WaitAsync(operation.Token);
            try
            {
                if (!CoreRunning)
                    throw new IOException("Для DIRECT-проверки с Kill Switch подключите VPN.");
                return await DirectServerCheck.MeasureAsync(runtimeDirectory, request.Endpoints!,
                    executable => guard?.AllowServerProbe(executable), operation.Token);
            }
            finally { change.Release(); }
        }
        finally
        {
            await watching.CancelAsync();
            await disconnected;
        }

        async Task WatchDisconnectAsync()
        {
            try
            {
                // This command has no further client payload. EOF means cancel/closed UI.
                _ = await pipe.ReadAsync(new byte[1], watching.Token);
                await operation.CancelAsync();
            }
            catch (OperationCanceledException) when (watching.IsCancellationRequested) { }
            catch (IOException) { await operation.CancelAsync(); }
        }
    }

    private async Task<object?> InspectAsync(HostRequest request, CancellationToken token)
    {
        if (core is IAlternativeCore alternate && request.Command is not ("status" or "attach"))
            return request.Command switch
            {
                "traffic" => await alternate.GetTrafficAsync(token),
                "connections" => (await alternate.GetTrafficAsync(token)).Connections.OrderByDescending(item => item.Started).ToArray(),
                "health" => await alternate.CheckMainRouteAsync(token),
                "configuration" => $"{alternate.Kind}, правила Linkway и подписки.",
                "routes" => Array.Empty<(string, string)>(),
                _ => throw new IOException("Эта проверка пока доступна с Mihomo.")
            };

        return request.Command switch
        {
        "status" => Status(),
        "attach" => new HostedAttachment(Status(), connection),
        "traffic" => await RequireCore().GetTrafficSnapshotAsync(token),
        "connections" => await RequireCore().GetConnectionsAsync(token),
        "health" => await RequireCore().CheckMainRouteAsync(token),
        "automatic-route" => await RequireCore().ReadAutomaticRouteAsync(token),
        "configuration" => await RequireCore().DescribeDiagnosticConfigurationAsync(token),
        "dns" => await RequireCore().TestDnsAsync(request.Flag, token),
        "probe-route" => await RequireCore().ProbeRouteAsync(request.Destination, token),
        "routes" => await RequireCore().GetDiagnosticRoutesAsync(
            (request.Ports ?? []).Distinct().ToDictionary(port => port, _ => (byte)0), token),
        _ => throw new IOException("Неизвестная операция фонового сеанса Linkway.")
        };
    }

    private bool CoreRunning => core is Mihomo { Exited: false } or IAlternativeCore { Exited: false };
    private HostedStatus Status() => new(CoreRunning, guard is not null);
    private Mihomo RequireCore() => core as Mihomo ?? throw new IOException("Фоновый VPN отключён.");

    private ISessionGuard CreateGuard(string executable) => createGuard?.Invoke(executable) ?? WindowsKillSwitch.Arm(executable);

    internal void ReleaseExpiredGuard(DateTimeOffset now)
    {
        if (guard is not null && !CoreRunning && guardReleaseAt is { } until && now >= until)
        {
            guard.Dispose();
            guard = null;
            guardReleaseAt = null;
        }
    }

    private async Task StopAsync(bool preserveGuard)
    {
        var previous = core;
        core = null;
        connection = null;
        try
        {
            guard?.BlockTunAdapter();
            if (proxyApplied)
            {
                restoreProxy();
                proxyApplied = false;
            }
        }
        finally
        {
            try
            {
                if (previous is not null)
                    await previous.DisposeAsync();
            }
            finally
            {
                if (!preserveGuard)
                {
                    guard?.Dispose();
                    guard = null;
                    guardReleaseAt = null;
                }
                else if (guard is not null)
                    guardReleaseAt ??= DateTimeOffset.UtcNow + GuardRecoveryWindow;
                idleSince = DateTimeOffset.UtcNow;
            }
        }
    }
}
