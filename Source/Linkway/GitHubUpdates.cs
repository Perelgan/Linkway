using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Linkway;

internal sealed record GitHubRelease(string Tag, UpdateVersion Version, Uri Download, byte[] Digest, long Size,
    UpdateManifestAsset? Manifest = null);

internal sealed record UpdateManifestAsset(byte[] Digest, long Size);

internal static partial class GitHubUpdates
{
    private const string Repository = "Perelgan/Linkway";
    public const string ReleasesUrl = $"https://github.com/{Repository}/releases";
    private const string AssetName = "Linkway-win-x64.zip";
    private const string LegacyAssetName = "VPNDesktop-win-x64.zip";
    private static bool LegacyPackage(GitHubRelease release) => release.Download.AbsolutePath.EndsWith("/" + LegacyAssetName, StringComparison.Ordinal);
    private static string BundleName(GitHubRelease release) => LegacyPackage(release) ? "VPNDesktop" : "Linkway";
    private static string PackageFile(GitHubRelease release, string name) => LegacyPackage(release) ? name.Replace("Linkway", "VPNDesktop", StringComparison.Ordinal) : name;
    private const long MaxArchive = 256L * 1024 * 1024;
    private const long MaxExpanded = 512L * 1024 * 1024;
    // Older clients cannot interpret canonical Linkway asset names. Keep their
    // cache intact so returning to an older version never reuses a wrong digest.
    private static readonly string CachePath = Path.Combine(ProfileStore.DirectoryPath, "update-releases-linkway.json");
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private static string InstallRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    public static Version InstalledVersion { get; } =
        Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));

    public static UpdateVersion InstalledRelease { get; } =
        ParseProductVersion(typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
        ?? new(InstalledVersion, null);

    private sealed record CachedRelease(string? Tag, string? Digest, long Size,
        string? ManifestDigest = null, long ManifestSize = 0, string ArchiveName = LegacyAssetName)
    {
        public GitHubRelease? ToRelease()
        {
            if (Tag is null || UpdateVersion.Parse(Tag) is not { } version || Digest is null
                || !DigestPattern().IsMatch(Digest) || Size <= 0 || Size > MaxArchive
                || ArchiveName is not (AssetName or LegacyAssetName))
                return null;
            return new GitHubRelease(Tag, version, new Uri($"{ReleasesUrl}/download/{Tag}/{ArchiveName}"),
                Convert.FromHexString(Digest[7..]), Size,
                ManifestDigest is { } digest && DigestPattern().IsMatch(digest) && ManifestSize is > 0 and <= MaxManifest
                    ? new UpdateManifestAsset(Convert.FromHexString(digest[7..]), ManifestSize) : null);
        }
    }

    public static GitHubRelease[] LoadCache()
    {
        try
        {
            string path = File.Exists(CachePath) ? CachePath : Path.Combine(ProfileStore.DirectoryPath, "update-releases.json");
            var saved = JsonSerializer.Deserialize<CachedRelease?[]>(File.ReadAllBytes(path)) ?? [];
            return OrderReleases(saved.Select(entry => entry?.ToRelease()).OfType<GitHubRelease>());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void SaveCache(GitHubRelease[] releases)
    {
        var saved = releases.Select(release => new CachedRelease(release.Tag,
            "sha256:" + Convert.ToHexString(release.Digest), release.Size,
            release.Manifest is { } manifest ? "sha256:" + Convert.ToHexString(manifest.Digest) : null,
            release.Manifest?.Size ?? 0, Path.GetFileName(release.Download.AbsolutePath)));
        try
        {
            File.WriteAllBytes(CachePath + ".new", JsonSerializer.SerializeToUtf8Bytes(saved));
            File.Move(CachePath + ".new", CachePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The refreshed list is still available in memory.
        }
    }

    public static async Task<GitHubRelease[]> ListAsync(bool experimental, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var releases = new List<GitHubRelease>();
        for (int page = 1; ; page++)
        {
            using var request = MakeRequest(new Uri($"https://api.github.com/repos/{Repository}/releases?per_page=100&page={page}"));
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new IOException("Репозиторий обновлений недоступен на GitHub.");
            if (!response.IsSuccessStatusCode)
                throw new IOException($"GitHub вернул HTTP {(int)response.StatusCode}.");

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
            releases.AddRange(ReadReleases(json.RootElement, experimental));
            if (!response.Headers.TryGetValues("Link", out var links) || !links.Any(link => link.Contains("rel=\"next\"", StringComparison.Ordinal)))
                break;
        }

        // Optional discovery has its own short budget and must not invalidate a
        // complete REST result when the REST deadline is nearly exhausted.
        await SupplementFromFeedAsync(releases, experimental, Http, cancellationToken);
        return OrderReleases(releases);
    }

    internal static GitHubRelease[] OrderReleases(IEnumerable<GitHubRelease> releases) => releases
        .GroupBy(release => release.Version.DisplayName, StringComparer.Ordinal)
        .Select(group => group.OrderBy(release => release.Version.Number.Build >= 0)
            .ThenByDescending(release => release.Version).First())
        .OrderByDescending(release => release.Version).ToArray();

    internal static IEnumerable<GitHubRelease> ReadReleases(JsonElement releases, bool experimental)
    {
        foreach (var release in releases.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean())
                continue;
            bool prerelease = release.GetProperty("prerelease").GetBoolean();
            string tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!experimental && prerelease)
                continue;
            var asset = release.GetProperty("assets").EnumerateArray()
                .Where(item => item.GetProperty("name").GetString() is AssetName or LegacyAssetName && item.GetProperty("state").GetString() == "uploaded")
                .OrderBy(item => item.GetProperty("name").GetString() != AssetName).FirstOrDefault();
            if (asset.ValueKind == JsonValueKind.Undefined)
                continue;
            string? digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            if (!asset.TryGetProperty("size", out var length) || !length.TryGetInt64(out long size))
                continue;

            string archiveName = asset.GetProperty("name").GetString()!;
            string manifestName = Path.ChangeExtension(archiveName, ".files.json");
            var manifest = release.GetProperty("assets").EnumerateArray().FirstOrDefault(item =>
                item.GetProperty("name").GetString() == manifestName && item.GetProperty("state").GetString() == "uploaded" &&
                item.GetProperty("browser_download_url").GetString() == $"{ReleasesUrl}/download/{tag}/{manifestName}");
            string? manifestDigest = manifest.ValueKind != JsonValueKind.Undefined && manifest.TryGetProperty("digest", out var hash)
                ? hash.GetString() : null;
            long manifestSize = manifest.ValueKind != JsonValueKind.Undefined && manifest.TryGetProperty("size", out var bytes) &&
                bytes.TryGetInt64(out long manifestLength) ? manifestLength : 0;
            if (new CachedRelease(tag, digest, size, manifestDigest, manifestSize, archiveName).ToRelease() is { } build
                && prerelease == (build.Version.Prerelease is not null)
                && string.Equals(asset.GetProperty("browser_download_url").GetString(), build.Download.AbsoluteUri, StringComparison.Ordinal))
                yield return build;
        }
    }

    public static async Task<string> PrepareAsync(GitHubRelease release, IProgress<int> progress, CancellationToken cancellationToken)
    {
        string stage = Path.Combine(InstallRoot, ".vpn-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string archivePath = Path.Combine(stage, AssetName);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            bool prepared = false;
            if (release.Manifest is not null)
            {
                try
                {
                    await Task.Run(() => PrepareChangedFilesAsync(release, InstallRoot, stage, progress, deadline.Token), deadline.Token);
                    prepared = true;
                }
                catch (RangeUnsupportedException)
                {
                    Directory.Delete(Path.Combine(stage, "package"), recursive: true);
                }
            }
            if (!prepared)
            {
                await DownloadAsync(release.Download, release.Digest, release.Size, archivePath, progress, deadline.Token);
                await Task.Run(() => Unpack(release, archivePath, stage, deadline.Token), deadline.Token);
                File.Delete(archivePath);
            }
            File.Copy(Path.Combine(InstallRoot, "Linkway.exe"), Path.Combine(stage, "updater.exe"));
            return stage;
        }
        catch
        {
            Discard(stage);
            throw;
        }
    }

    internal static async Task DownloadAsync(Uri url, byte[] digest, long size, string path,
        IProgress<int>? progress, CancellationToken token)
    {
        for (int redirect = 0; redirect < 5; redirect++)
        {
            using var request = MakeRequest(url);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                url = new Uri(url, next);
                if (!IsHttpsHost(url, "release-assets.githubusercontent.com") && !IsHttpsHost(url, "objects.githubusercontent.com"))
                    throw new IOException("Файл обновления перенаправлен на неизвестный сервер.");
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long declared && declared != size)
                throw new IOException("Размер скачиваемого файла отличается от данных GitHub.");

            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            long total = 0;
            int reported = -1;
            int count;
            while ((count = await input.ReadAsync(buffer, token)) != 0)
            {
                total += count;
                if (total > size)
                    throw new IOException("Файл обновления больше размера, указанного GitHub.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                int percent = (int)(total * 100 / size);
                if (percent != reported)
                {
                    reported = percent;
                    progress?.Report(percent);
                }
            }
            if (total != size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), digest))
                throw new IOException("SHA-256 файла обновления не совпадает с данными GitHub.");
            return;
        }
        throw new IOException("Слишком много перенаправлений при загрузке обновления.");
    }

    private static void Unpack(GitHubRelease release, string archivePath, string stage, CancellationToken token)
    {
        string package = Path.Combine(stage, "package");
        Directory.CreateDirectory(package);
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 4096)
            throw new IOException("В архиве обновления слишком много файлов.");

        long expanded = 0;
        byte[] buffer = new byte[65536];
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.FullName.Replace('\\', '/');
            var parts = path.TrimEnd('/').Split('/');
            if (parts[0] != BundleName(release) || parts.Any(InvalidPathPart)
                || (parts.Length > 1 && parts[1] != PackageFile(release, "Linkway.exe") && parts[1] is not ("README.md" or "Libraries" or "Languages" or "Licenses"))
                || (parts.Length > 2 && (parts[1] == PackageFile(release, "Linkway.exe") || parts[1] == "README.md"))
                || (entry.ExternalAttributes & 0x400) != 0 || (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000)
                throw new IOException("Архив имеет неподдерживаемую структуру.");

            expanded += entry.Length;
            if (expanded > MaxExpanded)
                throw new IOException("Распакованный архив обновления слишком большой.");
            string destination = Path.Combine(package, Path.Combine(parts));
            if (path.EndsWith('/'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
            long remaining = entry.Length;
            int count;
            while ((count = input.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                remaining -= count;
                if (remaining < 0)
                    throw new IOException("Размер файла в архиве отличается от заявленного.");
                output.Write(buffer, 0, count);
            }
            if (remaining != 0)
                throw new IOException("Архив обновления неполный.");
        }

        string payload = Path.Combine(package, BundleName(release));
        foreach (string file in RequiredFiles.Select(file => PackageFile(release, file)))
            if (!File.Exists(Path.Combine(payload, file)))
                throw new IOException("В архиве нет полной сборки Linkway.");
        if (!Directory.Exists(Path.Combine(payload, "Languages")) || !Directory.Exists(Path.Combine(payload, "Licenses")))
            throw new IOException("В архиве отсутствуют языковые ресурсы или лицензии.");
        var actualVersion = ParseProductVersion(FileVersionInfo.GetVersionInfo(Path.Combine(payload, "Libraries", PackageFile(release, "Linkway.dll"))).ProductVersion);
        if (actualVersion != release.Version)
            throw new IOException("Версия приложения внутри архива отличается от тега GitHub.");
    }

    private static bool InvalidPathPart(string part)
    {
        if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
            || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return true;
        string stem = part.Split('.')[0].ToUpperInvariant();
        return stem is "NUL" or "CON" or "AUX" or "PRN" || ReservedPortPattern().IsMatch(stem);
    }

    public static void StartInstaller(string stage)
    {
        var start = new ProcessStartInfo(Path.Combine(stage, "updater.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = stage
        };
        start.ArgumentList.Add("--install-update");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить установщик обновления.");
    }

    public static void Discard(string stage)
    {
        if (Path.GetDirectoryName(stage) != InstallRoot || !StagePattern().IsMatch(Path.GetFileName(stage)))
            return;
        try { Directory.Delete(stage, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static HttpRequestMessage MakeRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd($"Linkway/{InstalledVersion}");
        return request;
    }

    private static bool IsHttpsHost(Uri uri, string host) => uri.Scheme == "https" && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase);

    private static UpdateVersion? ParseProductVersion(string? version) =>
        version is null ? null : UpdateVersion.Parse(version.Split('+', 2)[0]);

    [GeneratedRegex(@"\Asha256:[a-fA-F0-9]{64}\z")]
    private static partial Regex DigestPattern();
    [GeneratedRegex(@"\A(?:COM|LPT)[1-9¹²³]\z")]
    private static partial Regex ReservedPortPattern();
    [GeneratedRegex(@"\A\.vpn-update-[a-f0-9]{32}\z")]
    private static partial Regex StagePattern();
}
