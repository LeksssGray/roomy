using System.Globalization;
using Avalonia;

namespace Roomy.Linux;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("ru-RU");
        try
        {
            if (args.Contains("--self-test")) return LinuxChecks.Run();
            var mac = OperatingSystem.IsMacOS();
            var probe = Array.IndexOf(args, "--probe");
            if (mac && probe >= 0)
                return LinuxChecks.ProbeMacAsync(args.ElementAtOrDefault(probe + 1)).GetAwaiter().GetResult();
            var installed = !mac && args.Contains("--installed");
            var profile = new LinuxProfile(installed);
            if (probe >= 0) return LinuxChecks.Probe(profile);
            if (args.Contains("--background")) return installed ? BackgroundChecks.RunAsync(profile).GetAwaiter().GetResult() : 2;
            return AppBuilder.Configure(() => new App(profile, args.Contains("--smoke-ui")))
                .UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
