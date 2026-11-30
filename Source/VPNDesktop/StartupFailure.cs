using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace VPNDesktop;

internal static class StartupFailure
{
    // Never show raw core output, URLs or exception messages that can contain subscription credentials.
    internal static string Describe(Exception error) => error switch
    {
        SocketException socket => $"Ошибка локального соединения ({socket.SocketErrorCode}).",
        HttpRequestException { StatusCode: { } status } => $"Ядро отклонило запрос (HTTP {(int)status}).",
        HttpRequestException http => $"Нет связи с локальным API ядра ({http.HttpRequestError}).",
        UnauthorizedAccessException => "Windows отказала в доступе. Запустите Linkway с правами администратора для TUN.",
        Win32Exception windows => $"Windows отклонила операцию (код {windows.NativeErrorCode}).",
        OperationCanceledException or TimeoutException => "Истекло время ожидания или операция отменена.",
        JsonException => "Ядро вернуло некорректный ответ.",
        IOException io when io.GetType() == typeof(IOException) || io is RoutingRecoveryException => io.Message,
        _ => "Не удалось обработать настройки подключения."
    };
}
