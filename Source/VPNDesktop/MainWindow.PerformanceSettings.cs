using System.Globalization;
using System.IO;
using System.Windows;

namespace VPNDesktop;

public partial class MainWindow
{
    private bool performanceAvailable;
    private CoreKind performanceCore;

    private void LoadPerformanceSettings()
    {
        var options = clientSettings.Network?.Performance ?? new();
        TunStackBox.SelectedIndex = (int)options.Stack;
        TunMtuBox.Text = options.Mtu == 0 ? "" : options.Mtu.ToString(CultureInfo.InvariantCulture);
        MultiplexModeBox.SelectedIndex = (int)options.Multiplex;
        MultiplexProtocolBox.SelectedIndex = (int)options.Protocol;
        MultiplexStreamsBox.Text = options.Streams.ToString(CultureInfo.InvariantCulture);
    }

    internal void UpdatePerformanceControls(bool available, CoreKind core)
    {
        if (SavePerformanceButton is null) return;
        performanceAvailable = available;
        performanceCore = core;
        TunStackBox.IsEnabled = available && core != CoreKind.Xray;
        TunStackNote.Text = core == CoreKind.Xray ? "Xray использует собственный TUN: выбор стека недоступен. MTU можно изменить."
            : "Mixed использует системный стек для TCP и gVisor для UDP. Выбор зависит от сети и приложений.";
        TunMtuBox.IsEnabled = MultiplexModeBox.IsEnabled = SavePerformanceButton.IsEnabled = available;
        bool enabled = available && MultiplexModeBox.SelectedIndex == (int)MultiplexMode.Enabled;
        MultiplexProtocolBox.IsEnabled = enabled && core != CoreKind.Xray;
        MultiplexStreamsBox.IsEnabled = enabled;
        MultiplexNote.Text = core == CoreKind.Xray
            ? "Xray использует Mux.Cool для VMess/VLESS без Vision, а для XHTTP — встроенный XMUX. Vision и остальные протоколы сохраняют обычный режим. От 1 до 128 потоков; для выключенного XMUX каждое соединение обслуживает один поток без повторного использования."
            : "Включайте при поддержке сервером sing-mux. Применяется к VMess, VLESS без Vision, Trojan и Shadowsocks. Для XHTTP в Mihomo используется встроенное объединение соединений; выбор протокола на него не влияет. От 1 до 128 потоков. Mihomo требует версию 1.19.34 или новее.";
    }

    private void PerformanceModeChanged(object sender, RoutedEventArgs e) =>
        UpdatePerformanceControls(performanceAvailable, performanceCore);

    private async void SavePerformanceSettings(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (backgroundUnavailable) return;
        var network = (clientSettings.Network ?? new()) with { Performance = ReadPerformanceSettings() };
        await ApplyNetworkSettingsAsync(clientSettings with { Network = network });
        Message.Text = session is null ? "Параметры сохранены для следующего подключения."
            : session.Core == CoreKind.Mihomo ? "Мультиплексирование применено. Параметры TUN вступят в силу после переподключения."
            : "Параметры сохранены. Для применения переподключите VPN.";
    });

    internal PerformanceOptions ReadPerformanceSettings()
    {
        int mtu = 0;
        if (!string.IsNullOrWhiteSpace(TunMtuBox.Text) && !int.TryParse(TunMtuBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out mtu))
            throw new IOException("Введите целое число MTU или оставьте поле пустым.");
        int streams = clientSettings.Network?.Performance?.Streams ?? 8;
        if (MultiplexModeBox.SelectedIndex == (int)MultiplexMode.Enabled &&
            !int.TryParse(MultiplexStreamsBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out streams))
            throw new IOException("Введите целое число потоков от 1 до 128.");
        var options = new PerformanceOptions((TunStack)TunStackBox.SelectedIndex, mtu,
            (MultiplexMode)MultiplexModeBox.SelectedIndex, (MultiplexProtocol)MultiplexProtocolBox.SelectedIndex, streams);
        options.Validate();
        return options;
    }
}
