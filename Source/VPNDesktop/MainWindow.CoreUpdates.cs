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
    private CoreKind VersionCore => (CoreKind)Math.Clamp(CoreVersionKind.SelectedIndex, 0, 2);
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

    private void ShowCoreBuilds(MihomoRelease[] releases)
    {
        mihomoBuilds = releases;
        ShowCurrentCoreBuilds();
    }

    private void CoreVersionKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!settingsInitialized || busy)
            return;
        CoreUpdateStatus.Text = "";
        ShowCurrentCoreBuilds();
        UpdateCoreControls(!closing, session is not null);
    }

    internal void ShowCurrentCoreBuilds()
    {
        CoreKind kind = VersionCore;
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
        CoreBuilds.ItemsSource = choices;
        CoreBuilds.SelectedItem = useDefault ? choices[0] : choices.Skip(1).FirstOrDefault(choice => choice.Version == active);
        UpdateCoreVersionLabel();
    }

    private void UpdateCoreVersionLabel() => CoreVersionLabel.Text = session is { } core && core.Core == VersionCore
        ? $"{CoreName(VersionCore)} · работает v{core.CoreVersion}"
        : $"{CoreName(VersionCore)} · выбрано v{ActiveCoreVersion(VersionCore).ToString(3)}";

    private void UpdateCoreControls(bool idle, bool connected)
    {
        CoreBuilds.IsEnabled = FindCoreBuildsButton.IsEnabled = CoreVersionKind.IsEnabled = idle;
        UpdateCoreVersionLabel();
        InstallCoreBuildButton.IsEnabled = idle && !connected && !killSwitch && !backgroundUnavailable && serverCheckCancellation is null &&
            CoreBuilds.SelectedItem is CoreChoice choice &&
            (choice.Version != ActiveCoreVersion(VersionCore) || choice.Default && !DefaultCoreSelected(VersionCore));
        InstallCoreBuildButton.ToolTip = connected || killSwitch
            ? "Отключите VPN и снимите блокировку сети перед сменой ядра."
            : "Выбранная версия будет использована при следующем подключении этим ядром.";
    }

    private void CoreBuildChanged(object sender, SelectionChangedEventArgs e)
    {
        if (settingsInitialized && !busy)
            UpdateCoreControls(!closing, session is not null);
    }

    private async void FindCoreBuilds(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        CoreKind kind = VersionCore;
        CoreUpdateStatus.Text = $"Загружаем список версий {CoreName(kind)}…";
        try
        {
            int count;
            if (kind == CoreKind.Mihomo)
            {
                mihomoBuilds = await MihomoVersions.ListAsync(lifetime.Token);
                count = mihomoBuilds.Length;
            }
            else
            {
                var releases = await AlternativeCoreVersions.ListAsync(kind, lifetime.Token);
                alternativeBuilds[kind] = releases;
                count = releases.Length;
            }
            ShowCurrentCoreBuilds();
            CoreUpdateStatus.Text = count == 0 ? "Подходящие стабильные Windows x64-версии не найдены." : "";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or
            IOException or InvalidOperationException or KeyNotFoundException)
        {
            if (!closing)
                CoreUpdateStatus.Text = $"Не удалось загрузить список версий {CoreName(kind)}.";
        }
    });

    private async void InstallCoreBuild(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (session is not null || killSwitch || backgroundUnavailable || serverCheckCancellation is not null ||
            CoreBuilds.SelectedItem is not CoreChoice choice)
            return;
        CoreKind kind = VersionCore;
        CoreUpdateStatus.Text = choice.Default ? "Выбираем рекомендуемое ядро…" : $"Загружаем и проверяем ядро {CoreName(kind)}…";
        try
        {
            if (kind == CoreKind.Mihomo)
                await Task.Run(() => MihomoVersions.SelectAsync(choice.Mihomo, lifetime.Token), lifetime.Token);
            else
                await Task.Run(() => AlternativeCoreVersions.SelectAsync(kind, choice.Alternative, lifetime.Token), lifetime.Token);
            ShowCurrentCoreBuilds();
            CoreUpdateStatus.Text = $"{CoreName(kind)} v{ActiveCoreVersion(kind).ToString(3)} выбрано.";
        }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or
            OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            if (!closing)
                CoreUpdateStatus.Text = error is IOException && error.GetType() == typeof(IOException)
                    ? error.Message : "Не удалось установить ядро. Продолжит использоваться прежняя версия.";
        }
    });
}
