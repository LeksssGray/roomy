using System.Security.Cryptography;
using System.Text.Json;

namespace Roomy.Core;

internal sealed record UpdatePackage(string Name, long Size, string Sha256)
{
    public const string ManifestName = "Roomy-Windows-Update.json";
    public const string SignatureName = "Roomy-Windows-Update.sig";
    public const int MetadataLimit = 64 * 1024;
    const long PayloadLimit = 256L * 1024 * 1024;

    public static string AssetName(bool portable) => portable ? "Roomy-Portable.exe" : "Roomy-Installed-win-x64.exe";

    sealed record Manifest(int Schema, string Version, string Architecture, UpdatePackage[] Packages);

    public static UpdatePackage Read(byte[] manifest, byte[] signature, RSA publisher, Version version, bool portable)
    {
        if (manifest.Length > MetadataLimit || signature.Length > MetadataLimit ||
            !publisher.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("Roomy update manifest signature is invalid.");

        var data = JsonSerializer.Deserialize<Manifest>(manifest);
        if (data is not { Schema: 1, Architecture: "x64", Packages: not null } || data.Version != version.ToString(3))
            throw new InvalidDataException("Roomy update manifest version or architecture is invalid.");

        var package = data.Packages.SingleOrDefault(p => p is not null && p.Name == AssetName(portable));
        if (package is not { Size: > 0 and <= PayloadLimit, Sha256.Length: 64 } ||
            !package.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Roomy update package metadata is invalid.");
        return package;
    }

    public bool Matches(string path)
    {
        using var file = File.OpenRead(path);
        return file.Length == Size && Convert.ToHexString(SHA256.HashData(file)).Equals(Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
