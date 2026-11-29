using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace VPNDesktop;

public partial class MainWindow
{
    private static readonly int[] UpdateHours = [0, 1, 6, 12, 24];
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private DateTimeOffset nextUpdateCheck;
    private bool checkingUpdates;
    private string? notifiedUpdate;

    private void InitializeUpdateSchedule()
    {
        nextUpdateCheck = clientSettings.CheckUpdatesAtStartup ? DateTimeOffset.UtcNow :
            DateTimeOffset.UtcNow.AddHours(Math.Max(1, clientSettings.UpdateIntervalHours));
        updateTimer.Tick += async (_, _) => await CheckScheduledUpdatesAsync();
        updateTimer.Start();
        Loaded += async (_, _) => { if (clientSettings.CheckUpdatesAtStartup) await CheckScheduledUpdatesAsync(); };
        if (tray is not null)
            tray.BalloonTipClicked += (_, _) =>
            {
                ShowFromTray();
                SettingsNav.IsChecked = true;
                UpdatesSection.IsExpanded = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdatesSection.BringIntoView()));
            };
    }

    private void SaveUpdateInterval(object sender, SelectionChangedEventArgs e) => SaveUpdateSchedule(sender, e);

    private void SaveUpdateSchedule(object sender, RoutedEventArgs e)
    {
        if (!settingsInitialized || UpdateInterval.SelectedIndex < 0)
            return;
        var updated = clientSettings with
        {
            CheckUpdatesAtStartup = UpdateAtStartup.IsChecked == true,
            UpdateIntervalHours = UpdateHours[UpdateInterval.SelectedIndex]
        };
        try
        {
            updated.Save();
            clientSettings = updated;
            nextUpdateCheck = updated.UpdateIntervalHours > 0 ? DateTimeOffset.UtcNow.AddHours(updated.UpdateIntervalHours) : DateTimeOffset.MaxValue;
        }
        catch (Exception) { Message.Text = "Не удалось сохранить расписание обновлений."; }
    }

    private async Task CheckScheduledUpdatesAsync()
    {
        if (closing || busy || checkingUpdates || buildListRequest is not null || DateTimeOffset.UtcNow < nextUpdateCheck)
            return;
        if (!clientSettings.CheckUpdatesAtStartup && clientSettings.UpdateIntervalHours == 0)
            return;
        checkingUpdates = true;
        bool experimental = clientSettings.ExperimentalUpdates;
        nextUpdateCheck = clientSettings.UpdateIntervalHours > 0 ?
            DateTimeOffset.UtcNow.AddHours(clientSettings.UpdateIntervalHours) : DateTimeOffset.MaxValue;
        try
        {
            var builds = await GitHubUpdates.ListAsync(experimental, lifetime.Token);
            if (closing || experimental != clientSettings.ExperimentalUpdates)
                return;
            cachedBuilds = builds;
            ShowCachedBuilds(UpdateBuilds.SelectedItem as UpdateBuildChoice);
            var latest = builds.FirstOrDefault();
            if (latest is not null && latest.Version.CompareTo(GitHubUpdates.InstalledRelease) > 0 && notifiedUpdate != latest.Tag)
            {
                notifiedUpdate = latest.Tag;
                tray?.ShowBalloonTip(8000, "Обновление Linkway",
                    $"Доступна версия {latest.Version.DisplayName}. Нажмите, чтобы открыть обновления.",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
        }
        catch (Exception)
        {
            RecordEvent("Автоматическая проверка обновлений не завершилась.");
        }
        finally { checkingUpdates = false; }
    }
}
