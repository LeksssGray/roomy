using System.Text.Json;

namespace Roomy.Linux;

public sealed record ProjectLink(string ApplicationId, string Path);
public sealed record LinuxSettings(bool Background = false, bool WeeklyCache = false)
{
    public bool Enabled => Background || WeeklyCache;
}
public sealed record LinuxBackgroundState(DateTimeOffset? LastCacheCheck = null, DateTimeOffset? LastNotice = null);

public sealed class LinuxProfile(bool installed, string? dataDirectory = null, string? configDirectory = null)
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
        Environment.SpecialFolderOption.DoNotVerify);
    public static string Cache => Xdg("XDG_CACHE_HOME", ".cache");
    public static string Config => Xdg("XDG_CONFIG_HOME", ".config");
    public static string Data => Xdg("XDG_DATA_HOME", ".local/share");
    public bool Installed => installed;
    public string StateDirectory { get; } = dataDirectory ?? (installed
        ? Path.Combine(Xdg("XDG_STATE_HOME", ".local/state"), "roomy")
        : Path.Combine(AppContext.BaseDirectory, "Roomy-data"));
    string ProjectFile => Path.Combine(StateDirectory, "projects.json");
    string SettingsFile => Path.Combine(StateDirectory, "settings.json");
    string BackgroundFile => Path.Combine(StateDirectory, "background.json");
    string Autostart => Path.Combine(configDirectory ?? Config, "autostart", "roomy.desktop");

    static string Xdg(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (value is not null && Path.IsPathFullyQualified(value)) return value;
        var home = Home;
        if (!Path.IsPathFullyQualified(home)) throw new InvalidOperationException("Не удалось определить домашний каталог пользователя.");
        return Path.GetFullPath(fallback, home);
    }

    public List<ProjectLink> ReadProjects() => Read<List<ProjectLink>>(ProjectFile) ?? [];
    public LinuxSettings ReadSettings() => Read<LinuxSettings>(SettingsFile) ?? new();
    public LinuxBackgroundState ReadBackgroundState() => Read<LinuxBackgroundState>(BackgroundFile) ?? new();
    static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default;

    public void SaveProjects(IEnumerable<ProjectLink> projects) => AtomicWrite(ProjectFile, JsonSerializer.Serialize(projects));

    public void SaveBackgroundState(LinuxBackgroundState state) => AtomicWrite(BackgroundFile, JsonSerializer.Serialize(state));

    public void SetBackground(bool enabled, bool weeklyCache = false)
    {
        if (!Installed) throw new InvalidOperationException("Автозапуск доступен в версии с установкой.");
        var settings = new LinuxSettings(enabled, weeklyCache);
        if (settings.Enabled)
            AtomicWrite(Autostart, """
                [Desktop Entry]
                Type=Application
                Name=Roomy
                Exec=/usr/bin/roomy --background
                Terminal=false
                """);
        else if (File.Exists(Autostart))
            File.Delete(Autostart);
        AtomicWrite(SettingsFile, JsonSerializer.Serialize(settings));
    }

    static void AtomicWrite(string destination, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, content + "\n");
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
