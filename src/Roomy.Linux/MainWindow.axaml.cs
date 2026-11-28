using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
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
    bool _cleanupBusy;
    bool _removalBusy;
    CacheSnapshot? _cachePreview;
    CacheChoice[] _cacheChoices = [];
    (string Id, string Name, LinuxFolder[] Folders)? _previousRemoval;

    public MainWindow() : this(new LinuxProfile(false), false) { }

    public MainWindow(LinuxProfile profile, bool smoke)
    {
        _profile = profile;
        InitializeComponent();
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        Edition.Text = (profile.Installed ? "Linux · " : "Linux Portable · ") + version;
        SettingsTab.IsVisible = profile.Installed;
        var targets = new List<ScanTarget> { new("Домашняя папка", LinuxProfile.Home), new("Кэш пользователя", LinuxProfile.Cache) };
        targets.AddRange(LinuxMounts.ScanTargets(LinuxMounts.Read()).Select(mount => new ScanTarget(mount.Label, mount.Path)));
        Targets.ItemsSource = targets;
        Targets.SelectedIndex = 0;
        try
        {
            _links = profile.ReadProjects();
            if (profile.Installed)
            {
                var settings = profile.ReadSettings();
                BackgroundOption.IsChecked = settings.Background;
                WeeklyOption.IsChecked = settings.WeeklyCache;
            }
        }
        catch (Exception ex) when (ex is JsonException || IsFileError(ex))
        {
            _projectsReadable = false;
            Status.Text = "Не удалось прочитать локальные настройки Roomy. " + ex.Message;
        }
        Closed += (_, _) => { Diagnostics.Stop(); _lifetime.Cancel(); _lifetime.Dispose(); };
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
            if (Navigation.Items.Count != 5 || !CacheScanButton.IsEnabled || CacheRemoveButton.IsEnabled)
                throw new InvalidOperationException("Cleanup view did not initialize with deletion disabled.");
            await Diagnostics.RefreshAsync();
            if (!Diagnostics.LoadedData) throw new InvalidOperationException("Diagnostics did not load Linux kernel data.");
            Console.WriteLine("PASS: Avalonia window, scan rendering, application list, cleanup view and Linux diagnostics.");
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
        if (Navigation is null || e.Source != Navigation) return;
        if (Navigation.SelectedIndex == 1 && !_inventoryLoaded) await LoadApplicationsAsync();
        if (Navigation.SelectedIndex == 3 && Diagnostics is not null && !Diagnostics.LoadedData) await Diagnostics.RefreshAsync();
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
            if (_previousRemoval is { } previous)
            {
                if (_apps.Any(app => app.Id == previous.Id))
                    Status.Text = $"«{previous.Name}» ещё в списке. Завершите удаление и обновите список.";
                else
                {
                    var remaining = previous.Folders.Where(folder => Directory.Exists(folder.Path)).ToArray();
                    Status.Text = $"«{previous.Name}» больше не найдена. Сохранилось известных папок: {remaining.Length}.";
                    if (remaining.Length > 0)
                    {
                        Applications.SelectedItem = null;
                        ApplicationTitle.Text = "Остатки · " + previous.Name;
                        RelatedFolders.ItemsSource = remaining;
                    }
                    _previousRemoval = null;
                }
            }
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
        RemoveAppButton.IsEnabled = !_removalBusy && app?.RemovalTarget is not null;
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
        if (folder.IsSharedPackageFolder)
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
        var link = new ProjectLink(app.ProjectId, path);
        if (!_links.Contains(link)) await SaveLinksAsync([.._links, link]);
    }

    async void Unlink_Click(object? sender, RoutedEventArgs e)
    {
        if (Applications.SelectedItem is not LinuxApplication app || RelatedFolders.SelectedItem is not LinuxFolder folder) return;
        var link = new ProjectLink(app.ProjectId, folder.Path);
        if (_links.Contains(link)) await SaveLinksAsync(_links.Where(item => item != link).ToList());
        else Status.Text = "Выберите папку с ручной привязкой.";
    }

    async Task SaveLinksAsync(List<ProjectLink> links)
    {
        try { _profile.SaveProjects(links); _links = links; await ShowApplicationAsync(); }
        catch (Exception ex) when (IsFileError(ex)) { Status.Text = "Не удалось сохранить привязку. " + ex.Message; }
    }

    async void RemoveApp_Click(object? sender, RoutedEventArgs e)
    {
        if (_removalBusy || Applications.SelectedItem is not LinuxApplication { RemovalTarget: not null } app) return;
        _removalBusy = true;
        RemoveAppButton.IsEnabled = false;
        try
        {
            using var preview = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            preview.CancelAfter(TimeSpan.FromSeconds(20));
            var request = await LinuxRemoval.PrepareAsync(app, preview.Token);
            if (!ReferenceEquals(Applications.SelectedItem, app) || Navigation.SelectedIndex != 1) return;
            if (!await ConfirmAsync("Удаление приложения", $"«{app.Name}»\n\n{request.Explanation}", "Открыть удаление")) return;
            LinuxRemoval.Open(request);
            var folders = (RelatedFolders.ItemsSource as IEnumerable<LinuxFolder> ?? [])
                .Where(folder => !folder.IsProject && !folder.IsSharedPackageFolder).ToArray();
            _previousRemoval = (app.Id, app.Name, folders);
            Status.Text = "Завершите действие в пакетном менеджере или Steam, затем обновите список Roomy.";
        }
        catch (OperationCanceledException) { Status.Text = "Истекло время подготовки удаления."; }
        catch (Exception ex) when (IsFileError(ex) || ex is Win32Exception or InvalidOperationException)
        {
            Status.Text = "Не удалось открыть удаление. " + ex.Message;
        }
        finally
        {
            _removalBusy = false;
            RemoveAppButton.IsEnabled = (Applications.SelectedItem as LinuxApplication)?.RemovalTarget is not null;
        }
    }

    async void CacheScan_Click(object? sender, RoutedEventArgs e)
    {
        if (_cleanupBusy) return;
        SetCleanupBusy(true);
        _cachePreview = null;
        _cacheChoices = [];
        CacheGroups.ItemsSource = _cacheChoices;
        Status.Text = "Проверяем известные каталоги кэша…";
        try
        {
            var ct = _lifetime.Token;
            _cachePreview = await Task.Run(() => CacheCleanup.Scan(LinuxProfile.Cache, DateTimeOffset.UtcNow, ct), ct);
            _cacheChoices = _cachePreview.Groups.Select(group => new CacheChoice(group)).ToArray();
            CacheGroups.ItemsSource = _cacheChoices;
            Status.Text = _cacheChoices.Length == 0 ? "Старых файлов в известных каталогах кэша не найдено."
                : $"Найдено {Format.Bytes(_cachePreview.Bytes)}. Выберите категории." +
                  (_cachePreview.Limited ? " Достигнут предел одной проверки." : "") +
                  (!CacheCleanup.CanRemove ? " Очистка доступна от обычного пользователя." : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsFileError(ex)) { Status.Text = "Не удалось проверить кэш. " + ex.Message; }
        finally { SetCleanupBusy(false); }
    }

    async void CacheRemove_Click(object? sender, RoutedEventArgs e)
    {
        if (_cleanupBusy || _cachePreview is not { } preview || !CacheCleanup.CanRemove) return;
        var selected = _cacheChoices.Where(group => group.Selected).Select(group => group.Group).ToArray();
        if (selected.Length == 0) { Status.Text = "Отметьте хотя бы одну категорию."; return; }
        SetCleanupBusy(true);
        try
        {
            var size = Format.Bytes(selected.Sum(group => group.Bytes));
            var count = selected.Sum(group => group.Entries.Count);
            if (!await ConfirmAsync("Очистка кэша", $"Удалить выбранные файлы кэша ({count:N0}, {size})? Файлы будут удалены без помещения в корзину.", "Удалить")) return;
            var names = selected.Select(group => group.Name).ToHashSet(StringComparer.Ordinal);
            var ct = _lifetime.Token;
            _cachePreview = null;
            _cacheChoices = [];
            CacheGroups.ItemsSource = _cacheChoices;
            Status.Text = "Удаляем выбранные файлы…";
            var result = await Task.Run(() => CacheCleanup.Remove(preview, names, DateTimeOffset.UtcNow, ct), ct);
            Status.Text = $"Удалено файлов: {result.Removed:N0} ({Format.Bytes(result.Bytes)}). Пропущено: {result.Skipped:N0}.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidOperationException)
        {
            Status.Text = "Не удалось завершить очистку. " + ex.Message;
        }
        finally { SetCleanupBusy(false); }
    }

    void SetCleanupBusy(bool busy)
    {
        _cleanupBusy = busy;
        CacheScanButton.IsEnabled = CacheGroups.IsEnabled = !busy;
        CacheRemoveButton.IsEnabled = !busy && _cacheChoices.Length > 0 && CacheCleanup.CanRemove;
    }

    internal Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        var dialog = new Window
        {
            Title = title, Width = 510, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        var confirm = new Button { Content = confirmText };
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22), Spacing = 15,
            Children =
            {
                new ScrollViewer
                {
                    MaxHeight = 280, Content = new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { cancel, confirm },
                },
            },
        };
        return dialog.ShowDialog<bool>(this);
    }

    internal sealed class CacheChoice(CacheGroup group)
    {
        internal CacheGroup Group => group;
        public string Name => group.Name;
        public string Details => $"{Format.Bytes(group.Bytes)} · {group.Entries.Count:N0} файлов";
        public bool Selected { get; set; }
    }

    void Settings_Click(object? sender, RoutedEventArgs e)
    {
        var lowSpace = BackgroundOption.IsChecked == true;
        var weekly = WeeklyOption.IsChecked == true;
        try
        {
            _profile.SetBackground(lowSpace, weekly);
            if (lowSpace || weekly)
            {
                var info = new ProcessStartInfo("/usr/bin/roomy");
                info.ArgumentList.Add("--background");
                using var process = Process.Start(info);
            }
            Status.Text = lowSpace || weekly ? "Выбранные фоновые проверки включены." : "Автозапуск и фоновые проверки отключены.";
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
