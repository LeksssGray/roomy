using System.Text.Json;
using Roomy.Localization;

namespace Roomy.Core;

public sealed record Preferences
{
    public bool RunInBackground { get; init; }
    public bool LowSpaceAlerts { get; init; }
    public bool WeeklyChecks { get; init; }
    public int LowSpaceGB { get; init; } = 10;
    public int CheckEveryMinutes { get; init; } = 30;
    /// <summary>Send cleaned files from Downloads to the Recycle Bin instead of deleting them.</summary>
    public bool RecycleDownloads { get; init; }
    /// <summary>Check GitHub for a newer version on launch. The Microsoft Store version never checks; the Store updates it.</summary>
    public bool CheckForUpdates { get; init; } = true;
    public bool ApplyUpdatesOnExit { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
    public DateTimeOffset? LastNotification { get; init; }
    public DateTimeOffset? LastWeeklyCheck { get; init; }

    public Preferences Normalize() => this with
    {
        LowSpaceGB = Math.Clamp(LowSpaceGB, 1, 500),
        CheckEveryMinutes = CheckEveryMinutes == 60 ? 60 : 30,
        ApplyUpdatesOnExit = CheckForUpdates && ApplyUpdatesOnExit,
    };

    public Preferences WithInstallerOptions(bool startup, bool lowSpace, bool weekly) => this with
    {
        RunInBackground = startup || lowSpace || weekly,
        LowSpaceAlerts = lowSpace,
        WeeklyChecks = weekly,
        LastWeeklyCheck = weekly && !WeeklyChecks ? null : LastWeeklyCheck,
    };
}

public sealed class PreferencesStore(string path)
{
    public static string DefaultPath => Path.Combine(AppProfile.DataDirectory, "settings.json");
    public string? LoadError { get; private set; }

    public Preferences Load()
    {
        try
        {
            return File.Exists(path)
                ? (JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) ?? new()).Normalize()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = S.CantReadSettings;
            return new();
        }
    }

    public void Save(Preferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(preferences.Normalize(), new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
            SweepAbandonedTempFiles(temp);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        LoadError = null;
    }

    /// <summary>
    /// A save that was interrupted by a crash or power loss can leave a settings.json.*.tmp behind.
    /// Sweep old ones after a successful save; the age check keeps a file another Roomy instance
    /// is writing right now safe.
    /// </summary>
    void SweepAbandonedTempFiles(string current)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var pattern = Path.GetFileName(path) + ".*.tmp";
            foreach (var f in Directory.GetFiles(dir, pattern))
                if (f != current && File.GetLastWriteTimeUtc(f) < DateTime.UtcNow - TimeSpan.FromHours(1))
                    File.Delete(f);
        }
        catch { /* never let tidy-up break the save */ }
    }
}

public static class ReminderPolicy
{
    public static bool CanNotify(Preferences p, DateTimeOffset now) => p.RunInBackground &&
        (p.SnoozedUntil is null || now >= p.SnoozedUntil) &&
        (p.LastNotification is null || now - p.LastNotification >= TimeSpan.FromDays(1));

    public static bool IsLowSpace(Preferences p, long freeBytes) => p.LowSpaceAlerts &&
        freeBytes >= 0 && freeBytes < p.LowSpaceGB * (1L << 30);

    public static bool WeeklyCheckDue(Preferences p, DateTimeOffset now) => p.WeeklyChecks &&
        CanNotify(p, now) && (p.LastWeeklyCheck is null || now - p.LastWeeklyCheck >= TimeSpan.FromDays(7));
}
