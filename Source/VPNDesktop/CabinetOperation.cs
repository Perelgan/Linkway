using System.IO;
using System.Net;

namespace VPNDesktop;

internal static class CabinetOperation
{
    internal static async Task<T> ExecuteAsync<T>(string description, Func<Task<string>> refresh,
        Func<string, Task<T>> write, Action<string?> saveJournal)
    {
        string token = await refresh();
        // Persist before the request. If persistence fails, no money-changing request is sent.
        saveJournal(description);
        try
        {
            T result = await write(token);
            saveJournal(null);
            return result;
        }
        catch (CabinetApiException error) when ((int)error.Status is >= 400 and < 500 && error.Status != HttpStatusCode.RequestTimeout)
        {
            saveJournal(null);
            throw;
        }
        catch (Exception error) when (error is IOException or CabinetApiException or OperationCanceledException)
        {
            throw new IOException("Результат операции не подтверждён. Не повторяйте оплату: нажмите «Проверить результат операции» и сверьте баланс, платежи и подписки.", error);
        }
    }
}
