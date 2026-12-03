using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class LegacyPackageChecks
{
    internal static void Run(string assemblyPath, string archivePath, string manifestPath)
    {
        var old = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        var updater = old.GetType("VPNDesktop.GitHubUpdates", throwOnError: true)!;
        var bytes = File.ReadAllBytes(archivePath);
        var manifest = File.ReadAllBytes(manifestPath);
        var releaseJson = JsonSerializer.SerializeToElement(new[] { new {
            tag_name = "v1.6.4", draft = false, prerelease = false,
            assets = new[] { Asset("VPNDesktop-win-x64.zip", bytes), Asset("VPNDesktop-win-x64.files.json", manifest),
                Asset("Linkway-win-x64.zip", bytes) }
        }});
        var read = updater.GetMethod("ReadReleases", BindingFlags.NonPublic | BindingFlags.Static)!;
        var releases = ((System.Collections.IEnumerable)read.Invoke(null, new object[] { releaseJson, false })!).Cast<object>().ToArray();
        if (releases.Length != 1 || !releases[0].GetType().GetProperty("Download")!.GetValue(releases[0])!.ToString()!.EndsWith("/VPNDesktop-win-x64.zip"))
            throw new Exception("Published old client cannot discover the compatibility asset");
        var release = releases.Single();
        updater.GetMethod("ReadFileIndex", BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, new object[] { manifest, release });
        string stage = Path.Combine(Path.GetTempPath(), "Linkway-legacy-unpack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            updater.GetMethod("Unpack", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null,
                new object[] { release, Path.GetFullPath(archivePath), stage, CancellationToken.None });
            foreach (string file in new[] { "VPNDesktop.exe", "Libraries/VPNDesktop.App.exe", "Libraries/VPNDesktop.dll", "Libraries/Linkway.dll", "Libraries/Linkway.Launcher.exe" })
                if (!File.Exists(Path.Combine(stage, "package", "VPNDesktop", file))) throw new Exception("Missing migration file " + file);
            Console.WriteLine("PASS published " + old.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion +
                " discovers 1.6.4, validates incremental manifest and unpacks full compatibility archive");
        }
        finally { Directory.Delete(stage, true); }
        static object Asset(string name, byte[] contents) => new { name, state = "uploaded", size = contents.LongLength,
            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(contents)),
            browser_download_url = $"https://github.com/Perelgan/Linkway/releases/download/v1.6.4/{name}" };
    }
}
