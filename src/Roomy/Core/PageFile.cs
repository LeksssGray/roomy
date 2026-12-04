using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Roomy.Core;

internal sealed record PageFilePlan(string Path, bool Automatic, long Ram, long Peak, long Allocated,
    uint? ConfiguredInitial, uint? ConfiguredMaximum, uint Initial, uint Maximum, string? Blocked)
{
    public string Report =>
        $"Файл: {Path}\nРежим: {(Automatic ? "управляет Windows" : "ручной")}\n" +
        $"Выделено сейчас: {Allocated:N0} МиБ\n" +
        (ConfiguredInitial is > 0 ? $"Задано: {ConfiguredInitial:N0}–{ConfiguredMaximum:N0} МиБ\n" : "") +
        $"ОЗУ: {Ram:N0} МиБ · пик выделенной памяти с запуска Windows: {Peak:N0} МиБ\n" +
        (Blocked ?? $"Предложение: {Initial:N0} МиБ при запуске, до {Maximum:N0} МиБ при росте нагрузки.");
}

internal static class PageFile
{
    const long MiB = 1024 * 1024;
    const string CrashControl = @"SYSTEM\CurrentControlSet\Control\CrashControl";

    public static PageFilePlan Read()
    {
        dynamic service = Connect();
        return Read((object)service, (object)Computer(service)).Plan;
    }

    static (PageFilePlan Plan, object? Setting) Read(dynamic service, dynamic computer)
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory)!;
        var path = Path.Combine(root, "pagefile.sys");
        var performance = new PerformanceInfo { Size = (uint)Marshal.SizeOf<PerformanceInfo>() };
        if (!K32GetPerformanceInfo(ref performance, performance.Size)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var ram = (long)((ulong)performance.PhysicalTotal * performance.PageSize / MiB);
        var peak = (long)(((ulong)performance.CommitPeak * performance.PageSize + MiB - 1) / MiB);
        var automatic = (bool)computer.Properties_.Item("AutomaticManagedPagefile").Value;
        long allocated = 0;
        var otherActive = false;
        foreach (dynamic usage in service.ExecQuery("SELECT Name, AllocatedBaseSize FROM Win32_PageFileUsage"))
        {
            if (string.Equals((string)usage.Properties_.Item("Name").Value, path, StringComparison.OrdinalIgnoreCase))
                allocated = Convert.ToInt64((object)usage.Properties_.Item("AllocatedBaseSize").Value);
            else otherActive = true;
        }
        object? setting = null;
        uint? currentInitial = null, currentMaximum = null;
        foreach (dynamic row in service.ExecQuery("SELECT * FROM Win32_PageFileSetting"))
        {
            if (!string.Equals((string)row.Properties_.Item("Name").Value, path, StringComparison.OrdinalIgnoreCase)) continue;
            setting = row;
            currentInitial = Convert.ToUInt32((object)row.Properties_.Item("InitialSize").Value);
            currentMaximum = Convert.ToUInt32((object)row.Properties_.Item("MaximumSize").Value);
            break;
        }

        using var crash = Registry.LocalMachine.OpenSubKey(CrashControl);
        var dump = (int?)crash?.GetValue("CrashDumpEnabled");
        var dumpFloor = dump is 0 or 3 ? 0 : ram + 257;
        var capacity = new DriveInfo(root).AvailableFreeSpace / MiB + allocated - 1024;
        var (initial, maximum) = Recommend(ram, peak, dumpFloor, capacity);
        var blocked = automatic && otherActive
            ? "Windows использует подкачку на нескольких дисках. Для этой схемы доступен автоматический режим Windows."
            : initial == 0 ? "На системном диске мало места для рассчитанного размера и резерва в 1 ГиБ." : null;
        return (new(path, automatic, ram, peak, allocated, currentInitial, currentMaximum, initial, maximum, blocked), setting);
    }

    internal static (uint Initial, uint Maximum) Recommend(long ram, long peak, long dumpFloor, long capacity)
    {
        var initial = Math.Max(Math.Max(1024, Math.Min(ram / 8, 32768)), Math.Max(dumpFloor, peak + Math.Max(1024, peak / 4) - ram));
        initial = (initial + 255) / 256 * 256;
        if (capacity < initial || initial > int.MaxValue) return (0, 0);
        var maximum = Math.Max(initial, Math.Max(ram / 2, peak + Math.Max(2048, peak / 2) - ram));
        return ((uint)initial, (uint)Math.Min(Math.Min(capacity, int.MaxValue), (maximum + 255) / 256 * 256));
    }

    public static PageFilePlan Apply(PageFilePlan? plan)
    {
        dynamic service = Connect();
        dynamic computer = Computer(service);
        if (plan is null)
        {
            if (!(bool)computer.Properties_.Item("AutomaticManagedPagefile").Value)
                SetAutomatic(computer, true);
            return Read((object)service, (object)computer).Plan;
        }

        var current = Read((object)service, (object)computer);
        if (current.Plan.Blocked is { } blocked) throw new InvalidOperationException(blocked);
        if (plan.Initial != current.Plan.Initial || plan.Maximum != current.Plan.Maximum ||
            plan.Automatic != current.Plan.Automatic || plan.ConfiguredInitial != current.Plan.ConfiguredInitial ||
            plan.ConfiguredMaximum != current.Plan.ConfiguredMaximum)
            throw new InvalidOperationException("Параметры изменились. Обновите расчёт и подтвердите размер ещё раз.");

        service.Security_.Privileges.AddAsString("SeCreatePagefilePrivilege", true);
        var changedMode = current.Plan.Automatic;
        if (changedMode) SetAutomatic(computer, false);
        try
        {
            dynamic setting = current.Setting ?? service.Get("Win32_PageFileSetting").SpawnInstance_();
            if (current.Setting is null) setting.Properties_.Item("Name").Value = plan.Path;
            setting.Properties_.Item("InitialSize").Value = (int)plan.Initial;
            setting.Properties_.Item("MaximumSize").Value = (int)plan.Maximum;
            setting.Put_();
        }
        catch
        {
            if (changedMode) SetAutomatic(computer, true);
            throw;
        }
        return Read((object)service, (object)computer).Plan;
    }

    static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: true)!;
        dynamic locator = Activator.CreateInstance(type)!;
        return locator.ConnectServer(".", @"root\cimv2");
    }

    static dynamic Computer(dynamic service)
    {
        foreach (dynamic row in service.ExecQuery("SELECT * FROM Win32_ComputerSystem")) return row;
        throw new InvalidOperationException("Windows не вернула настройки виртуальной памяти.");
    }

    static void SetAutomatic(dynamic computer, bool enabled)
    {
        computer.Properties_.Item("AutomaticManagedPagefile").Value = enabled;
        computer.Put_();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PerformanceInfo
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache;
        public nuint KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool K32GetPerformanceInfo(ref PerformanceInfo info, uint size);
}
