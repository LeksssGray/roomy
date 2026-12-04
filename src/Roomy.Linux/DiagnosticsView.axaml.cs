using System.ComponentModel;
using System.Text.Json;
using System.Xml;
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
    bool _queue;
    bool _configuringSwap;
    bool _stopQueue;
    readonly bool _mac = OperatingSystem.IsMacOS();
    public bool LoadedData { get; private set; }

    public DiagnosticsView()
    {
        InitializeComponent();
        if (_mac)
        {
            MemoryButton.IsVisible = SwapControls.IsVisible = false;
            Elevate.IsEnabled = true;
            Elevate.Content = "Разрешить macOS временно отключать смонтированные тома";
            FsButton.Content = "Проверить выбранные тома";
            SmartButton.Content = "Состояние и SMART";
            return;
        }
        FsButton.Content = "Проверить ext-разделы";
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
        var selected = Drives.SelectedItems!.Cast<object>().Select(DriveId).ToHashSet();
        if (_mac)
        {
            var disks = MacDiagnostics.DevicesAsync(ct);
            var (total, memory) = await MacDiagnostics.MemoryAsync(ct);
            MemorySummary.Text = memory + "\nАппаратный тест запускается при старте Mac через Apple Diagnostics.";
            var rows = await disks;
            SetDrives(rows, selected);
            LoadedData = total > 0 && rows.Count > 0;
            DiagnosticStatus.Text = $"Устройств: {rows.Count}. Проверка томов выполняется в режиме чтения.";
            return;
        }
        var devices = LinuxDiagnostics.DevicesAsync(ct);
        var trim = LinuxDiagnostics.TrimTimerAsync(ct);
        _memory = await Task.Run(LinuxDiagnostics.Memory, ct);
        _timerStatus = await trim;
        var drives = await devices;
        SetDrives(drives, selected);
        MemorySummary.Text = DescribeMemory(_memory);
        ShowDrive();
        LoadedData = _memory.Total > 0;
        DiagnosticStatus.Text = $"Устройств: {drives.Count}. Диагностика выполняется в режиме чтения.";
    });

    static string DriveId(object drive) => drive is MacDrive mac ? mac.Id : ((LinuxDrive)drive).Id;

    void SetDrives<T>(List<T> drives, HashSet<string> selected) where T : class
    {
        Drives.ItemsSource = drives;
        foreach (var drive in drives.Where(drive => selected.Contains(DriveId(drive)))) Drives.SelectedItems!.Add(drive);
        if (Drives.SelectedItems!.Count == 0) Drives.SelectedItem = drives.FirstOrDefault();
        ShowDrive();
    }

    internal void Stop()
    {
        _closed = true;
        _active?.Cancel();
    }

    void ShowDrive()
    {
        var count = Drives.SelectedItems?.Count ?? 0;
        if (count > 1)
        {
            DriveSummary.Text = $"Выбрано устройств: {count}. Поддерживаемые тома будут проверены по очереди.";
            return;
        }
        if (Drives.SelectedItem is MacDrive mac)
        {
            DriveSummary.Text = mac.Label;
            return;
        }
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
    void StopQueue_Click(object? sender, RoutedEventArgs e)
    {
        _stopQueue = true;
        StopQueueButton.IsEnabled = false;
        DiagnosticStatus.Text = "Очередь остановится после текущего тома.";
    }
    void Drive_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (DriveSummary is null) return;
        Report.Text = "";
        ShowDrive();
        UpdateButtons();
    }

    async void Smart_Click(object? sender, RoutedEventArgs e)
    {
        if (Drives.SelectedItem is MacDrive mac)
        {
            await ExecuteAsync("Читаем состояние устройства…", TimeSpan.FromSeconds(30), async ct =>
            {
                Report.Text = await MacDiagnostics.StatusAsync(mac, ct);
                DiagnosticStatus.Text = "Чтение сведений завершено.";
            });
            return;
        }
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
        var selected = Drives.SelectedItems!.Cast<object>().Where(CanCheck).ToArray();
        if (selected.Length == 0) return;
        var skipped = Drives.SelectedItems!.Count - selected.Length;
        var elevate = Elevate.IsChecked == true;
        await ExecuteAsync("Проверяем файловые системы в режиме чтения…", Timeout.InfiniteTimeSpan, async ct =>
        {
            _queue = true;
            _stopQueue = false;
            if (skipped > 0) AppendReport($"Пропущено устройств, недоступных для проверки: {skipped}.\n");
            var done = 0;
            var failed = 0;
            foreach (var drive in selected)
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
                step.CancelAfter(TimeSpan.FromMinutes(_mac ? 12 : 4));
                var name = drive is MacDrive mac ? mac.Label : ((LinuxDrive)drive).Path;
                DiagnosticStatus.Text = $"Том {done + 1} из {selected.Length} · {name}";
                StopQueueButton.IsVisible = done + 1 < selected.Length;
                StopQueueButton.IsEnabled = true;
                CancelButton.IsVisible = false;
                AppendReport(name);
                try
                {
                    var (result, changed) = drive is MacDrive volume
                        ? await MacDiagnostics.VerifyAsync(volume, elevate, step.Token, AppendReport)
                        : await LinuxDiagnostics.FileSystemAsync((LinuxDrive)drive, elevate, step.Token, AppendReport);
                    if (result.ExitCode != 0 || changed) failed++;
                    if (changed) AppendReport("Состояние монтирования изменилось. Проверьте, доступен ли том.");
                    AppendReport(result.ExitCode == 0 && !changed ? "Проверка завершилась без ошибок." :
                        $"Код завершения: {result.ExitCode}.");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    failed++;
                    AppendReport("Превышено время ожидания.");
                }
                catch (Exception ex) when (IsDiagnosticError(ex))
                {
                    failed++;
                    AppendReport(ex.Message);
                }
                AppendReport("");
                done++;
                if (_stopQueue) break;
            }
            DiagnosticStatus.Text = $"{(_stopQueue ? "Очередь остановлена" : "Проверка завершена")}. " +
                $"Обработано {done} из {selected.Length}, с ошибками: {failed}." +
                (skipped > 0 ? $" Пропущено: {skipped}." : "");
        });
    }

    bool CanCheck(object drive) => drive switch
    {
        MacDrive mac => mac.IsVolume,
        LinuxDrive linux => linux.CanCheckFileSystem && LinuxDiagnostics.FsTool is not null,
        _ => false
    };

    void AppendReport(string line)
    {
        if (_closed) return;
        var text = (Report.Text + line + "\n").Replace("\b", "");
        Report.Text = text.Length <= 24_000 ? text : text[^24_000..];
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

    async void Swap_Click(object? sender, RoutedEventArgs e) =>
        await ExecuteAsync("Читаем параметры подкачки…", TimeSpan.FromSeconds(15), async ct =>
        {
            Report.Text = (await Task.Run(LinuxSwap.Read, ct)).Report;
            DiagnosticStatus.Text = "Подкачка Linux";
        });

    async void InstallSwap_Click(object? sender, RoutedEventArgs e) => await ApplySwapAsync(remove: false);
    async void RemoveSwap_Click(object? sender, RoutedEventArgs e) => await ApplySwapAsync(remove: true);

    async Task ApplySwapAsync(bool remove)
    {
        if (TopLevel.GetTopLevel(this) is not MainWindow owner) return;
        _configuringSwap = true;
        try
        {
            await ExecuteAsync("Проверяем параметры подкачки…", Timeout.InfiniteTimeSpan, async ct =>
            {
                var plan = await Task.Run(LinuxSwap.Read, ct);
                Report.Text = plan.Report;
                if (!LinuxSwap.CanManage || (remove ? !plan.Configured : plan.Suggested == 0 || plan.InstallBlocked != null))
                {
                    DiagnosticStatus.Text = remove ? "Файл Roomy недоступен для снятия." :
                        plan.InstallBlocked ?? "Дополнительная подкачка не требуется.";
                    return;
                }

                var description = remove ? "Отключить и удалить только отдельный файл подкачки Roomy?" :
                    $"Создать и активировать отдельный файл подкачки Roomy размером {plan.Suggested:N0} МиБ? Файл будет подключаться при загрузке.";
                if (!await owner.ConfirmAsync("Подкачка Linux", description, remove ? "Снять файл" : "Установить"))
                {
                    DiagnosticStatus.Text = "Действие отменено.";
                    return;
                }

                DiagnosticStatus.Text = "Применяем подкачку…";
                Report.Text = "";
                var result = await LinuxSwap.ApplyAsync(remove ? null : plan.Suggested, ct, AppendReport);
                if (result.ExitCode == 0)
                    AppendReport((await Task.Run(LinuxSwap.Read, ct)).Report);
                DiagnosticStatus.Text = result.ExitCode == 0 ? "Подкачка обновлена." : $"Настройки не применены. Код: {result.ExitCode}.";
            });
        }
        finally { _configuringSwap = false; UpdateButtons(); }
    }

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
        catch (Exception ex) when (IsDiagnosticError(ex))
        {
            DiagnosticStatus.Text = ex.Message;
        }
        finally { _active = null; _queue = false; UpdateButtons(); }
    }

    static bool IsDiagnosticError(Exception ex) =>
        ex is IOException or JsonException or XmlException or UnauthorizedAccessException or InvalidOperationException or Win32Exception;

    void UpdateButtons()
    {
        var busy = _active is not null;
        RefreshButton.IsEnabled = Drives.IsEnabled = !busy;
        CancelButton.IsVisible = busy && !_queue && !_configuringSwap;
        if (!_queue) StopQueueButton.IsVisible = false;
        SmartButton.IsEnabled = !busy && Drives.SelectedItems?.Count == 1 &&
            (Drives.SelectedItem is MacDrive || Drives.SelectedItem is LinuxDrive { Type: "disk" } && LinuxDiagnostics.SmartTool is not null);
        FsButton.IsEnabled = !busy && Drives.SelectedItems?.Cast<object>().Any(CanCheck) == true;
        MemoryButton.IsEnabled = !busy && _memory?.Available >= 192L * 1024 * 1024 && LinuxDiagnostics.MemoryTool is not null;
        SwapButton.IsEnabled = !busy;
        InstallSwapButton.IsEnabled = RemoveSwapButton.IsEnabled = !busy && !_mac && LinuxSwap.CanManage;
    }
}
