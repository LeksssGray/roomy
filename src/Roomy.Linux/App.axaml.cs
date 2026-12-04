using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Roomy.Linux;

public sealed partial class App(LinuxProfile profile, bool smoke) : Application
{
    public App() : this(new LinuxProfile(false), false) { }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = OperatingSystem.IsMacOS() ? new MacWindow(smoke) : new MainWindow(profile, smoke);
        base.OnFrameworkInitializationCompleted();
    }
}
