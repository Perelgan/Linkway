using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace VPNDesktop;

internal sealed record LocalProxyCredentials(string Username, string Password)
{
    public static LocalProxyCredentials Generate() => new("linkway", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
    public void Validate()
    {
        if (Username != "linkway" || Password is not { Length: 64 } || !Password.All(Uri.IsHexDigit))
            throw new IOException("Некорректный автоматически созданный пароль локального прокси. Пересоздайте его в режиме разработчика.");
    }
    public WebProxy Proxy(int port)
    {
        Validate();
        return new WebProxy("127.0.0.1", port) { Credentials = new NetworkCredential(Username, Password) };
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Authorization => "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(Username + ":" + Password));
    public override string ToString() => "LocalProxyCredentials { Protected }";
}
