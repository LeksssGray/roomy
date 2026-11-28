using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Roomy.Core;

namespace Roomy.Linux;

public sealed record LinuxFolder(string Title, string Path, bool IsProject = false, bool IsSharedPackageFolder = false);
public sealed record LinuxApplication(string Id, string Name, string Version, string Source, long? Estimate,
    string Identifier, string Installation, IReadOnlyList<LinuxFolder> Folders)
{
    public string Caption => $"{Name} · {Source}";
    public string SizeText => Estimate is { } bytes ? "≈ " + Format.Bytes(bytes) : "Нет оценки";
    public string ProjectId => Source == LinuxInventory.Flatpak ? $"flatpak:{Installation}:{Identifier}" : Id;
    public string? RemovalTarget { get; init; }
}

static class LinuxInventory
{
    internal const string Debian = "APT / dpkg";
    internal const string Flatpak = "Flatpak";
    internal const string Steam = "Steam";
    const string DebianList = "${db:Status-Status}\t${binary:Package}\t${Version}\t${Installed-Size}\t${Essential}\t${Protected}\t${Priority}\n";

    public static async Task<List<LinuxApplication>> ReadAsync(CancellationToken ct)
    {
        var dpkg = LinuxCommands.ReadAsync("/usr/bin/dpkg-query", ["-W", "-f=" + DebianList], ct);
        var flatpak = LinuxCommands.ReadAsync("/usr/bin/flatpak",
            ["list", "--app", "--columns=application,name,version,installation,size,ref"], ct);
        var steam = ReadSteam(ct);
        await Task.WhenAll(dpkg, flatpak);
        return ParseDebian((await dpkg) ?? "").Concat(ParseFlatpak((await flatpak) ?? "")).Concat(steam)
            .DistinctBy(app => app.Id, StringComparer.Ordinal)
            .OrderByDescending(app => app.Estimate).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal static IEnumerable<LinuxApplication> ParseDebian(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length != 7 || fields[0] != "installed" || !LinuxRemoval.IsDebianName(fields[1])) continue;
            yield return new("deb:" + fields[1], fields[1], fields[2], Debian,
                long.TryParse(fields[3], out var kb) && kb is >= 0 and <= long.MaxValue / 1024 ? kb * 1024 : null,
                fields[1], "", [])
            {
                RemovalTarget = fields[4] == "yes" || fields[5] == "yes" || fields[6] == "required" ? null : fields[1],
            };
        }
    }

    internal static IEnumerable<LinuxApplication> ParseFlatpak(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length < 5 || !Regex.IsMatch(fields[0], "^[A-Za-z0-9_-]+(?:\\.[A-Za-z0-9_-]+){2,}$")) continue;
            var reference = fields.Length > 5 ? LinuxRemoval.FlatpakReference(fields[0], fields[5]) : null;
            yield return new($"flatpak:{fields[3]}:{reference ?? fields[0]}", fields[1].Length > 0 ? fields[1] : fields[0],
                fields[2], Flatpak, FlatpakSize(fields[4]), fields[0], fields[3],
                [new("Данные Flatpak", Path.Combine(LinuxProfile.Home, ".var/app", fields[0]))])
            {
                RemovalTarget = reference,
            };
        }
    }

    static long? FlatpakSize(string value)
    {
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
        var unit = parts[1].ToUpperInvariant() switch { "B" => 1d, "KB" => 1e3, "MB" => 1e6, "GB" => 1e9, "TB" => 1e12, _ => 0 };
        return unit > 0 && number >= 0 && number * unit < long.MaxValue ? (long)(number * unit) : null;
    }

    static List<LinuxApplication> ReadSteam(CancellationToken ct)
    {
        var candidates = new[]
        {
            Path.Combine(LinuxProfile.Data, "Steam"),
            Path.Combine(LinuxProfile.Home, ".steam/steam"),
            Path.Combine(LinuxProfile.Home, ".var/app/com.valvesoftware.Steam/.local/share/Steam"),
        };
        var libraries = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates.Where(Directory.Exists))
        {
            libraries.Add(candidate);
            var vdf = ReadSmallText(Path.Combine(candidate, "steamapps/libraryfolders.vdf"));
            foreach (Match match in Regex.Matches(vdf, "\"path\"\\s+\"([^\"\r\n]+)\""))
            {
                var path = match.Groups[1].Value;
                if (Path.IsPathFullyQualified(path) && Directory.Exists(Path.Combine(path, "steamapps"))) libraries.Add(path);
            }
        }
        var games = new List<LinuxApplication>();
        foreach (var library in libraries)
        {
            foreach (var manifest in Files(Path.Combine(library, "steamapps"), "appmanifest_*.acf").Take(4096))
            {
                ct.ThrowIfCancellationRequested();
                var vdf = ReadSmallText(manifest);
                string Field(string key) => Regex.Match(vdf, "\"" + key + "\"\\s+\"([^\"\r\n]*)\"").Groups[1].Value;
                var id = Field("appid");
                var name = Field("name");
                var directory = Field("installdir");
                if (id is "228980" || !uint.TryParse(id, out _) || name.Length == 0 || directory.Length == 0 ||
                    directory is "." or ".." || directory.Contains('/') || directory.Contains('\\')) continue;
                var path = Path.Combine(library, "steamapps/common", directory);
                if (!Directory.Exists(path)) continue;
                games.Add(new("steam:" + id, name, "", Steam, long.TryParse(Field("SizeOnDisk"), out var bytes) && bytes > 0 ? bytes : null,
                    id, "", [new("Папка игры", path),
                        new("Кэш шейдеров", Path.Combine(library, "steamapps/shadercache", id)),
                        new("Префикс Proton", Path.Combine(library, "steamapps/compatdata", id))])
                {
                    RemovalTarget = id,
                });
            }
        }
        return games;
    }

    public static async Task<(IReadOnlyList<LinuxFolder> Folders, string PackageDetails)> DetailsAsync(
        LinuxApplication app, IEnumerable<ProjectLink> links, CancellationToken ct)
    {
        var folders = app.Folders.ToList();
        string packageDetails = "";
        if (app.Source == Debian)
        {
            var contents = await LinuxCommands.ReadAsync("/usr/bin/dpkg-query", ["-L", "--", app.Identifier], ct);
            var installedFiles = new List<string>();
            long measured = 0;
            foreach (var path in (contents ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(Path.IsPathFullyQualified).Distinct(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var file = new FileInfo(path);
                    if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    measured += file.Length;
                    installedFiles.Add(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var group in installedFiles.GroupBy(p => p.StartsWith("/usr/share/", StringComparison.Ordinal) ? "/usr/share" :
                         p.StartsWith("/usr/lib/", StringComparison.Ordinal) ? "/usr/lib" : Path.GetDirectoryName(p) ?? "/")
                         .OrderByDescending(g => g.Count()).Take(8))
                folders.Add(new($"Файлы пакета в каталоге ({group.Count()})", group.Key, IsSharedPackageFolder: true));
            packageDetails = installedFiles.Count > 0
                ? $"Файлы пакета: {installedFiles.Count:N0}, измерено {Format.Bytes(measured)}." : "";
        }
        else if (app.Source == Flatpak)
        {
            var scope = app.Installation switch { "user" => "--user", "system" => "--system", _ => "--installation=" + app.Installation };
            var path = (await LinuxCommands.ReadAsync("/usr/bin/flatpak",
                ["info", "--show-location", scope, app.RemovalTarget ?? app.Identifier], ct))?.Trim();
            if (path is not null && Path.IsPathFullyQualified(path)) folders.Add(new("Папка установки Flatpak", path));
        }

        var family = app.Identifier.Split(':', 2)[0];
        var cache = family switch
        {
            "firefox" or "firefox-esr" => "mozilla/firefox",
            "chromium" or "chromium-browser" => "chromium",
            "google-chrome-stable" => "google-chrome",
            "discord" => "discord",
            _ => null,
        };
        if (cache is not null) folders.Add(new("Кэш приложения", Path.Combine(LinuxProfile.Cache, cache)));
        if (family is "code" or "code-insiders" or "com.visualstudio.code")
        {
            var profile = family switch
            {
                "com.visualstudio.code" => Path.Combine(LinuxProfile.Home, ".var/app/com.visualstudio.code/config/Code"),
                "code-insiders" => Path.Combine(LinuxProfile.Config, "Code - Insiders"),
                _ => Path.Combine(LinuxProfile.Config, "Code"),
            };
            foreach (var path in ReadWorkspaceFolders(Path.Combine(profile, "User/workspaceStorage"), ct))
                folders.Add(new("Рабочая область VS Code", path, IsProject: true));
        }
        folders.AddRange(links.Where(link => link.ApplicationId == app.ProjectId)
            .Select(link => new LinuxFolder("Ручная привязка проекта", link.Path, IsProject: true)));
        return (folders.Where(folder => Directory.Exists(folder.Path)).DistinctBy(folder => folder.Path, StringComparer.Ordinal).ToArray(), packageDetails);
    }

    internal static IEnumerable<string> ReadWorkspaceFolders(string storage, CancellationToken ct)
    {
        foreach (var file in Files(storage, "workspace.json", recurse: true).Take(512))
        {
            ct.ThrowIfCancellationRequested();
            using var stored = ReadJson(file);
            if (stored?.RootElement.ValueKind != JsonValueKind.Object) continue;
            if (stored.RootElement.TryGetProperty("folder", out var folder) && LocalPath(folder) is { } single && Directory.Exists(single))
                yield return single;
            if (!stored.RootElement.TryGetProperty("workspace", out var workspace) || LocalPath(workspace) is not { } config ||
                !config.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)) continue;
            using var multiroot = ReadJson(config);
            if (multiroot?.RootElement.ValueKind != JsonValueKind.Object ||
                !multiroot.RootElement.TryGetProperty("folders", out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in entries.EnumerateArray().Take(128))
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var path = entry.TryGetProperty("uri", out var uri) ? LocalPath(uri) :
                    entry.TryGetProperty("path", out var relative) && relative.ValueKind == JsonValueKind.String
                        ? Path.Combine(Path.GetDirectoryName(config)!, relative.GetString()!) : null;
                if (path is not null && Directory.Exists(path)) yield return Path.GetFullPath(path);
            }
        }
    }

    static string? LocalPath(JsonElement element) => element.ValueKind == JsonValueKind.String &&
        Uri.TryCreate(element.GetString(), UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc ? uri.LocalPath : null;

    static JsonDocument? ReadJson(string file)
    {
        try { return JsonDocument.Parse(ReadSmallText(file), new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException) { return null; }
    }

    static string[] Files(string directory, string pattern, bool recurse = false)
    {
        try
        {
            return Directory.EnumerateFiles(directory, pattern, new EnumerationOptions
            {
                IgnoreInaccessible = true, RecurseSubdirectories = recurse, MaxRecursionDepth = 1,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).Take(4096).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    static string ReadSmallText(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length <= 1024 * 1024 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                ? File.ReadAllText(path) : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
