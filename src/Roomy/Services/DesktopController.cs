using Roomy.Localization;
using System.ComponentModel;
using System.Windows;
using Roomy.Core;
using Roomy.ViewModels;
using Roomy.Views;
using Forms = System.Windows.Forms;

namespace Roomy.Services;

public sealed class DesktopController : IDisposable
{
    readonly MainWindow _window;
    readonly MainVM _vm;
    readonly PreferencesStore _store = new(PreferencesStore.DefaultPath);
    readonly NotificationService _notifications = new();
    readonly BackgroundMonitor _monitor;
    readonly Action _quit;
    Forms.NotifyIcon? _tray;
    SettingsWindow? _settingsWindow;
    readonly CancellationTokenSource _updateStop = new();
    AvailableUpdate? _availableUpdate;
    ApplicationUpdate? _preparedUpdate;
    Task<bool>? _trustedPublisher;
    bool _canInstallUpdate, _preparingUpdate;
    bool _quitting;
    bool _disposed;
    public Preferences Preferences { get; private set; }
    public bool IsDemo => _vm.IsDemo;
    public bool IsPortable => AppProfile.IsPortable;
    public bool CanConfigure => IsDemo || !Admin.IsElevated;
    public string? Status => IsDemo ? S.DemoSettingsNote :
        Admin.IsElevated ? S.OpenNormallyToChange : _store.LoadError ?? (IsPortable ? S.PortableSettingsNote : _notifications.Error);

    public DesktopController(MainWindow window, MainVM vm, Action quit)
    {
        _window = window;
        _vm = vm;
        _quit = quit;
        Preferences = vm.IsDemo ? new() : _store.Load();
        if (IsPortable || Admin.IsElevated)
            Preferences = Preferences with { RunInBackground = false, LowSpaceAlerts = false, WeeklyChecks = false };
        _monitor = new(() => Preferences,
            () => _disposed || _vm.State is AppState.Scanning or AppState.Cleaning || _vm.SpaceMap.IsScanning,
            (title, body, tag) => !IsDemo && _notifications.Show(title, body, tag), Save);
        _notifications.Activated += command => _window.Dispatcher.BeginInvoke(() => Handle(command));
        _window.Closing += OnClosing;
        _vm.PropertyChanged += OnActivity;
        _vm.SpaceMap.PropertyChanged += OnActivity;
        _vm.SettingsRequested += (_, _) => OpenSettings();
        _vm.UpdateRequested += OnUpdateRequested;
        Refresh();
    }

    public void RegisterNotificationActivation() => _notifications.Initialize();

    public void Save(Preferences preferences)
    {
        if (_disposed) return;
        if (!IsDemo) _store.Save(preferences);
        Preferences = preferences.Normalize();
    }

    public void Apply(Preferences preferences)
    {
        Save(preferences);
        Refresh();
        if (!Preferences.CheckForUpdates)
        {
            _preparedUpdate?.Discard();
            _preparedUpdate = null;
            _vm.ShowUpdate(null, false);
        }
        else if (_availableUpdate is { } update)
        {
            _vm.ShowUpdate(update.Version, _canInstallUpdate);
            if (Preferences.ApplyUpdatesOnExit && _canInstallUpdate)
                _ = PrepareUpdateAsync(update, interactive: false);
        }
    }

    internal async Task CheckForUpdatesAsync()
    {
        if (IsDemo || !Preferences.CheckForUpdates || StartupRegistration.IsPackaged) return;
        var current = typeof(DesktopController).Assembly.GetName().Version!;
        var update = await UpdateCheck.NewerReleaseAsync(current, _updateStop.Token);
        if (_disposed || update is null || !Preferences.CheckForUpdates) return;
        _canInstallUpdate = update.HasWindowsPackages && await HasTrustedPublisherAsync();
        if (_disposed || !Preferences.CheckForUpdates) return;
        _availableUpdate = update;
        _vm.ShowUpdate(update.Version, _canInstallUpdate);
        if (_canInstallUpdate && Preferences.ApplyUpdatesOnExit)
            await PrepareUpdateAsync(update, interactive: false);
    }

    internal Task<bool> HasTrustedPublisherAsync() => _trustedPublisher ??= Task.Run(() =>
    {
        try { return ApplicationUpdate.HasTrustedPublisher(); }
        catch (Exception ex) { CrashLog.Write(ex, "update publisher"); return false; }
    });

    async void OnUpdateRequested(object? sender, EventArgs e)
    {
        if (_disposed || _quitting || !Preferences.CheckForUpdates || _availableUpdate is not { } update) return;
        if (!_canInstallUpdate)
        {
            Shell.Open(UpdateCheck.ReleasesPage);
            return;
        }
        if (_vm.IsBusy)
        {
            _vm.ShowToast(S.WaitForOperation);
            return;
        }
        await PrepareUpdateAsync(update, interactive: true);
    }

    async Task PrepareUpdateAsync(AvailableUpdate release, bool interactive)
    {
        if (!interactive && ApplicationUpdate.WasRejected(release.Version)) return;
        if (_preparingUpdate)
        {
            if (interactive) _vm.ShowToast(S.UpdateDownloading);
            return;
        }
        _preparingUpdate = true;
        try
        {
            if (_preparedUpdate is null)
            {
                if (interactive) _vm.ShowToast(S.UpdateDownloading);
                var ct = _updateStop.Token;
                var downloaded = await Task.Run(() => ApplicationUpdate.PrepareAsync(release, ct), ct);
                if (_disposed || _quitting || !Preferences.CheckForUpdates || (!interactive && !Preferences.ApplyUpdatesOnExit))
                {
                    downloaded.Discard();
                    return;
                }
                _preparedUpdate = downloaded;
            }
            if (!interactive) return;
            if (_vm.IsBusy) { _vm.ShowToast(S.UpdateReady); return; }
            if (StartPreparedUpdate(restart: true))
            {
                _quitting = true;
                _quit();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_disposed)
        {
            CrashLog.Write(ex, "update download");
            if (interactive && !_disposed)
            {
                _vm.ShowToast(S.UpdateFailed);
                Shell.Open(UpdateCheck.ReleasesPage);
            }
        }
        catch (OperationCanceledException) { }
        finally { _preparingUpdate = false; }
    }

    bool StartPreparedUpdate(bool restart)
    {
        if (_preparedUpdate is not { } prepared || !Preferences.CheckForUpdates || _vm.IsBusy) return false;
        _preparedUpdate = null;
        try { prepared.StartWorker(restart); return true; }
        catch (Exception ex)
        {
            prepared.Discard();
            CrashLog.Write(ex, "update start");
            if (restart) _vm.ShowToast(S.UpdateFailed);
            return false;
        }
    }

    void Refresh()
    {
        if (IsPortable || Admin.IsElevated) return;
        if (Preferences.RunInBackground)
        {
            EnsureTray();
            if (!IsDemo && (Preferences.LowSpaceAlerts || Preferences.WeeklyChecks)) _notifications.Initialize();
        }
        else
        {
            DisposeTray();
        }
        if (!Preferences.RunInBackground || (!Preferences.LowSpaceAlerts && !Preferences.WeeklyChecks)) _notifications.Clear();
        if (!IsDemo) _monitor.Refresh();
    }

    void EnsureTray()
    {
        if (_tray != null) return;
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Roomy;component/Assets/roomy.ico"))!.Stream;
        using var icon = new System.Drawing.Icon(stream);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(S.TrayOpen, null, (_, _) => Open());
        menu.Items.Add(S.TrayScanNow, null, (_, _) => Handle("scan"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        var pause = menu.Items.Add(S.TrayPauseReminders, null, (_, _) => Handle("snooze"));
        menu.Items.Add(S.TrayResumeReminders, null, (_, _) => Handle("resume"));
        menu.Items.Add(S.TraySettings, null, (_, _) => OpenSettings());
        menu.Items.Add(new Forms.ToolStripSeparator());
        var quit = menu.Items.Add(S.TrayQuit, null, (_, _) => Quit());
        menu.Opening += (_, _) =>
        {
            pause.Enabled = Preferences.LowSpaceAlerts || Preferences.WeeklyChecks;
            menu.Items[4].Enabled = Preferences.SnoozedUntil > DateTimeOffset.UtcNow;
            quit.Enabled = _vm.State != AppState.Cleaning;
        };
        _tray = new Forms.NotifyIcon
        {
            Text = "Roomy", Icon = (System.Drawing.Icon)icon.Clone(), ContextMenuStrip = menu, Visible = true,
        };
        _tray.DoubleClick += (_, _) => Open();
    }

    public void Open()
    {
        if (_disposed) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void Handle(string command)
    {
        if (_disposed) return;
        try
        {
            switch (command)
            {
                case "background": return;
                case "snooze":
                    Save(Preferences with { SnoozedUntil = DateTimeOffset.UtcNow.AddDays(1) });
                    _monitor.CancelScan();
                    _notifications.Clear();
                    return;
                case "resume": Save(Preferences with { SnoozedUntil = null }); return;
                case "disable":
                    Apply(Preferences with { LowSpaceAlerts = false, WeeklyChecks = false });
                    return;
                case "quit": Quit(applyUpdate: false); return;
                case "scan":
                    _monitor.CancelScan();
                    Open();
                    if (_vm.State is not (AppState.Scanning or AppState.Cleaning) && !_vm.ConfirmVisible)
                        _vm.ScanCommand.Execute(null);
                    return;
                default: Open(); return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Open();
            _vm.ShowToast(S.CantSaveReminders + ex.Message);
        }
    }

    public void OpenSettings()
    {
        Open();
        if (_settingsWindow != null) { _settingsWindow.Activate(); return; }
        _settingsWindow = new SettingsWindow(this) { Owner = _window };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    void OnActivity(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm.State is AppState.Scanning or AppState.Cleaning || _vm.SpaceMap.IsScanning) _monitor.CancelScan();
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_quitting) return;
        if (Preferences.RunInBackground)
        {
            e.Cancel = true;
            _settingsWindow?.Close();
            _window.Hide();
        }
        else if (_vm.State == AppState.Cleaning)
        {
            e.Cancel = true;
            _vm.ShowToast(S.FinishBeforeClosing);
        }
        else
        {
            e.Cancel = true;
            _window.Dispatcher.BeginInvoke(() => Quit());
        }
    }

    public void Quit(bool applyUpdate = true)
    {
        if (_quitting) return;
        if (_vm.State == AppState.Cleaning)
        {
            Open();
            _vm.ShowToast(S.FinishBeforeQuitting);
            return;
        }
        if (applyUpdate && Preferences.ApplyUpdatesOnExit) StartPreparedUpdate(restart: false);
        _quitting = true;
        _quit();
    }

    public void Dispose()
    {
        _disposed = true;
        _quitting = true;
        _updateStop.Cancel();
        _updateStop.Dispose();
        _preparedUpdate?.Discard();
        _vm.UpdateRequested -= OnUpdateRequested;
        _monitor.Dispose();
        _notifications.Dispose();
        DisposeTray();
        _window.Closing -= OnClosing;
        _vm.PropertyChanged -= OnActivity;
        _vm.SpaceMap.PropertyChanged -= OnActivity;
    }

    void DisposeTray()
    {
        if (_tray is null) return;
        _tray.Visible = false;
        _tray.Icon?.Dispose();
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
        _tray = null;
    }
}
