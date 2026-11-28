using System.Runtime.InteropServices;

namespace Roomy.Linux;

internal sealed record CacheSnapshot(string Root, IReadOnlyList<CacheGroup> Groups, bool Limited)
{
    public long Bytes => Groups.Sum(group => group.Bytes);
}

internal sealed record CacheGroup(string Name, IReadOnlyList<CacheEntry> Entries)
{
    public long Bytes => Entries.Sum(entry => (long)entry.Identity.Size);
}

internal sealed record CacheEntry(string Path, CacheCleanup.FileIdentity Identity);
internal sealed record CacheResult(int Removed, int Skipped, long Bytes);

internal static class CacheCleanup
{
    const int MaxEntries = 60_000;
    const int MaxVisits = 250_000;
    const int MaxDepth = 32;
    const int AtCurrentWorkingDirectory = -100;
    const int AtEmptyPath = 0x1000;
    const uint StatxBasic = 0x7ff;
    const uint RequiredIdentity = 0x3cf;
    const ulong OpenPath = 0x200000;
    const ulong OpenDirectory = 0x10000;
    const ulong CloseOnExec = 0x80000;
    const ulong NoMount = 0x01;
    const ulong NoLinks = 0x06;
    const ulong Beneath = 0x08;
    const long OpenAt2Number = 437;
    static readonly TimeSpan MinAge = TimeSpan.FromDays(2);

    public static bool CanRemove => OperatingSystem.IsLinux() && EffectiveUser() != 0;

    internal static CacheSnapshot Scan(string cacheDirectory, DateTimeOffset now, CancellationToken ct)
    {
        var groups = new List<CacheGroup>();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
        using var cache = Open(AtCurrentWorkingDirectory, root, directory: true, restrict: false);
        if (cache.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) return new(root, groups, false);
            throw new IOException("Не удалось открыть каталог кэша без перехода по символическим ссылкам.");
        }
        var matches = 0;
        var visits = 0;
        var cutoff = (now - MinAge).ToUnixTimeSeconds();
        var owner = EffectiveUser();
        foreach (var (name, roots) in Catalog(cache, ct))
        {
            var files = new List<CacheEntry>();
            var pending = new Stack<(string Path, int Depth)>(roots.Select(path => (path, 0)));
            while (pending.TryPop(out var directory) && matches < MaxEntries && visits < MaxVisits)
            {
                ct.ThrowIfCancellationRequested();
                using var parent = Open(cache.Descriptor, directory.Path, directory: true);
                if (parent.IsInvalid) continue;
                foreach (var nameInDirectory in Names(parent))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++visits >= MaxVisits || matches >= MaxEntries) break;
                    using var file = Open(parent.Descriptor, nameInDirectory, directory: false);
                    if (file.IsInvalid || !Read(file, out var identity)) continue;
                    var path = directory.Path + "/" + nameInDirectory;
                    if (identity.IsDirectory && directory.Depth < MaxDepth)
                        pending.Push((path, directory.Depth + 1));
                    else if (identity.Eligible(owner, cutoff))
                    {
                        files.Add(new(path, identity));
                        matches++;
                    }
                }
            }
            if (files.Count > 0) groups.Add(new(name, files));
            if (matches >= MaxEntries || visits >= MaxVisits) break;
        }
        return new(root, groups, matches >= MaxEntries || visits >= MaxVisits);
    }

    internal static CacheResult Remove(CacheSnapshot preview, IReadOnlySet<string> selected, DateTimeOffset now, CancellationToken ct)
    {
        if (!CanRemove) throw new InvalidOperationException("Для очистки запустите Roomy от обычного пользователя.");
        using var cache = Open(AtCurrentWorkingDirectory, preview.Root, directory: true, restrict: false);
        if (cache.IsInvalid) throw new IOException("Каталог кэша стал недоступен. Выполните проверку заново.");
        var cutoff = (now - MinAge).ToUnixTimeSeconds();
        var owner = EffectiveUser();
        int removed = 0, skipped = 0;
        long bytes = 0;
        foreach (var group in preview.Groups.Where(group => selected.Contains(group.Name)))
        foreach (var directory in group.Entries.GroupBy(entry => entry.Path[..entry.Path.LastIndexOf('/')], StringComparer.Ordinal))
        {
            using var parent = Open(cache.Descriptor, directory.Key, directory: true);
            foreach (var entry in directory)
            {
                if (ct.IsCancellationRequested) return new(removed, skipped, bytes);
                var name = entry.Path[(entry.Path.LastIndexOf('/') + 1)..];
                if (parent.IsInvalid || !RemoveFile(parent, name, entry.Identity, owner, cutoff))
                {
                    skipped++;
                    continue;
                }
                removed++;
                bytes += (long)entry.Identity.Size;
            }
        }
        return new(removed, skipped, bytes);
    }

    static bool RemoveFile(DescriptorHandle parent, string name, FileIdentity expected, uint owner, long cutoff)
    {
        using var current = Open(parent.Descriptor, name, directory: false);
        return !current.IsInvalid && Read(current, out var identity) && identity.Eligible(owner, cutoff) &&
            identity.SameFile(expected) && Unlink(parent.Descriptor, name, 0) == 0;
    }

    static IEnumerable<(string Name, IEnumerable<string> Roots)> Catalog(DescriptorHandle cache, CancellationToken ct)
    {
        yield return ("Миниатюры", ["thumbnails/normal", "thumbnails/large", "thumbnails/x-large", "thumbnails/xx-large"]);
        yield return ("Кэш шейдеров Mesa", ["mesa_shader_cache", "mesa_shader_cache_db", "mesa_shader_cache_sf"]);
        yield return ("Кэш pip", ["pip/http-v2", "pip/wheels"]);
        yield return ("Кэш Firefox", Children(cache, "mozilla/firefox").Select(profile => "mozilla/firefox/" + profile + "/cache2"));
        foreach (var (title, root) in new[]
        {
            ("Кэш Chrome", "google-chrome"), ("Кэш Chromium", "chromium"),
            ("Кэш Brave", "BraveSoftware/Brave-Browser"), ("Кэш Microsoft Edge", "microsoft-edge"),
        })
        {
            ct.ThrowIfCancellationRequested();
            var profileCaches = Children(cache, root).Where(profile => profile is "Default" or "Guest Profile" ||
                    profile.StartsWith("Profile ", StringComparison.Ordinal))
                .SelectMany(profile => new[] { "Cache", "Code Cache", "GPUCache" }.Select(part => root + "/" + profile + "/" + part));
            yield return (title, profileCaches.Concat(new[] { root + "/ShaderCache", root + "/GrShaderCache", root + "/GraphiteDawnCache" }));
        }
    }

    static string[] Children(DescriptorHandle cache, string path)
    {
        using var directory = Open(cache.Descriptor, path, directory: true);
        return directory.IsInvalid ? [] : Names(directory).Take(256).ToArray();
    }

    static IEnumerable<string> Names(DescriptorHandle parent)
    {
        // The descriptor remains open while /proc exposes that exact directory. Child paths are opened separately.
        using var entries = Directory.EnumerateFileSystemEntries("/proc/self/fd/" + parent.Descriptor,
            "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).GetEnumerator();
        while (true)
        {
            string? name;
            try { name = entries.MoveNext() ? Path.GetFileName(entries.Current) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
            if (string.IsNullOrEmpty(name)) yield break;
            yield return name;
        }
    }

    static DescriptorHandle Open(int parent, string path, bool directory, bool restrict = true)
    {
        var how = new OpenHow(OpenPath | CloseOnExec | (directory ? OpenDirectory : 0),
            NoLinks | (restrict ? NoMount | Beneath : 0));
        return new((int)OpenAt2(OpenAt2Number, parent, path, ref how, 24));
    }

    static bool Read(DescriptorHandle file, out FileIdentity identity) =>
        Stat(file.Descriptor, "", AtEmptyPath, StatxBasic, out identity) == 0 &&
        (identity.Mask & RequiredIdentity) == RequiredIdentity;

    [StructLayout(LayoutKind.Sequential)]
    struct OpenHow(ulong flags, ulong resolve)
    {
        public ulong Flags = flags, Mode = 0, Resolve = resolve;
    }

    // Stable Linux statx ABI. Only the fields needed for revalidation are read.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct FileIdentity
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] uint Links;
        [FieldOffset(20)] uint User;
        [FieldOffset(28)] ushort Mode;
        [FieldOffset(32)] ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] long Changed;
        [FieldOffset(104)] uint ChangedNanos;
        [FieldOffset(112)] long Modified;
        [FieldOffset(120)] uint ModifiedNanos;
        [FieldOffset(136)] uint DeviceMajor;
        [FieldOffset(140)] uint DeviceMinor;

        public bool IsDirectory => (Mode & 0xf000) == 0x4000;
        public bool Eligible(uint owner, long cutoff) => (Mode & 0xf000) == 0x8000 && User == owner &&
            Links == 1 && Size is > 0 and <= long.MaxValue && Modified <= cutoff;
        public bool SameFile(FileIdentity other) => Inode == other.Inode && DeviceMajor == other.DeviceMajor &&
            DeviceMinor == other.DeviceMinor && Size == other.Size && Modified == other.Modified &&
            ModifiedNanos == other.ModifiedNanos && Changed == other.Changed && ChangedNanos == other.ChangedNanos;
    }

    sealed class DescriptorHandle : SafeHandle
    {
        public DescriptorHandle(int value) : base((IntPtr)(-1), ownsHandle: true) => SetHandle((IntPtr)value);
        public int Descriptor => (int)handle;
        public override bool IsInvalid => Descriptor < 0;
        protected override bool ReleaseHandle() => CacheCleanup.Close(Descriptor) == 0;
    }

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    static extern long OpenAt2(long number, int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    static extern int Stat(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out FileIdentity identity);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    static extern int Unlink(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "close")]
    static extern int Close(int descriptor);
    [DllImport("libc", EntryPoint = "geteuid")]
    static extern uint EffectiveUser();
}
