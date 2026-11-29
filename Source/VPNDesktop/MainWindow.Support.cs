using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace VPNDesktop;

public partial class MainWindow
{
    private CabinetApi.SupportConfig? supportConfig;
    private CabinetApi.SupportDetail? supportDetail;
    private bool supportLoaded, changingSupportList;
    private int supportPage = 1, supportPages = 1;
    private readonly List<SupportAttachment> supportNewFiles = [];
    private readonly List<SupportAttachment> supportReplyFiles = [];
    private sealed record SupportAttachment(string Path, long Bytes, DateTime LastWrite)
    {
        internal CabinetApi.SupportMedia? Uploaded { get; set; }
        public string Label => $"{System.IO.Path.GetFileName(Path)} · {Bytes / 1024d:0.#} КБ";
    }

    private void UpdateSupportControls(bool idle)
    {
        if (SupportReplyButton is null)
            return;
        bool signedIn = cabinetSession is not null;
        bool tickets = signedIn && supportConfig?.TicketsEnabled == true;
        SupportLoginButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        SupportLoginButton.IsEnabled = idle;
        SupportRefreshButton.IsEnabled = idle && signedIn;
        SupportNewButton.IsEnabled = SupportCreateButton.IsEnabled = idle && tickets;
        SupportContent.Visibility = tickets ? Visibility.Visible : Visibility.Collapsed;
        SupportNewTicketForm.IsEnabled = idle && tickets;
        SupportTicketsList.IsEnabled = idle && tickets;
        SupportPreviousButton.IsEnabled = idle && tickets && supportPage > 1;
        SupportNextButton.IsEnabled = idle && tickets && supportPage < supportPages;
        bool reply = tickets && supportDetail?.CanReply == true
            && (SupportTicketsList.SelectedItem as CabinetApi.SupportTicket)?.Id == supportDetail.Id;
        SupportReplyButton.IsEnabled = SupportReplyText.IsEnabled = idle && reply;
        SupportReplyFilesPanel.IsEnabled = idle && reply;
        SupportContactButton.Visibility = signedIn && supportConfig?.ContactAddress is not null ? Visibility.Visible : Visibility.Collapsed;
        SupportContactButton.IsEnabled = SupportWebButton.IsEnabled = idle;
        if (!signedIn)
            SupportStatus.Text = "Войдите в аккаунт, чтобы обращаться в поддержку.";
    }

    private async Task RunSupportAsync(Func<Task> action) => await RunCabinetAsync(async () =>
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or CabinetApiException)
        {
            SupportStatus.Text = error.Message;
            throw;
        }
    });

    private async void LoadSupportOnOpen()
    {
        if (cabinetSession is not null && !supportLoaded && !busy && !closing)
            await RunSupportAsync(() => LoadSupportAsync(1));
    }
    private void OpenSupportLogin(object sender, RoutedEventArgs e) => CabinetNav.IsChecked = true;
    private async void RefreshSupport(object sender, RoutedEventArgs e) => await RunSupportAsync(() => LoadSupportAsync(supportPage));
    private async void PreviousSupportPage(object sender, RoutedEventArgs e) => await RunSupportAsync(() => LoadSupportAsync(Math.Max(1, supportPage - 1)));
    private async void NextSupportPage(object sender, RoutedEventArgs e) => await RunSupportAsync(() => LoadSupportAsync(Math.Min(supportPages, supportPage + 1)));

    private async Task LoadSupportAsync(int page, long? selectId = null)
    {
        SupportStatus.Text = "Загружаем поддержку…";
        supportConfig = await CabinetReadAsync(token => cabinetApi.GetSupportConfigAsync(token, lifetime.Token));
        if (!supportConfig.TicketsEnabled)
        {
            SupportStatus.Text = supportConfig.ContactAddress is not null ? "Поддержка доступна по контактной ссылке кабинета."
                : "Обращения в кабинете отключены. Контакты можно проверить в веб-кабинете.";
            supportLoaded = true;
            return;
        }
        long? selected = selectId ?? (SupportTicketsList.SelectedItem as CabinetApi.SupportTicket)?.Id;
        var tickets = await CabinetReadAsync(token => cabinetApi.GetTicketsAsync(page, token, lifetime.Token));
        ShowSupportTickets(tickets, selected);
        if (SupportTicketsList.SelectedItem is CabinetApi.SupportTicket ticket)
            await LoadSupportThreadAsync(ticket.Id);
        SupportStatus.Text = tickets.Total == 0 ? "Обращений пока нет. Создайте новое обращение, чтобы написать в поддержку."
            : "Выберите обращение для просмотра переписки. Кнопка «Обновить» загрузит новые ответы.";
        supportLoaded = true;
    }

    internal void ShowSupportTickets(CabinetApi.Page<CabinetApi.SupportTicket> page, long? selected = null)
    {
        long? previous = supportDetail?.Id;
        changingSupportList = true;
        try
        {
            SupportTicketsList.ItemsSource = page.Items;
            SupportTicketsList.SelectedItem = page.Items.FirstOrDefault(t => t.Id == selected) ?? page.Items.FirstOrDefault();
        }
        finally { changingSupportList = false; }
        supportPage = Math.Max(1, page.PageNumber);
        supportPages = Math.Max(1, page.Pages);
        SupportPageLabel.Text = $"{supportPage} / {supportPages}";
        SupportEmptyNote.Visibility = page.Items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSupportThread(clearDraft: (SupportTicketsList.SelectedItem as CabinetApi.SupportTicket)?.Id != previous);
    }

    private async void SupportTicketChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingSupportList)
            return;
        ClearSupportThread();
        if (SupportTicketsList.SelectedItem is not CabinetApi.SupportTicket ticket || busy || closing)
            return;
        await RunSupportAsync(() => LoadSupportThreadAsync(ticket.Id));
    }
    private async Task LoadSupportThreadAsync(long id)
    {
        var detail = await CabinetReadAsync(token => cabinetApi.GetTicketAsync(id, token, lifetime.Token));
        if ((SupportTicketsList.SelectedItem as CabinetApi.SupportTicket)?.Id == id)
            ShowSupportThread(detail);
    }
    internal void ShowSupportThread(CabinetApi.SupportDetail detail)
    {
        supportDetail = detail;
        SupportThreadTitle.Text = $"№{detail.Id} · {detail.Title ?? "Обращение"}";
        SupportThreadState.Text = CabinetApi.TicketState(detail.Status)
            + (detail.IsReplyBlocked ? " · Ответы в этом обращении недоступны." : detail.Status == "closed" ? " · Для нового вопроса создайте обращение." : "");
        SupportMessages.ItemsSource = detail.Messages ?? [];
        SupportThreadScroll.ScrollToEnd();
    }
    private void ClearSupportThread(bool clearDraft = true)
    {
        supportDetail = null;
        SupportThreadTitle.Text = "Выберите обращение";
        SupportThreadState.Text = "";
        SupportMessages.ItemsSource = null;
        if (clearDraft)
        {
            SupportReplyText.Clear();
            supportReplyFiles.Clear();
            ShowSupportFiles();
        }
    }
    private void ClearSupport()
    {
        supportLoaded = false;
        supportConfig = null;
        supportPage = supportPages = 1;
        changingSupportList = true;
        SupportTicketsList.ItemsSource = null;
        changingSupportList = false;
        ClearSupportThread();
        SupportNewTitle.Clear();
        SupportNewMessage.Clear();
        supportNewFiles.Clear();
        ShowSupportFiles();
        SupportNewTicketForm.Visibility = Visibility.Collapsed;
        SupportStatus.Text = "Войдите в аккаунт, чтобы обращаться в поддержку.";
    }
    private void NewSupportTicket(object sender, RoutedEventArgs e)
    {
        SupportNewTicketForm.Visibility = Visibility.Visible;
        SupportNewTitle.Focus();
        SupportNewTicketForm.BringIntoView();
    }
    private void CancelNewSupportTicket(object sender, RoutedEventArgs e) => SupportNewTicketForm.Visibility = Visibility.Collapsed;

    private async Task<string> SupportWriteTokenAsync()
    {
        if (cabinetSession is null)
            throw new IOException("Войдите в аккаунт.");
        cabinetAccessToken = await RefreshCabinetTokenAsync(cabinetApi, cabinetSession);
        return cabinetAccessToken;
    }
    private async void CreateSupportTicket(object sender, RoutedEventArgs e) => await RunSupportAsync(async () =>
    {
        string title = SupportNewTitle.Text.Trim();
        string message = CabinetApi.ValidateSupportMessage(SupportNewMessage.Text, supportNewFiles.Count > 0);
        if (title.Length is < 3 or > 255)
            throw new IOException("Тема обращения должна содержать от 3 до 255 символов.");
        string token = await SupportWriteTokenAsync();
        var media = await UploadSupportFilesAsync(supportNewFiles, token);
        CabinetApi.SupportDetail created;
        try { created = await cabinetApi.CreateTicketAsync(title, message, token, lifetime.Token, media); }
        catch (IOException error)
        {
            throw new IOException("Создание обращения не подтверждено. Обновите список перед повторной отправкой. Текст сохранён в форме.", error);
        }
        SupportNewTitle.Clear();
        SupportNewMessage.Clear();
        supportNewFiles.Clear();
        ShowSupportFiles();
        SupportNewTicketForm.Visibility = Visibility.Collapsed;
        try { await LoadSupportAsync(1, created.Id); }
        catch (Exception error) when (error is IOException || error is CabinetApiException { Status: not HttpStatusCode.Unauthorized })
        {
            SupportStatus.Text = $"Обращение №{created.Id} создано. Не удалось обновить список: {error.Message}";
            return;
        }
        SupportStatus.Text = $"Обращение №{created.Id} отправлено в поддержку.";
    });

    private async void ReplySupportTicket(object sender, RoutedEventArgs e) => await RunSupportAsync(async () =>
    {
        if (supportDetail is not { CanReply: true } current || (SupportTicketsList.SelectedItem as CabinetApi.SupportTicket)?.Id != current.Id)
            throw new IOException("Выберите открытое обращение.");
        string message = CabinetApi.ValidateSupportMessage(SupportReplyText.Text, supportReplyFiles.Count > 0);
        var latest = await CabinetReadAsync(token => cabinetApi.GetTicketAsync(current.Id, token, lifetime.Token));
        if (!latest.CanReply)
        {
            ShowSupportThread(latest);
            throw new IOException("Ответы в этом обращении уже недоступны.");
        }
        string access = await SupportWriteTokenAsync();
        var media = await UploadSupportFilesAsync(supportReplyFiles, access);
        try { await cabinetApi.ReplyTicketAsync(current.Id, message, access, lifetime.Token, media); }
        catch (IOException error)
        {
            throw new IOException("Отправка не подтверждена. Обновите переписку перед повторной отправкой. Текст сохранён в поле ответа.", error);
        }
        SupportReplyText.Clear();
        supportReplyFiles.Clear();
        ShowSupportFiles();
        try { await LoadSupportThreadAsync(current.Id); }
        catch (Exception error) when (error is IOException || error is CabinetApiException { Status: not HttpStatusCode.Unauthorized })
        {
            SupportStatus.Text = "Сообщение отправлено. Не удалось обновить переписку: " + error.Message;
            return;
        }
        SupportStatus.Text = "Сообщение отправлено в поддержку.";
    });

    private async void OpenSupportContact(object sender, RoutedEventArgs e) => await RunSupportAsync(() =>
    {
        if (supportConfig?.ContactAddress is not { } address)
            throw new IOException("Кабинет не предоставил контакт поддержки.");
        OpenPaymentAddress(address);
        return Task.CompletedTask;
    });
    private async void OpenWebSupport(object sender, RoutedEventArgs e) => await RunSupportAsync(() =>
    {
        OpenPaymentAddress(new Uri(CabinetApi.Site, "support"));
        return Task.CompletedTask;
    });

    private async void AttachNewSupportFiles(object sender, RoutedEventArgs e) => await RunSupportAsync(() => PickSupportFiles(supportNewFiles));
    private async void AttachReplySupportFiles(object sender, RoutedEventArgs e) => await RunSupportAsync(() => PickSupportFiles(supportReplyFiles));
    private Task PickSupportFiles(List<SupportAttachment> target)
    {
        var picker = new OpenFileDialog { Title = "Вложения для поддержки", Multiselect = true, CheckFileExists = true, Filter = "Все файлы (*.*)|*.*" };
        if (picker.ShowDialog(this) != true) return Task.CompletedTask;
        var candidates = picker.FileNames.Where(p => !target.Any(f => string.Equals(f.Path, p, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (target.Count + candidates.Length > 10) throw new IOException("К одному сообщению можно прикрепить до 10 файлов.");
        var additions = new List<SupportAttachment>();
        foreach (string path in candidates)
        {
            _ = CabinetApi.SupportFileType(path);
            var file = new FileInfo(path);
            if (file.Length is <= 0 or > CabinetApi.SupportMaxFileBytes)
                throw new IOException($"«{file.Name}»: размер должен быть от 1 байта до 10 МБ.");
            additions.Add(new(path, file.Length, file.LastWriteTimeUtc));
        }
        target.AddRange(additions);
        ShowSupportFiles();
        return Task.CompletedTask;
    }
    private void RemoveSupportAttachment(object sender, RoutedEventArgs e)
    {
        if (busy || sender is not Button { Tag: SupportAttachment file }) return;
        supportNewFiles.Remove(file);
        supportReplyFiles.Remove(file);
        ShowSupportFiles();
    }
    private void ShowSupportFiles()
    {
        SupportNewAttachments.ItemsSource = supportNewFiles.ToArray();
        SupportReplyAttachments.ItemsSource = supportReplyFiles.ToArray();
    }
    private async Task<CabinetApi.SupportMedia[]> UploadSupportFilesAsync(List<SupportAttachment> files, string token)
    {
        for (int index = 0; index < files.Count; index++)
        {
            var file = files[index];
            var info = new FileInfo(file.Path);
            if (!info.Exists || info.Length != file.Bytes || info.LastWriteTimeUtc != file.LastWrite)
                throw new IOException("Вложение изменилось или удалено. Прикрепите его заново.");
            if (file.Uploaded is null)
            {
                SupportStatus.Text = $"Загружаем вложение {index + 1} из {files.Count}…";
                file.Uploaded = await cabinetApi.UploadSupportFileAsync(file.Path, token, lifetime.Token);
            }
        }
        return files.Select(f => f.Uploaded!).ToArray();
    }
    private async void OpenSupportAttachment(object sender, RoutedEventArgs e) => await RunSupportAsync(async () =>
    {
        if (sender is not Button { Tag: CabinetApi.SupportMedia media } || supportDetail is not { } detail)
            return;
        var latest = await CabinetReadAsync(token => cabinetApi.GetTicketAsync(detail.Id, token, lifetime.Token));
        var attachment = latest.Messages!.SelectMany(m => m.Attachments).FirstOrDefault(a => a.FileId == media.FileId)
            ?? throw new IOException("Вложение больше не доступно в обращении.");
        OpenPaymentAddress(CabinetApi.SupportMediaAddress(attachment));
    });
}
