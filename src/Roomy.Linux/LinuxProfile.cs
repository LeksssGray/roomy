using System.Text.Json;

namespace Roomy.Linux;

public sealed record ProjectLink(string ApplicationId, string Path);
public sealed record LinuxSettings(bool Background = false);

public sealed class LinuxProfile(bool installed, string? dataDirectory = null, string? configDirectory = null)
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string Cache => Xdg("XDG_CACHE_HOME", ".cache");
    public static string Config => Xdg("XDG_CONFIG_HOME", ".config");
    public static string Data => Xdg("XDG_DATA_HOME", ".local/share");
    public bool Installed => installed;
    public string StateDirectory { get; } = dataDirectory ?? (installed
        ? Path.Combine(Xdg("XDG_STATE_HOME", ".local/state"), "roomy")
        : Path.Combine(AppContext.BaseDirectory, "Roomy-data"));
    string ProjectFile => Path.Combine(StateDirectory, "projects.json");
    string SettingsFile => Path.Combine(StateDirectory, "settings.json");
    string Autostart => Path.Combine(configDirectory ?? Config, "autostart", "roomy.desktop");

    static string Xdg(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return value is not null && Path.IsPathFullyQualified(value) ? value : Path.GetFullPath(fallback, Home);
    }

    public List<ProjectLink> ReadProjects() => Read<List<ProjectLink>>(ProjectFile) ?? [];
    public LinuxSettings ReadSettings() => Read<LinuxSettings>(SettingsFile) ?? new();
    static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default;

    public void SaveProjects(IEnumerable<ProjectLink> projects) => AtomicWrite(ProjectFile, JsonSerializer.Serialize(projects));

    public void SetBackground(bool enabled)
    {
        if (!Installed) throw new InvalidOperationException("Автозапуск доступен в версии с установкой.");
        if (enabled)
            AtomicWrite(Autostart, """
                [Desktop Entry]
                Type=Application
                Name=Roomy
                Exec=/usr/bin/roomy --background
                Terminal=false
                """);
        else if (File.Exists(Autostart))
            File.Delete(Autostart);
        AtomicWrite(SettingsFile, JsonSerializer.Serialize(new LinuxSettings(enabled)));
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
