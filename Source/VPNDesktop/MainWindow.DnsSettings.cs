using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace VPNDesktop;

public partial class MainWindow
{
    private bool selectingDnsPreset;

    private void InitializeDnsPresets()
    {
        RefreshDnsPresets(DnsPresetBox, "cloudflare");
        RefreshDnsPresets(DnsBackupPresetBox, "google");
    }

    private void RefreshDnsPresets(ComboBox box, string? key = null)
    {
        key ??= (box.SelectedItem as DnsPreset)?.Key;
        var choices = DnsPresets.ForProtocol(DnsProtocol);
        var selected = choices.FirstOrDefault(item => item.Key == key)
            ?? choices.FirstOrDefault(item => item.Key == key?.Replace("-secondary", "", StringComparison.Ordinal)) ?? choices[0];
        if (selected.Key == "custom" && key is not (null or "custom"))
            (box == DnsBackupPresetBox ? DnsBackupAddressBox : DnsAddressBox).Clear();
        box.ItemsSource = choices;
        box.SelectedItem = selected;
    }

    private void DnsPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        var box = (ComboBox)sender;
        bool backup = box == DnsBackupPresetBox;
        (backup ? DnsBackupCustomPanel : DnsPrimaryCustomPanel).Visibility = box.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (box.SelectedItem is not DnsPreset { Address.Length: > 0 } preset) return;
        selectingDnsPreset = true;
        try
        {
            (backup ? DnsBackupAddressBox : DnsAddressBox).Text = preset.Address;
            (backup ? DnsBackupPortBox : DnsPortBox).Text = DnsEndpoint.DefaultPort(DnsProtocol).ToString(System.Globalization.CultureInfo.InvariantCulture);
            (backup ? DnsBackupPathBox : DnsPathBox).Text = "/dns-query";
            ClearDnsComposerStatus();
        }
        finally { selectingDnsPreset = false; }
    }

    private string DnsProtocol => (DnsProtocolBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "https";

    private void DnsProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearDnsComposerStatus();
        if (DnsBackupPathPanel is null) return;
        // Changing transport must preserve provider selections.
        selectingDnsPreset = true;
        try
        {
            DnsPortBox.Text = DnsBackupPortBox.Text = DnsEndpoint.DefaultPort(DnsProtocol).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        finally { selectingDnsPreset = false; }
        DnsPathPanel.Visibility = DnsBackupPathPanel.Visibility = DnsProtocol == "https" ? Visibility.Visible : Visibility.Collapsed;
        RefreshDnsPresets(DnsPresetBox);
        RefreshDnsPresets(DnsBackupPresetBox);
    }

    private void DnsScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearDnsComposerStatus();
        if (DnsDomainPanel is not null)
            DnsDomainPanel.Visibility = DnsScopeBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DnsInputChanged(object sender, TextChangedEventArgs e)
    {
        if (!selectingDnsPreset)
        {
            ComboBox? box = sender == DnsAddressBox || sender == DnsPortBox || sender == DnsPathBox ? DnsPresetBox
                : sender == DnsBackupAddressBox || sender == DnsBackupPortBox || sender == DnsBackupPathBox ? DnsBackupPresetBox : null;
            if (box is { SelectedIndex: > 0 }) box.SelectedIndex = 0;
        }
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
            // Validate the complete pair before changing either list.
            string primary = DnsEndpoint.Compose(DnsProtocol, DnsAddressBox.Text, DnsPortBox.Text, DnsPathBox.Text);
            string backup = DnsEndpoint.Compose(DnsProtocol, DnsBackupAddressBox.Text, DnsBackupPortBox.Text, DnsBackupPathBox.Text);
            if (DnsEndpoint.Identity(primary).Equals(DnsEndpoint.Identity(backup)))
                throw new IOException("Выберите разные основной и запасной DNS-серверы.");
            string resolvers = ResolversBox.Text, domains = DomainResolversBox.Text;
            if (DnsScopeBox.SelectedIndex == 1)
            {
                string domain = RoutingProfiles.Normalize(RouteMatch.DomainSuffix, DnsDomainBox.Text.Trim());
                var entries = domains.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => !string.Equals(line.Split('=', 2)[0].Trim(), domain, StringComparison.OrdinalIgnoreCase));
                domains = string.Join(Environment.NewLine, entries.Append(domain + "=" + primary + " | " + backup));
            }
            else
            {
                var entries = resolvers.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                resolvers = string.Join(Environment.NewLine, entries.Append(primary).Append(backup).DistinctBy(DnsEndpoint.Identity));
            }
            _ = new NetworkOptions(Resolvers: resolvers, DomainResolvers: domains).ParseDns("https://1.1.1.1/dns-query", RoutingConfig.Main);
            ResolversBox.Text = resolvers;
            DomainResolversBox.Text = domains;
            DnsComposerStatus.Text = "Пара добавлена: оба DNS используются одновременно. Нажмите «Сохранить сетевые настройки».";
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
