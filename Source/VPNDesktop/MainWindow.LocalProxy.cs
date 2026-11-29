using System.IO;
using System.Reflection;
using System.Windows;

namespace VPNDesktop;

public partial class MainWindow
{
    private bool localProxyCredentialsReady;

    private static string ProxyCredentialVersion => typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? GitHubUpdates.InstalledRelease.ToString();

    private void UpdateLocalProxyControls()
    {
        DeveloperSection.Visibility = LocalProxyDeveloperPanel.Visibility = clientSettings.DeveloperMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateSectionButtons();
        RegenerateLocalProxyButton.IsEnabled = session is null && !backgroundUnavailable && !busy;
        CopyLocalProxyUsernameButton.IsEnabled = CopyLocalProxyPasswordButton.IsEnabled = !busy && !backgroundUnavailable;
        LocalProxyStatus.Text = session is null ? "Новый пароль будет использоваться при следующем подключении."
            : "Для пересоздания пароля отключите VPN. Скопированные данные относятся к текущему сеансу.";
    }

    private LocalProxyCredentials VisibleProxyCredentials => session?.LocalProxy ?? clientSettings.LocalProxy;

    private async void CopyLocalProxyUsername(object sender, RoutedEventArgs e) => await CopyLocalProxyAsync(password: false);

    private async void CopyLocalProxyPassword(object sender, RoutedEventArgs e) => await CopyLocalProxyAsync(password: true);

    private Task CopyLocalProxyAsync(bool password) => RunAsync(() =>
    {
        if (!clientSettings.DeveloperMode) return Task.CompletedTask;
        try { Clipboard.SetText(password ? VisibleProxyCredentials.Password : VisibleProxyCredentials.Username); }
        catch (System.Runtime.InteropServices.COMException) { throw new IOException("Не удалось скопировать данные: буфер обмена занят."); }
        Message.Text = password ? "Пароль локального прокси скопирован." : "Логин локального прокси скопирован.";
        return Task.CompletedTask;
    });

    private async void RegenerateLocalProxyPassword(object sender, RoutedEventArgs e) => await RunAsync(() =>
    {
        if (!clientSettings.DeveloperMode || session is not null || backgroundUnavailable || HostProtocol.Exists())
            throw new IOException("Отключите VPN перед пересозданием пароля локального прокси.");
        var updated = clientSettings with { LocalProxy = LocalProxyCredentials.Generate(), LocalProxyVersion = ProxyCredentialVersion };
        updated.Save();
        clientSettings = updated;
        localProxyCredentialsReady = true;
        LocalProxyStatus.Text = "Создан и сохранён новый пароль. Обновите его в приложениях, использующих режим PROXY.";
        Message.Text = "Пароль локального прокси пересоздан.";
        return Task.CompletedTask;
    });
}
