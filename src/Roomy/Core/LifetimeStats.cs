using System.Text.Json;

namespace Roomy.Core;

/// <summary>
/// The running total of space Roomy has freed on this PC, kept in its own small file so it never
/// races with settings.json. Bytes sent to the Recycle Bin aren't counted until the bin is emptied.
/// </summary>
public sealed class LifetimeStats(string path)
{
    public static string DefaultPath => Path.Combine(AppProfile.DataDirectory, "stats.json");

    sealed record Data(long Freed);

    public long Freed
    {
        get
        {
            try { return File.Exists(path) ? Math.Max(0, JsonSerializer.Deserialize<Data>(File.ReadAllText(path))?.Freed ?? 0) : 0; }
            catch { return 0; }
        }
    }

    /// <summary>Adds to the total and returns the new one. Never throws: a stat isn't worth breaking a cleanup over.</summary>
    public long Add(long bytes)
    {
        if (bytes <= 0) return Freed;
        try
        {
            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            // Both the elevated and ordinary Roomy can finish a cleanup at the same time.
            using var writeLock = AcquireWriteLock(fullPath + ".lock");
            var current = Freed;
            var total = current + Math.Min(bytes, long.MaxValue - current);
            var temp = fullPath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new Data(total)));
                File.Move(temp, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            return total;
        }
        catch { return Freed; }
    }

    static FileStream AcquireWriteLock(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32 && attempt < 20) { Thread.Sleep(10); }
        }
    }
}
