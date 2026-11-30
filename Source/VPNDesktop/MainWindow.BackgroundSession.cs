using System.IO;
using System.Text.Json;

namespace VPNDesktop;

public partial class MainWindow
{
    private bool backgroundUnavailable, pollingSession;

    private HostedConfiguration SessionConfiguration(ServerChoice selected, RoutingProfile? profile, ClientSettings? settings = null)
    {
        settings ??= clientSettings;
        return new(HostedSource.From(selected.Source), selected.Node.Name, profiles.Select(HostedSource.From).ToArray(),
            profile, settings.Network, settings.DirectLan, TunMode.IsChecked == true,
            TunMode.IsChecked == true && KillSwitchToggle.IsChecked == true, session?.Core ?? SelectedCore)
        { LocalProxy = settings.LocalProxy, ClientExecutable = Environment.ProcessPath };
    }

    private async Task ApplyLiveRoutingAsync(VpnSessionClient core, HostedConfiguration configuration, Action save)
    {
        try
        {
            await core.ApplyRoutingAsync(configuration, save, lifetime.Token);
            routingEmergency = false;
            ResetAutomaticRouteStatus();
        }
        catch (RoutingRecoveryException)
        {
            routingEmergency = true;
            ResetAutomaticRouteStatus();
            throw;
        }
    }

    private async Task RestoreBackgroundSessionAsync()
    {
        if (await Task.Run(UpdateGuardClient.HasOrphanedGuard, lifetime.Token))
        {
            runtimeUpdateGuard = new UpdateGuardClient.Orphaned();
            killSwitch = true;
            Message.Text = "Обнаружено незавершённое переподключение после обновления. Сеть остаётся заблокированной. Нажмите «Восстановить сеть» для разрешения обычного интернета.";
            return;
        }
        if (HostProtocol.Exists())
        {
            await TryAttachAfterFailureAsync();
            if (session is null && killSwitch && !backgroundUnavailable)
            {
                await StopAsync();
                Message.Text = "Снята оставшаяся блокировка Kill Switch от отключённого сеанса.";
            }
            if (session is not null)
            {
                var attached = await VpnSessionClient.AttachAsync(lifetime.Token);
                if (attached.Connection?.LocalProxy is { } credentials)
                {
                    try
                    {
                        var updated = clientSettings.UseSessionProxy(credentials);
                        if (!clientSettingsReadable)
                        {
                            // Keep the live session usable without overwriting an unreadable settings file.
                            clientSettings = updated;
                            Message.Text = "VPN продолжает работать. Настройки не удалось прочитать; исходный файл сохранён без изменений.";
                            return;
                        }
                        if (!ReferenceEquals(updated, clientSettings)) updated.Save();
                        clientSettings = updated;
                        localProxyCredentialsReady = true;
                        if (await ReconnectUpdatedRuntimeAsync(attached)) return;
                        Message.Text = "Фоновое подключение VPN активно.";
                    }
                    catch (Exception)
                    {
                        Message.Text = "VPN продолжает работать. Не удалось сохранить данные фонового сеанса в настройки.";
                    }
                }
                else Message.Text = "Фоновый VPN работает на старой версии без пароля локального прокси. Для обновления защиты переподключите VPN вручную.";
            }
            return;
        }

        WindowsProxy.Restore();
        await Task.Run(() =>
        {
            HostRuntime.Reap();
            foreach (string directory in Directory.EnumerateDirectories(ProfileStore.DirectoryPath, "session-*"))
            {
                if (Guid.TryParseExact(Path.GetFileName(directory).AsSpan("session-".Length), "N", out _) &&
                    (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                    Mihomo.DeleteSession(directory);
            }
        }, lifetime.Token);
    }

    private async Task TryAttachAfterFailureAsync()
    {
        try { AcceptBackgroundSession(await VpnSessionClient.AttachAsync(lifetime.Token)); }
        catch (Exception error) when (IsHostCommunicationError(error))
        {
            if (!closing && HostProtocol.Exists())
            {
                backgroundUnavailable = true;
                Message.Text = "Фоновый VPN запущен. Откройте Linkway с теми же правами, чтобы управлять подключением.";
            }
        }
    }

    private void AcceptBackgroundSession(HostedAttachment result)
    {
        killSwitch = result.Status.Guard;
        if (!result.Status.Connected || result.Connection is not { } connection)
            return;

        var profile = connection.Source.Restore();
        var selected = profile.Nodes.First(node => node.Name == connection.Node);
        var visible = NodesList.Items.OfType<ServerChoice>().FirstOrDefault(server =>
            RouteServer.From(server) == new RouteServer(RouteServer.SourceKey(profile), selected.Name));
        activeServer = visible?.Source.Content == profile.Content ? visible : new ServerChoice(profile, selected);
        changingList = true;
        try
        {
            NodesList.SelectedItem = visible;
            (connection.Tun ? TunMode : ProxyMode).IsChecked = true;
        }
        finally { changingList = false; }

        session = new VpnSessionClient(connection);
        ResetAutomaticRouteStatus();
        StartDashboardSession();
        BeginRecovery();
        UpdateActiveServerRow();
        RefreshRoutingSourceView();
    }

    private void ClearBackgroundSession(bool interrupted)
    {
        if (session is not null)
        {
            RecordSessionEnd();
            RecordEvent(interrupted ? "Сеанс прерван" : "Сеанс завершён");
        }
        session = null;
        activeServer = null;
        ResetAutomaticRouteStatus();
        EndDashboardSession();
        UpdateActiveServerRow();
        RefreshRoutingSourceView();
    }

    private async Task PollBackgroundSessionAsync()
    {
        if (runtimeUpdateGuard is not null) return;
        var core = session;
        if (core is null && !killSwitch)
            return;

        HostedStatus status;
        try
        {
            if (HostProtocol.Exists())
                status = await VpnSessionClient.StatusAsync(lifetime.Token);
            else
            {
                WindowsProxy.Restore();
                status = new(false, false);
            }
        }
        catch (Exception error) when (IsHostCommunicationError(error) || error is System.ComponentModel.Win32Exception)
        {
            return;
        }
        if (closing || busy || session != core)
            return;

        killSwitch = status.Guard || runtimeUpdateGuard is not null;
        if (core is null)
        {
            if (!killSwitch)
            {
                Message.Text = "Kill Switch автоматически снял блокировку после обрыва VPN. Трафик может идти напрямую.";
                UpdateControls();
            }
            return;
        }
        if (status.Connected)
        {
            await PollAutomaticRouteAsync(core);
            if (!closing && !busy && session == core)
                await SampleDashboardAsync(core);
            return;
        }

        ScheduleRecovery();
        ClearBackgroundSession(interrupted: true);
        UpdateControls();
        string name = CoreName(core.Core);
        NotifyTray($"Ядро {name} завершилось.");
        Message.Text = killSwitch ? $"Ядро {name} завершилось. Kill Switch блокирует сеть максимум на 30 секунд для переподключения."
            : $"Ядро {name} завершилось. Подключение закрыто.";
    }

    private static bool IsHostCommunicationError(Exception error) => error is
        IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException or JsonException;
}
