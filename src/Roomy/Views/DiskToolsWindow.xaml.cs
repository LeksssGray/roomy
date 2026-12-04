using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using Roomy.Core;

namespace Roomy.Views;

public partial class DiskToolsWindow : Window
{
    bool _busy;

    public DiskToolsWindow(IEnumerable<string> roots, bool demo)
    {
        InitializeComponent();
        Volume.ItemsSource = roots.ToArray();
        Volume.SelectedIndex = 0;
        CheckButton.IsEnabled = AnalyzeButton.IsEnabled = OptimizeButton.IsEnabled = Volume.Items.Count > 0;
        Actions.IsEnabled = !demo;
        StatusText.Text = demo ? "Демонстрационный режим." : "Выберите действие. Отчёт появится в этом окне.";
    }

    internal void SelectVolume(string? root)
    {
        Volume.SelectedItem = root;
        if (Volume.SelectedIndex < 0 && root != null)
            StatusText.Text = $"Том {root} недоступен. Выберите другой том.";
    }

    async void Check_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Check);
    async void Health_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Health);
    async void Analyze_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Analyze);
    async void Optimize_Click(object sender, RoutedEventArgs e) => await RunAsync(DiskOperation.Optimize);

    internal async Task RunAsync(DiskOperation operation)
    {
        if (_busy || !Actions.IsEnabled) return;
        var root = Volume.SelectedItem as string;
        if (operation != DiskOperation.Health && root == null) return;
        await ShowReportAsync(async () =>
        {
            if (operation == DiskOperation.Health)
            {
                try { return ("Состояние физических накопителей", await Task.Run(DiskTools.StorageHealth)); }
                catch (Exception ex) when (!Admin.IsElevated && ex.HResult is
                    (unchecked((int)0x80041003) or unchecked((int)0x80070005)))
                {
                    return (await OpenElevatedAsync(operation, root), "");
                }
            }

            if (!Admin.IsElevated) return (await OpenElevatedAsync(operation, root), "");
            if (operation == DiskOperation.Optimize &&
                MessageBox.Show(this, $"Оптимизировать том {root}? Windows выберет операцию по типу носителя.",
                    "Оптимизация тома", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return ("Оптимизация отменена.", "");

            var (exitCode, report) = await DiskTools.RunVolumeToolAsync(operation, root!);
            return (exitCode == 0 ? $"Готово · {root}" : $"Код завершения: {exitCode} · {root}", report);
        });
    }

    async Task<string> OpenElevatedAsync(DiskOperation operation, string? root)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        info.ArgumentList.Add("--disk-diagnostics");
        info.ArgumentList.Add(operation.ToString());
        if (root != null) info.ArgumentList.Add(root);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows не запустила Roomy.");
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? "Окно диагностики с правами администратора закрыто." : "Не удалось открыть диагностику с правами администратора.";
    }

    async void MemoryResult_Click(object sender, RoutedEventArgs e) =>
        await ShowReportAsync(async () => ("Последний результат проверки ОЗУ", await Task.Run(DiskTools.LastMemoryResult)));

    void Memory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var process = Process.Start(DiskTools.MemoryScheduler());
            StatusText.Text = "Выберите время проверки в окне Windows.";
        }
        catch (Win32Exception ex)
        {
            ShowError(ex);
        }
    }

    async Task ShowReportAsync(Func<Task<(string Status, string Report)>> action)
    {
        _busy = true;
        Actions.IsEnabled = false;
        Report.Clear();
        StatusText.Text = "Выполняется…";
        try
        {
            var (status, report) = await action();
            Report.Text = report;
            StatusText.Text = status;
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            _busy = false;
            Actions.IsEnabled = true;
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
