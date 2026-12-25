using System.Globalization;
using Roomy.Core;

namespace Roomy.Tests;

public sealed class DiskLabelTests : IDisposable
{
    readonly CultureInfo _previousCulture = CultureInfo.CurrentUICulture;

    public DiskLabelTests() => CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

    public void Dispose() => CultureInfo.CurrentUICulture = _previousCulture;

    static readonly (string, string)[] Wsl =
    [
        ("Ubuntu", @"C:\Users\you\AppData\Local\wsl\{1eb9286e-1}"),
        // Docker registers its own distros, with the UNC prefix Lxss sometimes stores.
        ("docker-desktop", @"\\?\C:\Users\you\AppData\Local\Docker\wsl\main"),
    ];

    [Fact]
    public void NamesDockerDisk() =>
        Assert.Equal("Docker's disk. Manage it in Docker.",
            DiskLabel.Describe(@"C:\Users\you\AppData\Local\Docker\wsl\disk\docker_data.vhdx", Wsl));

    [Fact]
    public void DockerDistroDisksBelongToDocker()
    {
        // Without this, the distro row would win and call Docker's own disk "docker-desktop (WSL) disk".
        Assert.Equal("Docker's disk. Manage it in Docker.",
            DiskLabel.Describe(@"C:\Users\you\AppData\Local\Docker\wsl\main\ext4.vhdx", Wsl));
        Assert.Equal("Docker's disk. Manage it in Docker.",
            DiskLabel.Describe(@"C:\Users\you\AppData\Local\Docker\wsl\disk\ext4.vhdx", Wsl));
    }

    [Fact]
    public void NamesWslDiskAfterItsDistro() =>
        Assert.Equal("Ubuntu (WSL) disk",
            DiskLabel.Describe(@"C:\Users\you\AppData\Local\wsl\{1eb9286e-1}\ext4.vhdx", Wsl));

    [Fact]
    public void NamesHyperVCheckpoint() =>
        Assert.Equal("Hyper-V checkpoint. Remove it in Hyper-V Manager.",
            DiskLabel.Describe(@"C:\ProgramData\Microsoft\Windows\Hyper-V\Virtual Hard Disks\Win11_ABC.avhdx", Wsl));

    [Fact]
    public void LeavesOrdinaryFilesUnlabelled()
    {
        Assert.Null(DiskLabel.Describe(@"C:\pagefile.sys", Wsl));
        Assert.Null(DiskLabel.Describe(@"C:\Users\you\Downloads\image.iso", Wsl));
        // A .vhdx nobody claims is left alone rather than guessed at.
        Assert.Null(DiskLabel.Describe(@"D:\backups\old.vhdx", Wsl));
    }

    [Fact]
    public void NeedsTheDistroToClaimTheDisk() =>
        // Without a matching Lxss entry the path is left alone rather than guessed at.
        Assert.Null(DiskLabel.Describe(@"C:\Users\you\AppData\Local\wsl\{1eb9286e-1}\ext4.vhdx", []));

    [Fact]
    public void RegistryLookupCopesWithAnyMachine()
    {
        // No distro to assert against on CI, but the app's own path must not throw there.
        Assert.Null(DiskLabel.Describe(@"C:\nothing.vhdx"));
    }
}
