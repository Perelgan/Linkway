using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace VPNDesktop;

public partial class MainWindow
{
    private static readonly UpdateVersion FirstBackgroundRelease = UpdateVersion.Parse("1.4.0-beta.17")!;
    private ClientSettings clientSettings = new();
    private bool clientSettingsReadable;
    private bool settingsInitialized;
    private bool changingSections;
    private GitHubRelease[] cachedBuilds = [];
    private CancellationTokenSource? buildListRequest;
    private string? pendingUpdate;
    private bool killSwitch;

    private sealed record UpdateBuildChoice(GitHubRelease Release, bool Latest = false)
    {
        public string Label => Release.Version.DisplayName;

        public string DisplayName
        {
            get
            {
                string version = Label == GitHubUpdates.InstalledRelease.DisplayName
                    ? $"{Label} (установлена)" : Label;
                return Latest ? $"Последняя версия · {version}" : version;
            }
        }
    }

    private GitHubRelease? SelectedUpdate => (UpdateBuilds.SelectedItem as UpdateBuildChoice)?.Release;

    private IEnumerable<(SettingsColumns Columns, Button Button)> SectionPages()
    {
        foreach (var pair in new[]
        {
            (SettingsSections, ToggleSettingsSectionsButton), (ProfilesSections, ToggleProfilesSectionsButton),
            (CabinetSections, ToggleCabinetSectionsButton), (DiagnosticsSections, ToggleDiagnosticsSectionsButton)
        })
            if (pair.Item1 is not null && pair.Item2 is not null)
                yield return pair;
    }

    private IEnumerable<Expander> PageSections() => SectionPages()
        .SelectMany(page => page.Columns.Children.OfType<Expander>())
        .Concat(new[] { AdvancedNetworkSettings, CoreVersionsSection }.OfType<Expander>());

    internal Dictionary<string, bool> CaptureSectionStates() => PageSections()
        .ToDictionary(section => section.Name, section => section.IsExpanded, StringComparer.Ordinal);

    internal void RestoreSectionStates(IReadOnlyDictionary<string, bool>? states)
    {
        changingSections = true;
        try
        {
            foreach (var section in PageSections())
                if (states is not null && states.TryGetValue(section.Name, out bool expanded))
                    section.IsExpanded = expanded;
        }
        finally { changingSections = false; }
        UpdateSectionButtons();
    }

    private void UpdateSectionButtons()
    {
        foreach (var page in SectionPages())
            page.Button.Content = page.Columns.Children.OfType<Expander>().Any(section => section.Visibility != Visibility.Collapsed && section.IsExpanded)
                ? "Свернуть все" : "Развернуть все";
    }

    private void SaveSectionStates()
    {
        if (!settingsInitialized || changingSections)
            return;
        var updated = clientSettings with { ExpandedSections = CaptureSectionStates() };
        try
        {
            updated.Save();
            clientSettings = updated;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Message.Text = "Не удалось сохранить состояние разделов.";
        }
    }

    private void TogglePageSections(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SettingsColumns columns })
            return;
        var sections = columns.Children.OfType<Expander>().Where(section => section.Visibility != Visibility.Collapsed).ToArray();
        bool expand = !sections.Any(section => section.IsExpanded);
        changingSections = true;
        try
        {
            foreach (var section in sections)
                section.IsExpanded = expand;
        }
        finally { changingSections = false; }
        UpdateSectionButtons();
        SaveSectionStates();
    }

    private void PageSectionChanged(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource))
            return;
        UpdateSectionButtons();
        SaveSectionStates();
        e.Handled = true;
    }

    private void InitializeClientSettings()
    {
        try
        {
            clientSettings = ClientSettings.Load();
            clientSettingsReadable = true;
            var secured = clientSettings.EnsureLocalProxy();
            if (!ReferenceEquals(secured, clientSettings)) secured.Save();
            clientSettings = secured;
            localProxyCredentialsReady = true;
        }
        catch (Exception)
        {
            Message.Text = "Не удалось прочитать сохранённые настройки.";
        }
        (clientSettings.Tun ? TunMode : ProxyMode).IsChecked = true;
        ConnectionCore.SelectedIndex = (int)SelectedCore;
        BypassLan.IsChecked = clientSettings.DirectLan;
        KillSwitchToggle.IsChecked = clientSettings.KillSwitch;
        (clientSettings.ExperimentalUpdates ? ExperimentalUpdates : StableUpdates).IsChecked = true;
        AppVersionLabel.Text = $"Версия {GitHubUpdates.InstalledRelease.DisplayName}";
        cachedBuilds = GitHubUpdates.LoadCache();
        ShowCachedBuilds();
        if (!UpdateBuilds.HasItems)
            UpdateStatus.Text = "Нажмите «Проверить обновления», чтобы загрузить сборки.";
        LoadNetworkSettings();
        LoadDesktopSettings();
        ShowCurrentCoreBuilds();
        DeveloperModeToggle.IsChecked = clientSettings.DeveloperMode;
        UpdateLocalProxyControls();
        InitializeAppearance();
        ApplyServerDisplay();
        UpdateAtStartup.IsChecked = clientSettings.CheckUpdatesAtStartup;
        UpdateInterval.SelectedIndex = Math.Max(0, Array.IndexOf(UpdateHours, clientSettings.UpdateIntervalHours));
        RestoreSectionStates(clientSettings.ExpandedSections);
        settingsInitialized = true;
    }

    private void SaveRoutingSettings()
    {
        if (!settingsInitialized)
            return;
        var updated = clientSettings with
        {
            Tun = TunMode.IsChecked == true, DirectLan = BypassLan.IsChecked == true,
            KillSwitch = KillSwitchToggle.IsChecked == true
        };
        if (updated == clientSettings)
            return;
        try
        {
            updated.Save();
            clientSettings = updated;
        }
        catch (Exception)
        {
            Message.Text = "Настройки маршрутизации не удалось сохранить на диск.";
        }
    }

    private void UpdateSettingsControls(bool idle, bool connected)
    {
        UpdateNetworkSettingsControls(idle && !backgroundUnavailable, session?.Core ?? SelectedCore, AlternativeSession);
        ConnectionCore.IsEnabled = idle && !connected && !killSwitch && !backgroundUnavailable;
        bool alternative = (session?.Core ?? SelectedCore) != CoreKind.Mihomo;
        ConnectionCore.SelectedIndex = (int)(session?.Core ?? SelectedCore);
        SyncDashboardCore();
        ConnectionCoreNote.Visibility = alternative ? Visibility.Visible : Visibility.Collapsed;
        ConnectionCoreNote.Text = "Доступны режимы PROXY и TUN. " +
            "Ядро скачивается при первом подключении. Маршрутизация подписки преобразуется автоматически. " +
            ((session?.Core ?? SelectedCore) == CoreKind.SingBox ? "DNS можно изменить в разделе «DNS и выбор сервера»." :
                "Расширенные настройки DNS этого адаптера пока недоступны.");
        KillSwitchToggle.IsEnabled = idle && !connected && !killSwitch && !backgroundUnavailable && TunMode.IsChecked == true;
        KillSwitchRelease.IsEnabled = idle && !connected && killSwitch;
        KillSwitchRelease.Visibility = !connected && killSwitch ? Visibility.Visible : Visibility.Collapsed;
        KillSwitchNote.Text = runtimeUpdateGuard is not null
            ? "Ошибка обновления: сеть остаётся заблокированной до ручного восстановления. Если окно не запускается, используйте ярлык «Linkway — восстановление сети»."
            : killSwitch
            ? connected ? "Активен. Windows блокирует соединения приложений вне адаптера TUN."
                : "Соединение прервано. Блокировка снимется автоматически в течение 30 секунд; её можно снять сейчас."
            : "Для режима TUN. Защищает при обрыве соединения до 30 секунд. Ошибка подключения снимает блокировку сразу. После снятия трафик может идти напрямую.";
        StableUpdates.IsEnabled = idle;
        ExperimentalUpdates.IsEnabled = idle;
        UpdateBuilds.IsEnabled = idle && UpdateBuilds.HasItems;
        CheckUpdatesButton.IsEnabled = idle && buildListRequest is null;
        InstallUpdateButton.IsEnabled = idle && buildListRequest is null && SelectedUpdate is { } release
            && CanInstallUpdate(release);
        UpdateCoreControls(idle, connected);
        InstallUpdateButton.ToolTip = (SelectedUpdate is { } target ? UpdateBlockReason(target) : null)
            ?? (SelectedUpdate?.Manifest is not null
                ? "Скачивает изменившиеся файлы. Linkway откроется после установки."
                : "Скачивает архив сборки. Linkway откроется после установки.");
    }

    private async void ReleaseKillSwitch(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (runtimeUpdateGuard is not null) { StartNetworkRecovery(); return; }
        if (session is null && killSwitch)
        {
            retryAt = null;
            startupRetryUntil = null;
            await StopAsync();
            Message.Text = "Kill Switch снял блокировку сети.";
        }
    });

    private static bool SupportsBackgroundSession(GitHubRelease release) =>
        release.Version.CompareTo(FirstBackgroundRelease) >= 0;

    private string? UpdateBlockReason(GitHubRelease release)
    {
        if (release.Version.DisplayName == GitHubUpdates.InstalledRelease.DisplayName)
            return $"Сборка {release.Version.DisplayName} уже установлена. Нажмите «Проверить обновления», чтобы обновить список.";
        if (App.IsMachineInstallation && !HostProtocol.Elevated)
            return "Linkway установлен для всех пользователей. Для обновления запустите клиент от имени администратора.";
        if ((session is not null || killSwitch || backgroundUnavailable) && !SupportsBackgroundSession(release))
            return clientSettings.ExperimentalUpdates
                ? "Для установки при активном VPN выберите beta.17 или новее."
                : "Для обновления при активном VPN выберите экспериментальный канал.";
        return null;
    }

    private bool CanInstallUpdate(GitHubRelease release) => UpdateBlockReason(release) is null;

    private async void SelectUpdateChannel(object sender, RoutedEventArgs e)
    {
        if (!settingsInitialized || busy || closing)
            return;
        var updated = clientSettings with { ExperimentalUpdates = ReferenceEquals(sender, ExperimentalUpdates) };
        var previous = updated == clientSettings ? UpdateBuilds.SelectedItem as UpdateBuildChoice : null;
        if (updated != clientSettings)
        {
            try
            {
                updated.Save();
            }
            catch (Exception)
            {
                Message.Text = "Не удалось сохранить канал обновлений на диск.";
                (clientSettings.ExperimentalUpdates ? ExperimentalUpdates : StableUpdates).IsChecked = true;
                return;
            }
            clientSettings = updated;
        }

        await RefreshUpdateBuildsAsync(previous);
    }

    private async void CheckUpdates(object sender, RoutedEventArgs e)
    {
        if (!settingsInitialized || busy || closing || buildListRequest is not null)
            return;

        await RefreshUpdateBuildsAsync(UpdateBuilds.SelectedItem as UpdateBuildChoice);
    }

    private async Task RefreshUpdateBuildsAsync(UpdateBuildChoice? previous)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        buildListRequest?.Cancel();
        buildListRequest = request;
        ShowCachedBuilds(previous);
        UpdateControls();
        UpdateStatus.Text = "Проверяем список сборок на GitHub…";
        try
        {
            var builds = await GitHubUpdates.ListAsync(experimental: true, request.Token);
            request.Token.ThrowIfCancellationRequested();
            cachedBuilds = builds;
            GitHubUpdates.SaveCache(builds);
            ShowCachedBuilds(UpdateBuilds.SelectedItem as UpdateBuildChoice);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException
            or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException or FormatException)
        {
            UpdateStatus.Text = UpdateBuilds.HasItems
                ? "GitHub недоступен. Показан сохранённый список."
                : "Не удалось загрузить сборки с GitHub. Нажмите «Проверить обновления», чтобы повторить.";
        }
        finally
        {
            if (ReferenceEquals(buildListRequest, request))
            {
                buildListRequest = null;
                if (!closing)
                    UpdateControls();
            }
        }
    }

    private void ShowCachedBuilds(UpdateBuildChoice? previous = null)
    {
        var choices = GitHubUpdates.OrderReleases(cachedBuilds).Where(build => clientSettings.ExperimentalUpdates || build.Version.Prerelease is null)
            .Select(build => new UpdateBuildChoice(build)).ToList();
        if (choices.Count > 0)
            choices[0] = choices[0] with { Latest = true };

        UpdateBuilds.ItemsSource = choices;
        UpdateBuilds.SelectedItem = previous is { Latest: false }
            ? choices.FirstOrDefault(choice => !choice.Latest && choice.Label == previous.Label)
                ?? choices.FirstOrDefault()
            : choices.FirstOrDefault();
        ShowBuildStatus();
    }

    private void UpdateBuildChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!settingsInitialized || busy)
            return;
        ShowBuildStatus();
        UpdateControls();
    }

    private void ShowBuildStatus()
    {
        if (UpdateBuilds.SelectedItem is not UpdateBuildChoice choice)
        {
            UpdateStatus.Text = UpdateBuilds.HasItems ? "Выберите сборку для установки." : "В этом канале пока нет доступных сборок.";
            return;
        }

        var installed = GitHubUpdates.InstalledRelease;
        var build = choice.Release;
        UpdateStatus.Text = UpdateBlockReason(build) ?? (build.Version.CompareTo(installed) switch
        {
            < 0 => $"Вы выбрали более раннюю сборку {choice.Label}.",
            _ => $"Готово к установке сборки {choice.Label}. Интерфейс перезапустится."
        });
    }

    private async void DownloadUpdate(object sender, RoutedEventArgs e)
    {
        string? prepared = null;
        await RunAsync(async () =>
        {
            if (buildListRequest is not null || UpdateBuilds.SelectedItem is not UpdateBuildChoice choice ||
                !CanInstallUpdate(choice.Release))
                return;
            UpdateStatus.Text = $"Загружаем сборку {choice.Label}…";
            var progress = new Progress<int>(percent =>
            {
                if (busy && !closing)
                    UpdateStatus.Text = percent == 100 ? "Проверяем и распаковываем обновление…" : $"Загрузка · {percent}%";
            });
            try
            {
                prepared = await GitHubUpdates.PrepareAsync(choice.Release, progress, lifetime.Token);
            }
            catch
            {
                UpdateStatus.Text = "Загрузка или подготовка обновления не завершилась.";
                throw;
            }
        });
        if (prepared is null)
            return;
        if (closing)
        {
            GitHubUpdates.Discard(prepared);
            return;
        }
        pendingUpdate = prepared;
        Close();
    }

    private void InstallPendingUpdate()
    {
        if (pendingUpdate is not { } stage)
            return;
        try
        {
            GitHubUpdates.StartInstaller(stage);
            pendingUpdate = null;
        }
        catch (Exception)
        {
            CancelPendingUpdate();
            MessageBox.Show("Не удалось запустить установщик. Текущая версия осталась на месте.",
                "Linkway", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CancelPendingUpdate()
    {
        if (pendingUpdate is { } stage)
            GitHubUpdates.Discard(stage);
        pendingUpdate = null;
    }
}
