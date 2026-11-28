using Roomy.Core;

namespace Roomy.Linux;

static class LinuxChecks
{
    public static int Probe(LinuxProfile profile)
    {
        var apps = LinuxInventory.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        var mounts = LinuxMounts.Read();
        if (OperatingSystem.IsLinux() && (mounts.Count == 0 || apps.Count == 0))
            throw new InvalidOperationException("Missing Linux mounts or installed packages.");
        if (OperatingSystem.IsLinux())
        {
            var app = apps.FirstOrDefault(a => a.Identifier == "bash");
            if (app is not null)
            {
                var details = LinuxInventory.DetailsAsync(app, [], CancellationToken.None).GetAwaiter().GetResult();
                if (details.Folders.Count == 0) throw new InvalidOperationException("dpkg-query did not return bash package paths.");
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
        var applications = LinuxInventory.ParseDebian("installed\tcode\t1.2\t500\nconfig-files\tremoved\t1\t90").ToArray();
        Equal(1, applications.Length);
        Equal<long?>(512000, applications[0].Estimate);
        var flatpak = LinuxInventory.ParseFlatpak("org.example.Editor\tEditor\t1.2\tuser\t5.4 MB\n").Single();
        Equal<long?>(5_400_000, flatpak.Estimate);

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
        }
        finally { fixture.Delete(recursive: true); }

        Console.WriteLine("PASS: disk scan, mount boundaries, package formats, workspace discovery, project links and XDG autostart.");
        return 0;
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
