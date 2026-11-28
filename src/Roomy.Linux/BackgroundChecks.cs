using Roomy.Core;

namespace Roomy.Linux;

static class BackgroundChecks
{
    static readonly TimeSpan CacheInterval = TimeSpan.FromDays(7);
    static readonly TimeSpan NoticeInterval = TimeSpan.FromDays(1);

    public static async Task<int> RunAsync(LinuxProfile profile)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/roomy") || !profile.ReadSettings().Enabled) return 0;
        Directory.CreateDirectory(profile.StateDirectory);
        using var single = File.Open(Path.Combine(profile.StateDirectory, "background.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        try { single.Lock(0, 1); }
        catch (IOException) { return 0; }
        var state = profile.ReadBackgroundState();
        var nextSpace = DateTimeOffset.MinValue;
        var retryCache = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            var settings = profile.ReadSettings();
            if (!File.Exists("/usr/bin/roomy") || !settings.Enabled) return 0;
            var now = DateTimeOffset.UtcNow;
            try
            {
                var previous = state;
                if (settings.Background && now >= nextSpace)
                {
                    nextSpace = now.AddMinutes(30);
                    if (CanNotify(state, now) && await CheckSpaceAsync())
                        state = state with { LastNotice = now };
                }
                if (settings.WeeklyCache && now >= retryCache && CacheIsDue(state, now))
                {
                    retryCache = now.AddMinutes(30);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var caches = await Task.Run(() => CacheCleanup.Scan(LinuxProfile.Cache, now, timeout.Token));
                    var current = profile.ReadSettings();
                    if (current.WeeklyCache)
                    {
                        state = state with { LastCacheCheck = now };
                        if (caches.Bytes >= 1L << 30 && CanNotify(state, now) &&
                            await NotifyAsync("Накопился кэш", $"Roomy нашёл {Format.Bytes(caches.Bytes)} старого кэша. Откройте раздел «Очистка», чтобы посмотреть список."))
                            state = state with { LastNotice = now };
                    }
                }
                if (state != previous) profile.SaveBackgroundState(state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine(ex.Message);
            }
        } while (await timer.WaitForNextTickAsync());
        return 0;
    }

    internal static bool CacheIsDue(LinuxBackgroundState state, DateTimeOffset now) =>
        state.LastCacheCheck is not { } check || now - check >= CacheInterval;
    internal static bool CanNotify(LinuxBackgroundState state, DateTimeOffset now) =>
        state.LastNotice is not { } notice || now - notice >= NoticeInterval;

    static async Task<bool> CheckSpaceAsync()
    {
        var root = LinuxMounts.Read().Where(m => m.Path == LinuxProfile.Home || LinuxMounts.Within(m.Path, LinuxProfile.Home))
            .MaxBy(m => m.Path.Length)?.Path ?? "/";
        var available = new DriveInfo(root).AvailableFreeSpace;
        return available < 10L << 30 && await NotifyAsync("Мало свободного места", $"На {root} осталось {Format.Bytes(available)}.");
    }

    static async Task<bool> NotifyAsync(string title, string message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        return await LinuxCommands.ReadAsync("/usr/bin/notify-send",
            ["--app-name=Roomy", "--icon=roomy", title, message], timeout.Token) is not null;
    }
}
