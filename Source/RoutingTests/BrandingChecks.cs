using System.IO;
using System.Text.Json;
using Linkway;

internal static class BrandingChecks
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "Linkway-branding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Libraries"));
        try
        {
            byte[] binary = File.ReadAllBytes(typeof(MainWindow).Assembly.Location);
            File.WriteAllBytes(Path.Combine(root, "Libraries/Linkway.Launcher.exe"), binary);
            File.WriteAllText(Path.Combine(root, "VPNDesktop.exe"), "preserve legacy shortcut target");
            BrandingMigration.EnsureLauncher(root);
            BrandingMigration.EnsureLauncher(root);
            if (!File.ReadAllBytes(Path.Combine(root, "Linkway.exe")).SequenceEqual(binary) ||
                File.ReadAllText(Path.Combine(root, "VPNDesktop.exe")) != "preserve legacy shortcut target")
                throw new Exception("Legacy launcher migration failed");
            var json = JsonSerializer.SerializeToElement(new[] { new {
                tag_name = "v1.6.4", draft = false, prerelease = false,
                assets = new[] { Asset("VPNDesktop-win-x64.zip"), Asset("Linkway-win-x64.zip") }
            }});
            foreach (bool experimental in new[] { false, true })
                if (!GitHubUpdates.ReadReleases(json, experimental).Single().Download.AbsolutePath.EndsWith("/Linkway-win-x64.zip"))
                    throw new Exception("New clients did not prefer Linkway asset");
            var legacyJson = JsonSerializer.SerializeToElement(new[] { new {
                tag_name = "v1.6.4", draft = false, prerelease = false,
                assets = new[] { Asset("VPNDesktop-win-x64.zip") }
            }});
            if (!GitHubUpdates.ReadReleases(legacyJson, false).Single().Download.AbsolutePath.EndsWith("/VPNDesktop-win-x64.zip"))
                throw new Exception("Historical package compatibility failed");
            Console.WriteLine("PASS launcher migration, legacy forwarder preservation, Linkway asset preference and historical asset fallback");
        }
        finally { Directory.Delete(root, true); }
        static object Asset(string name) => new { name, state = "uploaded", size = 123,
            digest = "sha256:" + new string('a', 64),
            browser_download_url = $"https://github.com/Perelgan/Linkway/releases/download/v1.6.4/{name}" };
    }
}
