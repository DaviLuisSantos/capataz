using System.Security.Cryptography;
using System.Text.Json;
using Capataz.Client.I18n;

namespace Capataz.Cli.Install;

/// <summary>Reads GitHub releases, picks one by channel or version, and downloads assets checking their sha256.</summary>
public sealed class ReleaseFeed(HttpClient http, string gitHubRepo = ReleaseFeed.DefaultRepo, string? feedBase = null)
{
    public const string DefaultRepo = "DaviLuisSantos/capataz";
    public const string FeedEnvironmentVariable = "CAPATAZ_RELEASE_FEED";

    private sealed record Candidate(string Tag, SemVersion Version, bool Prerelease, Dictionary<string, string> Urls);

    public async Task<ReleaseInfo?> LatestAsync(string channel, CancellationToken ct)
    {
        var stableOnly = UpdateChannel.Normalize(channel) == UpdateChannel.Stable;
        var best = (await ListAsync(ct))
            .Where(c => !stableOnly || !c.Prerelease)
            .OrderByDescending(c => c.Version, Comparer<SemVersion>.Create(SemVersion.Compare))
            .FirstOrDefault();
        return best is null ? null : await LoadAsync(best, ct);
    }

    public async Task<ReleaseInfo?> ByVersionAsync(string version, CancellationToken ct)
    {
        var wanted = version.Trim().TrimStart('v', 'V');
        var found = (await ListAsync(ct)).FirstOrDefault(c => c.Tag.TrimStart('v', 'V') == wanted);
        return found is null ? null : await LoadAsync(found, ct);
    }

    /// <summary>Downloads the asset to <paramref name="destinationFile"/>; on a sha256 mismatch deletes it and throws.</summary>
    public async Task DownloadAsync(ReleaseAsset asset, string destinationFile, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(asset.DownloadUrl))
            throw new InvalidOperationException(Texts.T("cli-reports.releaseFeed.noUrl", ("name", asset.Name)));
        string actual;
        using (var resp = await http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(destinationFile, FileMode.Create, FileAccess.Write, FileShare.None);
            using var sha = SHA256.Create();
            await using var crypto = new CryptoStream(dst, sha, CryptoStreamMode.Write);
            await src.CopyToAsync(crypto, ct);
            await crypto.FlushFinalBlockAsync(ct);
            actual = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
        }
        if (!string.Equals(actual, asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(destinationFile); } catch (IOException) { }
            throw new InvalidDataException(
                Texts.T("cli-reports.releaseFeed.hashMismatch", ("name", asset.Name), ("expected", asset.Sha256), ("actual", actual)));
        }
    }

    private async Task<List<Candidate>> ListAsync(CancellationToken ct)
    {
        // feedBase, or else CAPATAZ_RELEASE_FEED, replaces the GitHub API with <base>/releases (same JSON); the end-to-end test uses it.
        var baseUrl = feedBase ?? Environment.GetEnvironmentVariable(FeedEnvironmentVariable);
        var listUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? $"https://api.github.com/repos/{gitHubRepo}/releases?per_page=30"
            : $"{baseUrl.Trim().TrimEnd('/')}/releases";
        using var resp = await http.GetAsync(listUrl, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<Candidate>();
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (Bool(r, "draft")) continue;
            var tag = Str(r, "tag_name");
            if (tag is null || !SemVersion.TryParse(tag, out var ver)) continue;
            var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (r.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                foreach (var a in assets.EnumerateArray())
                    if (Str(a, "name") is { } n && Str(a, "browser_download_url") is { } u) urls[n] = u;
            list.Add(new Candidate(tag, ver, Bool(r, "prerelease"), urls));
        }
        return list;
    }

    private async Task<ReleaseInfo> LoadAsync(Candidate c, CancellationToken ct)
    {
        if (!c.Urls.TryGetValue("release.json", out var manifestUrl))
            throw new InvalidOperationException(
                Texts.T("cli-reports.releaseFeed.noManifest", ("tag", c.Tag)));
        using var resp = await http.GetAsync(manifestUrl, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var version = Str(root, "version") ?? c.Tag.TrimStart('v', 'V');
        var channel = Str(root, "channel") ?? (version.Contains('-') ? UpdateChannel.Beta : UpdateChannel.Stable);
        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var a in arr.EnumerateArray())
            {
                var name = Str(a, "name");
                var sha = Str(a, "sha256");
                if (name is null || sha is null) continue;
                assets.Add(new ReleaseAsset(name, Str(a, "rid") ?? "", sha.ToLowerInvariant(),
                    c.Urls.GetValueOrDefault(name)));
            }
        return new ReleaseInfo(version, c.Tag, channel, assets);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
}
