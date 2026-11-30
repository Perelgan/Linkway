using System.Windows;

namespace VPNDesktop;

public partial class MainWindow
{
    internal void UpdateNetworkSettingsControls(bool available, CoreKind core, bool reconnect)
    {
        UpdatePerformanceControls(available, core);
        bool dnsSupported = core is CoreKind.Mihomo or CoreKind.SingBox;
        // Keep the section readable and expandable; restrict individual editors only.
        ServerStrategyBox.IsEnabled = available && dnsSupported;
        ((System.Windows.Controls.ComboBoxItem)ServerStrategyBox.Items[3]).IsEnabled = core != CoreKind.SingBox;
        FakeIpToggle.IsEnabled = GeoRefreshToggle.IsEnabled = available && core == CoreKind.Mihomo;
        FakeIpToggle.ToolTip = GeoRefreshToggle.ToolTip = core == CoreKind.Mihomo ? null : "Этот параметр пока применяется только к Mihomo.";
        ResolversBox.IsReadOnly = DomainResolversBox.IsReadOnly = !available || !dnsSupported;
        DnsComposer.IsEnabled = available && dnsSupported;
        RuleSetsBox.IsReadOnly = !available;
        SaveNetworkButton.IsEnabled = available;
        NetworkSettingsNote.Text = !available ? "Изменение настроек временно недоступно: дождитесь завершения текущей операции или восстановления связи с VPN." : core switch
        {
            CoreKind.SingBox => "DNS и правила по доменам применяются к sing-box. Fake-IP и обновление GeoIP/GeoSite этим адаптером пока не используются. " +
                (reconnect ? "После сохранения переподключите VPN." : "Изменения вступят в силу при следующем подключении."),
            CoreKind.Xray => "Для Xray здесь доступны наборы правил. Настройка DNS этого адаптера пока недоступна; текущий DNS — 1.1.1.1 через DoH. После сохранения переподключите VPN.",
            _ => ""
        };
        NetworkSettingsNote.Visibility = NetworkSettingsNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LoadNetworkSettings()
    {
        var network = clientSettings.Network ?? new();
        ServerStrategyBox.SelectedIndex = Enum.IsDefined(network.Strategy) ? (int)network.Strategy : 0;
        FakeIpToggle.IsChecked = network.FakeIp;
        GeoRefreshToggle.IsChecked = network.RefreshGeoData;
        ResolversBox.Text = network.Resolvers;
        DomainResolversBox.Text = network.DomainResolvers;
        RuleSetsBox.Text = network.RuleSets;
        LoadPerformanceSettings();
    }

    private async void SaveNetworkSettings(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (backgroundUnavailable)
            return;
        var network = (clientSettings.Network ?? new()) with { Strategy = (ServerStrategy)ServerStrategyBox.SelectedIndex,
            FakeIp = FakeIpToggle.IsChecked == true, RefreshGeoData = GeoRefreshToggle.IsChecked == true,
            Resolvers = ResolversBox.Text.Trim(), DomainResolvers = DomainResolversBox.Text.Trim(), RuleSets = RuleSetsBox.Text.Trim() };
        _ = network.ParseDns("https://1.1.1.1/dns-query", RoutingConfig.Main);
        _ = network.ParseRuleSets(RoutingConfig.Main).ToArray();
        if ((session?.Core ?? SelectedCore) == CoreKind.SingBox)
        {
            _ = SingBoxDns.Build(network);
            if (network.Strategy == ServerStrategy.Balance)
                throw new System.IO.IOException("Балансировка нагрузки пока не поддерживается адаптером sing-box. Выберите другой режим выбора сервера.");
        }
        await ApplyNetworkSettingsAsync(clientSettings with { Network = network });
    });

    private async Task ApplyNetworkSettingsAsync(ClientSettings updated)
    {
        if (session is { Core: CoreKind.Mihomo } core && activeServer is { } primary)
        {
            Message.Text = "Применяем сетевые настройки…";
            await ApplyLiveRoutingAsync(core, SessionConfiguration(primary, routing.Active, updated), updated.Save);
            ResetConnectionHealth();
        }
        else
            updated.Save();
        clientSettings = updated;
        UpdateActiveServerRow();
        Message.Text = session is null ? "Сетевые настройки сохранены для следующего подключения."
            : AlternativeSession ? "Сетевые настройки сохранены. Для применения переподключите VPN."
            : "Сетевые настройки применены к текущему подключению.";
    }

    private async void BypassLanChanged(object sender, RoutedEventArgs e)
    {
        if (!settingsInitialized || changingList || busy || closing || backgroundUnavailable)
            return;
        var updated = clientSettings with { DirectLan = BypassLan.IsChecked == true };
        if (updated == clientSettings)
            return;
        await RunAsync(async () =>
        {
            try { await ApplyNetworkSettingsAsync(updated); }
            finally { BypassLan.IsChecked = clientSettings.DirectLan; }
        });
    }
}
