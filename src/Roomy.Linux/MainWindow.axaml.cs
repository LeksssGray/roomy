using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Roomy.Core;

namespace Roomy.Linux;

public partial class MainWindow : Window
{
    readonly LinuxProfile _profile;
    readonly CancellationTokenSource _lifetime = new();
    CancellationTokenSource? _scan;
    CancellationTokenSource? _details;
    SpaceNode? _current;
    List<LinuxApplication> _apps = [];
    List<ProjectLink> _links = [];
    bool _inventoryLoaded;
    bool _projectsReadable = true;

    public MainWindow() : this(new LinuxProfile(false), false) { }

    public MainWindow(LinuxProfile profile, bool smoke)
    {
        _profile = profile;
        InitializeComponent();
        Edition.Text = profile.Installed ? "Linux · 0.1.0" : "Linux Portable · 0.1.0";
        SettingsTab.IsVisible = profile.Installed;
        var targets = new List<ScanTarget> { new("Домашняя папка", LinuxProfile.Home), new("Кэш пользователя", LinuxProfile.Cache) };
        targets.AddRange(LinuxMounts.ScanTargets(LinuxMounts.Read()).Select(mount => new ScanTarget(mount.Label, mount.Path)));
        Targets.ItemsSource = targets;
        Targets.SelectedIndex = 0;
        try
        {
            _links = profile.ReadProjects();
            BackgroundOption.IsChecked = profile.Installed && profile.ReadSettings().Background;
        }
        catch (Exception ex) when (ex is JsonException || IsFileError(ex))
        {
            _projectsReadable = false;
            Status.Text = "Не удалось прочитать локальные настройки Roomy. " + ex.Message;
        }
        Closed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); };
        if (smoke) Opened += async (_, _) => await SmokeAsync();
    }

    async Task SmokeAsync()
    {
        var directory = Directory.CreateTempSubdirectory("roomy-ui-");
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "Каталог"));
            File.WriteAllText(Path.Combine(directory.FullName, "Каталог", "пример.txt"), "Roomy");
            await ScanAsync(directory.FullName);
            if (_current?.Size != 5 || Directories.ItemCount != 1) throw new InvalidOperationException("Disk view did not display the fixture.");
            await LoadApplicationsAsync();
            if (Applications.ItemCount == 0) throw new InvalidOperationException("The app view did not load the host package list.");
            Console.WriteLine("PASS: Avalonia window, scan rendering and application list.");
            Close();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(1);
        }
        finally { directory.Delete(recursive: true); }
    }

    async void Scan_Click(object? sender, RoutedEventArgs e)
    {
        if (Targets.SelectedItem is ScanTarget target) await ScanAsync(target.Path);
    }

    async void Folder_Click(object? sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync("Выберите папку для проверки");
        if (path is not null) await ScanAsync(path);
    }

    async Task<string?> PickFolderAsync(string title)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
            return folders.FirstOrDefault()?.TryGetLocalPath();
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidOperationException)
        {
            Status.Text = "Не удалось открыть выбор папки. " + ex.Message;
            return null;
        }
    }

    async Task ScanAsync(string path)
    {
        if (_scan is not null || _lifetime.IsCancellationRequested) return;
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scan = scan;
        SetScanning(true);
        Status.Text = "Проверяем " + path;
        try
        {
            var scanner = new SpaceScanner(minimumBigFileBytes: 0);
            var root = await Task.Run(() =>
            {
                var resolved = new DirectoryInfo(path);
                var attributes = resolved.Attributes;
                if (!resolved.Exists || attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Выберите существующую папку. Символические ссылки пропускаются.");
                return scanner.Scan(resolved.FullName, scan.Token, LinuxMounts.Boundaries(LinuxMounts.Read(), resolved.FullName));
            }, scan.Token);
            scan.Token.ThrowIfCancellationRequested();
            LargeFiles.ItemsSource = scanner.BigFiles.Select(file => new FileRow(file)).ToArray();
            Show(root);
            Status.Text = $"Проверено файлов: {scanner.Files:N0}. Вложенные точки монтирования и символические ссылки пропущены.";
        }
        catch (OperationCanceledException) { Status.Text = "Проверка отменена."; }
        catch (Exception ex) when (IsFileError(ex)) { Status.Text = "Не удалось проверить папку. " + ex.Message; }
        finally { _scan = null; SetScanning(false); }
    }

    void SetScanning(bool busy)
    {
        ScanButton.IsEnabled = FolderButton.IsEnabled = Targets.IsEnabled = !busy;
        CancelButton.IsVisible = DiskProgress.IsVisible = busy;
    }

    void Show(SpaceNode node)
    {
        _current = node;
        CurrentPath.Text = node.FullPath;
        CurrentSize.Text = Format.Bytes(node.Size);
        UpButton.IsEnabled = node.Parent != null;
        Directories.ItemsSource = node.Children.Select(child => new DirectoryRow(child, node.Size)).ToArray();
    }

    void Up_Click(object? sender, RoutedEventArgs e)
    {
        if (_current?.Parent is { } parent) Show(parent);
    }

    void Cancel_Click(object? sender, RoutedEventArgs e) => _scan?.Cancel();
    void Directory_DoubleTapped(object? sender, TappedEventArgs e) => OpenDirectory();
    void Directory_KeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) OpenDirectory(); }
    void OpenDirectory() { if (Directories.SelectedItem is DirectoryRow row) Show(row.Node); }

    void BigFile_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (LargeFiles.SelectedItem is not FileRow row) return;
        try { LinuxCommands.OpenFolder(row.Directory); }
        catch (Win32Exception ex) { Status.Text = "Не удалось открыть файловый менеджер. " + ex.Message; }
    }

    async void Navigation_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (Navigation is not null && e.Source == Navigation && Navigation.SelectedIndex == 1 && !_inventoryLoaded)
            await LoadApplicationsAsync();
    }

    async void Refresh_Click(object? sender, RoutedEventArgs e) => await LoadApplicationsAsync();

    async Task LoadApplicationsAsync()
    {
        if (!RefreshButton.IsEnabled || _lifetime.IsCancellationRequested) return;
        try
        {
            RefreshButton.IsEnabled = false;
            Status.Text = "Читаем данные APT, Flatpak и Steam…";
            var token = _lifetime.Token;
            _apps = await Task.Run(() => LinuxInventory.ReadAsync(token), token);
            _inventoryLoaded = true;
            ApplyFilter();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsFileError(ex) || ex is Win32Exception)
        {
            Status.Text = "Не удалось прочитать список программ. " + ex.Message;
        }
        finally { RefreshButton.IsEnabled = true; }
    }

    void Search_Changed(object? sender, TextChangedEventArgs e)
    {
        if (Applications is not null && Search is not null) ApplyFilter();
    }

    void ApplyFilter()
    {
        var previous = (Applications.SelectedItem as LinuxApplication)?.Id;
        var query = Search.Text?.Trim() ?? "";
        bool Matches(string value) => value.Contains(query, StringComparison.CurrentCultureIgnoreCase);
        var filtered = _apps.Where(app => Matches(app.Name) || Matches(app.Identifier) || Matches(app.Source)).ToArray();
        Applications.ItemsSource = filtered;
        Applications.SelectedItem = filtered.FirstOrDefault(app => app.Id == previous) ?? filtered.FirstOrDefault();
        Status.Text = $"Найдено: {filtered.Length:N0} из {_apps.Count:N0}. Размеры в списке взяты из данных пакетов и Steam.";
    }

    async void Application_Changed(object? sender, SelectionChangedEventArgs e) => await ShowApplicationAsync();

    async Task ShowApplicationAsync()
    {
        var app = Applications.SelectedItem as LinuxApplication;
        _details?.Cancel();
        RelatedFolders.ItemsSource = Array.Empty<LinuxFolder>();
        ApplicationTitle.Text = app?.Name ?? "Выберите программу";
        ApplicationSummary.Text = app is null ? "" : string.Join(" · ", new[] { app.Source, app.Version, app.SizeText }.Where(s => s.Length > 0));
        ProjectButton.IsEnabled = UnlinkButton.IsEnabled = app != null && _projectsReadable;
        if (app is null || _lifetime.IsCancellationRequested) return;
        using var details = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _details = details;
        try
        {
            var links = _links.ToArray();
            var (folders, info) = await Task.Run(() => LinuxInventory.DetailsAsync(app, links, details.Token), details.Token);
            details.Token.ThrowIfCancellationRequested();
            RelatedFolders.ItemsSource = folders;
            if (info.Length > 0) ApplicationSummary.Text += "\n" + info;
            if (folders.Count == 0) ApplicationSummary.Text += "\nСвязанные папки не найдены.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsFileError(ex) || ex is Win32Exception) { Status.Text = "Не удалось прочитать карточку. " + ex.Message; }
        finally { if (_details == details) _details = null; }
    }

    async void Related_DoubleTapped(object? sender, TappedEventArgs e) => await OpenRelatedAsync();
    async void Related_KeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) await OpenRelatedAsync(); }
    async Task OpenRelatedAsync()
    {
        if (RelatedFolders.SelectedItem is not LinuxFolder folder) return;
        if (folder.Title.StartsWith("Файлы пакета ", StringComparison.Ordinal))
        {
            try { LinuxCommands.OpenFolder(folder.Path); }
            catch (Win32Exception ex) { Status.Text = "Не удалось открыть файловый менеджер. " + ex.Message; }
            return;
        }
        Navigation.SelectedIndex = 0;
        await ScanAsync(folder.Path);
    }

    async void Project_Click(object? sender, RoutedEventArgs e)
    {
        if (Applications.SelectedItem is not LinuxApplication app || !_projectsReadable) return;
        var path = await PickFolderAsync("Выберите папку проекта");
        if (path is null) return;
        var link = new ProjectLink(app.Id, path);
        if (!_links.Contains(link)) await SaveLinksAsync([.._links, link]);
    }

    async void Unlink_Click(object? sender, RoutedEventArgs e)
    {
        if (Applications.SelectedItem is not LinuxApplication app || RelatedFolders.SelectedItem is not LinuxFolder folder) return;
        var link = new ProjectLink(app.Id, folder.Path);
        if (_links.Contains(link)) await SaveLinksAsync(_links.Where(item => item != link).ToList());
        else Status.Text = "Выберите папку с ручной привязкой.";
    }

    async Task SaveLinksAsync(List<ProjectLink> links)
    {
        try { _profile.SaveProjects(links); _links = links; await ShowApplicationAsync(); }
        catch (Exception ex) when (IsFileError(ex)) { Status.Text = "Не удалось сохранить привязку. " + ex.Message; }
    }

    void Settings_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = BackgroundOption.IsChecked == true;
        try
        {
            _profile.SetBackground(enabled);
            if (enabled)
            {
                var info = new ProcessStartInfo("/usr/bin/roomy");
                info.ArgumentList.Add("--background");
                using var process = Process.Start(info);
            }
            Status.Text = enabled ? "Автозапуск и проверка свободного места включены." : "Автозапуск и проверка свободного места отключены.";
        }
        catch (Exception ex) when (IsFileError(ex) || ex is Win32Exception) { Status.Text = "Не удалось применить настройки. " + ex.Message; }
    }

    static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    public sealed record ScanTarget(string Label, string Path);
    public sealed record DirectoryRow(SpaceNode Node, long ParentSize)
    {
        public string Name => Node.Name;
        public string SizeText => Format.Bytes(Node.Size);
        public double Percent => ParentSize == 0 ? 0 : Node.Size * 100d / ParentSize;
    }
    public sealed record FileRow(BigFile File)
    {
        public string Name => Path.GetFileName(File.FullPath);
        public string Directory => Path.GetDirectoryName(File.FullPath) ?? "/";
        public string SizeText => Format.Bytes(File.Size);
    }
}
