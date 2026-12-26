using System.Net.Http;
using System.Text.Json;

namespace Roomy.Core;

internal sealed record AvailableUpdate(string Tag, Version Version, bool HasWindowsPackages)
{
    public Uri Asset(string name) =>
        new($"https://github.com/LeksssGray/roomy/releases/download/{Uri.EscapeDataString(Tag)}/{Uri.EscapeDataString(name)}");
}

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

    internal static async Task<AvailableUpdate?> NewerReleaseAsync(Version current, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Roomy/{current.Major}.{current.Minor}.{current.Build}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var doc = JsonDocument.Parse(await http.GetStringAsync(Api, ct));
            return ReadRelease(doc.RootElement, current);
        }
        catch { return null; }
    }

    internal static AvailableUpdate? ReadRelease(JsonElement release, Version current)
    {
        if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True ||
            release.TryGetProperty("prerelease", out var preview) && preview.ValueKind == JsonValueKind.True)
            return null;
        var tag = release.GetProperty("tag_name").GetString();
        var latest = ParseTag(tag);
        if (tag is null || latest is null || !IsNewer(latest, current)) return null;
        var assets = release.TryGetProperty("assets", out var list)
            ? list.EnumerateArray().Where(a => a.GetProperty("state").GetString() == "uploaded")
                .Select(a => a.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal)
            : [];
        return new(tag, latest, assets.Contains(UpdatePackage.ManifestName) && assets.Contains(UpdatePackage.SignatureName) &&
            assets.Contains(UpdatePackage.AssetName(AppProfile.IsPortable)));
    }
}
