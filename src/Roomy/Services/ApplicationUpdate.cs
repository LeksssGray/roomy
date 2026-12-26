using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Roomy.Core;

namespace Roomy.Services;

internal sealed class ApplicationUpdate(string target, string stage, Version version)
{
    const string StagePrefix = ".roomy-update-";
    const string WorkerName = "Roomy.Update.exe";
    const string CandidateName = "candidate.exe";
    const string BackupName = "previous.exe";
    const string CompleteName = "complete";
    const string FailedName = "--update-failed";
    public const string ApplyArgument = "--apply-roomy-update";
    public const string ReadyArgument = "--roomy-update-ready";

    public static bool IsSupported()
    {
        if (Admin.IsElevated || StartupRegistration.IsPackaged || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            Environment.ProcessPath is not { } path || SafeFs.TrustedPath(path) is null)
            return false;
        var product = FileVersionInfo.GetVersionInfo(path).ProductName;
        return product == (AppProfile.IsPortable ? "Roomy Portable" : "Roomy");
    }

    public static bool HasTrustedPublisher()
    {
        if (!IsSupported()) return false;
        using var certificate = UpdatePublisher.Verify(Environment.ProcessPath!);
        using var key = certificate?.GetRSAPublicKey();
        return key is not null;
    }

    public static async Task<ApplicationUpdate> PrepareAsync(AvailableUpdate release, CancellationToken ct)
    {
        if (!IsSupported()) throw new InvalidOperationException("Updating this copy of Roomy is unavailable.");
        var target = Environment.ProcessPath!;
        using var certificate = UpdatePublisher.Verify(target);
        using var publisher = certificate?.GetRSAPublicKey() ?? throw new InvalidDataException("Roomy publisher is untrusted.");
        var stage = Path.Combine(Path.GetDirectoryName(target)!, StagePrefix + Guid.NewGuid().ToString("N"));
        var update = new ApplicationUpdate(target, stage, release.Version);
        var root = Path.GetPathRoot(stage)!;
        if (!new DriveInfo(root).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Roomy needs NTFS for an in-place update with rollback.");
        using var identity = WindowsIdentity.GetCurrent();
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(stage).Create(access);
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Roomy-Updater");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            await update.DownloadAsync(http, release, publisher, timeout.Token).ConfigureAwait(false);
            update.VerifyCandidate(publisher);
            return update;
        }
        catch
        {
            update.Discard();
            throw;
        }
    }

    async Task DownloadAsync(HttpClient http, AvailableUpdate release, RSA publisher, CancellationToken ct)
    {
        foreach (var name in new[] { UpdatePackage.ManifestName, UpdatePackage.SignatureName })
            await DownloadAssetAsync(http, release.Asset(name), Path.Combine(stage, name), UpdatePackage.MetadataLimit, ct);
        var package = ReadPackage(publisher);
        await DownloadAssetAsync(http, release.Asset(package.Name), Path.Combine(stage, CandidateName), package.Size, ct);
    }

    static async Task DownloadAssetAsync(HttpClient http, Uri source, string destination, long limit, CancellationToken ct)
    {
        using var response = await http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Roomy update file is too large.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[64 * 1024];
        long length = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            length += read;
            if (length > limit) throw new InvalidDataException("Roomy update file is too large.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    UpdatePackage ReadPackage(RSA key) => UpdatePackage.Read(
        ReadMetadata(UpdatePackage.ManifestName), ReadMetadata(UpdatePackage.SignatureName), key, version, AppProfile.IsPortable);

    byte[] ReadMetadata(string name)
    {
        var path = TrustedStagedFile(name);
        using var file = File.OpenRead(path);
        if (file.Length > UpdatePackage.MetadataLimit) throw new InvalidDataException("Roomy update metadata is too large.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    void VerifyCandidate(RSA publisher)
    {
        var candidate = TrustedStagedFile(CandidateName);
        var package = ReadPackage(publisher);
        if (!package.Matches(candidate)) throw new InvalidDataException("Roomy update file hash differs from the signed manifest.");
        using var certificate = UpdatePublisher.Verify(candidate);
        using var candidateKey = certificate?.GetRSAPublicKey();
        if (candidateKey is null || !candidateKey.ExportSubjectPublicKeyInfo().SequenceEqual(publisher.ExportSubjectPublicKeyInfo()))
            throw new InvalidDataException("Roomy update has a different publisher.");
        var info = FileVersionInfo.GetVersionInfo(candidate);
        if (info.ProductName != (AppProfile.IsPortable ? "Roomy Portable" : "Roomy") ||
            new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != version)
            throw new InvalidDataException("Roomy update executable has a different edition or version.");
    }

    string TrustedStagedFile(string name) =>
        SafeFs.TrustedPath(Path.Combine(stage, name)) ?? throw new IOException("Roomy update file is unavailable.");

    public void StartWorker(bool restart)
    {
        if (!IsSupported()) throw new InvalidOperationException("Updating this copy of Roomy is unavailable.");
        var directory = SafeFs.TrustedPath(stage) ?? throw new IOException("Roomy update directory is unavailable.");
        var worker = Path.Combine(directory, WorkerName);
        File.Copy(target, worker, overwrite: false);
        using var parent = Process.GetCurrentProcess();
        using var process = Start(worker, ApplyArgument, Path.GetFileName(target),
            parent.Id.ToString(CultureInfo.InvariantCulture), parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
            version.ToString(3), restart ? "restart" : "quiet");
    }

    public static async Task<int> RunWorkerAsync(string[] args, Version current, Func<string?, Task<bool>> stopInstances)
    {
        if (!IsSupported() || args is not [ApplyArgument, var name, var pid, var ticks, var requested, var mode] ||
            Path.GetFileName(name) != name || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !int.TryParse(pid, out var parentId) || !long.TryParse(ticks, out var parentTicks) ||
            !Version.TryParse(requested, out var version) || !UpdateCheck.IsNewer(version, current) ||
            mode is not ("restart" or "quiet") || Environment.ProcessPath is not { } processPath ||
            !Path.GetFileName(processPath).Equals(WorkerName, StringComparison.OrdinalIgnoreCase))
            return 2;
        var stage = Path.GetDirectoryName(processPath)!;
        var stageName = Path.GetFileName(stage);
        if (!TryStageId(stageName, out var id)) return 2;
        var directory = Path.GetDirectoryName(stage)!;
        var target = Path.Combine(directory, name);
        var update = new ApplicationUpdate(target, stage, version);
        var restart = mode == "restart";
        var targetVerified = false;
        var backup = Path.Combine(stage, BackupName);
        try
        {
            var safeTarget = SafeFs.TrustedPath(target);
            if (safeTarget is null || !SameFileBytes(safeTarget, processPath)) return 2;
            targetVerified = true;
            if (AppProfile.IsPortable) CrashLog.FilePath = Path.Combine(directory, "Roomy-data", "crash.log");
            bool installed;
            using (new FileStream(LockPath(target), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                using var certificate = UpdatePublisher.Verify(processPath);
                using var publisher = certificate?.GetRSAPublicKey() ?? throw new InvalidDataException("Roomy publisher is untrusted.");
                update.VerifyCandidate(publisher);
                if (!await WaitForParentAsync(parentId, parentTicks) ||
                    !await stopInstances(AppProfile.IsPortable ? Path.Combine(directory, "Roomy-data") : null))
                    throw new IOException("Roomy is still running.");
                if (!SameFileBytes(safeTarget, processPath)) throw new IOException("Roomy changed during the update.");
                installed = await ReplaceAsync(safeTarget, update.TrustedStagedFile(CandidateName), backup,
                    () => CheckStartupAsync(safeTarget, id, restart));
            }
            if (!installed) update.RecordRejection();
            File.WriteAllText(Path.Combine(stage, CompleteName), "");
            if (!installed && restart) using (Start(safeTarget, FailedName)) { }
            return installed ? 0 : 1;
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "update");
            if (targetVerified) update.RecordRejection();
            if (!File.Exists(backup))
            {
                if (targetVerified)
                {
                    try
                    {
                        File.WriteAllText(Path.Combine(stage, CompleteName), "");
                        if (restart && await WaitForParentAsync(parentId, parentTicks))
                            using (Start(target, FailedName)) { }
                    }
                    catch (Exception error) { CrashLog.Write(error, "update restart"); }
                }
            }
            return 1;
        }
    }

    internal static async Task<bool> ReplaceAsync(string target, string candidate, string backup, Func<Task<bool>> check)
    {
        File.Replace(candidate, target, backup);
        var healthy = false;
        try { return healthy = await check(); }
        finally { if (!healthy) File.Replace(backup, target, null); }
    }

    static async Task<bool> WaitForParentAsync(int pid, long ticks)
    {
        Process parent;
        try { parent = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }
        using (parent)
        {
            if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != ticks) return true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await parent.WaitForExitAsync(timeout.Token); return true; }
            catch (OperationCanceledException) { return false; }
        }
    }

    static async Task<bool> CheckStartupAsync(string target, Guid id, bool restart)
    {
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id), out var created);
        if (!created) throw new IOException("Roomy update readiness event already exists.");
        using var process = Start(target, ReadyArgument, id.ToString("N"), restart ? "restart" : "quiet");
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(45))
        {
            if (ready.WaitOne(0)) return !process.HasExited || process.ExitCode == 0;
            if (process.HasExited) return false;
            await Task.Delay(100);
        }
        process.Kill();
        await process.WaitForExitAsync();
        return false;
    }

    public static EventWaitHandle? OpenReadyEvent(string[] args) =>
        args is [ReadyArgument, var value, "restart" or "quiet"] && Guid.TryParseExact(value, "N", out var id) &&
        EventWaitHandle.TryOpenExisting(EventName(id), out var ready) ? ready : null;

    public static bool IsFailedRestart(string[] args) => args is [FailedName];

    public static bool IsApplying() => Environment.ProcessPath is { } path && File.Exists(LockPath(path));

    static string LockPath(string target) => target + ".roomy-update.lock";

    static string RejectionPath(string target) => target + ".roomy-update-rejected";

    public static bool WasRejected(Version version)
    {
        try
        {
            return Environment.ProcessPath is { } target && SafeFs.TrustedPath(RejectionPath(target)) is { } path &&
                new FileInfo(path).Length < 64 && File.ReadAllText(path) == version.ToString(3);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    void RecordRejection()
    {
        try
        {
            var pending = Path.Combine(stage, "rejected");
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var text = new StreamWriter(file)) text.Write(version.ToString(3));
            File.Move(pending, RejectionPath(target), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CrashLog.Write(ex, "update rejection"); }
    }

    static string EventName(Guid id) => @"Local\Roomy.Update." + id.ToString("N");

    static bool TryStageId(string name, out Guid id)
    {
        id = default;
        return name.StartsWith(StagePrefix, StringComparison.Ordinal) && Guid.TryParseExact(name[StagePrefix.Length..], "N", out id);
    }

    static bool SameFileBytes(string first, string second)
    {
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        return a.Length == b.Length && SHA256.HashData(a).SequenceEqual(SHA256.HashData(b));
    }

    static Process Start(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file)! };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new IOException("Unable to start Roomy.");
    }

    public void Discard() => RemoveStage(stage);

    public static void RemoveCompletedStages()
    {
        try
        {
            if (!IsSupported()) return;
            var directory = Path.GetDirectoryName(Environment.ProcessPath!)!;
            foreach (var stage in Directory.EnumerateDirectories(directory, StagePrefix + "*"))
                if (TryStageId(Path.GetFileName(stage), out _) && File.Exists(Path.Combine(stage, CompleteName)))
                    RemoveStage(stage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void RemoveStage(string path)
    {
        if (!TryStageId(Path.GetFileName(path), out _) || SafeFs.TrustedPath(path) is not { } directory) return;
        try
        {
            foreach (var name in new[] { WorkerName, CandidateName, BackupName, UpdatePackage.ManifestName, UpdatePackage.SignatureName, CompleteName, "rejected" })
                File.Delete(Path.Combine(directory, name));
            Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
