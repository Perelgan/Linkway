using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VPNDesktop;

internal static class CoreVersionChecks
{
    public static async Task RunAsync(bool live)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "core-versions-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (CoreKind kind in new[] { CoreKind.SingBox, CoreKind.Xray })
            {
                var version = new Version(kind == CoreKind.SingBox ? "1.14.6" : "26.11.9");
                string zipPath = Path.Combine(root, kind + ".zip");
                MakeArchive(zipPath, kind, version);
                byte[] archive = await File.ReadAllBytesAsync(zipPath);
                var release = new AlternativeCoreRelease(kind, version, SHA256.HashData(archive), archive.Length);
                using var json = JsonDocument.Parse(JsonSerializer.Serialize(new[]
                {
                    Release(release, draft: false, prerelease: false), Release(release, draft: true, prerelease: false),
                    Release(release, draft: false, prerelease: true), Release(release, draft: false, prerelease: false, unsafeUrl: true)
                }));
                var parsed = AlternativeCoreVersions.ReadReleases(kind, json.RootElement);
                Require(parsed.Length == 1 && parsed[0].Version == version, "Only stable releases from the official download address may be listed.");
                string store = Path.Combine(root, kind.ToString());
                int downloads = 0, validations = 0;
                Task Download(AlternativeCoreRelease requested, string destination, CancellationToken token)
                {
                    downloads++;
                    return File.WriteAllBytesAsync(destination, archive, token);
                }
                Task Validate(string executable, AlternativeCoreRelease requested, CancellationToken token)
                {
                    Require(File.Exists(executable), "The executable must be extracted before version validation.");
                    validations++;
                    return Task.CompletedTask;
                }
                await AlternativeCoreVersions.SelectAsync(kind, release, default, store, Download, Validate);
                Require(AlternativeCoreVersions.ReadSelected(kind, store)?.Version == version && downloads == 1 && validations == 1,
                    "A verified release must become the selected version.");
                string installed = Directory.GetDirectories(store).Single();
                Require(AlternativeCoreVersions.Verified(kind, installed), "All installed files must match their hashes.");
                string snapshot = Path.Combine(root, kind + "-runtime");
                Directory.CreateDirectory(snapshot);
                foreach (string name in AlternativeCoreVersions.RequiredFiles(kind).Append(AlternativeCoreVersions.MetadataName(kind)))
                    File.Copy(Path.Combine(installed, name), Path.Combine(snapshot, name));
                Require(AlternativeCoreVersions.Verified(kind, snapshot) && AlternativeCoreVersions.RuntimeVersion(kind, snapshot) == version.ToString(3),
                    "Background sessions must retain their own verified version metadata.");
                await AlternativeCoreVersions.SelectAsync(kind, release, default, store, Download, Validate);
                Require(downloads == 1 && validations == 2, "A valid cached release must be rechecked without another download.");
                await File.AppendAllTextAsync(Path.Combine(installed, AlternativeCoreVersions.RequiredFiles(kind)[0]), "tampered");
                Require(!AlternativeCoreVersions.Verified(kind, installed), "Executable corruption must be detected.");
                await AlternativeCoreVersions.SelectAsync(kind, release, default, store, Download, Validate);
                Require(downloads == 2 && AlternativeCoreVersions.Verified(kind, installed), "A corrupt cache must be replaced with a verified copy.");
                var bad = release with { Version = new Version(kind == CoreKind.SingBox ? "1.14.7" : "26.11.10"), Digest = new byte[32] };
                try
                {
                    await AlternativeCoreVersions.SelectAsync(kind, bad, default, store, Download, Validate);
                    throw new InvalidOperationException("A mismatched archive hash was accepted.");
                }
                catch (IOException) { }
                Require(AlternativeCoreVersions.ReadSelected(kind, store)?.Version == version,
                    "A failed install must preserve the previous selected core.");
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    try { await AlternativeCoreVersions.SelectAsync(kind, null, cancelled.Token, store); throw new InvalidOperationException("Cancelled selection was accepted."); }
                    catch (OperationCanceledException) { }
                }
                Require(AlternativeCoreVersions.ReadSelected(kind, store)?.Version == version, "Cancellation must preserve the selected core.");
                await AlternativeCoreVersions.SelectAsync(kind, null, default, store);
                Require(AlternativeCoreVersions.ReadSelected(kind, store) is null && AlternativeCoreVersions.Verified(kind, snapshot),
                    "Returning to the recommended version must not invalidate a running snapshot.");
                if (live)
                {
                    var releases = await AlternativeCoreVersions.ListAsync(kind, CancellationToken.None);
                    Require(releases.Length > 0, "Official stable core versions must be available.");
                    var latest = releases[0];
                    string liveRoot = Path.Combine(root, kind + "-official");
                    await AlternativeCoreVersions.SelectAsync(kind, latest, CancellationToken.None, liveRoot);
                    string liveDirectory = Directory.GetDirectories(liveRoot).Single();
                    Require(AlternativeCoreVersions.Verified(kind, liveDirectory), "The official download must pass runtime verification.");
                    if (kind == CoreKind.SingBox)
                        Require(SingBoxInstallation.Verified(Path.Combine(liveDirectory, "sing-box.exe")), "sing-box sessions must accept the selected binary.");
                    else
                        Require(XrayInstallation.Verified(liveDirectory), "Xray sessions must accept the selected files.");
                    Console.WriteLine($"PASS official {kind} {latest.Version} download, SHA-256, executable version and runtime verification");
                }
            }
            Console.WriteLine("PASS core release parsing, cache verification, snapshots, failure rollback and cancellation");
        }
        finally
        {
            if (Directory.GetParent(root)?.FullName == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) &&
                Path.GetFileName(root).StartsWith("core-versions-fixture-", StringComparison.Ordinal))
                Directory.Delete(root, true);
        }
    }

    private static object Release(AlternativeCoreRelease release, bool draft, bool prerelease, bool unsafeUrl = false) => new
    {
        draft, prerelease, tag_name = release.Tag,
        assets = new[] { new { name = release.AssetName, state = "uploaded", browser_download_url = unsafeUrl ? "https://example.org/core.zip" : release.Address.AbsoluteUri,
            size = release.Size, digest = "sha256:" + Convert.ToHexString(release.Digest) } }
    };

    private static void MakeArchive(string path, CoreKind kind, Version version)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        string prefix = kind == CoreKind.SingBox ? $"sing-box-{version.ToString(3)}-windows-amd64/" : "";
        foreach (string name in AlternativeCoreVersions.RequiredFiles(kind))
        {
            using var output = zip.CreateEntry(prefix + name).Open();
            output.Write(Encoding.UTF8.GetBytes("fixture: " + name));
        }
        // Entries outside the allowlist are never extracted.
        using var ignored = zip.CreateEntry("../outside.txt").Open();
        ignored.Write("ignored"u8);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
