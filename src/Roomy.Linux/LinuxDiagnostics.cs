using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Roomy.Core;

namespace Roomy.Linux;

internal sealed record LinuxDrive(string Path, string Id, string Type, string Model, string Transport, long Bytes,
    bool? Rotating, bool ReadOnly, string FileSystem, IReadOnlyList<string> Mounts, long? DiscardMax)
{
    public bool CanCheckFileSystem => FileSystem is "ext2" or "ext3" or "ext4" && Mounts.Count == 0;
    public string Label => $"{Path} · {Format.Bytes(Bytes)}" + (Model.Length == 0 ? "" : " · " + Model);
}

internal sealed record LinuxMemory(long Total, long Available, long SwapTotal, long SwapFree, long? HardwareCorrupted,
    long? Corrected, long? Uncorrected);
internal sealed record SmartReport(bool? Passed, long? Temperature, long? CriticalWarning, long? MediaErrors,
    long? ReallocatedSectors, long? PendingSectors, long? OfflineUncorrectable);

internal static class LinuxDiagnostics
{
    const string DeviceColumns = "NAME,MAJ:MIN,TYPE,MODEL,TRAN,SIZE,ROTA,RO,FSTYPE,MOUNTPOINTS,DISC-MAX";
    public static string? SmartTool => Available("/usr/sbin/smartctl", "/usr/bin/smartctl");
    public static string? FsTool => Available("/usr/sbin/e2fsck", "/sbin/e2fsck");
    public static string? MemoryTool => Available("/usr/bin/memtester", "/usr/sbin/memtester");
    public static bool CanElevate => File.Exists("/usr/bin/pkexec");
    static string? Available(params string[] paths) => paths.FirstOrDefault(File.Exists);

    public static async Task<List<LinuxDrive>> DevicesAsync(CancellationToken ct)
    {
        var data = await LinuxCommands.ReadAsync("/usr/bin/lsblk",
            ["--json", "--bytes", "--paths", "--output", DeviceColumns], ct);
        if (string.IsNullOrWhiteSpace(data)) throw new IOException("Не удалось получить список устройств через lsblk.");
        return ParseDevices(data);
    }

    internal static List<LinuxDrive> ParseDevices(string data)
    {
        using var json = JsonDocument.Parse(data);
        if (!json.RootElement.TryGetProperty("blockdevices", out var root) || root.ValueKind != JsonValueKind.Array) return [];
        var devices = new Dictionary<string, LinuxDrive>(StringComparer.Ordinal);
        void Visit(JsonElement rows)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var type = Text(row, "type");
                var path = Text(row, "name");
                var id = Text(row, "maj:min");
                if (type is not ("loop" or "rom") && IsDevicePath(path) && Regex.IsMatch(id, @"^\d+:\d+$"))
                {
                    var mounts = MountPaths(row).ToArray();
                    if (devices.TryGetValue(id, out var old))
                        devices[id] = old with { Mounts = old.Mounts.Concat(mounts).Distinct(StringComparer.Ordinal).ToArray() };
                    else
                        devices[id] = new(path, id, type, Text(row, "model").Trim(), Text(row, "tran"),
                            Number(row, "size") ?? 0, Flag(row, "rota"), Flag(row, "ro") == true,
                            Text(row, "fstype"), mounts, Number(row, "disc-max"));
                }
                if (row.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                    Visit(children);
            }
        }
        Visit(root);
        return devices.Values.ToList();
    }

    static IEnumerable<string> MountPaths(JsonElement device)
    {
        if (!device.TryGetProperty("mountpoints", out var mounts)) yield break;
        if (mounts.ValueKind == JsonValueKind.String && mounts.GetString() is { Length: > 0 } single) yield return single;
        if (mounts.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in mounts.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } path) yield return path;
    }

    internal static bool IsDevicePath(string path) => Regex.IsMatch(path,
        @"\A/dev/(?:mapper/)?[A-Za-z0-9][A-Za-z0-9_.+:-]*\z");

    public static LinuxMemory Memory()
    {
        var memory = ParseMemory(File.ReadLines("/proc/meminfo"));
        var controllers = "/sys/devices/system/edac/mc";
        var errors = new List<(long? Corrected, long? Uncorrected)>();
        if (Directory.Exists(controllers))
        {
            try
            {
                foreach (var controller in Directory.EnumerateDirectories(controllers, "mc*"))
                    errors.Add((ReadCounter(Path.Combine(controller, "ce_count")), ReadCounter(Path.Combine(controller, "ue_count"))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return memory with
        {
            Corrected = errors.Any(row => row.Corrected.HasValue) ? errors.Sum(row => row.Corrected ?? 0) : null,
            Uncorrected = errors.Any(row => row.Uncorrected.HasValue) ? errors.Sum(row => row.Uncorrected ?? 0) : null,
        };
    }

    static long? ReadCounter(string path)
    {
        try { return long.TryParse(File.ReadAllText(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static LinuxMemory ParseMemory(IEnumerable<string> lines)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 3 && fields[0].EndsWith(':') && fields[2] == "kB" &&
                long.TryParse(fields[1], CultureInfo.InvariantCulture, out var kb) && kb is >= 0 and <= long.MaxValue / 1024)
                values[fields[0][..^1]] = kb * 1024;
        }
        return new(values.GetValueOrDefault("MemTotal"), values.GetValueOrDefault("MemAvailable"),
            values.GetValueOrDefault("SwapTotal"), values.GetValueOrDefault("SwapFree"),
            values.TryGetValue("HardwareCorrupted", out var hardware) ? hardware : null, null, null);
    }

    public static async Task<string> TrimTimerAsync(CancellationToken ct)
    {
        if (!Directory.Exists("/run/systemd/system")) return "Таймер systemd недоступен в этом сеансе.";
        var result = await LinuxCommands.RunAsync("/usr/bin/systemctl", ["is-enabled", "fstrim.timer"], ct);
        return result?.Output.Trim() switch
        {
            "enabled" or "enabled-runtime" => "Таймер fstrim включён.",
            "disabled" or "masked" or "masked-runtime" => "Таймер fstrim выключен.",
            _ => "Состояние таймера fstrim неизвестно.",
        };
    }

    public static async Task<CommandResult> SmartAsync(LinuxDrive selected, bool elevate, CancellationToken ct)
    {
        var current = await FindDeviceAsync(selected, ct);
        if (current.Type != "disk") throw new InvalidOperationException("Для SMART выберите физический диск.");
        var command = SmartTool ?? throw new InvalidOperationException("Для чтения SMART установите пакет smartmontools.");
        return await RunAsync(command, ["-j", "-H", "-A", current.Path], elevate, ct);
    }

    internal static SmartReport? ParseSmart(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var nvme = Child(root, "nvme_smart_health_information_log");
            var ata = Child(Child(root, "ata_smart_attributes"), "table");
            long? Attribute(int id)
            {
                if (ata.ValueKind != JsonValueKind.Array) return null;
                foreach (var attr in ata.EnumerateArray())
                    if (Number(attr, "id") == id) return Number(Child(attr, "raw"), "value");
                return null;
            }
            var report = new SmartReport(Flag(Child(root, "smart_status"), "passed"),
                Number(Child(root, "temperature"), "current") ?? Number(nvme, "temperature"),
                Number(nvme, "critical_warning"), Number(nvme, "media_errors"), Attribute(5), Attribute(197), Attribute(198));
            return report == new SmartReport(null, null, null, null, null, null, null) ? null : report;
        }
        catch (JsonException) { return null; }
    }

    public static async Task<(CommandResult Output, bool MountChanged)> FileSystemAsync(
        LinuxDrive selected, bool elevate, CancellationToken ct, Action<string>? writeLine = null)
    {
        var current = await FindDeviceAsync(selected, ct);
        if (!current.CanCheckFileSystem) throw new InvalidOperationException("Размонтируйте ext2, ext3 или ext4 перед проверкой.");
        var command = FsTool ?? throw new InvalidOperationException("Для проверки ext нужен пакет e2fsprogs.");
        var result = await RunAsync(command, FsArguments(current), elevate, ct, writeLine);
        var devices = await DevicesAsync(ct);
        var stable = devices.Any(device => device.Id == current.Id && device.Path == current.Path && device.CanCheckFileSystem);
        return (result, !stable);
    }

    internal static string[] FsArguments(LinuxDrive current)
    {
        if (!IsDevicePath(current.Path) || !current.CanCheckFileSystem)
            throw new InvalidOperationException("Проверка требует доступного размонтированного ext-устройства.");
        return ["-f", "-n", current.Path];
    }

    public static async Task<CommandResult> MemoryTestAsync(CancellationToken ct)
    {
        if (Memory().Available < 192L * 1024 * 1024)
            throw new InvalidOperationException("Для короткой проверки нужно не менее 192 МиБ доступной памяти.");
        var command = MemoryTool ?? throw new InvalidOperationException("Для короткого теста ОЗУ установите пакет memtester.");
        return await RunAsync(command, ["32M", "1"], false, ct);
    }

    static async Task<LinuxDrive> FindDeviceAsync(LinuxDrive selected, CancellationToken ct)
    {
        var devices = await DevicesAsync(ct);
        return devices.FirstOrDefault(device => device.Id == selected.Id && device.Path == selected.Path && File.Exists(device.Path))
            ?? throw new InvalidOperationException("Устройство недоступно. Обновите список дисков.");
    }

    static async Task<CommandResult> RunAsync(string command, string[] args, bool elevate, CancellationToken ct,
        Action<string>? writeLine = null)
    {
        if (elevate && !CanElevate) throw new InvalidOperationException("Для запроса прав нужен pkexec и агент polkit.");
        var result = elevate
            ? await LinuxCommands.RunAsync("/usr/bin/pkexec", ["--disable-internal-agent", command, ..args], ct, writeLine)
            : await LinuxCommands.RunAsync(command, args, ct, writeLine);
        return result ?? throw new IOException("Диагностическая утилита недоступна.");
    }

    static JsonElement Child(JsonElement row, string key) => row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(key, out var value) ? value : default;
    static string Text(JsonElement row, string key) => Child(row, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";
    static long? Number(JsonElement row, string key) => Child(row, key) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out var n) => n,
        { ValueKind: JsonValueKind.String } value when long.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };
    static bool? Flag(JsonElement row, string key) => Child(row, key) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => Number(row, key) is { } n ? n != 0 : null,
    };
}
