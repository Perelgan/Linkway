using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace VPNDesktop;

public partial class MainWindow
{
    private bool selectingDnsPreset;

    private void InitializeDnsPresets()
    {
        DnsPresetBox.ItemsSource = DnsPresets.All;
        DnsPresetBox.SelectedIndex = 0;
    }

    private void DnsPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DnsPresetBox.SelectedItem is not DnsPreset { Protocol.Length: > 0 } preset) return;
        selectingDnsPreset = true;
        try
        {
            DnsProtocolBox.SelectedItem = DnsProtocolBox.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == preset.Protocol);
            DnsAddressBox.Text = preset.Address;
            DnsPortBox.Text = preset.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            DnsPathBox.Text = preset.Path.Length == 0 ? "/dns-query" : preset.Path;
            ClearDnsComposerStatus();
        }
        finally { selectingDnsPreset = false; }
    }

    private void UseCustomDnsPreset()
    {
        if (!selectingDnsPreset && DnsPresetBox is { SelectedIndex: > 0 }) DnsPresetBox.SelectedIndex = 0;
    }

    private string DnsProtocol => (DnsProtocolBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "https";

    private void DnsProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        UseCustomDnsPreset();
        ClearDnsComposerStatus();
        if (DnsPortBox is null || DnsPathPanel is null) return;
        DnsPortBox.Text = DnsEndpoint.DefaultPort(DnsProtocol).ToString(System.Globalization.CultureInfo.InvariantCulture);
        DnsPathPanel.Visibility = DnsProtocol == "https" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DnsScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearDnsComposerStatus();
        if (DnsDomainPanel is not null)
            DnsDomainPanel.Visibility = DnsScopeBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DnsInputChanged(object sender, TextChangedEventArgs e)
    {
        UseCustomDnsPreset();
        ClearDnsComposerStatus();
    }

    private void ClearDnsComposerStatus()
    {
        if (DnsComposerStatus is null) return;
        DnsComposerStatus.Text = "";
        DnsComposerStatus.Visibility = Visibility.Collapsed;
    }

    private void AddDnsServer(object sender, RoutedEventArgs e)
    {
        if (!DnsComposer.IsEnabled) return;
        try
        {
            string endpoint = DnsEndpoint.Compose(DnsProtocol, DnsAddressBox.Text, DnsPortBox.Text, DnsPathBox.Text);
            string resolvers = ResolversBox.Text, domains = DomainResolversBox.Text;
            if (DnsScopeBox.SelectedIndex == 1)
            {
                string domain = RoutingProfiles.Normalize(RouteMatch.DomainSuffix, DnsDomainBox.Text.Trim());
                var entries = domains.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => !string.Equals(line.Split('=', 2)[0].Trim(), domain, StringComparison.OrdinalIgnoreCase));
                domains = string.Join(Environment.NewLine, entries.Append(domain + "=" + endpoint));
            }
            else
            {
                var entries = resolvers.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (entries.Select(DnsEndpoint.Normalize).Contains(endpoint, StringComparer.Ordinal))
                    throw new IOException("Этот DNS-сервер уже есть в списке.");
                resolvers = string.Join(Environment.NewLine, entries.Append(endpoint));
            }
            _ = new NetworkOptions(Resolvers: resolvers, DomainResolvers: domains).ParseDns("https://1.1.1.1/dns-query", RoutingConfig.Main);
            ResolversBox.Text = resolvers;
            DomainResolversBox.Text = domains;
            DnsComposerStatus.Text = "Добавлено в список. Нажмите «Сохранить сетевые настройки», чтобы сохранить изменения.";
            DnsComposerStatus.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        }
        catch (Exception error) when (error is IOException or ArgumentException or UriFormatException)
        {
            DnsComposerStatus.Text = error.Message;
            DnsComposerStatus.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarning");
        }
        DnsComposerStatus.Visibility = Visibility.Visible;
    }
}
