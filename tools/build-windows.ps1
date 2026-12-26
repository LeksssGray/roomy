param(
    [Parameter(Mandatory)][string]$InnoCompiler,
    [string]$OutputDirectory = 'artifacts/windows',
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '0.6.0',
    [string]$SignTool,
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string]$SigningThumbprint,
    [uri]$TimestampUrl = 'https://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
$installed = Join-Path $output 'installed'
$portable = Join-Path $output 'portable'
$project = Join-Path $repo 'src/Roomy'
$manifestFile = Join-Path $output 'Roomy-Windows-Update.json'
$signatureFile = Join-Path $output 'Roomy-Windows-Update.sig'
$installedAsset = Join-Path $output 'Roomy-Installed-win-x64.exe'
if ((Test-Path -LiteralPath $manifestFile) -or (Test-Path -LiteralPath $signatureFile) -or (Test-Path -LiteralPath $installedAsset)) {
    throw 'Update assets already exist. Choose a new output directory.'
}
if ([bool]$SignTool -ne [bool]$SigningThumbprint) { throw 'Specify both SignTool and SigningThumbprint for signed builds.' }
if ($SignTool) {
    $signer = (Resolve-Path -LiteralPath $SignTool).Path
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$SigningThumbprint"
    if (!$certificate.HasPrivateKey -or !$TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -ne 'https') {
        throw 'A signing certificate with a private key and an HTTPS timestamp service are required.'
    }
}

function Sign-RoomyFile([string]$Path) {
    & $signer sign /sha1 $SigningThumbprint /fd SHA256 /tr $TimestampUrl.AbsoluteUri /td SHA256 $Path
    if ($LASTEXITCODE -ne 0) { throw "SignTool failed for $Path." }
    $authenticode = Get-AuthenticodeSignature -LiteralPath $Path
    if ($authenticode.Status -ne 'Valid' -or $authenticode.SignerCertificate.Thumbprint -ne $SigningThumbprint) {
        throw "The Windows signature on $Path failed verification."
    }
}

foreach ($edition in @(@{ Path = $installed; Portable = 'false' }, @{ Path = $portable; Portable = 'true' })) {
    dotnet publish $project -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false "-p:Version=$Version" "-p:RoomyPortable=$($edition.Portable)" -o $edition.Path
    if ($LASTEXITCODE -ne 0) { throw "Roomy publish failed (code $LASTEXITCODE)." }
    if ($SignTool) { Sign-RoomyFile (Join-Path $edition.Path 'Roomy.exe') }
}

Copy-Item -LiteralPath (Join-Path $portable 'Roomy.exe') -Destination (Join-Path $output 'Roomy-Portable.exe')
& $compiler "/DAppVersion=$Version" "/DPayloadDir=$installed" "/O$output" (Join-Path $repo 'installer/roomy.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (code $LASTEXITCODE)." }
Get-Item -LiteralPath (Join-Path $output 'Roomy-Portable.exe'), (Join-Path $output 'Roomy-Setup.exe')
if ($SignTool) {
    Sign-RoomyFile (Join-Path $output 'Roomy-Setup.exe')
    Copy-Item -LiteralPath (Join-Path $installed 'Roomy.exe') -Destination $installedAsset
    $packages = foreach ($path in @((Join-Path $output 'Roomy-Portable.exe'), $installedAsset)) {
        $file = Get-Item -LiteralPath $path
        @{ Name = $file.Name; Size = $file.Length; Sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    }
    $manifest = @{ Schema = 1; Architecture = 'x64'; Version = $Version; Packages = @($packages) }
    $bytes = [System.Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 4))
    $key = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
    if (!$key) { throw 'The signing certificate must have an RSA key.' }
    try {
        $signature = $key.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
        [System.IO.File]::WriteAllBytes($signatureFile, $signature)
        [System.IO.File]::WriteAllBytes($manifestFile, $bytes)
    }
    finally { $key.Dispose() }
    Get-Item -LiteralPath $installedAsset, $manifestFile, $signatureFile
}
