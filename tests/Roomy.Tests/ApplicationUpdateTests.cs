using System.Security.Cryptography;
using System.Text.Json;
using Roomy.Core;
using Roomy.Services;

namespace Roomy.Tests;

public sealed class ApplicationUpdateTests : IDisposable
{
    readonly string _folder = Directory.CreateTempSubdirectory("Roomy-update-test-").FullName;

    [Fact]
    public void ManifestBindsTheReleaseAndEditionToThePayload()
    {
        using var key = RSA.Create(2048);
        var path = Path.Combine(_folder, "payload");
        var content = new byte[] { 1, 2, 3 };
        File.WriteAllBytes(path, content);
        var bytes = Manifest(content);
        var signature = Sign(key, bytes);
        var package = UpdatePackage.Read(bytes, signature, key, new Version(0, 6, 1), portable: true);
        Assert.True(package.Matches(path));
        File.WriteAllBytes(path, [1, 2, 4]);
        Assert.False(package.Matches(path));
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(bytes, signature, key, new Version(0, 6, 2), true));
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(bytes, signature, key, new Version(0, 6, 1), false));
    }

    [Fact]
    public void RejectsAlteredManifestsAndOtherSigningKeys()
    {
        using var key = RSA.Create(2048);
        using var unrelated = RSA.Create(2048);
        var bytes = Manifest([1]);
        var signature = Sign(key, bytes);
        var version = new Version(0, 6, 1);
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(bytes, signature, unrelated, version, true));
        bytes[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Read(bytes, signature, key, version, true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacesOnlyTheExecutableAndRollsBackWhenStartupFails(bool healthy)
    {
        var target = Path.Combine(_folder, "Roomy.exe");
        var candidate = Path.Combine(_folder, "candidate");
        var backup = Path.Combine(_folder, "previous");
        var data = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, "Roomy-data")).FullName, "settings.json");
        File.WriteAllText(target, "old");
        File.WriteAllText(candidate, "new");
        File.WriteAllText(data, """{"LowSpaceGB":20}""");

        var result = await ApplicationUpdate.ReplaceAsync(target, candidate, backup, () =>
        {
            Assert.Equal("new", File.ReadAllText(target));
            Assert.Equal("old", File.ReadAllText(backup));
            return Task.FromResult(healthy);
        });

        Assert.Equal(healthy, result);
        Assert.Equal(healthy ? "new" : "old", File.ReadAllText(target));
        Assert.Equal("""{"LowSpaceGB":20}""", File.ReadAllText(data));
    }

    [Fact]
    public void DraftsAndPreviewsNeverOfferAnUpdate()
    {
        foreach (var field in new[] { "draft", "prerelease" })
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
                { ["tag_name"] = "ru-0.6.1", [field] = true }));
            Assert.Null(UpdateCheck.ReadRelease(json.RootElement, new Version(0, 6, 0)));
        }
    }

    [Fact]
    public void StableReleasesWithoutUpdateFilesStillOfferTheDownloadLink()
    {
        using var json = JsonDocument.Parse("""{"tag_name":"ru-0.6.1","assets":[]}""");
        var update = Assert.IsType<AvailableUpdate>(UpdateCheck.ReadRelease(json.RootElement, new Version(0, 6, 0)));
        Assert.Equal(new Version(0, 6, 1), update.Version);
        Assert.False(update.HasWindowsPackages);
    }

    static byte[] Manifest(byte[] payload) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        Schema = 1, Version = "0.6.1", Architecture = "x64",
        Packages = new[] { new UpdatePackage(UpdatePackage.AssetName(true), payload.Length, Convert.ToHexString(SHA256.HashData(payload))) },
    });

    static byte[] Sign(RSA key, byte[] bytes) => key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
