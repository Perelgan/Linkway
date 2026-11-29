using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VPNDesktop;

internal sealed record AlternativeCoreRelease(CoreKind Kind, Version Version, byte[] Digest, long Size)
{
    public string Tag => "v" + Version.ToString(3);
    public string AssetName => Kind == CoreKind.SingBox ? $"sing-box-{Version.ToString(3)}-windows-amd64.zip" : "Xray-windows-64.zip";
    public Uri Address => new($"https://github.com/{AlternativeCoreVersions.Repository(Kind)}/releases/download/{Tag}/{AssetName}");
}

internal static class AlternativeCoreVersions
{
    private const long MaxArchive = 96L * 1024 * 1024, MaxFile = 160L * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(25) };
    private static string Root => Path.Combine(ProfileStore.DirectoryPath, "Cores", "Versions");
    private sealed record Metadata(AlternativeCoreRelease Release, Dictionary<string, string> Files);
    internal static string Repository(CoreKind kind) => kind switch
    {
        CoreKind.SingBox => "SagerNet/sing-box", CoreKind.Xray => "XTLS/Xray-core",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    internal static string MetadataName(CoreKind kind) => kind == CoreKind.SingBox ? "linkway-sing-box-core.json" : "linkway-xray-core.json";
    private static string Key(CoreKind kind) => kind == CoreKind.SingBox ? "sing-box" : "xray";
    internal static string[] RequiredFiles(CoreKind kind) => kind == CoreKind.SingBox
        ? ["sing-box.exe"] : ["xray.exe", "geoip.dat", "geosite.dat", "wintun.dll"];
    private static string SelectionPath(CoreKind kind, string root) => Path.Combine(root, Key(kind) + ".selected.json");
    private static string DirectoryFor(AlternativeCoreRelease release, string root) =>
        Path.Combine(root, $"{Key(release.Kind)}-{release.Tag}-{Convert.ToHexString(release.Digest)}");

    private static bool SupportedVersion(CoreKind kind, Version version) => version.Build >= 0 && version.Revision < 0 &&
        (kind == CoreKind.SingBox ? version.Major == 1 && version >= new Version(SingBoxInstallation.Version)
            : kind == CoreKind.Xray && version >= new Version(XrayInstallation.Version));

    private static bool ValidRelease(AlternativeCoreRelease release) => release.Kind is CoreKind.SingBox or CoreKind.Xray &&
        release.Version is not null && SupportedVersion(release.Kind, release.Version) && release.Digest is { Length: 32 } &&
        release.Size is > 0 and <= MaxArchive;

    public static async Task<AlternativeCoreRelease[]> ListAsync(CoreKind kind, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository(kind)}/releases?per_page=30");
        request.Headers.UserAgent.ParseAdd($"Linkway/{GitHubUpdates.InstalledVersion}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return ReadReleases(kind, json.RootElement);
    }

    internal static AlternativeCoreRelease[] ReadReleases(CoreKind kind, JsonElement releases)
    {
        var result = new List<AlternativeCoreRelease>();
        foreach (var item in releases.EnumerateArray())
        {
            if (item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean() ||
                item.GetProperty("tag_name").GetString() is not { } tag || !tag.StartsWith('v') ||
                !Version.TryParse(tag.AsSpan(1), out var version) || !SupportedVersion(kind, version) || tag != "v" + version.ToString(3))
                continue;
            var expected = new AlternativeCoreRelease(kind, version, [], 0);
            foreach (var asset in item.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != expected.AssetName || asset.GetProperty("state").GetString() != "uploaded" ||
                    asset.GetProperty("browser_download_url").GetString() != expected.Address.AbsoluteUri ||
                    !asset.TryGetProperty("size", out var bytes) || !bytes.TryGetInt64(out long size) || size is <= 0 or > MaxArchive ||
                    !asset.TryGetProperty("digest", out var hash) || hash.GetString() is not { Length: 71 } digest ||
                    !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit))
                    continue;
                result.Add(new(kind, version, Convert.FromHexString(digest[7..]), size));
                break;
            }
        }
        return result.OrderByDescending(release => release.Version).DistinctBy(release => release.Version).ToArray();
    }

    public static AlternativeCoreRelease? Selected(CoreKind kind) => ReadSelected(kind, Root);

    internal static AlternativeCoreRelease? ReadSelected(CoreKind kind, string root)
    {
        try
        {
            string path = SelectionPath(kind, root);
            if (!Plain(path, false) || new FileInfo(path).Length > 4096)
                return null;
            var selected = JsonSerializer.Deserialize<AlternativeCoreRelease>(File.ReadAllText(path));
            return selected is not null && selected.Kind == kind && ValidRelease(selected) ? selected : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    public static string? SelectedDirectory(CoreKind kind) => Selected(kind) is { } selected ? DirectoryFor(selected, Root) : null;
    public static string[] SnapshotFiles(CoreKind kind) => Selected(kind) is null ? RequiredFiles(kind) : [.. RequiredFiles(kind), MetadataName(kind)];

    public static async Task<bool> EnsureSelectedAsync(CoreKind kind, CancellationToken token)
    {
        if (Selected(kind) is not { } selected)
            return false;
        await SelectAsync(kind, selected, token);
        return true;
    }

    public static async Task SelectAsync(CoreKind kind, AlternativeCoreRelease? release, CancellationToken token,
        string? storageRoot = null, Func<AlternativeCoreRelease, string, CancellationToken, Task>? download = null,
        Func<string, AlternativeCoreRelease, CancellationToken, Task>? validate = null)
    {
        string root = Path.GetFullPath(storageRoot ?? Root);
        Directory.CreateDirectory(root);
        if (!Plain(root, true))
            throw new IOException("Папка версий ядер недоступна.");
        token.ThrowIfCancellationRequested();
        if (release is null)
        {
            File.Delete(SelectionPath(kind, root));
            return;
        }
        if (!ValidRelease(release) || release.Kind != kind)
            throw new IOException("Некорректная версия ядра.");
        validate ??= CheckExecutableAsync;
        string target = DirectoryFor(release, root);
        if (Verified(kind, target) && RuntimeVersion(kind, target) == release.Version.ToString(3))
        {
            await validate(Path.Combine(target, RequiredFiles(kind)[0]), release, token);
            SaveSelection(release, root, token);
            return;
        }
        string stage = Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string archive = Path.Combine(stage, "download.zip");
            if (download is null)
                await GitHubUpdates.DownloadAsync(release.Address, release.Digest, release.Size, archive, null, token);
            else
                await download(release, archive, token);
            using (var input = File.OpenRead(archive))
                if (input.Length != release.Size || !SHA256.HashData(input).AsSpan().SequenceEqual(release.Digest))
                    throw new IOException("Контрольная сумма архива ядра не совпала.");
            await ExtractAsync(release, archive, stage, token);
            File.Delete(archive);
            var files = RequiredFiles(kind).ToDictionary(name => name, name => Hash(Path.Combine(stage, name)));
            await File.WriteAllTextAsync(Path.Combine(stage, MetadataName(kind)), JsonSerializer.Serialize(new Metadata(release, files)), token);
            await validate(Path.Combine(stage, RequiredFiles(kind)[0]), release, token);
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(target))
            {
                if (!Plain(target, true))
                    throw new IOException("Папка ядра занята ссылкой.");
                string old = Path.Combine(root, ".old-" + Guid.NewGuid().ToString("N"));
                Directory.Move(target, old);
                try { Directory.Move(stage, target); }
                catch { Directory.Move(old, target); throw; }
                DeleteStage(old, root);
            }
            else
                Directory.Move(stage, target);
            SaveSelection(release, root, token);
        }
        finally { DeleteStage(stage, root); }
    }

    private static async Task ExtractAsync(AlternativeCoreRelease release, string archive, string stage, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(archive);
        string prefix = release.Kind == CoreKind.SingBox ? $"sing-box-{release.Version.ToString(3)}-windows-amd64/" : "";
        foreach (string name in RequiredFiles(release.Kind).Concat(["LICENSE", "LICENSE-Wintun"]))
        {
            var entries = zip.Entries.Where(entry => entry.FullName == prefix + name).ToArray();
            bool required = RequiredFiles(release.Kind).Contains(name, StringComparer.Ordinal);
            if (entries.Length == 0 && !required)
                continue;
            if (entries.Length != 1 || entries[0].Length is <= 0 or > MaxFile)
                throw new IOException("В архиве отсутствуют ожидаемые файлы Windows x64 или повторяются их имена.");
            await using var source = entries[0].Open();
            await using var output = new FileStream(Path.Combine(stage, name), FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            long copied = 0;
            byte[] buffer = new byte[65536];
            int count;
            while ((count = await source.ReadAsync(buffer, token)) != 0)
            {
                copied += count;
                if (copied > entries[0].Length || copied > MaxFile)
                    throw new IOException("Некорректный размер файла ядра.");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
            if (copied != entries[0].Length)
                throw new IOException("Архив ядра распакован не полностью.");
        }
    }

    private static Metadata? ReadMetadata(CoreKind kind, string directory)
    {
        try
        {
            string path = Path.Combine(directory, MetadataName(kind));
            if (!Plain(directory, true) || !Plain(path, false) || new FileInfo(path).Length > 16384)
                return null;
            var metadata = JsonSerializer.Deserialize<Metadata>(File.ReadAllText(path));
            return metadata is not null && metadata.Release is { } release && ValidRelease(release) && release.Kind == kind &&
                metadata.Files is { } files && files.Count == RequiredFiles(kind).Length && RequiredFiles(kind).All(name =>
                    files.TryGetValue(name, out string? hash) && hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit)) ? metadata : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    public static string? RuntimeVersion(CoreKind kind, string directory) => ReadMetadata(kind, directory)?.Release.Version.ToString(3);
    public static bool Verified(CoreKind kind, string directory)
    {
        var metadata = ReadMetadata(kind, directory);
        if (metadata is null)
            return false;
        try
        {
            return metadata.Files.All(file => Plain(Path.Combine(directory, file.Key), false) &&
                string.Equals(Hash(Path.Combine(directory, file.Key)), file.Value, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void SaveSelection(AlternativeCoreRelease release, string root, CancellationToken token)
    {
        string path = SelectionPath(release.Kind, root), temporary = path + ".new";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(release));
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    internal static async Task CheckExecutableAsync(string executable, AlternativeCoreRelease release, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var job = new ProcessJob();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("version");
        using var process = Process.Start(start) ?? throw new IOException("Не удалось проверить версию ядра.");
        try
        {
            job.Attach(process);
            Task<string> output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            Task<string> errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            string text = await output + await errors;
            if (process.ExitCode != 0 || !Regex.IsMatch(text, @"\b" + Regex.Escape(release.Version.ToString(3)) + @"(?:\s|$)", RegexOptions.CultureInvariant))
                throw new IOException("Ядро сообщило другую версию или не поддерживает эту систему.");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static string Hash(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)); }
    private static bool Plain(string path, bool directory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return !attributes.HasFlag(FileAttributes.ReparsePoint) && attributes.HasFlag(FileAttributes.Directory) == directory;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
    private static void DeleteStage(string path, string root)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) != root ||
            !(Path.GetFileName(path).StartsWith(".install-", StringComparison.Ordinal) || Path.GetFileName(path).StartsWith(".old-", StringComparison.Ordinal)) ||
            !Plain(path, true))
            return;
        try { Directory.Delete(path, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
