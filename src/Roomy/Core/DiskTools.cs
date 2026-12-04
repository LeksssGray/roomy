using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Text;

namespace Roomy.Core;

public enum DiskOperation { Check, Health, Analyze, Optimize }

public static class DiskTools
{
    public static ProcessStartInfo? VolumeTool(DiskOperation operation, string? root)
    {
        if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\')
            return null;

        var (tool, option) = operation switch
        {
            DiskOperation.Check => ("chkdsk.exe", null),
            DiskOperation.Analyze => ("defrag.exe", "/A"),
            DiskOperation.Optimize => ("defrag.exe", "/O"),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding((int)GetOEMCP()) ?? Encoding.UTF8;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding
        };
        info.ArgumentList.Add($"{char.ToUpperInvariant(root[0])}:");
        if (option != null)
        {
            info.ArgumentList.Add(option);
            info.ArgumentList.Add("/V");
        }
        return info;
    }

    public static async Task<(int ExitCode, string Report)> RunVolumeToolAsync(DiskOperation operation, string root)
    {
        var info = VolumeTool(operation, root);
        if (info == null || new DriveInfo(root) is not { DriveType: DriveType.Fixed, IsReady: true })
            throw new IOException("Выбранный локальный том недоступен.");

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows не запустила средство.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var report = string.Join(Environment.NewLine, new[] { (await output).Trim(), (await errors).Trim() }
            .Where(part => part.Length > 0));
        return (process.ExitCode, report);
    }

    public static string StorageHealth()
    {
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: true)!;
        dynamic locator = Activator.CreateInstance(locatorType)!;
        dynamic service = locator.ConnectServer(".", @"root\Microsoft\Windows\Storage");
        dynamic disks = service.ExecQuery("SELECT FriendlyName, MediaType, HealthStatus, OperationalStatus FROM MSFT_PhysicalDisk");
        var rows = new List<string>();
        foreach (dynamic disk in disks)
        {
            dynamic properties = disk.Properties_;
            var name = (string?)properties.Item("FriendlyName").Value;
            var media = (object?)properties.Item("MediaType").Value;
            var health = (object?)properties.Item("HealthStatus").Value;
            var status = (Array?)properties.Item("OperationalStatus").Value;
            var mediaText = media?.ToString() switch
            {
                "3" => "HDD", "4" => "SSD", "5" => "SCM", _ => "тип неизвестен"
            };
            var healthText = health?.ToString() switch
            {
                "0" => "Исправен", "1" => "Предупреждение", "2" => "Неисправен", _ => "Неизвестно"
            };
            var state = status is { Length: > 0 }
                ? string.Join(", ", status.Cast<object>().Select(code => OperationalStatus(Convert.ToInt32(code))))
                : "Неизвестно";
            rows.Add($"{name ?? "Накопитель"} · {mediaText}\nСостояние: {healthText}\nРабочий статус: {state}");
        }
        return rows.Count == 0 ? "Windows не вернула сведения о физических накопителях." : string.Join("\n\n", rows);
    }

    static string OperationalStatus(int code) => code switch
    {
        0 => "Неизвестно",
        2 => "Работает",
        3 => "Работает со сбоями",
        4 => "Требует внимания",
        5 => "Прогнозируется отказ",
        6 => "Ошибка",
        7 => "Неустранимая ошибка",
        8 => "Запускается",
        9 => "Останавливается",
        10 => "Остановлен",
        11 => "Обслуживается",
        12 => "Связь не установлена",
        13 => "Связь потеряна",
        14 => "Аварийно остановлен",
        15 => "Неактивен",
        16 => "Ошибка связанного устройства",
        17 => "Операция завершена",
        0xD004 => "Отказ носителя",
        0xD007 => "Ошибка ввода-вывода",
        _ => $"код {code}"
    };

    public static string LastMemoryResult()
    {
        var query = new EventLogQuery("System", PathType.LogName,
            "*[System[Provider[@Name='Microsoft-Windows-MemoryDiagnostics-Results']]]") { ReverseDirection = true };
        using var reader = new EventLogReader(query);
        using var result = reader.ReadEvent();
        if (result == null) return "В системном журнале пока нет результатов проверки памяти.";
        return $"{result.TimeCreated:g} · Событие {result.Id}\n{result.FormatDescription()}";
    }

    public static ProcessStartInfo MemoryScheduler() =>
        new(Path.Combine(Environment.SystemDirectory, "MdSched.exe")) { UseShellExecute = true };

    [DllImport("kernel32.dll")]
    static extern uint GetOEMCP();
}
