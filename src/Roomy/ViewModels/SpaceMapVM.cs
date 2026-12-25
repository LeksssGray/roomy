using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Roomy.Core;
using Roomy.Localization;

namespace Roomy.ViewModels;

public sealed class SpaceMapVM : ObservableObject
{
    readonly MainVM _main;
    SpaceNode? _root, _current;
    DriveVM? _drive, _mapped; // _mapped: the drive the map on screen belongs to
    string? _folder, _mappedFolder;
    long _demoFolderBytes;
    long _unseen;

    public SpaceMapVM(MainVM main)
    {
        _main = main;
        ScanCommand = new RelayCommand(() => _ = ScanAsync());
        SelectDriveCommand = new RelayCommand<DriveVM>(d =>
        {
            if (d is null || IsScanning) return;
            _folder = null;
            Select(d);
            _ = ScanAsync();
        });
        UpCommand = new RelayCommand(() => { if (_current?.Parent is { } p) Navigate(p); });
        OpenCurrentCommand = new RelayCommand(() => { if (CurrentPath is { } p) Shell.Open(p); });
        CopyCurrentCommand = new RelayCommand(() => { if (CurrentPath is { } p) CopyPath(p); });
        ExportCommand = new RelayCommand(Export);
    }

    string? CurrentPath => _current?.FullPath;

    void CopyPath(string path)
    {
        try { Clipboard.SetText(path); _main.ShowToast(S.PathCopied); }
        catch { }
    }

    void Export()
    {
        if (_root is null || _mapped is null || IsScanning) return;
        var root = _root;
        var mapped = _mapped;
        var folder = _mappedFolder;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"roomy-space-report-{mapped.Letter.TrimEnd(':')}-{DateTime.Now:yyyy-MM-dd}.txt",
            DefaultExt = ".txt",
            Filter = "Text file (*.txt)|*.txt",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var text = SpaceReport.Build(root, root.FullPath, BigFiles.Select(b => b.Model),
                folder is null ? mapped.Total : null, folder is null ? mapped.Free : null,
                DateTime.Now, S.ReportTitle, S.ReportFolders, S.ReportFiles);
            File.WriteAllText(dialog.FileName, text);
            _main.ShowToast(S.ReportSaved);
            Shell.Reveal(dialog.FileName);
        }
        catch (Exception ex)
        {
            _main.ShowToast(S.CantSaveReport + ex.Message);
        }
    }

    public ObservableCollection<DriveVM> Drives => _main.Drives;
    public ObservableCollection<SpaceRowVM> Rows { get; } = [];
    public ObservableCollection<CrumbVM> Crumbs { get; } = [];
    public ObservableCollection<BigFileVM> BigFiles { get; } = [];

    bool _scanning;
    public bool IsScanning
    {
        get => _scanning;
        private set { if (Set(ref _scanning, value)) Raise(nameof(ShowEmpty)); }
    }

    bool _hasData;
    public bool HasData
    {
        get => _hasData;
        private set
        {
            if (!Set(ref _hasData, value)) return;
            Raise(nameof(ShowEmpty));
            Raise(nameof(ScanButtonText));
        }
    }

    public bool ShowEmpty => !IsScanning && !HasData;
    public string ScanButtonText => HasData ? S.Rescan : S.Scan;

    string _progress = "";
    public string ProgressText { get => _progress; private set => Set(ref _progress, value); }

    string _currentSize = "";
    public string CurrentSizeText { get => _currentSize; private set => Set(ref _currentSize, value); }

    public bool CanGoUp => _current?.Parent != null;

    public ICommand ScanCommand { get; }
    public ICommand SelectDriveCommand { get; }
    public ICommand UpCommand { get; }
    public ICommand OpenCurrentCommand { get; }
    public ICommand CopyCurrentCommand { get; }
    public ICommand ExportCommand { get; }

    void Select(DriveVM d)
    {
        foreach (var x in Drives) x.IsSpaceSelected = x == d;
        _drive = d;
    }

    public void EnsureScanned()
    {
        if (!HasData && !IsScanning) _ = ScanAsync();
    }

    public Task OpenFolderAsync(MeasuredFolder folder)
    {
        if (IsScanning) return Task.CompletedTask;
        var path = folder.Folder.Path;
        _folder = path;
        _demoFolderBytes = folder.Bytes;
        var drive = Drives.FirstOrDefault(d => string.Equals(d.Root, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase));
        if (drive is not null) Select(drive);
        return ScanAsync();
    }

    async Task ScanAsync()
    {
        if (IsScanning) return;
        var drive = _drive ?? _main.SystemDrive;
        if (drive is null) return;
        var folder = _folder;
        Select(drive);
        IsScanning = true;
        HasData = false;
        ProgressText = S.Starting;
        try
        {
            IReadOnlyList<BigFile> big;
            SpaceNode root;
            if (_main.IsDemo)
            {
                for (int i = 1; i <= 12; i++)
                {
                    ProgressText = $"{i * 41_337:N0} {Loc.Files(i * 41_337)} · {Format.Bytes((long)(i * 18.9 * (1L << 30)))}";
                    await Task.Delay(110);
                }
                root = folder is null ? DemoData.SpaceTree(drive.Root) : new SpaceNode
                {
                    Name = Path.GetFileName(folder),
                    FullPath = folder,
                    Size = _demoFolderBytes,
                    FileBytes = _demoFolderBytes,
                    FileCount = _demoFolderBytes > 0 ? 1 : 0,
                };
                big = folder is null
                    ? DemoData.BigFiles().Select(file => file with { FullPath = Path.Combine(drive.Root, file.FullPath[3..]) }).ToArray()
                    : [];
            }
            else
            {
                var scanner = new SpaceScanner();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                timer.Tick += (_, _) => ProgressText = $"{scanner.Files:N0} {Loc.Files(scanner.Files)} · {Format.Bytes(scanner.Bytes)}";
                timer.Start();
                try { root = await Task.Run(() =>
                {
                    if (folder is not null && !ProgramInventory.CanTraverseFolder(folder))
                        throw new IOException(S.ProgramFolderUnavailable);
                    return scanner.Scan(folder ?? drive.Root);
                }); }
                finally { timer.Stop(); }
                big = scanner.BigFiles;
            }

            root.Name = folder is null ? drive.Title : Path.GetFileName(folder);
            _root = root;
            _mapped = drive;
            _mappedFolder = folder;
            _unseen = folder is null ? Math.Max(0, drive.Used - root.Size) : 0;
            BigFiles.Clear();
            foreach (var b in big) BigFiles.Add(new BigFileVM(b));
            Navigate(root);
            HasData = true;
        }
        catch (Exception ex)
        {
            // A failed rescan keeps the previous map on screen: HasData is already false, so the
            // empty-state panel would otherwise sit on top of the stale rows and crumbs.
            if (_root is not null)
            {
                HasData = true;
                _folder = _mappedFolder;
                if (_mapped is not null) Select(_mapped); // the map on screen is still the previous drive's
            }
            _main.ShowToast(S.CantMapDrive + ex.Message);
        }
        finally
        {
            IsScanning = false;
        }
    }

    void Navigate(SpaceNode node)
    {
        _current = node;
        bool atRoot = node.Parent is null;
        long denominator = atRoot ? node.Size + _unseen : node.Size;

        var rows = new List<SpaceRowVM>();
        foreach (var child in node.Children.Where(c => c.Size > 0).Take(80))
        {
            var target = child;
            rows.Add(SpaceRowVM.Folder(target, denominator, () => Navigate(target), CopyPath));
        }
        if (node.FileBytes > 0)
        {
            var label = atRoot && _mappedFolder is null ? S.SystemFiles : Loc.Format("FilesInFolder", node.FileCount.ToString("N0"));
            rows.Add(SpaceRowVM.Files(label, node.FileBytes, denominator, node.FullPath, CopyPath));
        }
        if (atRoot && _unseen > 1L << 30)
            rows.Add(SpaceRowVM.Locked(S.LockedSystemFiles, _unseen, denominator));

        rows.Sort((a, b) => b.Size.CompareTo(a.Size));
        long max = rows.Count > 0 ? rows[0].Size : 1;
        Rows.Clear();
        foreach (var r in rows)
        {
            r.SetScale(max);
            Rows.Add(r);
        }

        var chain = new List<SpaceNode>();
        for (var n = node; n != null; n = n.Parent) chain.Insert(0, n);
        Crumbs.Clear();
        for (int i = 0; i < chain.Count; i++)
        {
            var target = chain[i];
            Crumbs.Add(new CrumbVM(target.Name, i == 0, new RelayCommand(() => Navigate(target))));
        }

        CurrentSizeText = Format.Bytes(node.Size);
        Raise(nameof(CanGoUp));
    }
}

public sealed class SpaceRowVM : ObservableObject
{
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public long ParentSize { get; init; }
    public string Glyph { get; init; } = G.Folder;
    public Brush GlyphBrush { get; init; } = Res.Brush("MutedBrush");
    public Brush BarBrush { get; init; } = Res.Brush("AccentGradient");
    public ICommand? OpenCommand { get; init; }
    public ICommand? RevealCommand { get; init; }
    public ICommand? CopyPathCommand { get; init; }
    public bool CanReveal => RevealCommand != null;
    public bool CanOpen => OpenCommand != null;
    public string SizeText => Format.Bytes(Size);
    public string PercentText => ParentSize > 0 ? $"{Size * 100.0 / ParentSize:0}%" : "";

    double _fraction;
    public GridLength BarWidth => new(Math.Max(_fraction, 0.006), GridUnitType.Star);
    public GridLength RestWidth => new(Math.Max(1 - _fraction, 0.0001), GridUnitType.Star);
    public void SetScale(long max) => _fraction = max > 0 ? (double)Size / max : 0;

    public static SpaceRowVM Folder(SpaceNode n, long parentSize, Action open, Action<string> copy) => new()
    {
        Name = n.Name, Size = n.Size, ParentSize = parentSize,
        Glyph = G.Folder, GlyphBrush = Res.Brush("Accent2Brush"),
        OpenCommand = n.Children.Count > 0 ? new RelayCommand(open) : null,
        RevealCommand = new RelayCommand(() => Shell.Reveal(n.FullPath)),
        CopyPathCommand = new RelayCommand(() => copy(n.FullPath)),
    };

    public static SpaceRowVM Files(string label, long size, long parentSize, string folder, Action<string> copy) => new()
    {
        Name = label, Size = size, ParentSize = parentSize,
        Glyph = G.Document, BarBrush = Res.Brush("MutedBrush"),
        RevealCommand = new RelayCommand(() => Shell.Open(folder)),
        CopyPathCommand = new RelayCommand(() => copy(folder)),
    };

    public static SpaceRowVM Locked(string label, long size, long parentSize) => new()
    {
        Name = label, Size = size, ParentSize = parentSize,
        Glyph = G.Shield, GlyphBrush = Res.Brush("FaintBrush"), BarBrush = Res.Brush("FaintBrush"),
    };
}

public sealed record CrumbVM(string Name, bool IsFirst, ICommand Command)
{
    public bool ShowSeparator => !IsFirst;
}

public sealed class BigFileVM
{
    public BigFileVM(BigFile file)
    {
        Model = file;
        Name = Path.GetFileName(file.FullPath);
        Folder = Path.GetDirectoryName(file.FullPath) ?? "";
        SizeText = Format.Bytes(file.Size);
        // A virtual disk's folder says nothing useful; what it belongs to does.
        Hint = DiskLabel.Describe(file.FullPath) ?? Folder;
        RevealCommand = new RelayCommand(() => Shell.Reveal(file.FullPath));
    }

    public BigFile Model { get; }
    public string Name { get; }
    public string Folder { get; }
    public string Hint { get; }
    public string SizeText { get; }
    public ICommand RevealCommand { get; }
}
