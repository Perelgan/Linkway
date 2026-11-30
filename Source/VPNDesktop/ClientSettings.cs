using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VPNDesktop;

internal sealed record ClientSettings(bool Tun = false, bool DirectLan = false, bool KillSwitch = false, bool ExperimentalUpdates = false,
    bool LightTheme = false, bool AutoConnect = false, bool AutoRecover = false, bool MinimizeToTray = false, bool SaveHistory = false,
    bool DeveloperMode = false, WindowCloseAction CloseAction = WindowCloseAction.Ask)
{
    private static readonly string PathName = Path.Combine(ProfileStore.DirectoryPath, "settings.json");

    [JsonIgnore]
    public NetworkOptions? Network { get; init; }

    [JsonIgnore]
    public LocalProxyCredentials LocalProxy { get; init; } = LocalProxyCredentials.Generate();
    public string? ProtectedLocalProxy { get; init; }
    public string? LocalProxyVersion { get; init; }

    internal ClientSettings EnsureLocalProxy()
    {
        // Build versions do not change the credential format. Rotating here forces a live
        // background VPN to reconnect when an updated interface attaches to it.
        if (ProtectedLocalProxy is not null)
        {
            LocalProxy.Validate();
            return this;
        }
        return this with { LocalProxy = LocalProxyCredentials.Generate(), LocalProxyVersion = null, ProtectedLocalProxy = null };
    }

    internal ClientSettings UseSessionProxy(LocalProxyCredentials credentials)
    {
        credentials.Validate();
        return LocalProxy == credentials && ProtectedLocalProxy is not null ? this
            : this with { LocalProxy = credentials, LocalProxyVersion = null, ProtectedLocalProxy = null };
    }

    public string? ProtectedNetwork { get; init; }
    public CoreKind Core { get; init; }
    public bool CheckUpdatesAtStartup { get; init; }
    public int UpdateIntervalHours { get; init; }
    public Dictionary<string, bool>? ExpandedSections { get; init; }
    public AppearanceOptions? Appearance { get; init; }
    public ServerStatusDisplay ServerDisplay { get; init; }


    public static ClientSettings Load() => Load(PathName);

    internal static ClientSettings Load(string path)
    {
        if (!File.Exists(path))
            return new();
        var settings = JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(path)) ?? new();
        if (settings.ProtectedLocalProxy is { } protectedProxy)
        {
            byte[] proxyClear = ProtectedData.Unprotect(Convert.FromBase64String(protectedProxy), null, DataProtectionScope.CurrentUser);
            try { settings = settings with { LocalProxy = JsonSerializer.Deserialize<LocalProxyCredentials>(proxyClear) ?? throw new IOException("Не удалось прочитать пароль локального прокси.") }; }
            finally { CryptographicOperations.ZeroMemory(proxyClear); }
            settings.LocalProxy.Validate();
        }
        if (settings.ProtectedNetwork is not { } encrypted)
            return settings;
        byte[] clear = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
        try { return settings with { Network = JsonSerializer.Deserialize<NetworkOptions>(clear), ProtectedNetwork = null }; }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public void Save() => Save(PathName);

    internal void Save(string path)
    {
        string? encrypted = null;
        if (Network is not null)
        {
            byte[] clear = JsonSerializer.SerializeToUtf8Bytes(Network);
            try { encrypted = Convert.ToBase64String(ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        LocalProxy.Validate();
        byte[] proxyClear = JsonSerializer.SerializeToUtf8Bytes(LocalProxy);
        string protectedProxy;
        try { protectedProxy = Convert.ToBase64String(ProtectedData.Protect(proxyClear, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(proxyClear); }
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(this with { ProtectedNetwork = encrypted, ProtectedLocalProxy = protectedProxy }));
        File.Move(path + ".new", path, true);
    }
}
