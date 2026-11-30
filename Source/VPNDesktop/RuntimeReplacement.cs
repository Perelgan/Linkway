using System.IO;

namespace VPNDesktop;

internal interface IRuntimeReplacementOperations
{
    Task<RuntimeStamp> PrepareAsync(RuntimeStamp previous, HostedConfiguration configuration, CancellationToken token);
    Task StopAsync(CancellationToken token);
    Task<HostedAttachment> StartAsync(RuntimeStamp runtime, HostedConfiguration configuration, CancellationToken token);
    Task VerifyConnectivityAsync(HostedAttachment attachment, CancellationToken token);
    Task<IAsyncDisposable> ArmGuardAsync(string executable, CancellationToken token);
}

internal sealed record RuntimeReplacementResult(HostedAttachment? Attachment, bool Updated, bool RolledBack,
    IAsyncDisposable? RetainedGuard = null);

internal static class RuntimeReplacement
{
    internal static async Task<RuntimeReplacementResult> RunAsync(RuntimeStamp previous, HostedConfiguration configuration,
        IRuntimeReplacementOperations operations, CancellationToken token)
    {
        // All copies/downloads/validation finish while the original VPN still runs.
        var prepared = await operations.PrepareAsync(previous, configuration, token);
        token.ThrowIfCancellationRequested();
        if (prepared.Fingerprint == previous.Fingerprint) return new(null, false, false);
        // The handoff is protected even when the persistent Kill Switch is off.
        // If arming fails, the original core has not been stopped.
        IAsyncDisposable? bridge = await operations.ArmGuardAsync(prepared.CorePath(configuration.Core), token);
        try
        {
            await operations.StopAsync(token);
            var attached = await operations.StartAsync(prepared, configuration, token);
            Verify(attached, configuration, prepared, allowLegacy: false);
            await operations.VerifyConnectivityAsync(attached, token);
            if (bridge is not null) await bridge.DisposeAsync();
            return new(attached, true, false);
        }
        catch
        {
            // The old snapshot remains intact until the new session is confirmed.
            // Independent timeout permits rollback after the forward operation times out.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(110));
            try
            {
                if (bridge is not null)
                {
                    var rollbackBridge = await operations.ArmGuardAsync(previous.CorePath(configuration.Core), recovery.Token);
                    await bridge.DisposeAsync();
                    bridge = rollbackBridge;
                }
                await operations.StopAsync(recovery.Token);
                var attached = await operations.StartAsync(previous, configuration, recovery.Token);
                Verify(attached, configuration, previous, allowLegacy: true);
                await operations.VerifyConnectivityAsync(attached, recovery.Token);
                if (bridge is not null) await bridge.DisposeAsync();
                return new(attached, false, true);
            }
            catch
            {
                // Never release the temporary block after an unconfirmed guarded start.
                return new(null, false, false, bridge);
            }
        }
    }

    private static void Verify(HostedAttachment result, HostedConfiguration configuration, RuntimeStamp expected, bool allowLegacy)
    {
        if (!result.Status.Connected || result.Connection is not { } connection || connection.Core != configuration.Core ||
            connection.Tun != configuration.Tun || connection.Node != configuration.Node ||
            connection.LocalProxy != configuration.LocalProxy || configuration.Guard && !result.Status.Guard)
            throw new IOException("Фоновый VPN не подтвердил восстановление режима и защиты подключения.");
        if (connection.Runtime is { } reported ? reported.Fingerprint != expected.Fingerprint : !allowLegacy)
            throw new IOException("Фоновый VPN не подтвердил запуск обновлённого ядра.");
    }
}

internal sealed class RuntimeReplacementOperations : IRuntimeReplacementOperations
{
    private readonly Dictionary<string, HostedConfiguration> preparedConfigurations = new(StringComparer.OrdinalIgnoreCase);
    private string? guardDirectory;

    public async Task<RuntimeStamp> PrepareAsync(RuntimeStamp previous, HostedConfiguration configuration, CancellationToken token)
    {
        if (!RuntimeCompatibility.SupportsPreparedStartup(previous.AppVersion))
            throw new IOException("Прежний фоновый процесс не поддерживает подготовленный запуск. Сохранено работающее подключение VPN.");
        var core = configuration.Core;
        if (core == CoreKind.SingBox) await SingBoxInstallation.InstallAsync(token);
        if (core == CoreKind.Xray) await XrayInstallation.InstallAsync(token);
        string directory = await HostRuntime.PrepareAsync(token, core);
        guardDirectory = directory;
        if (core == CoreKind.Mihomo)
        {
            // Rollback runs under the same network block as the forward start.
            // Prepare its providers and geodata before interrupting the working VPN too.
            await Mihomo.PrepareReplacementAsync(configuration, previous.Directory, previous.Directory, token);
            preparedConfigurations[previous.Directory] = configuration with { PreparedRouting = true };
            await Mihomo.PrepareReplacementAsync(configuration, directory, previous.Directory, token);
            preparedConfigurations[directory] = configuration with { PreparedRouting = true };
        }
        else
        {
            var plan = UnifiedRoutingPlan.Build(1, 2, "", configuration.Source.Restore(), configuration.Node,
                configuration.Sources.Select(item => item.Restore()), configuration.Routing, configuration.BypassLan, configuration.Network);
            var sets = await UnifiedRuleSets.LoadAsync(plan, token);
            if (core == CoreKind.Xray) _ = XrayConfig.Build(configuration, 1, 2, sets);
            else _ = SingBoxConfig.Build(configuration, 1, 2, "", sets);
            preparedConfigurations[directory] = configuration with { PreparedRuleSets = sets };
            preparedConfigurations[previous.Directory] = configuration with { PreparedRuleSets = sets };
        }
        return RuntimeCompatibility.Read(directory, core, configuration.Tun);
    }

    public async Task StopAsync(CancellationToken token)
    {
        if (HostProtocol.Exists()) await VpnSessionClient.StopAsync(false, token, reapRuntime: false);
    }

    public async Task<HostedAttachment> StartAsync(RuntimeStamp runtime, HostedConfiguration configuration, CancellationToken token)
    {
        var prepared = preparedConfigurations.GetValueOrDefault(runtime.Directory)
            ?? throw new IOException("Данные подключения не подготовлены до блокировки сети.");
        await HostRuntime.StartPreparedAsync(runtime.Directory, token);
        return await VpnSessionClient.StartPreparedAsync(prepared, token);
    }

    public async Task VerifyConnectivityAsync(HostedAttachment attachment, CancellationToken token)
    {
        var client = new VpnSessionClient(attachment.Connection ?? throw new IOException("VPN не подтвердил сеанс."));
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (await client.CheckMainRouteAsync(token) is not null) return;
            if (attempt < 2) await Task.Delay(500, token);
        }
        throw new IOException("После обновления VPN запущен, но соединение через него не подтверждено.");
    }

    public Task<IAsyncDisposable> ArmGuardAsync(string executable, CancellationToken token) =>
        UpdateGuardClient.ArmAsync(guardDirectory ?? throw new IOException("Временная защита не подготовлена."), executable, token);
}
