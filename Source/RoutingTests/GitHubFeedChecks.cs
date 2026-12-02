using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using VPNDesktop;

internal static class GitHubFeedChecks
{
    internal static async Task RunAsync(bool live)
    {
        var known = GitHubUpdates.ReadReleases(JsonSerializer.SerializeToElement(new[]
        {
            Release("v1.6.3", prerelease: false), Release("v1.6.3-beta.1")
        }), true).ToArray();
        string feed = Feed([
            "https://github.com/Perelgan/Linkway/releases/tag/v1.6.3-beta.2",
            "https://github.com/Perelgan/Linkway/releases/tag/v1.6.3-beta.2",
            "https://github.com/Perelgan/Linkway/releases/tag/v1.6.3-beta.3",
            "https://github.com/Perelgan/Linkway/releases/tag/v1.6.3-beta.4",
            "https://github.com/Perelgan/Linkway/releases/tag/v1.6.3-beta.5",
            "https://github.com/Perelgan/Linkway/releases/tag/v1.6.3-beta.6",
            "https://github.com/Perelgan/Linkway/releases/tag/v1.6.3",
            "https://github.com/other/project/releases/tag/v9.0",
            "https://github.com.evil.test/Perelgan/Linkway/releases/tag/v9.0",
            "http://github.com/Perelgan/Linkway/releases/tag/v9.0",
            "https://github.com/Perelgan/Linkway/releases/tag/v9.0?redirect=evil",
            "https://github.com/Perelgan/Linkway/releases/tag/android-v1.6.3-beta.2"
        ]);
        using var handler = new FixtureHandler(feed, tag => tag switch
        {
            "v1.6.3-beta.2" => JsonSerializer.Serialize(Release(tag)),
            "v1.6.3-beta.3" => JsonSerializer.Serialize(Release(tag, draft: true)),
            "v1.6.3-beta.4" => JsonSerializer.Serialize(Release(tag, digest: false)),
            "v1.6.3-beta.5" => JsonSerializer.Serialize(Release("v1.6.3-beta.99")),
            _ => null
        });
        using var client = new HttpClient(handler);
        var catalog = known.ToList();
        await GitHubUpdates.SupplementFromFeedAsync(catalog, true, client, CancellationToken.None);
        Require(GitHubUpdates.OrderReleases(catalog).Select(release => release.Tag).SequenceEqual(
            ["v1.6.3-beta.2", "v1.6.3-beta.1", "v1.6.3"]),
            "stale REST catalog gains the verified beta without losing older versions");
        Require(handler.Tags.Count == 5 && handler.Tags.Count(tag => tag == "v1.6.3-beta.2") == 1,
            "no duplicate, foreign, Android, known or malformed tag requests");
        Require(catalog.Single(release => release.Tag == "v1.6.3-beta.2").Manifest is not null,
            "incremental update manifest remains available");
        Console.WriteLine("PASS stale REST list supplemented by verified Atom candidate; drafts, absent checksums, wrong tags and foreign URLs rejected");

        using var stableHandler = new FixtureHandler(feed, _ => throw new Exception("Stable channel must not fetch beta metadata"));
        using var stableClient = new HttpClient(stableHandler);
        var stable = known.Where(release => release.Version.Prerelease is null).ToList();
        await GitHubUpdates.SupplementFromFeedAsync(stable, false, stableClient, CancellationToken.None);
        Require(stable is [{ Tag: "v1.6.3" }] && stableHandler.Tags.Count == 0, "stable channel stays separate");

        foreach (string invalid in new[]
        {
            "<invalid>",
            "<!DOCTYPE feed [<!ENTITY x SYSTEM 'file:///not-allowed'>]><feed xmlns='http://www.w3.org/2005/Atom'>&x;</feed>"
        })
        {
            using var brokenClient = new HttpClient(new FixtureHandler(invalid, _ => null));
            var retained = known.ToList();
            await GitHubUpdates.SupplementFromFeedAsync(retained, true, brokenClient, CancellationToken.None);
            Require(retained.SequenceEqual(known), "bad or external-entity XML cannot replace the verified REST catalog");
        }
        using (var offline = new HttpClient(new FixtureHandler(null, _ => null)))
        {
            var retained = known.ToList();
            await GitHubUpdates.SupplementFromFeedAsync(retained, true, offline, CancellationToken.None);
            Require(retained.SequenceEqual(known), "unavailable optional feed preserves the REST catalog");
        }
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try
            {
                await GitHubUpdates.SupplementFromFeedAsync(known.ToList(), true, client, cancellation.Token);
                throw new Exception("Caller cancellation was swallowed");
            }
            catch (OperationCanceledException) { }
        }
        Console.WriteLine("PASS stable channel, full REST history, XML safety, optional-source failure and caller cancellation preserved");
        if (!live) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var current = await GitHubUpdates.ListAsync(true, deadline.Token);
        var stableLive = await GitHubUpdates.ListAsync(false, deadline.Token);
        Require(current.Any(release => release.Tag == "v1.6.3-beta.2" && release.Manifest is not null) &&
            stableLive.All(release => release.Version.Prerelease is null), "published beta.2 is discoverable in the real updater");
        Console.WriteLine("PASS live production updater finds beta.2 with SHA-256/manifest; experimental latest: " + current[0].Tag +
            "; stable latest: " + stableLive[0].Tag + "; no installation or settings writes");
    }

    private static object Release(string tag, bool prerelease = true, bool draft = false, bool digest = true) => new
    {
        tag_name = tag, prerelease, draft,
        assets = new[]
        {
            new { name = "VPNDesktop-win-x64.zip", state = "uploaded", size = 123,
                digest = digest ? "sha256:" + new string('a', 64) : null,
                browser_download_url = $"https://github.com/Perelgan/Linkway/releases/download/{tag}/VPNDesktop-win-x64.zip" },
            new { name = "VPNDesktop-win-x64.files.json", state = "uploaded", size = 42,
                digest = (string?)("sha256:" + new string('b', 64)),
                browser_download_url = $"https://github.com/Perelgan/Linkway/releases/download/{tag}/VPNDesktop-win-x64.files.json" }
        }
    };

    private static string Feed(string[] urls)
    {
        XNamespace atom = "http://www.w3.org/2005/Atom";
        return new XDocument(new XElement(atom + "feed", urls.Select(url => new XElement(atom + "entry",
            new XElement(atom + "title", "Untrusted title"),
            new XElement(atom + "link", new XAttribute("rel", "alternate"), new XAttribute("href", url)))))).ToString();
    }

    private sealed class FixtureHandler(string? feed, Func<string, string?> metadata) : HttpMessageHandler
    {
        internal List<string> Tags { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Require(request.Headers.Authorization is null, "public feed requests must not transmit credentials");
            string content;
            string type;
            if (request.RequestUri!.AbsoluteUri == "https://github.com/Perelgan/Linkway/releases.atom")
            {
                if (feed is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                content = feed; type = "application/atom+xml";
            }
            else
            {
                const string prefix = "https://api.github.com/repos/Perelgan/Linkway/releases/tags/";
                Require(request.RequestUri.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal), "metadata requests must stay on the official tag endpoint");
                string tag = Uri.UnescapeDataString(request.RequestUri.AbsoluteUri[prefix.Length..]);
                lock (Tags) Tags.Add(tag);
                string? json = metadata(tag);
                if (json is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                content = json; type = "application/json";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, type) });
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
