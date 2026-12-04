using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using Roomy.Core;

namespace Roomy.Views;

public partial class DiskToolsWindow : Window
{
    bool _busy;
    bool _stopQueue;

    public DiskToolsWindow(IEnumerable<string> roots, bool demo)
    {
        InitializeComponent();
        Volumes.ItemsSource = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Volumes.SelectedIndex = 0;
        UpdateVolumeActions();
        Actions.IsEnabled = !demo;
        StatusText.Text = demo ? "Демонстрационный режим." : "Выберите действие. Отчёт появится в этом окне.";
    }

    internal void SelectVolumes(string[] roots)
    {
        if (roots.Length == 0) return;
        Volumes.SelectedItems.Clear();
        foreach (var root in Volumes.Items.Cast<string>().Where(root => roots.Contains(root, StringComparer.OrdinalIgnoreCase)))
            Volumes.SelectedItems.Add(root);
    }

    void Volumes_SelectionChanged(object sender, RoutedEventArgs e) => UpdateVolumeActions();

    void UpdateVolumeActions() =>
        CheckButton.IsEnabled = AnalyzeButton.IsEnabled = OptimizeButton.IsEnabled = Volumes.SelectedItems.Count > 0;

    async void Check_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Check);
    async void Health_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Health);
    async void Analyze_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Analyze);
    async void Optimize_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Optimize);

    internal async Task RunAsync(DiskOperation operation, string[]? requestedRoots = null)
    {
        if (_busy || !Actions.IsEnabled) return;
        var roots = requestedRoots ?? Volumes.Items.Cast<string>().Where(root => Volumes.SelectedItems.Contains(root)).ToArray();
        var volumeOperation = operation is DiskOperation.Check or DiskOperation.Analyze or DiskOperation.Optimize;
        if (volumeOperation && roots.Length == 0) return;

        if (Admin.IsElevated)
        {
            var confirmation = operation switch
            {
                DiskOperation.Optimize => $"Оптимизировать выбранные тома ({string.Join(", ", roots)})? Windows выберет операцию по типу носителя.",
                DiskOperation.ScheduleMemory => "Запустить проверку памяти при следующей перезагрузке? Roomy запланирует её один раз.",
                DiskOperation.CancelMemory => "Снять проверку памяти при следующей перезагрузке?",
                _ => null
            };
            if (confirmation != null && MessageBox.Show(this, confirmation, "Диагностика · Roomy",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                StatusText.Text = "Действие отменено.";
                return;
            }
        }

        await ShowReportAsync(async () =>
        {
            if (operation == DiskOperation.Health)
            {
                try
                {
                    Report.Text = await Task.Run(DiskTools.StorageHealth);
                    return "Состояние физических накопителей";
                }
                catch (Exception ex) when (!Admin.IsElevated && ex.HResult is
                    (unchecked((int)0x80041003) or unchecked((int)0x80070005)))
                {
                    return await OpenElevatedAsync(operation, []);
                }
            }

            if (operation is DiskOperation.PageFile or DiskOperation.ApplyPageFile or DiskOperation.AutoPageFile)
                return await RunPageFileAsync(operation);
            if (!Admin.IsElevated) return await OpenElevatedAsync(operation, volumeOperation ? roots : []);
            if (volumeOperation) return await RunQueueAsync(operation, roots);
            var cancel = operation == DiskOperation.CancelMemory;
            var exitCode = await DiskTools.SetMemoryScheduleAsync(cancel, AppendReport);
            if (exitCode != 0) return $"Windows не изменила расписание проверки ОЗУ. Код: {exitCode}.";
            RestartButton.Visibility = cancel ? Visibility.Collapsed : Visibility.Visible;
            return cancel ? "Запланированная проверка ОЗУ снята." : "Проверка ОЗУ запланирована на следующую перезагрузку.";
        });
    }

    async Task<string> RunQueueAsync(DiskOperation operation, string[] roots)
    {
        QueueProgress.Maximum = roots.Length;
        QueueProgress.Value = 0;
        QueueProgress.Visibility = Visibility.Visible;
        _stopQueue = false;
        var completed = 0;
        var failed = 0;
        foreach (var root in roots)
        {
            var step = $"{completed + 1} из {roots.Length} · {root}";
            StatusText.Text = $"Выполняется · {step}";
            StopQueueButton.Visibility = completed + 1 < roots.Length ? Visibility.Visible : Visibility.Collapsed;
            StopQueueButton.IsEnabled = true;
            AppendReport(step);
            try
            {
                var exitCode = await DiskTools.RunVolumeToolAsync(operation, root, AppendReport);
                if (exitCode != 0) failed++;
                AppendReport(exitCode == 0 ? $"Готово · {root}" : $"Код завершения: {exitCode} · {root}");
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
            {
                failed++;
                AppendReport($"Ошибка · {root} · {ex.Message}");
            }
            AppendReport("");
            QueueProgress.Value = ++completed;
            if (_stopQueue) break;
        }
        var state = _stopQueue ? "Очередь остановлена" : "Очередь завершена";
        return $"{state}. Обработано {completed} из {roots.Length}. С ошибками или ненулевым кодом: {failed}.";
    }

    void StopQueue_Click(object sender, RoutedEventArgs e)
    {
        _stopQueue = true;
        StopQueueButton.IsEnabled = false;
        StatusText.Text = "Очередь остановится после текущего тома.";
    }

    void AppendReport(string line)
    {
        var follow = Report.VerticalOffset >= Report.ExtentHeight - Report.ViewportHeight - 1;
        Report.AppendText(line + Environment.NewLine);
        if (follow) Report.ScrollToEnd();
    }

    async Task<string> OpenElevatedAsync(DiskOperation operation, string[] roots)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        info.ArgumentList.Add("--disk-diagnostics");
        info.ArgumentList.Add(operation.ToString());
        foreach (var root in roots) info.ArgumentList.Add(root);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows не запустила Roomy.");
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? "Окно диагностики с правами администратора закрыто." : "Не удалось открыть диагностику с правами администратора.";
    }

    async void MemoryResult_Click(object sender, RoutedEventArgs e) =>
        await ShowReportAsync(async () =>
        {
            Report.Text = DiskTools.MemoryUsage();
            AppendReport(Environment.NewLine + Environment.NewLine + await Task.Run(DiskTools.LastMemoryResult));
            return "Состояние ОЗУ";
        });

    async void Memory_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.ScheduleMemory);
    async void CancelMemory_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.CancelMemory);
    async void PageFile_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.PageFile);
    async void ApplyPageFile_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.ApplyPageFile);
    async void AutoPageFile_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.AutoPageFile);

    async Task<string> RunPageFileAsync(DiskOperation operation)
    {
        if (operation != DiskOperation.PageFile && !Admin.IsElevated)
            return await OpenElevatedAsync(operation, []);

        PageFilePlan plan;
        try { plan = await Task.Run(PageFile.Read); }
        catch (Exception ex) when (!Admin.IsElevated && ex.HResult is
            (unchecked((int)0x80041003) or unchecked((int)0x80070005)))
        {
            return await OpenElevatedAsync(operation, []);
        }
        Report.Text = plan.Report;
        if (operation == DiskOperation.PageFile) return "Файл подкачки Windows";
        var automatic = operation == DiskOperation.AutoPageFile;
        if (!automatic && plan.Blocked is { } blocked) return blocked;
        var prompt = automatic ? "Передать управление размером файла подкачки Windows?" :
            $"Задать для {plan.Path} начальный размер {plan.Initial:N0} МиБ и предел {plan.Maximum:N0} МиБ?";
        if (MessageBox.Show(this, prompt, "Файл подкачки · Roomy", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return "Параметры подкачки сохранены без изменений.";

        var updated = await Task.Run(() => PageFile.Apply(automatic ? null : plan));
        Report.Text = updated.Report;
        return "Настройки подкачки сохранены. Для применения перезагрузите компьютер.";
    }

    async void Restart_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Сохраните открытые документы. Перезагрузить компьютер сейчас для проверки ОЗУ?",
                "Перезагрузка · Roomy", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        await ShowReportAsync(async () =>
        {
            var exitCode = await DiskTools.RestartAsync(AppendReport);
            return exitCode == 0 ? "Команда перезагрузки передана Windows." : $"Не удалось перезагрузить компьютер. Код: {exitCode}.";
        });
    }

    async Task ShowReportAsync(Func<Task<string>> action)
    {
        _busy = true;
        Actions.IsEnabled = false;
        Report.Clear();
        QueueProgress.Visibility = Visibility.Collapsed;
        StatusText.Text = "Выполняется…";
        try
        {
            StatusText.Text = await action();
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            _busy = false;
            Actions.IsEnabled = true;
            StopQueueButton.Visibility = Visibility.Collapsed;
        }
    }

    void ShowError(Exception ex) =>
        StatusText.Text = ex is Win32Exception { NativeErrorCode: 1223 } ? "Запуск отменён." : "Ошибка диагностики. " + ex.Message;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy) e.Cancel = true;
        base.OnClosing(e);
    }
}
