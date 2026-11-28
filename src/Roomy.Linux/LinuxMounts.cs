using System.Text.RegularExpressions;

namespace Roomy.Linux;

public sealed record LinuxMount(string Path, string Type, string Device)
{
    public string Label => $"{Path} · {Type}";
}

public static class LinuxMounts
{
    public static List<LinuxMount> Read() => OperatingSystem.IsLinux()
        ? Parse(File.ReadLines("/proc/self/mountinfo")) : [];

    public static List<LinuxMount> Parse(IEnumerable<string> lines) => lines.Select(line =>
    {
        var halves = line.Split(" - ", 2, StringSplitOptions.None);
        if (halves.Length != 2) return null;
        var left = halves[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var right = halves[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return left.Length >= 5 && right.Length >= 2 ? new LinuxMount(Unescape(left[4]), right[0], Unescape(right[1])) : null;
    }).OfType<LinuxMount>().DistinctBy(m => m.Path, StringComparer.Ordinal).ToList();

    public static IEnumerable<LinuxMount> ScanTargets(IEnumerable<LinuxMount> mounts) => mounts
        .Where(m => m.Path == "/" || (m.Device.StartsWith("/dev/", StringComparison.Ordinal) &&
            (m.Path == "/home" || m.Path.StartsWith("/mnt/", StringComparison.Ordinal) ||
             m.Path.StartsWith("/media/", StringComparison.Ordinal) || m.Path.StartsWith("/run/media/", StringComparison.Ordinal))))
        .OrderBy(m => m.Path, StringComparer.Ordinal);

    public static HashSet<string> Boundaries(IEnumerable<LinuxMount> mounts, string root) =>
        mounts.Select(m => m.Path).Where(path => path != root && Within(root, path)).ToHashSet(StringComparer.Ordinal);

    public static bool Within(string root, string path) =>
        path.StartsWith(root.EndsWith('/') ? root : root + '/', StringComparison.Ordinal);

    static string Unescape(string value) => Regex.Replace(value, @"\\([0-7]{3})",
        m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString(), RegexOptions.CultureInvariant);
}
