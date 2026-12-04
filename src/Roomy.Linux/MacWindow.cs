using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace Roomy.Linux;

sealed class MacWindow : Window
{
    public MacWindow(bool smoke)
    {
        Title = "Roomy · Диагностика macOS";
        Width = 900;
        Height = 620;
        MinWidth = 680;
        MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var diagnostics = new DiagnosticsView { Margin = new Thickness(18) };
        Content = diagnostics;
        Closed += (_, _) => diagnostics.Stop();
        Opened += async (_, _) =>
        {
            await diagnostics.RefreshAsync();
            if (!smoke) return;
            Console.WriteLine(diagnostics.LoadedData ? "PASS: macOS Avalonia diagnostics." : "FAIL: macOS diagnostics did not load data.");
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(diagnostics.LoadedData ? 0 : 1);
        };
    }
}
