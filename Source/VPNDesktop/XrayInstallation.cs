using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace VPNDesktop;

internal static class XrayInstallation
{
    public const string Version = "26.11.9";
    public const string ExecutableName = "xray.exe";
    private const string ArchiveHash = "1262522266337b824f07beb8e1375786b437683b3890105469088f8e17e0a69d";
    private static readonly Dictionary<string, string> Hashes = new()
    {
        ["xray.exe"] = "1CA7A2CF61BA2C5D20B21A80D405B57933939751081CB289F07BD8DDF7CC3185",
        ["geoip.dat"] = "283119B5C7679D3CC9A750E1B6DA693ECFD42E5D5036B57F0C2D0505F76E36F4",
        ["geosite.dat"] = "DAAAE9760AB5E687845817967257A6E9883D42AC9C09F4B774A32BD5CB39B4D7",
        ["wintun.dll"] = "E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE"
    };
    public static string DirectoryPath => AlternativeCoreVersions.SelectedDirectory(CoreKind.Xray)
        ?? Path.Combine(ProfileStore.DirectoryPath, "Cores", "xray-" + Version);
    public static string Executable => Path.Combine(DirectoryPath, ExecutableName);
    public static IEnumerable<string> FileNames => AlternativeCoreVersions.Selected(CoreKind.Xray) is null
        ? Hashes.Keys : AlternativeCoreVersions.SnapshotFiles(CoreKind.Xray);

    public static bool Verified(string directory) => File.Exists(Path.Combine(directory, AlternativeCoreVersions.MetadataName(CoreKind.Xray)))
        ? AlternativeCoreVersions.Verified(CoreKind.Xray, directory) : Hashes.All(pair =>
    {
        string path = Path.Combine(directory, pair.Key);
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return false;
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)) == pair.Value;
    });

    public static async Task InstallAsync(CancellationToken token)
    {
        if (await AlternativeCoreVersions.EnsureSelectedAsync(CoreKind.Xray, token))
            return;
        if (Verified(DirectoryPath))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(DirectoryPath)!);
        string temporary = DirectoryPath + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(temporary);
        string archive = Path.Combine(temporary, "download.zip");
        try
        {
            await GitHubUpdates.DownloadAsync(new($"https://github.com/XTLS/Xray-core/releases/download/v{Version}/Xray-windows-64.zip"),
                Convert.FromHexString(ArchiveHash), 16697596, archive, null, token);
            using (var zip = ZipFile.OpenRead(archive))
            {
                foreach (string name in Hashes.Keys.Concat(["LICENSE", "LICENSE-Wintun"]))
                {
                    var entry = zip.GetEntry(name) ?? throw new IOException("Официальный пакет Xray неполный.");
                    if (entry.Length is <= 0 or > 64 * 1024 * 1024)
                        throw new IOException("Некорректный размер файла Xray.");
                    await using var source = entry.Open();
                    await using var output = File.Create(Path.Combine(temporary, name));
                    await source.CopyToAsync(output, token);
                }
            }
            if (!Verified(temporary))
                throw new IOException("Контрольная сумма Xray не совпала.");
            Directory.CreateDirectory(DirectoryPath);
            foreach (string name in Hashes.Keys.Concat(["LICENSE", "LICENSE-Wintun"]))
                File.Move(Path.Combine(temporary, name), Path.Combine(DirectoryPath, name), overwrite: true);
        }
        finally
        {
            File.Delete(archive);
            foreach (string name in Hashes.Keys.Concat(["LICENSE", "LICENSE-Wintun"]))
                File.Delete(Path.Combine(temporary, name));
            Directory.Delete(temporary);
        }
    }
}
