using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace VPNDesktop;

internal static class SingBoxInstallation
{
    public const string Version = "1.14.4";
    public const string ExecutableName = "sing-box.exe";
    private const string Variant = "sing-box-" + Version + "-windows-amd64";
    private const string ArchiveHash = "99185d75d314a07dbba4a130c8ad986cbeb629a07927975636b341ca61f991df";
    private const string ExecutableHash = "8F30682EE198855440D2A7FE070D5D3653793B2D01BB8C85EEA88F93BBE7C8B9";
    private static string Root => Path.Combine(ProfileStore.DirectoryPath, "Cores", Variant);
    public static string Executable => Path.Combine(AlternativeCoreVersions.SelectedDirectory(CoreKind.SingBox) ?? Root, ExecutableName);
    public static IEnumerable<string> FileNames => AlternativeCoreVersions.SnapshotFiles(CoreKind.SingBox);

    public static async Task InstallAsync(CancellationToken token)
    {
        if (await AlternativeCoreVersions.EnsureSelectedAsync(CoreKind.SingBox, token))
            return;
        if (Verified(Executable))
            return;

        Directory.CreateDirectory(Root);
        string temporary = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        string archive = temporary + ".zip";
        try
        {
            Uri url = new($"https://github.com/SagerNet/sing-box/releases/download/v{Version}/{Variant}.zip");
            await GitHubUpdates.DownloadAsync(url, Convert.FromHexString(ArchiveHash), 32891280, archive, null, token);
            using var zip = ZipFile.OpenRead(archive);
            var entry = zip.GetEntry($"{Variant}/{ExecutableName}") ??
                throw new IOException("В официальном ZIP отсутствует sing-box.exe.");
            if (entry.Length != 82074624)
                throw new IOException("Размер sing-box.exe отличается от ожидаемого.");
            await using (var source = entry.Open())
            await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await source.CopyToAsync(destination, token);
            if (!Verified(temporary))
                throw new IOException("Контрольная сумма sing-box.exe не совпала.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, Executable, overwrite: true);
        }
        finally
        {
            File.Delete(archive);
            File.Delete(temporary);
        }
    }

    public static bool Verified(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        if (File.Exists(Path.Combine(directory, AlternativeCoreVersions.MetadataName(CoreKind.SingBox))))
            return AlternativeCoreVersions.Verified(CoreKind.SingBox, directory);
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return false;
        using var file = File.OpenRead(path);
        return file.Length == 82074624 && Convert.ToHexString(SHA256.HashData(file)) == ExecutableHash;
    }
}
