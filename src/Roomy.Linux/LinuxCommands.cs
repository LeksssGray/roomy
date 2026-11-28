using System.Diagnostics;

namespace Roomy.Linux;

static class LinuxCommands
{
    public static async Task<string?> ReadAsync(string program, IEnumerable<string> arguments, CancellationToken ct)
    {
        if (!File.Exists(program)) return null;
        var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["LC_ALL"] = "C";
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        if (process is null) return null;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            await errors;
            return process.ExitCode == 0 ? await output : null;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw;
        }
    }

    public static void OpenFolder(string path)
    {
        var info = new ProcessStartInfo("/usr/bin/xdg-open");
        info.ArgumentList.Add(path);
        using var process = Process.Start(info);
    }
}
