using System.Globalization;

namespace Roomy.Linux;

internal sealed record LinuxSwapPlan(long Total, long Used, long Managed, long Suggested, bool Configured, string? InstallBlocked)
{
    public string Report =>
        $"Подкачка в системе: {Total:N0} МиБ · занято: {Used:N0} МиБ\n" +
        $"Файл Roomy: {(Managed > 0 ? $"активен, {Managed:N0} МиБ" : Configured ? "настроен, сейчас не активен" : "отсутствует")}\n" +
        (Suggested == 0 ? "Дополнительная подкачка по текущему расчёту не требуется." : $"Рекомендуемый дополнительный объём: {Suggested:N0} МиБ.") +
        (InstallBlocked is { } blocked ? "\n" + blocked : "");
}

internal static class LinuxSwap
{
    const string Helper = "/usr/lib/roomy/roomy-swap";
    const string Unit = "/etc/systemd/system/var-lib-roomyswap-swapfile.swap";
    const string SwapFile = "/var/lib/roomyswap/swapfile";
    const long MiB = 1024 * 1024;
    public static bool CanManage => File.Exists(Helper) && LinuxDiagnostics.CanElevate && Directory.Exists("/run/systemd/system");

    public static LinuxSwapPlan Read()
    {
        var memory = LinuxDiagnostics.ParseMemory(File.ReadLines("/proc/meminfo"));
        var managed = ReadManagedSize(File.ReadLines("/proc/swaps"));
        var total = memory.SwapTotal / MiB;
        var used = Math.Max(0, memory.SwapTotal - memory.SwapFree) / MiB;
        var configured = File.Exists(Unit) || managed > 0;
        var suggested = RecommendedSize(memory.Total / MiB, memory.Available / MiB, Math.Max(0, total - managed), used);
        var mount = LinuxMounts.Read().Where(row => LinuxMounts.Within(row.Path, SwapFile))
            .MaxBy(row => row.Path.Length);
        var free = mount is null ? 0 : new DriveInfo(mount.Path).AvailableFreeSpace / MiB;
        var blocked = !CanManage ? "Для применения нужен установленный пакет Roomy, systemd и агент polkit." :
            configured ? "Чтобы задать другой размер, сначала снимите файл Roomy." :
            mount?.Type != "ext4" ? "Автоматическая установка доступна, когда /var/lib находится на ext4." :
            suggested > 0 && free < suggested + 1024 ? "Недостаточно места с учётом резерва в 1 ГиБ." : null;
        return new(total, used, managed, suggested, configured, blocked);
    }

    internal static long RecommendedSize(long ram, long available, long existing, long used)
    {
        if (ram <= 0) return 0;
        var baseline = Math.Clamp(ram / 4, 512, 8192);
        var demand = Math.Clamp(used, 0, 16384) * 2 + Math.Max(0, ram / 8 - available);
        var needed = Math.Max(0, Math.Max(baseline, demand) - existing);
        return Math.Min(32768, (needed + 255) / 256 * 256);
    }

    internal static long ReadManagedSize(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 3 && fields[0] == SwapFile &&
                long.TryParse(fields[2], CultureInfo.InvariantCulture, out var kib) && kib is > 0 and <= long.MaxValue - 1023)
                return (kib + 1023) / 1024;
        }
        return 0;
    }

    public static async Task<CommandResult> ApplyAsync(long? size, CancellationToken ct, Action<string> writeLine)
    {
        if (!CanManage) throw new InvalidOperationException("Системная установка подкачки недоступна.");
        var arguments = size is { } mib
            ? new[] { "install", mib.ToString(CultureInfo.InvariantCulture) }
            : ["remove"];
        return await LinuxCommands.RunAsync("/usr/bin/pkexec", ["--disable-internal-agent", Helper, ..arguments], ct, writeLine)
            ?? throw new IOException("Не удалось запустить настройку подкачки.");
    }
}
