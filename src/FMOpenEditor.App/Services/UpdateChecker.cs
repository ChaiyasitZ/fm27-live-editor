using System.Net.Http;
using System.Text.Json;

namespace FMOpenEditor.App.Services;

public sealed record ReleaseUpdateInfo(string LatestVersion, string ReleaseUrl, string? ReleaseName);

/// <summary>
/// Lightweight, non-blocking check against GitHub Releases to let users know when a newer build is
/// published. Fails silently when offline and is never invoked during automated headless tests.
/// </summary>
public static class UpdateChecker
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/ChaiyasitZ/fm27-live-editor/releases/latest";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    static UpdateChecker()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("FMOpenEditor-UpdateCheck/1.0");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>Returns true when <paramref name="latestTag"/> represents a higher semantic version than <paramref name="currentVersion"/>.</summary>
    public static bool IsNewerVersion(string? currentVersion, string? latestTag)
    {
        if (!TryParseVersion(currentVersion, out var cur) || !TryParseVersion(latestTag, out var latest))
            return false;
        return latest > cur;
    }

    internal static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var dash = s.IndexOfAny(['-', '+']);
        if (dash >= 0) s = s[..dash];
        return Version.TryParse(s, out version!);
    }

    /// <summary>Queries GitHub Releases once; returns update info only if a strictly newer release exists, else null.</summary>
    public static async Task<ReleaseUpdateInfo?> CheckLatestAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            var url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(url)) return null;
            if (!IsNewerVersion(currentVersion, tag)) return null;
            return new ReleaseUpdateInfo(tag.TrimStart('v', 'V'), url, name);
        }
        catch
        {
            return null;
        }
    }
}
