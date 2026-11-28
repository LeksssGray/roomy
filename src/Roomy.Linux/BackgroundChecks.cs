using Roomy.Core;

namespace Roomy.Linux;

static class BackgroundChecks
{
    public static async Task<int> RunAsync(LinuxProfile profile)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/roomy") || !profile.ReadSettings().Background) return 0;
        Directory.CreateDirectory(profile.StateDirectory);
        using var single = File.Open(Path.Combine(profile.StateDirectory, "background.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        try { single.Lock(0, 1); }
        catch (IOException) { return 0; }
        var nextCheck = DateTimeOffset.MinValue;
        var nextNotice = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            if (!File.Exists("/usr/bin/roomy") || !profile.ReadSettings().Background) return 0;
            var now = DateTimeOffset.UtcNow;
            if (now < nextCheck) continue;
            nextCheck = now.AddMinutes(30);
            try
            {
                var root = LinuxMounts.Read().Where(m => m.Path == LinuxProfile.Home || LinuxMounts.Within(m.Path, LinuxProfile.Home))
                    .MaxBy(m => m.Path.Length)?.Path ?? "/";
                var available = new DriveInfo(root).AvailableFreeSpace;
                if (available >= 10L << 30 || now < nextNotice) continue;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (await LinuxCommands.ReadAsync("/usr/bin/notify-send",
                    ["--app-name=Roomy", "--icon=roomy", "Мало свободного места", $"На {root} осталось {Format.Bytes(available)}."],
                    timeout.Token) is not null)
                    nextNotice = now.AddDays(1);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine(ex.Message);
            }
        } while (await timer.WaitForNextTickAsync());
        return 0;
    }
}
