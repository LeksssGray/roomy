using System.Net.Http;
using System.Text.Json;

namespace Roomy.Core;

/// <summary>
/// Asks GitHub once per launch whether a newer Roomy release exists. It only reads the latest
/// release's tag: nothing is downloaded or installed, and nothing about the PC is sent.
/// </summary>
public static class UpdateCheck
{
    public const string ReleasesPage = "https://github.com/LeksssGray/roomy/releases/latest";
    const string Api = "https://api.github.com/repos/LeksssGray/roomy/releases/latest";

    /// <summary>Accepts numeric versions with the fork's ru- prefix or the standard v prefix.</summary>
    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim();
        if (t.StartsWith("ru-", StringComparison.OrdinalIgnoreCase)) t = t[3..];
        else if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        return Version.TryParse(t, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    public static bool IsNewer(Version latest, Version current) =>
        latest > new Version(current.Major, current.Minor, Math.Max(0, current.Build));

    /// <summary>The newer version if there is one, otherwise null (also on any network or parse error).</summary>
    public static async Task<Version?> NewerVersionAsync(Version current, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Roomy/{current.Major}.{current.Minor}.{current.Build}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var doc = JsonDocument.Parse(await http.GetStringAsync(Api, ct));
            var latest = ParseTag(doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : null);
            return latest is not null && IsNewer(latest, current) ? latest : null;
        }
        catch { return null; }
    }
}
