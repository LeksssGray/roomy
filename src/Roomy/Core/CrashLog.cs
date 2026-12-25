using System.Runtime.InteropServices;
using System.Text;
using Roomy.Localization;

namespace Roomy.Core;

/// <summary>
/// Writes errors to %LOCALAPPDATA%\Roomy\crash.log so a failed start can be diagnosed.
/// The file stays on this PC; nothing is sent anywhere. Writing never throws.
/// </summary>
public static class CrashLog
{
    const long MaxBytes = 256 * 1024;

    public static string FilePath { get; set; } = Path.Combine(AppProfile.DataDirectory, "crash.log");

    /// <summary>Logs anything that would otherwise end the process without a trace.</summary>
    /// <summary>True once the app is closing. Errors from then on are logged but not shown.</summary>
    public static bool Exiting { get; set; }

    public static void Install()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Exiting = true;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Write(e.ExceptionObject as Exception, Exiting ? "while closing" : e.IsTerminating ? "fatal" : "unhandled");
            // A failure during shutdown can't lose any work, so don't alarm people with a dialog.
            if (e.IsTerminating && !Exiting) ShowNative(e.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write(e.Exception, "background task");
            e.SetObserved();
        };
    }

    public static void Write(Exception? ex, string where)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
            {
                // Keep the newest half so the file never grows without limit, but restart at an
                // entry boundary (=====) so the log never begins inside a half-written entry or
                // character. With no later entry, at least cut at a line boundary.
                var old = File.ReadAllText(FilePath);
                var half = old.Length / 2;
                var cut = old.IndexOf("\n===== ", half, StringComparison.Ordinal);
                if (cut < 0) cut = old.IndexOf('\n', half);
                File.WriteAllText(FilePath, old[(cut < 0 ? half : cut + 1)..]);
            }
            var v = typeof(CrashLog).Assembly.GetName().Version;
            var sb = new StringBuilder()
                .AppendLine($"===== {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture)} · {where}")
                .AppendLine($"Roomy {v?.ToString(3) ?? "?"} · {RuntimeInformation.OSDescription} · {RuntimeInformation.OSArchitecture}")
                .AppendLine($".NET {Environment.Version} · language {System.Globalization.CultureInfo.CurrentUICulture.Name} · admin {SafeIsElevated()}")
                .AppendLine($"Args: {string.Join(' ', Environment.GetCommandLineArgs().Skip(1))}")
                .AppendLine(ex?.ToString() ?? "(no exception details)")
                .AppendLine();
            File.AppendAllText(FilePath, sb.ToString());
        }
        catch { /* never make a crash worse */ }
    }

    static string SafeIsElevated()
    {
        try { return Admin.IsElevated ? "yes" : "no"; }
        catch { return "?"; }
    }

    /// <summary>A short, user-facing description of what failed, with where the details are.</summary>
    public static string Describe(Exception? ex, string intro)
    {
        var e = ex;
        // Wrapper exceptions hide the real cause; show the one underneath.
        while (e?.InnerException != null && (e is TypeInitializationException or System.Reflection.TargetInvocationException ||
               e.GetType().FullName == "System.Windows.Markup.XamlParseException"))
            e = e.InnerException;
        var what = e is null ? "" : $"{e.GetType().Name}: {e.Message}";
        return $"{intro}\n\n{what}\n\n{Loc.Format("CrashLogPath", FilePath)}\n\n{S.CrashLogIssue}";
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    /// <summary>A plain Windows message box: works even when WPF itself is what failed.</summary>
    public static void ShowNative(Exception? ex, string? intro = null)
    {
        try { MessageBoxW(IntPtr.Zero, Describe(ex, intro ?? S.FatalError), "Roomy", 0x10 /* MB_ICONERROR */); }
        catch { }
    }
}
