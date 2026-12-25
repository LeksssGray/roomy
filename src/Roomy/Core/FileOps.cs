using System.IO.Enumeration;

namespace Roomy.Core;

/// <summary>Measuring and deleting, with guard rails.</summary>
public static class FileOps
{
    public readonly record struct DeleteResult(long Freed, int Files, int Failed);

    static EnumerationOptions Deep() => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        // Never follow junctions/symlinks: they can point anywhere.
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// ".net" folders hold the files that single-file .NET apps (Roomy itself included) unpack and load
    /// while they run. Deleting them under a running app breaks it, so cleanup never goes inside.
    /// </summary>
    static bool IsRuntimeCache(ref FileSystemEntry x) =>
        x.IsDirectory && x.FileName.Equals(".net", StringComparison.OrdinalIgnoreCase);

    static bool IsInsideRuntimeCache(string path) =>
        path.Split(Path.DirectorySeparatorChar).Contains(".net", StringComparer.OrdinalIgnoreCase);

    static DateTime Cutoff(TimeSpan? minAge) => minAge is { } a ? DateTime.UtcNow - a : DateTime.MaxValue;

    public static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    public static (long Bytes, int Files) Measure(string path, TimeSpan? minAge, CancellationToken ct = default)
    {
        long bytes = 0;
        int files = 0;
        var cutoff = Cutoff(minAge);
        try
        {
            // Only count what really lives at this path: nothing reached through a junction or symlink.
            if (SafeFs.TrustedPath(path) is not { } root || IsInsideRuntimeCache(root)) return (0, 0);
            if (File.Exists(root))
            {
                var fi = new FileInfo(root);
                return fi.LastWriteTimeUtc <= cutoff ? (fi.Length, 1) : (0, 0);
            }
            if (!Directory.Exists(root)) return (0, 0);

            var e = new FileSystemEnumerable<(long Len, DateTime Mod)>(root,
                (ref FileSystemEntry x) => (x.Length, x.LastWriteTimeUtc.UtcDateTime), Deep())
            {
                ShouldIncludePredicate = (ref FileSystemEntry x) => !x.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry x) => !IsRuntimeCache(ref x),
            };
            foreach (var (len, mod) in e)
            {
                ct.ThrowIfCancellationRequested();
                if (mod <= cutoff) { bytes += len; files++; }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* keep whatever we counted */ }
        return (bytes, files);
    }

    /// <summary>
    /// Deletes a file, or the contents of a folder (the folder itself stays).
    /// Files that are in use are skipped, never forced. The exception is a file whose app opened it with
    /// delete sharing: that one is removed, and its space comes back once the app closes it.
    /// Nothing is reached through a junction or symlink, wherever it sits in the path, and every delete
    /// is checked against the file's real location.
    /// </summary>
    public static DeleteResult Delete(string path, TimeSpan? minAge, CancellationToken ct = default)
    {
        var cutoff = Cutoff(minAge);
        if (SafeFs.TrustedPath(path) is not { } root || IsInsideRuntimeCache(root)) return default;
        Guard(path);
        Guard(root);

        if (File.Exists(root))
        {
            var fi = new FileInfo(root);
            if (fi.LastWriteTimeUtc > cutoff) return default;
            long len = fi.Length;
            return SafeFs.Delete(root, root) ? new(len, 1, 0) : new(0, 0, 1);
        }

        if (!Directory.Exists(root)) return default;

        List<(string, long, DateTime)> files;
        try
        {
            files = new FileSystemEnumerable<(string, long, DateTime)>(root,
                (ref FileSystemEntry x) => (x.ToFullPath(), x.Length, x.LastWriteTimeUtc.UtcDateTime), Deep())
            {
                ShouldIncludePredicate = (ref FileSystemEntry x) => !x.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry x) => !IsRuntimeCache(ref x),
            }.ToList();
        }
        catch { return default; }

        long freed = 0;
        int ok = 0, failed = 0;
        foreach (var (p, len, mod) in files)
        {
            ct.ThrowIfCancellationRequested();
            if (mod > cutoff) continue;
            if (SafeFs.Delete(p, root)) { freed += len; ok++; }
            else failed++;
        }

        // Tidy up now-empty subfolders, deepest first. Never removes the root.
        try
        {
            var dirs = new FileSystemEnumerable<string>(root, (ref FileSystemEntry x) => x.ToFullPath(), Deep())
            {
                ShouldIncludePredicate = (ref FileSystemEntry x) => x.IsDirectory && !IsRuntimeCache(ref x),
                ShouldRecursePredicate = (ref FileSystemEntry x) => !IsRuntimeCache(ref x),
            }.ToList();
            foreach (var d in dirs.OrderByDescending(d => d.Count(ch => ch == '\\')))
            {
                SafeFs.Delete(d, root); // only succeeds if the folder is empty
            }
        }
        catch { }

        return new(freed, ok, failed);
    }

    /// <summary>Removes a folder once it's empty (after its contents were cleaned). Never removes protected folders.</summary>
    public static void RemoveIfEmpty(string path)
    {
        if (SafeFs.TrustedPath(path) is not { } real || IsInsideRuntimeCache(real) || !Directory.Exists(real)) return;
        try { Guard(real); } catch { return; }
        SafeFs.Delete(real, real); // only succeeds if the folder is empty
    }

    /// <summary>Sends a file, or a whole folder, to the Recycle Bin, with the same guards as <see cref="Delete"/>.</summary>
    public static DeleteResult Recycle(string path, TimeSpan? minAge, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (SafeFs.TrustedPath(path) is not { } real || IsInsideRuntimeCache(real)) return default;
        if (Directory.Exists(real))
        {
            Guard(path);
            Guard(real);
            if (!CanCleanWholeFolder(real, minAge, ct)) return default;
            var (bytes, count) = Measure(real, minAge, ct);
            return Native.SendToRecycleBin(real) && !Directory.Exists(real) ? new(bytes, count, 0) : new(0, 0, 1);
        }
        if (!File.Exists(real)) return default;
        Guard(path);
        Guard(real);
        var fi = new FileInfo(real);
        if (fi.LastWriteTimeUtc > Cutoff(minAge)) return default;
        long len = fi.Length;
        return Native.SendToRecycleBin(real) && !File.Exists(real) ? new(len, 1, 0) : new(0, 0, 1);
    }

    internal static bool CanCleanWholeFolder(string path, TimeSpan? minAge, CancellationToken ct)
    {
        var cutoff = Cutoff(minAge);
        if (SafeFs.TrustedPath(path) is not { } root || IsInsideRuntimeCache(root)
            || Directory.GetLastWriteTimeUtc(root) > cutoff) return false;

        var entries = new FileSystemEnumerable<bool>(root, (ref FileSystemEntry entry) =>
            (entry.Attributes & FileAttributes.ReparsePoint) != 0 || IsRuntimeCache(ref entry) ||
            entry.LastWriteTimeUtc.UtcDateTime > cutoff,
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                (entry.Attributes & FileAttributes.ReparsePoint) == 0 && !IsRuntimeCache(ref entry),
        };
        foreach (var blocked in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (blocked) return false;
        }
        return true;
    }

    static readonly string[] Protected = new[]
    {
        Env.SystemRoot, Env.Windows, Path.Combine(Env.Windows, "System32"), Env.UserProfile,
        Path.GetDirectoryName(Env.UserProfile) ?? "", Env.ProgramFiles, Env.ProgramFilesX86,
        Env.ProgramData, Env.Local, Env.Roaming, Env.Downloads,
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
    }.Where(s => s.Length > 0).Select(Norm).ToArray();

    static string Norm(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\'); }
        catch { return p.TrimEnd('\\'); }
    }

    /// <summary>Last line of defence: never wipe a drive root or a top-level personal/system folder.</summary>
    static void Guard(string path)
    {
        var n = Norm(path);
        if (n.Length <= 3 || Protected.Any(p => string.Equals(p, n, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Refusing to clean a protected location: {path}");
    }
}
