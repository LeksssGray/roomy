using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Roomy.Core;

namespace Roomy.Linux;

internal sealed record MacDrive(string Id, string Name, long Bytes, bool IsVolume)
{
    public string Label => $"/dev/{Id} · {Name}" + (Bytes > 0 ? $" · {Format.Bytes(Bytes)}" : "");
}

internal static class MacDiagnostics
{
    const string DiskUtil = "/usr/sbin/diskutil";
    static bool IsDiskId(string value) => Regex.IsMatch(value, @"\Adisk[0-9]+(?:s[0-9]+)*\z");

    public static async Task<List<MacDrive>> DevicesAsync(CancellationToken ct)
    {
        var plist = await LinuxCommands.ReadAsync(DiskUtil, ["list", "-plist"], ct)
            ?? throw new IOException("macOS не вернула список устройств.");
        return ParseDevices(plist);
    }

    internal static List<MacDrive> ParseDevices(string plist)
    {
        var disks = Values(ParsePlist(plist)).GetValueOrDefault("AllDisksAndPartitions")?.Elements("dict") ?? [];
        var drives = new List<MacDrive>();
        foreach (var disk in disks) Visit(disk, whole: true);
        return drives.DistinctBy(drive => drive.Id).ToList();

        void Visit(XElement element, bool whole, bool apfs = false)
        {
            var data = Values(element);
            var id = Text(data, "DeviceIdentifier");
            if (!IsDiskId(id)) return;
            var content = Text(data, "Content");
            var name = Text(data, "VolumeName");
            if (name.Length == 0) name = Text(data, "Name");
            var volume = apfs || content is "Apple_HFS" or "Apple_APFS" && name.Length > 0;
            if (whole || volume)
                drives.Add(new(id, name.Length != 0 ? name : whole ? "Диск" : "Том APFS",
                    Number(data, "Size"), volume));
            foreach (var partition in data.GetValueOrDefault("Partitions")?.Elements("dict") ?? [])
                Visit(partition, whole: false);
            foreach (var partition in data.GetValueOrDefault("APFSVolumes")?.Elements("dict") ?? [])
                Visit(partition, whole: false, apfs: true);
        }
    }

    public static async Task<string> StatusAsync(MacDrive drive, CancellationToken ct)
    {
        var info = await DiskInfoAsync(drive, ct);
        var smart = Text(info, "SMARTStatus");
        var mount = Text(info, "MountPoint");
        var details = new List<string> { drive.Label };
        if (mount.Length != 0) details.Add("Точка монтирования: " + mount);
        var fileSystem = Text(info, "FilesystemName");
        if (fileSystem.Length != 0) details.Add("Файловая система: " + fileSystem);
        details.Add(smart switch
        {
            "Verified" => "SMART: проверка пройдена.",
            "Failing" => "SMART: накопитель сообщает об ошибке.",
            "" or "Not Supported" => "SMART: данные недоступны для этого устройства.",
            _ => "SMART: " + smart
        });
        return string.Join('\n', details);
    }

    public static async Task<(CommandResult Output, bool MountChanged)> VerifyAsync(MacDrive drive, bool allowMounted,
        CancellationToken ct, Action<string> writeLine)
    {
        var args = VerifyArguments(drive);
        var info = await DiskInfoAsync(drive, ct);
        if (Text(info, "FilesystemType") is not ("apfs" or "hfs"))
            throw new InvalidOperationException("Проверка доступна для томов APFS и HFS+.");
        var mount = Text(info, "MountPoint");
        var mounted = mount.Length != 0 || info.GetValueOrDefault("Mounted")?.Name == "true";
        if (mounted && !allowMounted)
            throw new InvalidOperationException("Том смонтирован. Разрешите временное отключение перед проверкой.");
        var result = await LinuxCommands.RunAsync(DiskUtil, args, ct, writeLine)
            ?? throw new IOException("Не удалось запустить проверку тома.");
        var after = await DiskInfoAsync(drive, ct);
        return (result, mount != Text(after, "MountPoint") ||
            mounted != (Text(after, "MountPoint").Length != 0 || after.GetValueOrDefault("Mounted")?.Name == "true"));
    }

    internal static string[] VerifyArguments(MacDrive drive)
    {
        if (!IsDiskId(drive.Id) || !drive.IsVolume)
            throw new InvalidOperationException("Выберите том APFS или HFS+.");
        return ["verifyVolume", "/dev/" + drive.Id];
    }

    static async Task<Dictionary<string, XElement>> DiskInfoAsync(MacDrive drive, CancellationToken ct)
    {
        if (!IsDiskId(drive.Id)) throw new InvalidOperationException("Неверный идентификатор устройства.");
        var plist = await LinuxCommands.ReadAsync(DiskUtil, ["info", "-plist", "/dev/" + drive.Id], ct)
            ?? throw new IOException("Устройство недоступно. Обновите список дисков.");
        var info = Values(ParsePlist(plist));
        if (Text(info, "DeviceIdentifier") != drive.Id)
            throw new IOException("Устройство изменилось. Обновите список дисков.");
        return info;
    }

    public static async Task<(long Total, string Report)> MemoryAsync(CancellationToken ct)
    {
        var size = LinuxCommands.ReadAsync("/usr/sbin/sysctl", ["-n", "hw.memsize"], ct);
        var vm = LinuxCommands.ReadAsync("/usr/bin/vm_stat", [], ct);
        var bytes = long.TryParse(await size, CultureInfo.InvariantCulture, out var total) ? total : 0;
        var report = bytes > 0 ? "Установлено: " + Format.Bytes(bytes) : "Объём памяти недоступен.";
        if (ParseFreeMemory(await vm ?? "") is { } free) report += "\nСвободно по vm_stat: " + Format.Bytes(free);
        return (bytes, report);
    }

    internal static long? ParseFreeMemory(string vm)
    {
        var page = Regex.Match(vm, @"page size of ([0-9]+) bytes");
        var free = Regex.Match(vm, @"^Pages free:\s*([0-9]+)", RegexOptions.Multiline);
        if (!long.TryParse(page.Groups[1].Value, out var pageBytes) || pageBytes <= 0 ||
            !long.TryParse(free.Groups[1].Value, out var freePages)) return null;
        return freePages <= long.MaxValue / pageBytes ? freePages * pageBytes : null;
    }

    static XElement? ParsePlist(string xml) => XDocument.Parse(xml).Root?.Element("dict");

    static Dictionary<string, XElement> Values(XElement? dict) =>
        (dict?.Elements("key") ?? []).Where(key => key.ElementsAfterSelf().Any())
            .ToDictionary(key => key.Value, key => key.ElementsAfterSelf().First(), StringComparer.Ordinal);

    static string Text(Dictionary<string, XElement> values, string key) => values.GetValueOrDefault(key)?.Value ?? "";
    static long Number(Dictionary<string, XElement> values, string key) =>
        long.TryParse(Text(values, key), CultureInfo.InvariantCulture, out var number) ? number : 0;
}
