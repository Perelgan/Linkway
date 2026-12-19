using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;

namespace Linkway;

public partial class MainWindow
{
    private CabinetSession? cabinetSession;
    private string? cabinetAccessToken;
    private CancellationTokenSource? telegramLogin;
    private CabinetApi cabinetApi = new();

    private async void RestoreCabinetOnLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= RestoreCabinetOnLoad;
        await RunAsync(RestoreBackgroundSessionAsync);
        if (runtimeUpdateGuard is not null) return;
        await RunCabinetAsync(async () =>
        {
            cabinetSession = CabinetSession.Load();
            if (cabinetSession is not null)
                await SyncCabinetAsync();
        });
        if (windowsStartup && session is null && !backgroundUnavailable &&
            (SelectedServer is not null || cabinetSession is not null))
        {
            startupRetryUntil = DateTimeOffset.UtcNow.AddMinutes(2);
            nextStartupAttempt = DateTimeOffset.UtcNow.AddSeconds(15);
        }
        if ((clientSettings.AutoConnect || windowsStartup) && session is null && SelectedServer is not null)
            await RunAsync(ConnectAutomaticallyAsync);
    }

    private void UpdateCabinetControls(bool idle, bool connected)
    {
        bool signedIn = cabinetSession is not null;
        CabinetLoginForm.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        CabinetAccountActions.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        CabinetLoginForm.IsEnabled = idle && !connected && profilesReadable;
        SyncCabinetButton.IsEnabled = signedIn && idle && profilesReadable;
        CabinetSubscriptionsNote.Text = signedIn
            ? cabinetPlans.Length == 0 ? "В аккаунте пока нет подписок. Обновите список или выберите тариф."
                : "Здесь показаны все подписки, включая истёкшие и приостановленные."
            : "Войдите в аккаунт, чтобы загрузить свои подписки.";
        SignOutCabinetButton.IsEnabled = idle;
        CancelTelegramLoginButton.Visibility = telegramLogin is null ? Visibility.Collapsed : Visibility.Visible;
        CancelTelegramLoginButton.IsEnabled = telegramLogin is { IsCancellationRequested: false } && !closing;
        CabinetAccountName.Text = cabinetSession?.Account ?? "";
        UpdateCabinetCommerceControls(idle, signedIn);
    }

    private async void CabinetPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await LoginCabinetEmailAsync();
        }
    }

    private async void LoginCabinetEmail(object sender, RoutedEventArgs e) => await LoginCabinetEmailAsync();

    private Task LoginCabinetEmailAsync() => RunCabinetAsync(async () =>
    {
        string email = CabinetEmailBox.Text.Trim();
        string password = CabinetPasswordBox.Password;
        if (email.Length == 0 || password.Length == 0)
            throw new IOException("Введите email и пароль от кабинета.");
        CabinetPasswordBox.Clear();
        CabinetStatus.Text = "Входим в аккаунт…";
        var tokens = await cabinetApi.LoginAsync(email, password, lifetime.Token);
        await CompleteCabinetLoginAsync(tokens, email);
    });

    private async void LoginCabinetTelegram(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        var api = cabinetApi;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        telegramLogin = pending;
        UpdateControls();
        try
        {
            CabinetStatus.Text = "Получаем ссылку на Telegram-бота…";
            var challenge = await api.RequestTelegramAsync(pending.Token);
            if (challenge.BotUsername is not { } bot || !Regex.IsMatch(bot, @"\A[A-Za-z0-9_]{5,32}\z")
                || challenge.Token is not { } token || !Regex.IsMatch(token, @"\A[A-Za-z0-9_-]{16,56}\z")
                || challenge.ExpiresIn <= 0)
                throw new IOException("Кабинет вернул некорректную ссылку на Telegram-бота.");

            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Min(challenge.ExpiresIn, 300));
            Process.Start(new ProcessStartInfo($"https://t.me/{bot}?start=webauth_{token}") { UseShellExecute = true });
            CabinetStatus.Text = "Откройте бота в Telegram и подтвердите вход.";
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), pending.Token);
                if (await api.PollTelegramAsync(token, pending.Token) is { } result)
                {
                    pending.Token.ThrowIfCancellationRequested();
                    await CompleteCabinetLoginAsync(result, "Telegram");
                    return;
                }
            }
            throw new IOException("Время подтверждения истекло. Начните вход заново.");
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested && !closing)
        {
            SetCabinetStatus("Вход через Telegram отменён.");
        }
        finally { telegramLogin = null; }
    });

    private void CancelTelegramLogin(object sender, RoutedEventArgs e)
    {
        telegramLogin?.Cancel();
        UpdateControls();
    }

    private async Task CompleteCabinetLoginAsync(CabinetApi.Tokens tokens, string fallback)
    {
        ValidateCabinetTokens(tokens);
        string account = tokens.User?.Email ?? tokens.User?.Username ?? tokens.User?.FirstName ?? fallback;
        var saved = new CabinetSession(CabinetApi.Site.AbsoluteUri, account, tokens.RefreshToken);
        saved.Save();
        cabinetSession = saved;
        cabinetAccessToken = tokens.AccessToken;
        UpdateControls();
        await SyncCabinetAsync(openConnectionPage: true);
    }

    private async void RefreshCabinet(object sender, RoutedEventArgs e) =>
        await RunCabinetAsync(() => SyncCabinetAsync(refreshAccount: true));

    private async void SignOutCabinet(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (cabinetSession is not { } saved)
            return;
        await ClearCabinetSessionAsync();
        try { await cabinetApi.LogoutAsync(saved.RefreshToken, lifetime.Token); }
        catch (Exception error) when (error is IOException or CabinetApiException)
        {
            SetCabinetStatus("Вы вышли из аккаунта на этом устройстве. Кабинет не подтвердил отзыв сессии.");
            return;
        }
        SetCabinetStatus("Вы вышли из аккаунта.");
    });

    private async Task ClearCabinetSessionAsync()
    {
        CabinetSession.Delete();
        cabinetSession = null;
        cabinetAccessToken = null;
        ClearCabinetCommerce();
        ClearSupport();
        try
        {
            if (activeServer?.Source.CabinetPlanId is not null)
                await StopAsync();
        }
        finally
        {
            profiles.RemoveAll(profile => profile.CabinetPlanId is not null);
            ShowProfiles(Current?.Id);
        }
    }

    private async Task SyncCabinetAsync(bool openConnectionPage = false, bool refreshAccount = false)
    {
        if (cabinetSession is not { } saved)
            return;
        var api = cabinetApi;
        CabinetStatus.Text = "Загружаем подписки аккаунта…";
        try
        {
            var list = await CabinetReadAsync(token => api.GetPlanListAsync(token, lifetime.Token));
            CabinetApi.Plan[] plans = list.Subscriptions;
            ShowCabinetPlans(list);

            var previous = profiles.Where(profile => profile.CabinetPlanId is not null)
                .ToDictionary(profile => profile.CabinetPlanId!.Value);
            var loaded = new List<Profile>();
            int unavailable = 0;
            string? deviceError = null;
            foreach (var plan in plans.Where(plan => plan.CanConnect).DistinctBy(plan => plan.Id))
            {
                previous.TryGetValue(plan.Id, out var existing);
                string? tariffName = plan.DisplayName;
                if (tariffName is null)
                {
                    try { tariffName = await CabinetReadAsync(token => api.GetTariffNameAsync(plan.Id, token, lifetime.Token)); }
                    catch (IOException) { /* The title lookup is optional. Keep loading the servers. */ }
                }
                string name = tariffName ?? existing?.Name ?? "Тариф не указан";
                try
                {
                    string? url = plan.SubscriptionUrl;
                    if (string.IsNullOrWhiteSpace(url))
                        url = await CabinetReadAsync(token => api.GetConnectionLinkAsync(plan.Id, token, lifetime.Token));
                    if (url is null || !Subscription.TryGetAddress(url, out var address)
                        || address!.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0)
                    {
                        unavailable++;
                        continue;
                    }

                    var profile = existing ?? new Profile(Guid.NewGuid(), name, null, "", [], null, plan.Id);
                    loaded.Add(await FetchSubscriptionAsync(profile with { Name = name, Subscription = address.AbsoluteUri },
                        address.AbsoluteUri));
                }
                catch (Exception error) when (error is IOException or Win32Exception
                    || error is CabinetApiException { Status: not HttpStatusCode.Unauthorized })
                {
                    unavailable++;
                    if (error is SubscriptionDeviceException)
                        deviceError ??= error.Message;
                    if (existing is not null && existing.Nodes.Any(node => node.IsServer))
                        loaded.Add(existing with { Name = name });
                }
            }

            lifetime.Token.ThrowIfCancellationRequested();
            if (activeServer?.Source.CabinetPlanId is { } activePlan
                && loaded.All(profile => profile.CabinetPlanId != activePlan))
                await StopAsync();
            var selected = loaded.FirstOrDefault(profile => profile.CabinetPlanId == cabinetSession?.SelectedPlanId)
                ?? loaded.FirstOrDefault(profile => profile.Id == Current?.Id) ?? loaded.FirstOrDefault();
            profiles = [.. profiles.Where(profile => profile.CabinetPlanId is null), .. loaded];
            ShowProfiles(selected?.Id ?? Current?.Id,
                preferSelected: session is null && (openConnectionPage || cabinetSession?.SelectedPlanId is not null));
            if (openConnectionPage && selected is not null)
                ConnectionNav.IsChecked = true;

            int count = loaded.Sum(profile => profile.Nodes.Length);
            string status = unavailable > 0 ? $"Серверов в списке: {count}. Не удалось обновить подписок: {unavailable}."
                : count > 0 ? $"Серверов из аккаунта: {count}." : "В аккаунте нет активных подписок.";
            if (unavailable > 0)
                Message.Text = status;
            CabinetStatus.Text = loaded.Count == 1 ? $"{status} {SubscriptionRuleSummary(loaded[0])}" : status;
            if (deviceError is not null)
                SetCabinetStatus($"{deviceError} Рабочих серверов в списке: {count}.");
            if (refreshAccount)
                await LoadCabinetCommerceAsync();
        }
        catch (CabinetSessionExpiredException)
        {
            await ClearCabinetSessionAsync();
            throw new IOException("Сессия кабинета истекла. Войдите в аккаунт снова.");
        }
        catch (CabinetApiException error) when (error.Status == HttpStatusCode.Unauthorized)
        {
            throw new IOException("Кабинет отклонил запрос. Вход сохранён. Попробуйте обновить данные позже.");
        }
    }

    private async Task<string> RefreshCabinetTokenAsync(CabinetApi api, CabinetSession saved)
    {
        var tokens = await api.RefreshAsync(saved.RefreshToken, lifetime.Token);
        ValidateCabinetTokens(tokens);
        var refreshed = saved with { RefreshToken = tokens.RefreshToken };
        refreshed.Save();
        cabinetSession = refreshed;
        return tokens.AccessToken;
    }

    private static void ValidateCabinetTokens(CabinetApi.Tokens tokens)
    {
        if (string.IsNullOrWhiteSpace(tokens.AccessToken) || string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new IOException("Кабинет не вернул данные сессии.");
    }

    private async Task RunCabinetAsync(Func<Task> action) => await RunAsync(async () =>
    {
        try { await action(); }
        catch (CabinetSessionExpiredException)
        {
            await ClearCabinetSessionAsync();
            SetCabinetStatus("Сессия кабинета истекла. Войдите в аккаунт снова.");
        }
        catch (CabinetApiException error) when (error.Status == HttpStatusCode.Unauthorized && cabinetSession is not null)
        {
            SetCabinetStatus("Кабинет отклонил запрос. Вход сохранён. Попробуйте обновить данные позже.");
        }
        catch (Exception error) when (error is IOException or CabinetApiException)
        {
            SetCabinetStatus(error.Message);
        }
    });

    private void SetCabinetStatus(string text) => CabinetStatus.Text = Message.Text = text;
}
