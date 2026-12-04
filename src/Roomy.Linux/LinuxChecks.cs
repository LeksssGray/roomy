using Roomy.Core;

namespace Roomy.Linux;

static class LinuxChecks
{
    public static async Task<int> ProbeMacAsync(string? volumeName)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var devices = await MacDiagnostics.DevicesAsync(timeout.Token);
        var memory = await MacDiagnostics.MemoryAsync(timeout.Token);
        if (devices.Count == 0 || !devices.Any(drive => drive.IsVolume) || memory.Total <= 0)
            throw new InvalidOperationException("Missing macOS volumes or memory information.");
        await MacDiagnostics.StatusAsync(devices[0], timeout.Token);
        Console.WriteLine($"PASS: macOS disk inventory ({devices.Count}) and memory information.");
        if (volumeName is not null)
        {
            var volume = devices.Single(drive => drive.IsVolume && drive.Name == volumeName);
            var (result, changed) = await MacDiagnostics.VerifyAsync(volume, allowMounted: false, timeout.Token, Console.WriteLine);
            if (result.ExitCode != 0 || changed)
                throw new InvalidOperationException($"Volume verification returned {result.ExitCode}, mount changed: {changed}.");
        }
        return 0;
    }

    public static int Probe(LinuxProfile profile)
    {
        var apps = LinuxInventory.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        var mounts = LinuxMounts.Read();
        if (OperatingSystem.IsLinux() && (mounts.Count == 0 || apps.Count == 0))
            throw new InvalidOperationException("Missing Linux mounts or installed packages.");
        if (OperatingSystem.IsLinux())
        {
            var devices = LinuxDiagnostics.DevicesAsync(CancellationToken.None).GetAwaiter().GetResult();
            var memory = LinuxDiagnostics.Memory();
            Equal(true, memory.Total > 0 && memory.Available <= memory.Total);
            Console.WriteLine($"Diagnostics: {devices.Count} block devices; {memory.Total} bytes of RAM.");
            var app = apps.FirstOrDefault(a => a.Identifier == "bash");
            if (app is not null)
            {
                var details = LinuxInventory.DetailsAsync(app, [], CancellationToken.None).GetAwaiter().GetResult();
                if (details.Folders.Count == 0) throw new InvalidOperationException("dpkg-query did not return bash package paths.");
                Equal<string?>(null, app.RemovalTarget);
            }
            if (profile.Installed && apps.Any(app => app.Identifier == "roomy"))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var plan = LinuxCommands.ReadAsync("/usr/bin/apt-get", LinuxRemoval.AptArguments("roomy", simulate: true),
                    timeout.Token).GetAwaiter().GetResult();
                Equal(true, plan is not null && LinuxRemoval.AptRemovals(plan).Contains("roomy"));
            }
        }
        Console.WriteLine($"Installed edition: {profile.Installed}. Mounts: {mounts.Count}; packages and games: {apps.Count}.");
        foreach (var source in apps.GroupBy(app => app.Source)) Console.WriteLine($"{source.Key}: {source.Count()}");
        return 0;
    }

    public static int Run()
    {
        string[] mountInfo =
        [
            "36 24 8:1 / / rw - ext4 /dev/sda1 rw",
            @"37 36 0:31 / /proc rw - proc proc rw",
            @"38 36 8:3 / /media/Project\040Drive rw - ext4 /dev/sdb1 rw",
        ];
        var mounts = LinuxMounts.Parse(mountInfo);
        Equal(3, mounts.Count);
        Equal("/media/Project Drive", mounts[2].Path);
        Equal(2, LinuxMounts.ScanTargets(mounts).Count());
        Equal(2, LinuxMounts.Boundaries(mounts, "/").Count);
        var applications = LinuxInventory.ParseDebian(
            "installed\tcode\t1.2\t500\t\t\toptional\ninstalled\tbash\t1\t90\tyes\t\trequired\nconfig-files\tremoved\t1\t90\t\t\toptional").ToArray();
        Equal(2, applications.Length);
        Equal<long?>(512000, applications[0].Estimate);
        Equal("code", applications[0].RemovalTarget);
        Equal<string?>(null, applications[1].RemovalTarget);
        var flatpak = LinuxInventory.ParseFlatpak("org.example.Editor\tEditor\t1.2\tuser\t5.4 MB\torg.example.Editor/x86_64/stable\n").Single();
        Equal<long?>(5_400_000, flatpak.Estimate);
        Equal("app/org.example.Editor/x86_64/stable", flatpak.RemovalTarget);
        Equal("flatpak:user:org.example.Editor", flatpak.ProjectId);
        Equal<string?>(null, LinuxRemoval.FlatpakReference("org.example.Editor", "app/org.other.Editor/x86_64/stable"));
        Equal(true, LinuxRemoval.AptArguments("roomy", simulate: true).Contains("-s"));
        Equal(false, LinuxRemoval.AptArguments("roomy", simulate: false).Contains("-y"));
        Equal("roomy:amd64,related", string.Join(',', LinuxRemoval.AptRemovals("Remv roomy:amd64 [0.1.0]\nRemv related [1.0]\nRemv ")));
        CheckDiagnostics();
        Equal(2048L, LinuxSwap.RecommendedSize(8192, 2048, 0, 0));
        Equal(0L, LinuxSwap.RecommendedSize(8192, 2048, 4096, 0));
        Equal(3072L, LinuxSwap.RecommendedSize(8192, 0, 0, 1024));
        Equal(256L, LinuxSwap.ReadManagedSize(["/dev/zram0 partition 1048576 0 100",
            "/var/lib/roomyswap/swapfile file 262140 0 -2"]));
        CheckMacDiagnostics();

        var fixture = Directory.CreateTempSubdirectory("roomy-linux-test-");
        try
        {
            var disk = fixture.CreateSubdirectory("disk");
            var project = disk.CreateSubdirectory("project");
            var mount = disk.CreateSubdirectory("mount");
            File.WriteAllBytes(Path.Combine(project.FullName, "one.bin"), new byte[27]);
            File.WriteAllBytes(Path.Combine(mount.FullName, "other.bin"), new byte[251]);
            if (OperatingSystem.IsLinux())
                Directory.CreateSymbolicLink(Path.Combine(project.FullName, "cycle"), disk.FullName);
            var scan = new SpaceScanner(minimumBigFileBytes: 0);
            var tree = scan.Scan(disk.FullName, boundaries: new HashSet<string>(StringComparer.Ordinal) { mount.FullName });
            Equal(27L, tree.Size);
            Equal(1L, scan.Files);
            Equal("project", tree.Children.Single().Name);
            Equal(27L, scan.BigFiles.Single().Size);
            AssertCancelled(disk.FullName);

            var storage = fixture.CreateSubdirectory("workspaceStorage").CreateSubdirectory("one");
            File.WriteAllText(Path.Combine(storage.FullName, "workspace.json"),
                System.Text.Json.JsonSerializer.Serialize(new { folder = new Uri(project.FullName).AbsoluteUri }));
            Equal(project.FullName, LinuxInventory.ReadWorkspaceFolders(storage.Parent!.FullName, CancellationToken.None).Single());
            var profile = new LinuxProfile(false, Path.Combine(fixture.FullName, "data"));
            profile.SaveProjects([new(applications[0].Id, project.FullName)]);
            Equal(project.FullName, profile.ReadProjects().Single().Path);
            var config = Path.Combine(fixture.FullName, "config");
            var installed = new LinuxProfile(true, Path.Combine(fixture.FullName, "state"), config);
            var autostart = Path.Combine(config, "autostart", "roomy.desktop");
            installed.SetBackground(true);
            Equal(true, installed.ReadSettings().Background);
            Equal(true, File.ReadAllText(autostart).Contains("Exec=/usr/bin/roomy --background", StringComparison.Ordinal));
            installed.SetBackground(false);
            Equal(false, installed.ReadSettings().Background);
            Equal(false, File.Exists(autostart));
            installed.SetBackground(false, weeklyCache: true);
            Equal(true, installed.ReadSettings().Enabled);
            Equal(true, File.Exists(autostart));
            var now = DateTimeOffset.UtcNow;
            var state = new LinuxBackgroundState(now, now);
            installed.SaveBackgroundState(state);
            Equal(state, installed.ReadBackgroundState());
            Equal(false, BackgroundChecks.CacheIsDue(state, now.AddDays(6)));
            Equal(true, BackgroundChecks.CacheIsDue(state, now.AddDays(7)));
            Equal(false, BackgroundChecks.CanNotify(state, now.AddHours(23)));
            if (OperatingSystem.IsLinux()) CheckCleanup(fixture, now);
        }
        finally { fixture.Delete(recursive: true); }

        Console.WriteLine("PASS: disk scan, mount boundaries, package formats, workspace discovery, project links and XDG autostart.");
        return 0;
    }

    static void CheckMacDiagnostics()
    {
        var disks = MacDiagnostics.ParseDevices("""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict><key>AllDisksAndPartitions</key><array>
              <dict><key>DeviceIdentifier</key><string>disk0</string>
                <key>Partitions</key><array>
                  <dict><key>DeviceIdentifier</key><string>disk0s1</string><key>Content</key><string>EFI</string></dict>
                  <dict><key>DeviceIdentifier</key><string>disk0s2</string><key>Content</key><string>Apple_HFS</string>
                    <key>VolumeName</key><string>Archive &amp; Work</string></dict>
                </array>
              </dict>
              <dict><key>DeviceIdentifier</key><string>disk1</string>
                <key>APFSVolumes</key><array>
                  <dict><key>DeviceIdentifier</key><string>disk1s1</string><key>VolumeName</key><string>Data</string>
                    <key>Size</key><integer>16777216</integer></dict>
                </array>
              </dict>
              <dict><key>DeviceIdentifier</key><string>disk9; verify</string></dict>
            </array></dict></plist>
            """);
        Equal("disk0,disk0s2,disk1,disk1s1", string.Join(',', disks.Select(drive => drive.Id)));
        Equal("Archive & Work", disks[1].Name);
        Equal("verifyVolume /dev/disk1s1", string.Join(' ', MacDiagnostics.VerifyArguments(disks[3])));
        Equal<long?>(32768, MacDiagnostics.ParseFreeMemory("Mach Virtual Memory Statistics: (page size of 16384 bytes)\nPages free: 2."));
        Equal<long?>(null, MacDiagnostics.ParseFreeMemory("invalid"));
        Console.WriteLine("PASS: macOS APFS/HFS+ inventory, read-only command and memory parser.");
    }

    static void CheckDiagnostics()
    {
        var drives = LinuxDiagnostics.ParseDevices("""
            {"blockdevices":[{"name":"/dev/sda","maj:min":"8:0","type":"disk","size":2000000,"rota":false,"disc-max":"16777216",
            "children":[{"name":"/dev/sda1","maj:min":"8:1","type":"part","fstype":"ext4","mountpoints":["/home"]},
            {"name":"/dev/sda2","maj:min":"8:2","type":"part","fstype":"ext4","mountpoints":[null]}]},
            {"name":"/dev/loop0","maj:min":"7:0","type":"loop"},{"name":"/dev/../etc/passwd","maj:min":"8:9","type":"part"}]}
            """);
        Equal(3, drives.Count);
        Equal<long?>(16_777_216, drives[0].DiscardMax);
        Equal(false, drives[1].CanCheckFileSystem);
        Equal(true, drives[2].CanCheckFileSystem);
        Equal("-f,-n,/dev/sda2", string.Join(',', LinuxDiagnostics.FsArguments(drives[2])));
        Equal(false, LinuxDiagnostics.IsDevicePath("/dev/sda\n"));
        AssertRejected(() => LinuxDiagnostics.FsArguments(drives[1]));
        AssertRejected(() => LinuxDiagnostics.FsArguments(drives[2] with { FileSystem = "xfs" }));
        AssertRejected(() => LinuxDiagnostics.FsArguments(drives[2] with { Path = "/etc/passwd" }));

        var smart = LinuxDiagnostics.ParseSmart("""
            {"smart_status":{"passed":false},"temperature":{"current":47},
             "ata_smart_attributes":{"table":[{"id":5,"raw":{"value":4}},{"id":197,"raw":{"value":3}}]},
             "nvme_smart_health_information_log":{"critical_warning":1,"media_errors":2}}
            """)!;
        Equal<bool?>(false, smart.Passed);
        Equal<long?>(47, smart.Temperature);
        Equal<long?>(4, smart.ReallocatedSectors);
        Equal<long?>(3, smart.PendingSectors);
        Equal<long?>(2, smart.MediaErrors);
        Equal<SmartReport?>(null, LinuxDiagnostics.ParseSmart("{\"smartctl\":{\"exit_status\":2}}"));
        var memory = LinuxDiagnostics.ParseMemory(["MemTotal: 4096 kB", "MemAvailable: 1024 kB", "SwapFree: 512 kB", "HardwareCorrupted: 4 kB"]);
        Equal(4_194_304L, memory.Total);
        Equal(1_048_576L, memory.Available);
        Equal<long?>(4096, memory.HardwareCorrupted);
        if (OperatingSystem.IsLinux())
            Equal<int?>(1, LinuxCommands.RunAsync("/usr/bin/false", [], CancellationToken.None).GetAwaiter().GetResult()?.ExitCode);
        Console.WriteLine("PASS: Linux devices, filesystem safety gates, SMART reports and memory counters.");
    }

    static void AssertRejected(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Unsafe filesystem check was accepted.");
    }

    static void CheckCleanup(DirectoryInfo fixture, DateTimeOffset now)
    {
        var cache = fixture.CreateSubdirectory("cache");
        var normal = cache.CreateSubdirectory("thumbnails/normal");
        var large = cache.CreateSubdirectory("thumbnails/large");
        var pip = cache.CreateSubdirectory("pip/wheels");
        var outside = fixture.CreateSubdirectory("outside");
        string Write(DirectoryInfo directory, string name)
        {
            var file = Path.Combine(directory.FullName, name);
            File.WriteAllText(file, "existing payload");
            File.SetLastWriteTimeUtc(file, now.UtcDateTime.AddDays(-3));
            return file;
        }
        var old = Write(normal, "old.png");
        var changed = Write(normal, "changed.png");
        var recent = Write(normal, "fresh.png");
        File.SetLastWriteTimeUtc(recent, now.UtcDateTime);
        var redirected = Write(large, "redirected.png");
        var unselected = Write(pip, "unselected.whl");
        var outsideFile = Write(outside, "redirected.png");
        _ = Write(cache, "unknown.png");
        File.CreateSymbolicLink(Path.Combine(normal.FullName, "file-link"), outsideFile);
        Directory.CreateSymbolicLink(Path.Combine(normal.FullName, "dir-link"), outside.FullName);
        var hardlink = Path.Combine(normal.FullName, "hardlink.png");
        var linkResult = LinuxCommands.ReadAsync("/usr/bin/ln", [outsideFile, hardlink], CancellationToken.None).GetAwaiter().GetResult();
        if (linkResult is null) throw new InvalidOperationException("Could not create the hard-link fixture.");
        var preview = CacheCleanup.Scan(cache.FullName, now, CancellationToken.None);
        var thumbs = preview.Groups.Single(group => group.Name == "Миниатюры");
        Equal(3, thumbs.Entries.Count);
        Equal(2, preview.Groups.Count);
        if (!CacheCleanup.CanRemove) return;
        File.AppendAllText(changed, " changed after preview");
        var moved = Path.Combine(fixture.FullName, "moved-after-preview");
        Directory.Move(large.FullName, moved);
        Directory.CreateSymbolicLink(large.FullName, outside.FullName);
        var result = CacheCleanup.Remove(preview, new HashSet<string>(StringComparer.Ordinal) { thumbs.Name }, now, CancellationToken.None);
        Equal(1, result.Removed);
        Equal(2, result.Skipped);
        Equal(false, File.Exists(old));
        Equal(true, File.Exists(changed) && File.Exists(recent) && File.Exists(unselected) &&
            File.Exists(redirected) && File.Exists(Path.Combine(moved, "redirected.png")) &&
            File.Exists(outsideFile) && File.Exists(hardlink) && File.Exists(Path.Combine(cache.FullName, "unknown.png")));
        Console.WriteLine("PASS: selective cache cleanup skips recent, changed, unknown, symbolic and hard-linked files.");
    }

    static void AssertCancelled(string path)
    {
        try { new SpaceScanner().Scan(path, new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Cancelled scan returned a result.");
    }

    static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
