using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Toolkit.Uwp.Notifications;
using Roomy;
using Roomy.Core;
using Roomy.Services;
using Roomy.ViewModels;
using Roomy.Views;

namespace Roomy.DesktopChecks;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Roomy;component/Themes/Styles.xaml", UriKind.Relative),
        });
        var exitCode = 0;
        app.Startup += async (_, _) =>
        {
            try
            {
                var snapshotIndex = Array.IndexOf(args, "--snapshot");
                var snapshot = snapshotIndex >= 0 && snapshotIndex + 1 < args.Length ? args[snapshotIndex + 1] : null;
                await CheckLifecycle(snapshot);
                var programsSnapshotIndex = Array.IndexOf(args, "--programs-snapshot");
                var programsSnapshot = programsSnapshotIndex >= 0 && programsSnapshotIndex + 1 < args.Length
                    ? args[programsSnapshotIndex + 1] : null;
                await ProgramChecks.Run(programsSnapshot);
                if (args.Contains("--programs-real"))
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                    var programs = await Task.Run(() => ProgramInventory.Measure(
                        ProgramEvidence.Enrich(ProgramInventory.Read(), timeout.Token), [], timeout.Token));
                    if (!programs.Any(p => p.HasSize && p.Bytes > 0))
                        throw new InvalidOperationException("The Windows program inventory returned no measured folders.");
                    var sources = string.Join(", ", programs.GroupBy(p => p.Program.Source).Select(g => $"{g.Key}: {g.Count()}"));
                    Console.WriteLine($"PASS: Windows programs ({sources}), {programs.Count(p => p.HasSize)} with measured folders.");
                    Console.WriteLine($"PASS: {programs.Sum(p => p.Program.Registry.Count)} registry references, " +
                        $"{programs.SelectMany(p => p.Folders).Count(f => f.Folder.Kind == ProgramFolderKind.Project)} project links.");
                }
                if (args.Contains("--notifications")) CheckNotifications();
                Console.WriteLine("Desktop checks passed.");
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); exitCode = 1; }
            finally { app.Shutdown(); }
        };
        app.Run();
        return exitCode;
    }

    static async Task CheckLifecycle(string? snapshot)
    {
        var vm = new MainVM(demo: true);
        CheckCategoryItems(vm);
        var window = new MainWindow(vm)
        {
            Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        var quitRequests = 0;
        using (var desktop = new DesktopController(window, vm, () => quitRequests++))
        {
            window.Show();
            await CheckConfirmation(vm, window);
            await CheckSettings(desktop, window, snapshot);
            if (!desktop.IsPortable)
            {
                desktop.Apply(new Preferences { RunInBackground = true, LowSpaceAlerts = true, WeeklyChecks = true });
                window.Close();
                Require(!window.IsVisible && quitRequests == 0, "Closing in background mode should hide the window.");
                desktop.Open();
                Require(window.IsVisible, "Opening from the tray should restore the window.");
                desktop.Handle("snooze");
                Require(desktop.Preferences.SnoozedUntil > DateTimeOffset.UtcNow.AddHours(23), "Snooze should last a day.");
                desktop.Handle("disable");
                Require(!desktop.Preferences.LowSpaceAlerts && !desktop.Preferences.WeeklyChecks, "Turn off should disable both reminders.");
                desktop.Handle("resume");
                Require(desktop.Preferences.SnoozedUntil is null, "Resume should clear the pause.");
                desktop.Apply(new Preferences());
                Console.WriteLine("PASS: tray lifecycle, snooze, resume and reminder opt-out.");
            }
            window.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(quitRequests == 1, "Closing with background mode off should exit.");
        }
        window.Close();
        Console.WriteLine("PASS: normal close.");
    }

    static async Task CheckConfirmation(MainVM vm, MainWindow window)
    {
        var model = Catalog.Create("hibernation");
        model.Items.Add(new CleanupItem { Name = "hiberfil.sys", Paths = [], Size = 1L << 30 });
        var category = new CategoryVM(model, vm);
        vm.Categories.Add(category);
        category.TurnOffHibernationCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var content = (UIElement)window.FindName("MainContent");
        Require(vm.ConfirmVisible && !content.IsEnabled, "Confirmation must block access to the main window.");
        window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        });
        Require(!vm.ConfirmVisible && content.IsEnabled && vm.Categories.Contains(category),
            "Esc must cancel confirmation and leave the operation untouched.");
        vm.Categories.Remove(category);
        Console.WriteLine("PASS: confirmation blocks the main window and Esc cancels.");
    }

    static void CheckCategoryItems(MainVM owner)
    {
        foreach (int count in new[] { 39, 40, 41, 86 })
        {
            var model = Catalog.Create("downloads");
            for (int i = 0; i < count; i++)
                model.Items.Add(new CleanupItem { Name = $"File {i}", Paths = [], Size = 1, IsFile = true });

            var category = new CategoryVM(model, owner);
            Require(category.VisibleItems.Count() == Math.Min(40, count), "The initial list should be limited to 40 items.");
            Require(category.CanToggleItems == (count > 40), "Only long lists should offer expansion.");
            Require(category.ToggleItemsCommand.CanExecute(null) == (count > 40), "The command should be available only for long lists.");
            if (!category.CanToggleItems) continue;

            category.IsSelected = true;
            var changes = new List<string?>();
            category.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            category.ToggleItemsCommand.Execute(null);
            Require(category.VisibleItems.SequenceEqual(category.Items), "Expansion should show every original item.");
            Require(category.SelectedSize == count, "Expansion must preserve selection.");
            Require(changes.Contains(nameof(CategoryVM.VisibleItems)) && changes.Contains(nameof(CategoryVM.ToggleItemsText)),
                "Expansion must notify the item list and toggle label bindings.");

            category.Items[^1].IsSelected = false;
            category.ToggleItemsCommand.Execute(null);
            Require(category.VisibleItems.Count() == 40, "Collapsing should restore the preview.");
            Require(category.SelectedItems().Count == count - 1, "Collapsing must preserve individual selections.");
            category.ToggleItemsCommand.Execute(null);
            Require(!category.VisibleItems.Last().IsSelected, "Reopening must preserve hidden item selections.");
        }
        Console.WriteLine("PASS: category list expansion and selection preservation.");
    }

    static async Task CheckSettings(DesktopController desktop, Window owner, string? snapshot)
    {
        var settings = new SettingsWindow(desktop)
        {
            Owner = owner, Left = -20000, Top = -20000, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        settings.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        T Control<T>(string name) where T : FrameworkElement => (T)settings.FindName(name);
        var save = Control<Button>("SaveButton");
        Require(save.IsEnabled, "Settings should be ready to save after loading.");
        var automatic = Control<CheckBox>("AutoUpdateCheck");
        Require(automatic.IsChecked == false, "Automatic installation should require opt-in.");
        if (desktop.IsPortable)
        {
            Require(Control<Border>("StartupCard").Visibility == Visibility.Collapsed
                && Control<Border>("BackgroundCard").Visibility == Visibility.Collapsed,
                "Portable should only show applicable settings.");
            Control<CheckBox>("RecycleCheck").IsChecked = true;
            automatic.IsChecked = true;
            Control<CheckBox>("UpdatesCheck").IsChecked = false;
            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Require(!settings.IsVisible && desktop.Preferences.RecycleDownloads
                && !desktop.Preferences.CheckForUpdates && !desktop.Preferences.ApplyUpdatesOnExit && !desktop.Preferences.RunInBackground,
                "Portable should save cleanup and update preferences without enabling background mode.");
            Console.WriteLine("PASS: Portable cleanup and update settings.");
            return;
        }
        Require(!Control<CheckBox>("StartupCheck").IsEnabled, "Demo mode must not register startup.");
        if (snapshot != null)
        {
            var bitmap = new RenderTargetBitmap((int)settings.ActualWidth * 2, (int)settings.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(settings);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = System.IO.File.Create(snapshot);
            png.Save(output);
        }
        var lowSpace = Control<CheckBox>("LowSpaceCheck");
        lowSpace.IsChecked = true;
        lowSpace.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Require(Control<CheckBox>("BackgroundCheck").IsChecked == true, "Enabling reminders should also enable tray mode.");
        Control<TextBox>("ThresholdBox").Text = "0";
        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Require(settings.IsVisible && !desktop.Preferences.LowSpaceAlerts, "Invalid thresholds must not save preferences.");
        Control<TextBox>("ThresholdBox").Text = "20";
        automatic.IsChecked = true;
        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Require(!settings.IsVisible && desktop.Preferences.LowSpaceAlerts && desktop.Preferences.LowSpaceGB == 20,
            "Valid settings should save and close the window.");
        Require(desktop.Preferences.ApplyUpdatesOnExit, "The automatic installation opt-in should be saved.");
        Console.WriteLine("PASS: settings initialization, dependencies, validation and saving.");
    }

    static void CheckNotifications()
    {
        // This console app gets its own notification identity. Never unregister Roomy's identity.
        using var notifications = new NotificationService();
        try
        {
            Require(notifications.Show("Roomy notification test", "This test notification will clear itself.", "test"),
                notifications.Error ?? "Windows has disabled notifications for the test app.");
            Require(ToastNotificationManagerCompat.History.GetHistory().Any(n => n.Tag == "test"), "Notification should appear in Windows history.");
            notifications.Clear();
            Require(ToastNotificationManagerCompat.History.GetHistory().Count == 0, "Test notification should be cleared.");
            Console.WriteLine("PASS: native notification registration, delivery and removal.");
        }
        finally { ToastNotificationManagerCompat.Uninstall(); }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
