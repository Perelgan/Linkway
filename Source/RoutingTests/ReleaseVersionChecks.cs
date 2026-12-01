using System.Text.Json;
using VPNDesktop;

internal static class ReleaseVersionChecks
{
    internal static void Run()
    {
        string[] timeline = ["1.6", "1.6.1", "1.6-beta.1", "1.6-beta.4", "1.6.2", "1.6.3-rc.1", "1.6.3",
            "1.6.3-beta.1", "1.6.3-beta.2", "1.6.3-beta.10", "1.6.4", "1.6.4-beta.1",
            "1.7", "1.7-beta.1", "2.0", "2.0-beta.1"];
        var versions = timeline.Select(tag => UpdateVersion.Parse(tag)!).ToArray();
        Require(versions.Reverse().Order().Select(version => version.ToString()).SequenceEqual(timeline),
            "betas extend the existing stable version and the next stable patch/minor supersedes them");
        for (int i = 0; i < versions.Length; i++)
        for (int j = 0; j < versions.Length; j++)
            Require(Math.Sign(versions[i].CompareTo(versions[j])) == Math.Sign(i.CompareTo(j)),
                "the whole release timeline must compare consistently in both directions");
        Require(UpdateVersion.Parse("1.6.3-beta.1")!.DisplayName == "1.6.3-beta.1",
            "the displayed beta retains the complete existing stable version");
        Require(UpdateVersion.Parse("1.2.0")!.CompareTo(UpdateVersion.Parse("1.2.0-rc.1")) > 0 &&
            UpdateVersion.Parse("1.6.2")!.CompareTo(UpdateVersion.Parse("1.6-beta.4")) > 0,
            "historical prerelease and 1.6 promotion ordering is preserved");

        var releases = JsonSerializer.SerializeToElement(new[]
        {
            Release("1.6.3-beta.2", prerelease: true, draft: true),
            Release("1.6.3"), Release("1.6.2"), Release("1.6.3-beta.1", prerelease: true)
        });
        Require(GitHubUpdates.OrderReleases(GitHubUpdates.ReadReleases(releases, experimental: true))
            .Select(release => release.Tag).SequenceEqual(["v1.6.3-beta.1", "v1.6.3", "v1.6.2"]),
            "experimental selection prefers the published beta and excludes draft builds");
        Require(GitHubUpdates.OrderReleases(GitHubUpdates.ReadReleases(releases, experimental: false))
            .Select(release => release.Tag).SequenceEqual(["v1.6.3", "v1.6.2"]),
            "the stable update channel continues to prefer stable 1.6.3");
        Console.WriteLine("PASS existing-version beta numbering, historical/future release ordering, experimental/stable channel selection and draft filtering.");
    }

    private static object Release(string version, bool prerelease = false, bool draft = false) => new
    {
        tag_name = "v" + version,
        prerelease,
        draft,
        assets = new[] { new
        {
            name = "VPNDesktop-win-x64.zip",
            state = "uploaded",
            size = 1024,
            digest = "sha256:" + new string('a', 64),
            browser_download_url = $"https://github.com/Perelgan/Linkway/releases/download/v{version}/VPNDesktop-win-x64.zip"
        } }
    };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
