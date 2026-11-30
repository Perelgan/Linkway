using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace VPNDesktop;

public partial class MainWindow
{
    private CoreKind SelectedCore => Enum.IsDefined(clientSettings.Core) ? clientSettings.Core : CoreKind.Mihomo;
    private bool AlternativeSession => session is { Core: not CoreKind.Mihomo };
    private bool syncingDashboardCore;

    private void DashboardCoreChanged(object sender, RoutedEventArgs e)
    {
        if (syncingDashboardCore || !settingsInitialized || sender is not RadioButton { Tag: string tag })
            return;
        if (ConnectionCore.IsEnabled)
            ConnectionCore.SelectedIndex = int.Parse(tag);
        else
            SyncDashboardCore();
    }

    private void SyncDashboardCore()
    {
        syncingDashboardCore = true;
        try
        {
            var buttons = new[] { DashboardMihomo, DashboardSingBox, DashboardXray };
            foreach (var button in buttons)
                button.IsEnabled = ConnectionCore.IsEnabled;
            buttons[(int)(session?.Core ?? SelectedCore)].IsChecked = true;
            DashboardCoreSwitch.ToolTip = ConnectionCore.IsEnabled ? "Ядро подключения"
                : "Для смены ядра сначала отключите VPN и снимите блокировку Kill Switch.";
        }
        finally { syncingDashboardCore = false; }
    }
    private static string CoreName(CoreKind core) => core switch
    {
        CoreKind.SingBox => "sing-box",
        CoreKind.Xray => "Xray",
        _ => "Mihomo"
    };

    private async void ConnectionCoreChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!settingsInitialized || busy || closing || session is not null)
            return;
        var selected = (CoreKind)Math.Clamp(ConnectionCore.SelectedIndex, 0, 2);
        if (selected == SelectedCore)
            return;
        await RunAsync(() =>
        {
            try
            {
                var updated = clientSettings with { Core = selected };
                updated.Save();
                clientSettings = updated;
                ResetConnectionHealth();
                Message.Text = "";
            }
            finally { ConnectionCore.SelectedIndex = (int)SelectedCore; }
            return Task.CompletedTask;
        });
    }

    private readonly Dictionary<CoreKind, AlternativeCoreRelease[]> alternativeBuilds = new();
    private MihomoRelease[] mihomoBuilds = [];
    private IEnumerable<(CoreKind Kind, CoreVersionPicker Picker)> CorePickers()
    {
        foreach (var item in new[] { (CoreKind.Mihomo, MihomoCorePicker), (CoreKind.SingBox, SingBoxCorePicker), (CoreKind.Xray, XrayCorePicker) })
            if (item.Item2 is not null)
                yield return item;
    }
    private CoreKind PickerKind(CoreVersionPicker picker) => CorePickers().First(item => ReferenceEquals(item.Picker, picker)).Kind;
    private sealed record CoreChoice(Version Version, string Label, MihomoRelease? Mihomo = null, AlternativeCoreRelease? Alternative = null)
    {
        public bool Default => Mihomo is null && Alternative is null;
    }

    private static Version DefaultCoreVersion(CoreKind kind) => kind switch
    {
        CoreKind.SingBox => new(SingBoxInstallation.Version), CoreKind.Xray => new(XrayInstallation.Version),
        _ => MihomoVersions.BundledVersion
    };
    private static Version ActiveCoreVersion(CoreKind kind) => kind == CoreKind.Mihomo
        ? MihomoVersions.Active.Version : AlternativeCoreVersions.Selected(kind)?.Version ?? DefaultCoreVersion(kind);
    private static bool DefaultCoreSelected(CoreKind kind) => kind == CoreKind.Mihomo
        ? MihomoVersions.Active.Bundled : AlternativeCoreVersions.Selected(kind) is null;

    internal void ShowCoreBuilds(MihomoRelease[] releases)
    {
        mihomoBuilds = releases;
        ShowCurrentCoreBuilds(CoreKind.Mihomo);
    }

    internal void ShowAlternativeCoreBuilds(CoreKind kind, AlternativeCoreRelease[] releases)
    {
        alternativeBuilds[kind] = releases;
        ShowCurrentCoreBuilds(kind);
    }

    internal void ShowCurrentCoreBuilds()
    {
        foreach (var item in CorePickers())
            ShowCurrentCoreBuilds(item.Kind);
    }

    internal void ShowCurrentCoreBuilds(CoreKind kind)
    {
        var picker = CorePickers().First(item => item.Kind == kind).Picker;
        Version bundled = DefaultCoreVersion(kind);
        var choices = new List<CoreChoice> { new(bundled, $"{(kind == CoreKind.Mihomo ? "Комплектное ядро" : "Рекомендуемая версия")} · v{bundled.ToString(3)}") };
        if (kind == CoreKind.Mihomo)
        {
            for (int index = 0; index < mihomoBuilds.Length; index++)
            {
                var release = mihomoBuilds[index];
                choices.Add(new(release.Version, $"{(index == 0 ? "Последняя стабильная · " : "")}v{release.Version.ToString(3)}", Mihomo: release));
            }
        }
        else
        {
            var releases = alternativeBuilds.GetValueOrDefault(kind) ?? [];
            for (int index = 0; index < releases.Length; index++)
            {
                var release = releases[index];
                choices.Add(new(release.Version, $"{(index == 0 ? "Последняя стабильная · " : "")}v{release.Version.ToString(3)}", Alternative: release));
            }
            if (AlternativeCoreVersions.Selected(kind) is { } selected && !choices.Any(choice => choice.Alternative?.Version == selected.Version))
                choices.Add(new(selected.Version, $"Выбранная версия · v{selected.Version.ToString(3)}", Alternative: selected));
        }
        bool useDefault = DefaultCoreSelected(kind);
        Version active = ActiveCoreVersion(kind);
        picker.Builds.ItemsSource = choices;
        picker.Builds.SelectedItem = useDefault ? choices[0] : choices.Skip(1).FirstOrDefault(choice => choice.Version == active);
        UpdateCoreVersionLabel(kind, picker);
    }

    private void UpdateCoreVersionLabel(CoreKind kind, CoreVersionPicker picker) => picker.VersionLabel.Text = session is { } core && core.Core == kind
        ? $"Работает v{core.CoreVersion}" : $"Выбрано v{ActiveCoreVersion(kind).ToString(3)}";

    private void UpdateCoreControls(bool idle, bool connected)
    {
        foreach (var (kind, picker) in CorePickers())
        {
            picker.Builds.IsEnabled = picker.FindButton.IsEnabled = idle;
            UpdateCoreVersionLabel(kind, picker);
            picker.InstallButton.IsEnabled = idle && !connected && !killSwitch && !backgroundUnavailable && serverCheckCancellation is null &&
                picker.Builds.SelectedItem is CoreChoice choice &&
                (choice.Version != ActiveCoreVersion(kind) || choice.Default && !DefaultCoreSelected(kind));
            picker.InstallButton.ToolTip = connected || killSwitch
                ? "Отключите VPN и снимите блокировку сети перед сменой ядра."
                : "Выбранная версия будет использована при следующем подключении этим ядром.";
        }
    }

    private void CoreBuildChanged(object sender, SelectionChangedEventArgs e)
    {
        if (settingsInitialized && !busy)
            UpdateCoreControls(!closing, session is not null);
    }

    private async void FindCoreBuilds(object sender, RoutedEventArgs e)
    {
        if (sender is not CoreVersionPicker picker)
            return;
        CoreKind kind = PickerKind(picker);
        await RunAsync(async () =>
        {
            picker.Status.Text = $"Загружаем список версий {CoreName(kind)}…";
            try
            {
                int count;
                if (kind == CoreKind.Mihomo)
                {
                    var releases = await MihomoVersions.ListAsync(lifetime.Token);
                    ShowCoreBuilds(releases);
                    count = releases.Length;
                }
                else
                {
                    var releases = await AlternativeCoreVersions.ListAsync(kind, lifetime.Token);
                    ShowAlternativeCoreBuilds(kind, releases);
                    count = releases.Length;
                }
                picker.Status.Text = count == 0 ? "Подходящие стабильные Windows x64-версии не найдены." : "";
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or
                IOException or InvalidOperationException or KeyNotFoundException)
            {
                if (!closing)
                    picker.Status.Text = $"Не удалось загрузить список версий {CoreName(kind)}.";
            }
        });
    }

    private async void InstallCoreBuild(object sender, RoutedEventArgs e)
    {
        if (sender is not CoreVersionPicker picker)
            return;
        CoreKind kind = PickerKind(picker);
        await RunAsync(async () =>
        {
            if (session is not null || killSwitch || backgroundUnavailable || serverCheckCancellation is not null ||
                picker.Builds.SelectedItem is not CoreChoice choice)
                return;
            picker.Status.Text = choice.Default ? "Выбираем рекомендуемое ядро…" : $"Загружаем и проверяем ядро {CoreName(kind)}…";
            try
            {
                if (kind == CoreKind.Mihomo)
                    await Task.Run(() => MihomoVersions.SelectAsync(choice.Mihomo, lifetime.Token), lifetime.Token);
                else
                    await Task.Run(() => AlternativeCoreVersions.SelectAsync(kind, choice.Alternative, lifetime.Token), lifetime.Token);
                ShowCurrentCoreBuilds(kind);
                picker.Status.Text = $"{CoreName(kind)} v{ActiveCoreVersion(kind).ToString(3)} выбрано.";
            }
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or
                OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                if (!closing)
                    picker.Status.Text = error is IOException && error.GetType() == typeof(IOException)
                        ? error.Message : "Не удалось установить ядро. Продолжит использоваться прежняя версия.";
            }
        });
    }
}
