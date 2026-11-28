using System.ComponentModel;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Roomy.Core;

namespace Roomy.Linux;

public partial class DiagnosticsView : UserControl
{
    CancellationTokenSource? _active;
    string _timerStatus = "";
    LinuxMemory? _memory;
    bool _closed;
    public bool LoadedData { get; private set; }

    public DiagnosticsView()
    {
        InitializeComponent();
        Elevate.IsEnabled = LinuxDiagnostics.CanElevate;
        var missing = new List<string>();
        if (LinuxDiagnostics.SmartTool is null) missing.Add("smartmontools для SMART");
        if (LinuxDiagnostics.FsTool is null) missing.Add("e2fsprogs для ext");
        if (LinuxDiagnostics.MemoryTool is null) missing.Add("memtester для теста ОЗУ");
        if (!LinuxDiagnostics.CanElevate) missing.Add("pkexec для запроса прав");
        ToolHint.Text = missing.Count == 0 ? "" : "Дополнительные пакеты: " + string.Join(", ", missing) + ".";
    }

    internal Task RefreshAsync() => ExecuteAsync("Читаем данные ядра…", TimeSpan.FromSeconds(20), async ct =>
    {
        var selected = (Drives.SelectedItem as LinuxDrive)?.Id;
        var devices = LinuxDiagnostics.DevicesAsync(ct);
        var trim = LinuxDiagnostics.TrimTimerAsync(ct);
        _memory = await Task.Run(LinuxDiagnostics.Memory, ct);
        _timerStatus = await trim;
        var drives = await devices;
        Drives.ItemsSource = drives;
        Drives.SelectedItem = drives.FirstOrDefault(drive => drive.Id == selected) ?? drives.FirstOrDefault();
        MemorySummary.Text = DescribeMemory(_memory);
        ShowDrive();
        LoadedData = _memory.Total > 0;
        DiagnosticStatus.Text = $"Устройств: {drives.Count}. Диагностика выполняется в режиме чтения.";
    });

    internal void Stop()
    {
        _closed = true;
        _active?.Cancel();
    }

    void ShowDrive()
    {
        if (Drives.SelectedItem is not LinuxDrive drive)
        {
            DriveSummary.Text = "Выберите диск или раздел.";
            return;
        }
        var medium = drive.Rotating switch { true => "вращающийся", false => "не вращается", _ => "" };
        var details = string.Join(" · ", new[] { drive.Path, Format.Bytes(drive.Bytes), drive.Transport,
            medium, drive.FileSystem, drive.ReadOnly ? "только чтение" : "" }.Where(value => value.Length > 0));
        var mounts = drive.Mounts.Count == 0 ? "Точек монтирования нет." : "Смонтирован: " + string.Join(", ", drive.Mounts);
        var discard = drive.DiscardMax switch
        {
            > 0 => "Устройство сообщает о поддержке discard (TRIM).",
            0 => "Устройство не сообщает о поддержке discard.",
            _ => "Поддержка discard неизвестна.",
        };
        DriveSummary.Text = string.Join('\n', new[] { details, mounts, discard, _timerStatus }.Where(value => value.Length > 0));
    }

    static string DescribeMemory(LinuxMemory info)
    {
        if (info.Total <= 0) return "Размер памяти недоступен.";
        var lines = new List<string>
        {
            $"Доступно {Format.Bytes(info.Available)} из {Format.Bytes(info.Total)}.",
            info.SwapTotal <= 0 ? "Подкачка отключена." : $"Свободно в подкачке {Format.Bytes(info.SwapFree)} из {Format.Bytes(info.SwapTotal)}.",
        };
        if (info.HardwareCorrupted is { } corrupted) lines.Add("Память, отмеченная ядром как повреждённая: " + Format.Bytes(corrupted) + ".");
        lines.Add(info.Corrected is not null || info.Uncorrected is not null
            ? $"EDAC: исправлено {info.Corrected?.ToString("N0") ?? "—"}, неисправимых {info.Uncorrected?.ToString("N0") ?? "—"}."
            : "Счётчики EDAC недоступны.");
        return string.Join('\n', lines);
    }

    async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();
    void Cancel_Click(object? sender, RoutedEventArgs e) => _active?.Cancel();
    void Drive_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (DriveSummary is null) return;
        Report.Text = "";
        ShowDrive();
        UpdateButtons();
    }

    async void Smart_Click(object? sender, RoutedEventArgs e)
    {
        if (Drives.SelectedItem is not LinuxDrive drive) return;
        var elevate = Elevate.IsChecked == true;
        await ExecuteAsync("Читаем SMART…", TimeSpan.FromSeconds(70), async ct =>
        {
            var result = await LinuxDiagnostics.SmartAsync(drive, elevate, ct);
            var report = LinuxDiagnostics.ParseSmart(result.Output);
            var fields = new List<string> { $"SMART · {drive.Path}" };
            if (report is not null)
            {
                fields.Add(report.Passed switch
                {
                    true => "Самооценка накопителя: пройдена.",
                    false => "Самооценка накопителя: обнаружена проблема.",
                    null => "Самооценка накопителя недоступна.",
                });
                Add("Температура", report.Temperature, " °C");
                Add("NVMe Critical Warning", report.CriticalWarning);
                Add("Ошибки носителя NVMe", report.MediaErrors);
                Add("Переназначенные сектора", report.ReallocatedSectors);
                Add("Сектора, ожидающие переназначения", report.PendingSectors);
                Add("Неисправимые сектора при офлайн-проверке", report.OfflineUncorrectable);
            }
            else
            {
                fields.Add("Накопитель не вернул данные SMART. Возможны ограничения доступа или отсутствие поддержки.");
                if (!elevate && LinuxDiagnostics.CanElevate) fields.Add("При необходимости включите запрос прав и повторите проверку.");
                fields.Add(SmartMessages(result));
            }
            if (result.ExitCode != 0) fields.Add($"Код smartctl: {result.ExitCode}.");
            Report.Text = string.Join('\n', fields.Where(field => field.Length > 0));
            DiagnosticStatus.Text = "Чтение SMART завершено.";
            void Add(string name, long? value, string suffix = "")
            {
                if (value is not null) fields.Add($"{name}: {value:N0}{suffix}.");
            }
        });
    }

    static string SmartMessages(CommandResult result)
    {
        try
        {
            using var json = JsonDocument.Parse(result.Output);
            if (json.RootElement.TryGetProperty("smartctl", out var smart) &&
                smart.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
                return string.Join('\n', messages.EnumerateArray().Select(m => m.TryGetProperty("string", out var value) ? value.GetString() : null));
        }
        catch (JsonException) { }
        return result.Error.Trim();
    }

    async void Fs_Click(object? sender, RoutedEventArgs e)
    {
        if (Drives.SelectedItem is not LinuxDrive drive) return;
        var elevate = Elevate.IsChecked == true;
        await ExecuteAsync("Проверяем ext-раздел в режиме чтения…", TimeSpan.FromMinutes(4), async ct =>
        {
            var (result, changed) = await LinuxDiagnostics.FileSystemAsync(drive, elevate, ct);
            Report.Text = $"e2fsck · {drive.Path}\n" + (changed ? "Состояние монтирования изменилось. Требуется повторная проверка.\n" : "") +
                (result.ExitCode switch
                {
                    0 when !changed => "Проверка завершилась без ошибок.\n\n",
                    var code when (code & 4) != 0 => "Обнаружены ошибки файловой системы.\n\n",
                    var code => $"Код e2fsck: {code}.\n\n",
                }) + CommandText(result);
            DiagnosticStatus.Text = "Проверка раздела завершена.";
        });
    }

    async void Memory_Click(object? sender, RoutedEventArgs e) =>
        await ExecuteAsync("Тестируем 32 МиБ оперативной памяти…", TimeSpan.FromSeconds(120), async ct =>
        {
            var result = await LinuxDiagnostics.MemoryTestAsync(ct);
            Report.Text = "memtester · 32 МиБ, один проход\n" +
                (result.ExitCode == 0 ? "Ошибок в проверенной области не выявлено.\n\n" : $"Код memtester: {result.ExitCode}.\n\n") +
                CommandText(result);
            DiagnosticStatus.Text = "Тест выделенной области памяти завершён.";
        });

    static string CommandText(CommandResult result)
    {
        var text = (result.Output + "\n" + result.Error).Replace("\b", "").Replace("\r", "").Trim();
        return text.Length <= 15_000 ? text : "Последняя часть отчёта\n" + text[^15_000..];
    }

    async Task ExecuteAsync(string status, TimeSpan limit, Func<CancellationToken, Task> action)
    {
        if (_closed || _active is not null) return;
        using var cancellation = new CancellationTokenSource(limit);
        _active = cancellation;
        DiagnosticStatus.Text = status;
        Report.Text = "";
        UpdateButtons();
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) { DiagnosticStatus.Text = "Ожидание отменено или истекло время проверки."; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            DiagnosticStatus.Text = ex.Message;
        }
        finally { _active = null; UpdateButtons(); }
    }

    void UpdateButtons()
    {
        var busy = _active is not null;
        RefreshButton.IsEnabled = Drives.IsEnabled = !busy;
        CancelButton.IsVisible = busy;
        var drive = Drives.SelectedItem as LinuxDrive;
        SmartButton.IsEnabled = !busy && drive?.Type == "disk" && LinuxDiagnostics.SmartTool is not null;
        FsButton.IsEnabled = !busy && drive?.CanCheckFileSystem == true && LinuxDiagnostics.FsTool is not null;
        MemoryButton.IsEnabled = !busy && _memory?.Available >= 192L * 1024 * 1024 && LinuxDiagnostics.MemoryTool is not null;
    }
}
