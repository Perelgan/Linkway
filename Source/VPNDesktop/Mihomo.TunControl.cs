using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace VPNDesktop;

internal sealed partial class Mihomo
{
    // ReCreateTun runs synchronously in PATCH /configs. Wintun can wait 15 seconds per
    // creation attempt, and Mihomo retries three times. The ordinary API deadline is too short.
    internal static async Task SendTunControlAsync(Uri endpoint, AuthenticationHeaderValue? authorization,
        object tun, CancellationToken token)
    {
        using var control = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(75)
        };
        control.DefaultRequestHeaders.Authorization = authorization;
        using var request = new HttpRequestMessage(HttpMethod.Patch, "configs") { Content = JsonContent.Create(new { tun }) };
        using var response = await control.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
    }
}
