using System.Diagnostics;
using System.ComponentModel;

namespace Roomy.Linux;

internal sealed record CommandResult(int ExitCode, string Output, string Error);

static class LinuxCommands
{
    public static async Task<string?> ReadAsync(string program, IEnumerable<string> arguments, CancellationToken ct)
    {
        var result = await RunAsync(program, arguments, ct);
        return result is { ExitCode: 0 } ? result.Output : null;
    }

    public static async Task<CommandResult?> RunAsync(string program, IEnumerable<string> arguments, CancellationToken ct,
        Action<string>? writeLine = null)
    {
        if (!File.Exists(program)) return null;
        var info = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment["LC_ALL"] = "C";
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        if (process is null) return null;
        try
        {
            var output = ReadAsync(process.StandardOutput);
            var errors = ReadAsync(process.StandardError);
            await process.WaitForExitAsync(ct);
            return new(process.ExitCode, await output, await errors);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            throw;
        }

        async Task<string> ReadAsync(StreamReader stream)
        {
            if (writeLine is null) return await stream.ReadToEndAsync(ct);
            while (await stream.ReadLineAsync(ct) is { } line) writeLine(line);
            return "";
        }
    }

    public static void OpenFolder(string path)
    {
        var info = new ProcessStartInfo("/usr/bin/xdg-open");
        info.ArgumentList.Add(path);
        using var process = Process.Start(info);
    }
}
