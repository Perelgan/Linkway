using System.IO;
using System.Windows;
using System.Diagnostics;

namespace VPNDesktop;

public partial class MainWindow
{
    private IAsyncDisposable? runtimeUpdateGuard;

    private void StartNetworkRecovery()
    {
        string launcher = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "VPNDesktop.exe"));
        var start = new ProcessStartInfo(launcher) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--restore-network");
        using var helper = Process.Start(start) ?? throw new IOException("Не удалось запустить восстановление сети.");
        Message.Text = "Открыто восстановление сети. Подтвердите остановку VPN и разрешение обычного интернета.";
    }

    private async void RestoreRuntimeNetwork(object sender, RoutedEventArgs e) => await RunAsync(() =>
    { StartNetworkRecovery(); return Task.CompletedTask; });

    private async Task<bool> ReconnectUpdatedRuntimeAsync(HostedAttachment attached)
    {
        if (session is null || activeServer is null || attached.Connection is not { } connection ||
            !clientSettingsReadable || !routingReadable || backgroundUnavailable) return false;
        try
        {
            var previous = connection.Runtime ?? await Task.Run(() => RuntimeCompatibility.FindLegacy(connection.Core, connection.Tun), lifetime.Token);
            if (previous is null || !HostRuntime.IsSnapshot(previous.Directory)) return false;
            string desired = await Task.Run(() => RuntimeCompatibility.Desired(connection.Core, connection.Tun), lifetime.Token);
            if (desired == previous.Fingerprint) return false;
            if (!RuntimeCompatibility.SupportsPreparedStartup(previous.AppVersion))
            {
                Message.Text = "VPN продолжает работать прежним сеансом. Эта версия фонового процесса не поддерживает запуск из подготовленных файлов при блокировке сети. Один раз переподключите VPN вручную для перехода на обновлённый процесс.";
                return true;
            }
            if (!HostProtocol.Elevated)
            {
                Message.Text = "Обновлено ядро или его конфигурация. VPN продолжает работать прежним сеансом: для автоматического переподключения с временной блокировкой сети нужны права администратора.";
                return true;
            }
            var configuration = SessionConfiguration(activeServer, routing.Active) with
            {
                Core = connection.Core, Tun = connection.Tun, Guard = attached.Status.Guard,
                LocalProxy = connection.LocalProxy ?? clientSettings.LocalProxy
            };
            Message.Text = "Обновлено ядро или параметры его работы. Переподключаем VPN…";
            var result = await RuntimeReplacement.RunAsync(previous, configuration, new RuntimeReplacementOperations(), lifetime.Token);
            if (result.Attachment is { } restored)
            {
                ClearBackgroundSession(interrupted: false);
                AcceptBackgroundSession(restored);
                Message.Text = result.Updated ? "VPN переподключён: применены обновления ядра и конфигурации."
                    : result.RolledBack ? "Новое ядро не запустилось. Восстановлено прежнее подключение VPN."
                    : "Фоновое подключение VPN активно.";
                if (result.Updated) HostRuntime.Reap();
            }
            else if (result.RetainedGuard is not null)
            {
                runtimeUpdateGuard = result.RetainedGuard;
                ClearBackgroundSession(interrupted: true);
                killSwitch = true;
                Message.Text = "Переподключение после обновления не удалось. Сеть остаётся заблокированной. Кнопка подключения восстановит обычный интернет. Если окно не запускается, используйте ярлык «Linkway — восстановление сети».";
            }
            else
            {
                // Preparation may have observed an identical runtime after a selection changed.
                if (!result.Updated && !result.RolledBack && HostProtocol.Exists())
                {
                    var current = await VpnSessionClient.AttachAsync(lifetime.Token);
                    if (current.Status.Connected) { ClearBackgroundSession(false); AcceptBackgroundSession(current); return false; }
                }
                ClearBackgroundSession(interrupted: true);
                killSwitch = false;
                Message.Text = "Переподключение после обновления не удалось. Подключите VPN вручную.";
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            Message.Text = "Не удалось подготовить обновление ядра. Сохранено прежнее подключение VPN.";
            return true;
        }
    }
}
