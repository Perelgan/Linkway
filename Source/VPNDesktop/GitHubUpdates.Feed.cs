using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace VPNDesktop;

internal static partial class GitHubUpdates
{
    // GitHub's REST collection can omit a published release while its Atom feed
    // and tag endpoint already expose it. The feed supplies candidate tags only;
    // download URLs, channel flags and SHA-256 still come from verified API data.
    internal static async Task SupplementFromFeedAsync(List<GitHubRelease> releases, bool experimental,
        HttpClient client, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var request = MakeRequest(new Uri(ReleasesUrl + ".atom"));
            request.Headers.Accept.ParseAdd("application/atom+xml");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024
            });
            var feed = await XDocument.LoadAsync(reader, LoadOptions.None, deadline.Token);
            var known = releases.Select(release => release.Tag).ToHashSet(StringComparer.Ordinal);
            var tags = ReadFeedTags(feed, experimental).Where(tag => !known.Contains(tag)).ToArray();
            var found = await Task.WhenAll(tags.Select(ReadTagAsync));
            releases.AddRange(found.OfType<GitHubRelease>());
        }
        catch (Exception error) when (!token.IsCancellationRequested && OptionalFeedFailure(error))
        {
            // An optional source must never discard the complete REST catalog.
        }

        async Task<GitHubRelease?> ReadTagAsync(string tag)
        {
            try
            {
                using var request = MakeRequest(new Uri($"https://api.github.com/repos/{Repository}/releases/tags/{Uri.EscapeDataString(tag)}"));
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
                if (document.RootElement.GetProperty("tag_name").GetString() != tag) return null;
                var array = JsonSerializer.SerializeToElement(new[] { document.RootElement });
                return ReadReleases(array, experimental).SingleOrDefault();
            }
            catch (Exception error) when (!token.IsCancellationRequested && OptionalFeedFailure(error)) { return null; }
        }
    }

    internal static IEnumerable<string> ReadFeedTags(XDocument feed, bool experimental)
    {
        XNamespace atom = "http://www.w3.org/2005/Atom";
        if (feed.Root?.Name != atom + "feed") yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string prefix = $"/{Repository}/releases/tag/";
        foreach (var entry in feed.Root.Elements(atom + "entry").Take(20))
        {
            string? href = entry.Elements(atom + "link").FirstOrDefault(link =>
                (string?)link.Attribute("rel") == "alternate")?.Attribute("href")?.Value;
            if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string tag = Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..]);
            if (UpdateVersion.Parse(tag) is not { } version || !experimental && version.Prerelease is not null ||
                !seen.Add(tag)) continue;
            yield return tag;
        }
    }

    private static bool OptionalFeedFailure(Exception error) => error is HttpRequestException or IOException or
        XmlException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OperationCanceledException;
}
