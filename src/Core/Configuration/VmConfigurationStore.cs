using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinQemu.Core.Models;

namespace WinQemu.Core.Configuration;

public static class VmDirectoryLayout
{
    public const string ConfigFileName = "vm.json";
    public const string LockFileName = "vm.lock.json";
    public const string SnapshotsFileName = "snapshots.json";
    public const string DisksSubdir = "disks";
    public const string NvramSubdir = "nvram";
    public const string SecuritySubdir = "security";
    public const string TpmSubdir = "security/tpm";
    public const string SnapshotsSubdir = "snapshots";
    public const string LogsSubdir = "logs";
    public const string ScreenshotsSubdir = "screenshots";

    public static void EnsureStructure(string vmDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmDirectory);
        Directory.CreateDirectory(vmDirectory);
        Directory.CreateDirectory(Path.Combine(vmDirectory, DisksSubdir));
        Directory.CreateDirectory(Path.Combine(vmDirectory, NvramSubdir));
        Directory.CreateDirectory(Path.Combine(vmDirectory, SecuritySubdir));
        Directory.CreateDirectory(Path.Combine(vmDirectory, SecuritySubdir, "tpm"));
        Directory.CreateDirectory(Path.Combine(vmDirectory, SnapshotsSubdir));
        Directory.CreateDirectory(Path.Combine(vmDirectory, LogsSubdir));
        Directory.CreateDirectory(Path.Combine(vmDirectory, ScreenshotsSubdir));
    }

    public static string GetConfigPath(string vmDirectory) => Path.Combine(vmDirectory, ConfigFileName);
    public static string GetLockPath(string vmDirectory) => Path.Combine(vmDirectory, LockFileName);
    public static string GetSnapshotsMetadataPath(string vmDirectory) => Path.Combine(vmDirectory, SnapshotsSubdir, SnapshotsFileName);
    public static string GetDefaultSystemDiskPath(string vmDirectory, string extension = "qcow2") =>
        Path.Combine(vmDirectory, DisksSubdir, $"system.{extension}");
    public static string GetDefaultVarsPath(string vmDirectory) =>
        Path.Combine(vmDirectory, NvramSubdir, "vars.fd");
    public static string GetTpmStateDirectory(string vmDirectory) =>
        Path.Combine(vmDirectory, SecuritySubdir, "tpm");
    public static string GetLogsDirectory(string vmDirectory) =>
        Path.Combine(vmDirectory, LogsSubdir);
    public static string GetScreenshotsDirectory(string vmDirectory) =>
        Path.Combine(vmDirectory, ScreenshotsSubdir);
}

public sealed class VmConfigurationStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>VM directories skipped by the most recent <see cref="LoadAllFromLibraryAsync"/> call (issue #34).</summary>
    public IReadOnlyList<string> LastLoadSkippedConfigurationPaths { get; private set; } = [];

    /// <summary>Non-fatal warnings recorded by the most recent import (issue #8).</summary>
    public IReadOnlyList<string> LastImportWarnings { get; private set; } = [];

    /// <summary>
    /// qemu-img executable to prefer for storage operations. Set by the app from
    /// its selected QEMU runtime so a custom installation is honoured.
    /// </summary>
    public string? QemuImgPathOverride { get; set; }

    /// <summary>
    /// Validates only the dangerous sinks reachable from a library-loaded vm.json
    /// (issue #9): the generated seed path (deleted at stop) and the UEFI vars
    /// file (opened read-write by QEMU) must stay under the VM directory.
    /// </summary>
    public static IReadOnlyList<string> ValidateLoadedVmConfiguration(VirtualMachine vm, string vmDirectory)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var errors = new List<string>();

        string? ResolveUnderVmDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(vmDirectory))
            {
                return Path.GetFullPath(path);
            }

            return Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(vmDirectory, path));
        }

        var seedPath = vm.Integration?.UnattendedInstall?.GeneratedSeedMediaPath;
        if (!string.IsNullOrWhiteSpace(seedPath))
        {
            var resolved = ResolveUnderVmDir(seedPath)!;
            if (string.IsNullOrWhiteSpace(vmDirectory) || !IsUnderDirectory(vmDirectory, resolved))
            {
                errors.Add($"GeneratedSeedMediaPath '{seedPath}' resolves outside the VM directory '{vmDirectory}'.");
            }
        }

        if (vm.Firmware?.FirmwareType == VmFirmwareType.Uefi &&
            !string.IsNullOrWhiteSpace(vm.Firmware.VarsFilePath))
        {
            var varsPath = vm.Firmware.VarsFilePath;
            var resolved = ResolveUnderVmDir(varsPath)!;
            if (string.IsNullOrWhiteSpace(vmDirectory) || !IsUnderDirectory(vmDirectory, resolved))
            {
                errors.Add($"Firmware.VarsFilePath '{varsPath}' resolves outside the VM directory '{vmDirectory}'.");
            }
        }

        return errors;
    }

    public async Task SaveAsync(VirtualMachine vm, string vmDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentException.ThrowIfNullOrWhiteSpace(vmDirectory);

        VmDirectoryLayout.EnsureStructure(vmDirectory);
        vm.DirectoryPath = vmDirectory;
        vm.SchemaVersion = VirtualMachine.CurrentSchemaVersion;
        vm.Metadata.UpdatedAtUtc = DateTimeOffset.UtcNow;

        var configPath = VmDirectoryLayout.GetConfigPath(vmDirectory);
        var tempPath = $"{configPath}.{Guid.NewGuid():N}.tmp";

        var json = JsonSerializer.Serialize(vm, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, configPath, overwrite: true);
    }

    public async Task<VirtualMachine> LoadAsync(string vmDirectoryOrConfigFile, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmDirectoryOrConfigFile);

        var configPath = Directory.Exists(vmDirectoryOrConfigFile)
            ? VmDirectoryLayout.GetConfigPath(vmDirectoryOrConfigFile)
            : vmDirectoryOrConfigFile;

        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException($"VM configuration file not found: {configPath}", configPath);
        }

        var fileInfo = new FileInfo(configPath);
        if (fileInfo.Length > 10 * 1024 * 1024)
        {
            throw new InvalidDataException("VM configuration file exceeds maximum allowed size (10 MiB).");
        }

        var rawJson = await File.ReadAllTextAsync(configPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var vmDir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        var migratedJson = SchemaMigrator.MigrateJsonIfNeeded(rawJson, vmDir);

        var vm = JsonSerializer.Deserialize<VirtualMachine>(migratedJson, JsonOptions)
            ?? throw new InvalidDataException($"Failed to deserialize VM configuration at {configPath}.");

        vm.DirectoryPath = vmDir;
        RebaseRelativePaths(vm, vmDir);
        return vm;
    }

    public async Task<IReadOnlyList<VirtualMachine>> LoadAllFromLibraryAsync(
        string libraryDirectory,
        CancellationToken cancellationToken = default)
    {
        var skipped = new List<string>();
        LastLoadSkippedConfigurationPaths = skipped;

        if (string.IsNullOrWhiteSpace(libraryDirectory) || !Directory.Exists(libraryDirectory))
        {
            return [];
        }

        var results = new List<VirtualMachine>();
        foreach (var dir in Directory.EnumerateDirectories(libraryDirectory))
        {
            var configPath = VmDirectoryLayout.GetConfigPath(dir);
            if (!File.Exists(configPath))
            {
                continue;
            }

            try
            {
                var vm = await LoadAsync(dir, cancellationToken).ConfigureAwait(false);
                results.Add(vm);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Quarantine the unreadable config instead of silently swallowing
                // it, so the VM does not appear deleted (issue #34).
                skipped.Add(dir);
                await PreserveCorruptConfigurationAsync(dir, configPath, cancellationToken).ConfigureAwait(false);
            }
        }

        return results
            .OrderByDescending(v => v.Metadata.LastStartedAtUtc ?? v.Metadata.CreatedAtUtc)
            .ThenBy(v => v.Identity.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Keeps one bounded backup per corrupt configuration revision. The file is
    /// never buffered in memory and oversized files are left in the skipped
    /// list instead of being copied; hashes are streamed so a hostile config
    /// cannot force a large allocation. Cancellation propagates, while other
    /// backup failures remain non-fatal (the VM is already in the skipped list).
    /// </summary>
    private static async Task PreserveCorruptConfigurationAsync(
        string vmDirectory,
        string configPath,
        CancellationToken cancellationToken)
    {
        const long maxPreservedBytes = 10 * 1024 * 1024;
        try
        {
            var configInfo = new FileInfo(configPath);
            if (!configInfo.Exists || configInfo.Length > maxPreservedBytes)
            {
                return;
            }

            var currentHash = await ComputeFileSha256Async(configPath, cancellationToken).ConfigureAwait(false);

            // Keep one backup per failed revision: the original stays in place,
            // so every refresh would otherwise copy it again.
            var alreadyPreserved = false;
            foreach (var existing in Directory.EnumerateFiles(vmDirectory, "vm.json.corrupt-*"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!IsUnderDirectory(vmDirectory, existing) ||
                        new FileInfo(existing).Length != configInfo.Length)
                    {
                        continue;
                    }

                    var existingHash = await ComputeFileSha256Async(existing, cancellationToken).ConfigureAwait(false);
                    if (string.Equals(existingHash, currentHash, StringComparison.Ordinal))
                    {
                        alreadyPreserved = true;
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }

            if (!alreadyPreserved)
            {
                var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                File.Copy(
                    configPath,
                    Path.Combine(vmDirectory, $"vm.json.corrupt-{stamp}-{currentHash[..8]}"),
                    overwrite: false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    public async Task<string> MoveVmDirectoryAsync(
        VirtualMachine vm,
        string targetParentDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vm);
        if (string.IsNullOrWhiteSpace(vm.DirectoryPath) || !Directory.Exists(vm.DirectoryPath))
        {
            throw new InvalidOperationException("VM does not have an existing source directory.");
        }

        var oldDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(vm.DirectoryPath));
        var normalizedTargetParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetParentDirectory));
        if (string.Equals(oldDir, normalizedTargetParent, StringComparison.OrdinalIgnoreCase) ||
            normalizedTargetParent.StartsWith(oldDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cannot move VM directory '{oldDir}' into itself or its subdirectory '{normalizedTargetParent}'.");
        }

        var folderName = SanitizeFolderName(vm.Identity.Name, vm.Identity.Id);
        var newDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(normalizedTargetParent, folderName)));
        if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
        {
            return oldDir;
        }

        if (Directory.Exists(newDir) || File.Exists(newDir))
        {
            newDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(normalizedTargetParent, $"{folderName}-{GetShortIdPrefix(vm.Identity.Id)}")));
        }

        // Find linked-clone dependents before moving anything (issue #13):
        // scan sibling VM directories under the same parent as the old directory.
        var dependents = await FindDependentLinkedClonesAsync(vm, oldDir, newDir, cancellationToken).ConfigureAwait(false);

        var rebasedDependents = new List<DependentRebaseRecord>();
        var moved = false;
        try
        {
            foreach (var dependent in dependents.Where(d => d.RequiresRebase))
            {
                if (!File.Exists(dependent.OverlayPath) || ResolveQemuImgExecutablePath() is null)
                {
                    throw new InvalidOperationException(
                        $"Cannot move '{vm.Identity.Name}': linked clone '{dependent.Vm.Identity.Name}' depends on a disk being moved " +
                        "but qemu-img is unavailable (or the overlay is missing), so its backing file cannot be rebased. Move aborted before any directory was relocated.");
                }
            }

            Directory.CreateDirectory(normalizedTargetParent);
            MoveDirectorySafe(oldDir, newDir);
            moved = true;

            RetargetDirectoryPaths(vm, oldDir, newDir);
            await SaveAsync(vm, newDir, cancellationToken).ConfigureAwait(false);

            foreach (var dependent in dependents)
            {
                if (!dependent.RequiresRebase)
                {
                    continue;
                }

                await RebaseOverlayAsync(dependent.OverlayPath, dependent.NewBasePath, dependent.BackingFormat, cancellationToken).ConfigureAwait(false);
                rebasedDependents.Add(dependent);
                dependent.Disk.ParentBackingFilePath = dependent.NewBasePath;
                await SaveAsync(dependent.Vm, dependent.Vm.DirectoryPath!, cancellationToken).ConfigureAwait(false);
            }

            return newDir;
        }
        catch (Exception moveFailure)
        {
            // Best-effort rollback: rebase already-rebased dependents back to
            // their old base, then move the VM directory back. Rollback uses a
            // fresh cleanup token -- the caller's token may have just been
            // cancelled, and reusing it would abort the repair halfway and
            // leave a clone header pointing at the destination.
            var rollbackFailures = new List<Exception>();
            using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (var i = rebasedDependents.Count - 1; i >= 0; i--)
            {
                var dependent = rebasedDependents[i];
                try
                {
                    if (File.Exists(dependent.OverlayPath) && ResolveQemuImgExecutablePath() is not null)
                    {
                        await RebaseOverlayAsync(
                            dependent.OverlayPath,
                            dependent.OldBasePath,
                            dependent.BackingFormat,
                            cleanupCts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    rollbackFailures.Add(new InvalidOperationException(
                        $"Could not rebase linked clone '{dependent.Vm.Identity.Name}' back to '{dependent.OldBasePath}'.", ex));
                }

                try
                {
                    dependent.Disk.ParentBackingFilePath = dependent.OriginalParentBackingFilePath;
                    await SaveAsync(dependent.Vm, dependent.Vm.DirectoryPath!, cleanupCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    rollbackFailures.Add(new InvalidOperationException(
                        $"Could not restore the configuration of linked clone '{dependent.Vm.Identity.Name}'.", ex));
                }
            }

            if (moved && Directory.Exists(newDir) && !Directory.Exists(oldDir))
            {
                try
                {
                    MoveDirectorySafe(newDir, oldDir);
                    RetargetDirectoryPaths(vm, newDir, oldDir);
                    await SaveAsync(vm, oldDir, cleanupCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    rollbackFailures.Add(new InvalidOperationException(
                        $"Could not restore VM directory '{oldDir}' after the move failed; its files may still be at '{newDir}'.", ex));
                }
            }

            if (rollbackFailures.Count > 0)
            {
                throw new AggregateException(
                    $"Moving VM '{vm.Identity.Name}' failed and the rollback did not fully restore the previous state.",
                    [moveFailure, .. rollbackFailures]);
            }

            throw;
        }
    }

    private sealed record DependentRebaseRecord(
        VirtualMachine Vm,
        VmStorageDevice Disk,
        string OverlayPath,
        string OldBasePath,
        string NewBasePath,
        string? OriginalParentBackingFilePath,
        string? BackingFormat)
    {
        public bool RequiresRebase =>
            !string.Equals(Path.GetFullPath(NewBasePath), Path.GetFullPath(OldBasePath), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<DependentRebaseRecord>> FindDependentLinkedClonesAsync(
        VirtualMachine vm,
        string oldDir,
        string newDir,
        CancellationToken cancellationToken)
    {
        var results = new List<DependentRebaseRecord>();

        // Scan both the old and the new library root recursively: a linked
        // clone may live under a different library directory than its base.
        var scanRoots = new List<string>();
        var oldParent = Path.GetDirectoryName(oldDir);
        if (!string.IsNullOrWhiteSpace(oldParent) && Directory.Exists(oldParent))
        {
            scanRoots.Add(oldParent);
        }

        var newParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(newDir));
        if (!string.IsNullOrWhiteSpace(newParent) && Directory.Exists(newParent) &&
            !scanRoots.Contains(newParent, StringComparer.OrdinalIgnoreCase))
        {
            scanRoots.Add(newParent);
        }

        if (scanRoots.Count == 0)
        {
            return results;
        }

        var targetDiskPaths = vm.Storage
            .Where(d => !string.Equals(d.Media, "cdrom", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(d.Path))
            .Select(d => Path.IsPathRooted(d.Path)
                ? Path.GetFullPath(d.Path)
                : Path.GetFullPath(Path.Combine(oldDir, d.Path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targetDiskPaths.Count == 0)
        {
            return results;
        }

        string? qemuImgPath = null;
        foreach (var siblingDir in EnumerateVmDirectories(scanRoots, maxDepth: 4))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var siblingFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(siblingDir));
            if (string.Equals(siblingFull, oldDir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!File.Exists(VmDirectoryLayout.GetConfigPath(siblingFull)))
            {
                continue;
            }

            VirtualMachine siblingVm;
            try
            {
                siblingVm = await LoadAsync(siblingFull, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }

            foreach (var disk in siblingVm.Storage)
            {
                string? matchedBase = null;

                if (!string.IsNullOrWhiteSpace(disk.ParentBackingFilePath))
                {
                    var fieldPath = Path.IsPathRooted(disk.ParentBackingFilePath)
                        ? Path.GetFullPath(disk.ParentBackingFilePath)
                        : Path.GetFullPath(Path.Combine(siblingFull, disk.ParentBackingFilePath));
                    if (targetDiskPaths.Contains(fieldPath))
                    {
                        matchedBase = fieldPath;
                    }
                }

                var diskPath = Path.IsPathRooted(disk.Path)
                    ? Path.GetFullPath(disk.Path)
                    : Path.GetFullPath(Path.Combine(siblingFull, disk.Path ?? string.Empty));
                qemuImgPath ??= ResolveQemuImgExecutablePath();
                var inspectionSucceeded = false;
                var inspectedBacking = (string?)null;
                if (qemuImgPath is not null &&
                    !string.Equals(disk.Media, "cdrom", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(disk.Path) &&
                    File.Exists(diskPath))
                {
                    var inspection = await InspectQemuImgAsync(qemuImgPath, diskPath, cancellationToken).ConfigureAwait(false);
                    inspectionSucceeded = inspection.Succeeded;
                    if (inspection.Succeeded && !string.IsNullOrWhiteSpace(inspection.BackingFile))
                    {
                        inspectedBacking = Path.IsPathRooted(inspection.BackingFile)
                            ? Path.GetFullPath(inspection.BackingFile)
                            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(diskPath)!, inspection.BackingFile));
                    }
                }

                // The image header is authoritative: if the config field names one
                // base but the overlay actually sits on another, a rebase would
                // silently detach real contents from the recorded parent. An
                // inspection that fails, or reports no backing file, is not a
                // match either: metadata alone must not schedule a rebase.
                if (matchedBase is not null && qemuImgPath is not null)
                {
                    if (!inspectionSucceeded)
                    {
                        throw new InvalidOperationException(
                            $"Cannot move the base VM: linked clone '{siblingVm.Identity.Name}' records backing file '{matchedBase}' " +
                            $"but its disk '{diskPath}' could not be inspected with qemu-img. Reconcile the configuration before moving.");
                    }

                    if (inspectedBacking is null)
                    {
                        throw new InvalidOperationException(
                            $"Cannot move the base VM: linked clone '{siblingVm.Identity.Name}' records backing file '{matchedBase}' " +
                            $"but its disk '{diskPath}' has no backing file. Reconcile the configuration before moving.");
                    }

                    if (!string.Equals(matchedBase, inspectedBacking, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Cannot move the base VM: linked clone '{siblingVm.Identity.Name}' records backing file '{matchedBase}' " +
                            $"but its disk '{diskPath}' actually uses '{inspectedBacking}'. Reconcile the configuration before moving.");
                    }
                }

                if (matchedBase is null && inspectedBacking is not null && targetDiskPaths.Contains(inspectedBacking))
                {
                    matchedBase = inspectedBacking;
                }

                if (matchedBase is null)
                {
                    continue;
                }

                var newBasePath = RetargetPathIfUnderDirectory(matchedBase, oldDir, newDir) ?? matchedBase;

                // Capture the verified backing format before anything moves so
                // the forward and rollback rebases use the same value even when
                // the old/new path does not exist yet at rollback time.
                string? backingFormat = null;
                if (qemuImgPath is not null && File.Exists(matchedBase))
                {
                    backingFormat = await TryGetQemuImgImageFormatAsync(qemuImgPath, matchedBase, cancellationToken).ConfigureAwait(false);
                }

                results.Add(new DependentRebaseRecord(
                    Vm: siblingVm,
                    Disk: disk,
                    OverlayPath: diskPath,
                    OldBasePath: matchedBase,
                    NewBasePath: newBasePath,
                    OriginalParentBackingFilePath: disk.ParentBackingFilePath,
                    BackingFormat: backingFormat));
            }
        }

        return results;
    }

    public async Task ExportPortablePackageAsync(
        VirtualMachine vm,
        string destinationQvmFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vm);
        if (string.IsNullOrWhiteSpace(vm.DirectoryPath) || !Directory.Exists(vm.DirectoryPath))
        {
            throw new InvalidOperationException("VM directory does not exist.");
        }

        var vmDir = Path.GetFullPath(vm.DirectoryPath);

        // Refuse to export linked clones as linked overlays (issue #11): the
        // exported overlay would keep an absolute host backing path and the
        // clone would be stranded (or silently alias another VM's disk).
        foreach (var disk in vm.Storage)
        {
            var isDiskMedia = !string.Equals(disk.Media, "cdrom", StringComparison.OrdinalIgnoreCase);
            if (!isDiskMedia)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(disk.ParentBackingFilePath))
            {
                throw new InvalidDataException(
                    $"Cannot export VM '{vm.Identity.Name}': disk '{disk.Name}' is a linked clone overlay backed by '{disk.ParentBackingFilePath}'. " +
                    "Flatten the disk (full clone / convert) before exporting.");
            }

            if (!string.IsNullOrWhiteSpace(disk.Path))
            {
                var diskFull = Path.IsPathRooted(disk.Path) ? Path.GetFullPath(disk.Path) : Path.GetFullPath(Path.Combine(vmDir, disk.Path));
                var declaredQcow2 = string.Equals(disk.Format, "qcow2", StringComparison.OrdinalIgnoreCase) ||
                                    disk.Path.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase);
                // Trust content too: a qcow2 image renamed to disk.img with an
                // empty Format is still opened as qcow2 by the command builder.
                if ((declaredQcow2 || HasQcow2Magic(diskFull)) && File.Exists(diskFull))
                {
                    var qemuImgPath = ResolveQemuImgExecutablePath();
                    if (qemuImgPath is null)
                    {
                        // Fail closed: without inspection we cannot prove the
                        // image is standalone, and exporting a hidden overlay
                        // would ship a package that depends on a host file.
                        throw new InvalidOperationException(
                            $"Cannot export VM '{vm.Identity.Name}': qemu-img is unavailable, so disk '{disk.Name}' cannot be verified as standalone. " +
                            "Configure a QEMU runtime (Settings) and retry.");
                    }

                    var inspection = await InspectQemuImgAsync(qemuImgPath, diskFull, cancellationToken).ConfigureAwait(false);
                    if (!inspection.Succeeded)
                    {
                        throw new InvalidOperationException(
                            $"Cannot export VM '{vm.Identity.Name}': inspecting disk '{disk.Name}' with qemu-img failed. Retry or check the image.");
                    }

                    if (!string.IsNullOrWhiteSpace(inspection.BackingFile) ||
                        !string.IsNullOrWhiteSpace(inspection.DataFile))
                    {
                        throw new InvalidDataException(
                            $"Cannot export VM '{vm.Identity.Name}': disk '{disk.Name}' has an embedded backing or data file " +
                            $"('{inspection.BackingFile ?? inspection.DataFile}'). Flatten the disk (full clone / convert) before exporting.");
                    }
                }
            }
        }

        var portableCopy = JsonSerializer.Deserialize<VirtualMachine>(
            JsonSerializer.Serialize(vm, JsonOptions), JsonOptions)!;

        var seedPath = vm.Integration.UnattendedInstall.GeneratedSeedMediaPath;
        var seedFull = string.IsNullOrWhiteSpace(seedPath)
            ? null
            : Path.GetFullPath(Path.IsPathRooted(seedPath) ? seedPath : Path.Combine(vmDir, seedPath));

        // Never export generated unattended seed media containing credentials (§37, §58)
        portableCopy.Integration.UnattendedInstall.GeneratedSeedMediaPath = null;
        portableCopy.Integration.UnattendedInstall.Enabled = false;
        portableCopy.Storage.RemoveAll(d =>
            !string.IsNullOrWhiteSpace(d.Path) &&
            ((seedFull is not null && string.Equals(
                Path.GetFullPath(Path.IsPathRooted(d.Path) ? d.Path : Path.Combine(vmDir, d.Path)),
                seedFull,
                StringComparison.OrdinalIgnoreCase)) ||
             string.Equals(Path.GetFileName(d.Path), "express-seed.iso", StringComparison.OrdinalIgnoreCase)));

        // Strip host-specific absolute paths inside the VM directory into portable relative paths (§47)
        foreach (var disk in portableCopy.Storage)
        {
            if (!string.IsNullOrWhiteSpace(disk.Path) && IsUnderDirectory(vmDir, disk.Path))
            {
                disk.Path = Path.GetRelativePath(vmDir, Path.GetFullPath(disk.Path)).Replace('\\', '/');
            }
            disk.ParentBackingFilePath = null;
        }

        if (!string.IsNullOrWhiteSpace(portableCopy.Firmware.VarsFilePath) &&
            IsUnderDirectory(vmDir, portableCopy.Firmware.VarsFilePath))
        {
            portableCopy.Firmware.VarsFilePath = Path.GetRelativePath(vmDir, Path.GetFullPath(portableCopy.Firmware.VarsFilePath)).Replace('\\', '/');
        }

        portableCopy.GuestProfile.InstallerIsoPath = null;
        portableCopy.SharedServices.HostFolderPath = null;

        // Enumerate once and validate against exactly the list the writer
        // consumes: a disk stored as a reparse point would otherwise be
        // silently omitted from the package, producing an unopenable VM.
        var exportFiles = EnumerateFilesWithoutLinks(vmDir)
            .Select(Path.GetFullPath)
            .ToList();
        var exportFileSet = exportFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var disk in vm.Storage)
        {
            if (string.IsNullOrWhiteSpace(disk.Path))
            {
                continue;
            }

            var diskFull = Path.IsPathRooted(disk.Path)
                ? Path.GetFullPath(disk.Path)
                : Path.GetFullPath(Path.Combine(vmDir, disk.Path));
            if (!File.Exists(diskFull) || !IsUnderDirectory(vmDir, diskFull))
            {
                continue;
            }

            if (seedFull is not null && string.Equals(diskFull, seedFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!exportFileSet.Contains(diskFull))
            {
                throw new InvalidDataException(
                    $"Cannot export VM '{vm.Identity.Name}': disk '{disk.Name}' is stored as a link or reparse point and would be omitted from the package. " +
                    "Replace it with a regular file inside the VM directory before exporting.");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationQvmFilePath))!);
        if (File.Exists(destinationQvmFilePath))
        {
            File.Delete(destinationQvmFilePath);
        }

        using var archiveStream = new FileStream(destinationQvmFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false);

        var configEntry = zip.CreateEntry(VmDirectoryLayout.ConfigFileName, CompressionLevel.Optimal);
        await using (var entryStream = configEntry.Open())
        {
            var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(portableCopy, JsonOptions));
            await entryStream.WriteAsync(jsonBytes, cancellationToken).ConfigureAwait(false);
        }

        foreach (var file in exportFiles)
        {
            var fileName = Path.GetFileName(file);
            if (seedFull is not null && string.Equals(Path.GetFullPath(file), seedFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(fileName, "express-seed.iso", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, VmDirectoryLayout.ConfigFileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, VmDirectoryLayout.LockFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relPath = Path.GetRelativePath(vmDir, file).Replace('\\', '/');
            var relSegments = relPath.Split('/');
            if (string.Equals(relSegments[0], VmDirectoryLayout.LogsSubdir, StringComparison.OrdinalIgnoreCase) ||
                (relSegments.Length >= 2 &&
                 string.Equals(relSegments[0], VmDirectoryLayout.SecuritySubdir, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(relSegments[1], "tpm", StringComparison.OrdinalIgnoreCase)))
            {
                // Never re-export TPM state or logs (issue #29).
                continue;
            }
            var entry = zip.CreateEntry(relPath, CompressionLevel.Fastest);
            await using var destStream = entry.Open();
            await using var srcStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await srcStream.CopyToAsync(destStream, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the ZIP end-of-central-directory record and rejects archives that
    /// declare more entries than <paramref name="maxEntries"/> before any
    /// central-directory metadata is materialized. ZIP64 archives (entry count
    /// 0xFFFF sentinel) are resolved through the ZIP64 locator/record instead
    /// of falling through to <c>ZipArchive.Entries</c>.
    /// </summary>
    private static void PreValidateZipEntryCount(string archivePath, int maxEntries)
    {
        const uint eocdSignature = 0x06054b50;
        const int eocdMinSize = 22;
        const int maxCommentSize = 65535;

        using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < eocdMinSize)
        {
            return;
        }

        var tailSize = (int)Math.Min(stream.Length, eocdMinSize + maxCommentSize);
        var tail = new byte[tailSize];
        stream.Seek(-tailSize, SeekOrigin.End);
        var read = ReadUpTo(stream, tail);
        for (var i = read - eocdMinSize; i >= 0; i--)
        {
            if (BitConverter.ToUInt32(tail, i) != eocdSignature)
            {
                continue;
            }

            var declaredEntries = BitConverter.ToUInt16(tail, i + 10);
            ulong totalEntries = declaredEntries;
            if (declaredEntries == ushort.MaxValue)
            {
                var eocdAbsoluteOffset = stream.Length - read + i;
                totalEntries = ReadZip64TotalEntries(stream, eocdAbsoluteOffset)
                    ?? throw new InvalidDataException(
                        "Portable VM package has a ZIP64 end-of-central-directory sentinel but no readable ZIP64 directory record.");
            }

            if (totalEntries > (ulong)maxEntries)
            {
                throw new InvalidDataException(
                    $"Portable VM package declares {totalEntries} entries, exceeding the maximum of {maxEntries}.");
            }

            return;
        }
    }

    private static ulong? ReadZip64TotalEntries(FileStream stream, long eocdOffset)
    {
        const uint locatorSignature = 0x07064b50;
        const uint recordSignature = 0x06064b50;

        if (eocdOffset < 20)
        {
            return null;
        }

        var locator = new byte[20];
        stream.Position = eocdOffset - 20;
        if (ReadUpTo(stream, locator) != locator.Length ||
            BitConverter.ToUInt32(locator, 0) != locatorSignature)
        {
            return null;
        }

        var recordOffset = BitConverter.ToUInt64(locator, 8);
        if (recordOffset + 56 > (ulong)eocdOffset)
        {
            return null;
        }

        var record = new byte[56];
        stream.Position = (long)recordOffset;
        if (ReadUpTo(stream, record) != record.Length ||
            BitConverter.ToUInt32(record, 0) != recordSignature)
        {
            return null;
        }

        return BitConverter.ToUInt64(record, 32);
    }

    private static int ReadUpTo(Stream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        return read;
    }

    /// <summary>
    /// Yields directories that contain a vm.json, breadth-first, bounded by
    /// <paramref name="maxDepth"/> and skipping reparse points.
    /// </summary>
    private static IEnumerable<string> EnumerateVmDirectories(IReadOnlyList<string> roots, int maxDepth)
    {
        var pending = new Queue<(string Directory, int Depth)>();
        foreach (var root in roots)
        {
            pending.Enqueue((root, 0));
        }

        while (pending.Count > 0)
        {
            var (directory, depth) = pending.Dequeue();
            if (File.Exists(VmDirectoryLayout.GetConfigPath(directory)))
            {
                yield return directory;
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(directory);
            }
            catch
            {
                continue;
            }

            foreach (var child in children)
            {
                try
                {
                    if (!File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint))
                    {
                        pending.Enqueue((child, depth + 1));
                    }
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>
    /// Enumerates regular files below <paramref name="root"/> without
    /// following junctions/symlinks and without including link entries: the
    /// TPM/log export exclusion is name-based, so a link could otherwise
    /// smuggle excluded content out under a different name.
    /// </summary>
    private static IEnumerable<string> EnumerateFilesWithoutLinks(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var attrs = File.GetAttributes(entry);
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                if (attrs.HasFlag(FileAttributes.Directory))
                {
                    pending.Push(entry);
                }
                else
                {
                    yield return entry;
                }
            }
        }
    }

    public async Task<VirtualMachine> ImportPortablePackageAsync(
        string qvmFilePath,
        string targetLibraryDirectory,
        CancellationToken cancellationToken = default,
        bool allowExternalHostPathsAndRawArgs = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(qvmFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLibraryDirectory);

        if (!File.Exists(qvmFilePath))
        {
            throw new FileNotFoundException("Portable VM package (.qvm) not found.", qvmFilePath);
        }

        var importWarnings = new List<string>();
        LastImportWarnings = importWarnings;

        var tempExtractDir = Path.Combine(targetLibraryDirectory, $".import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempExtractDir);

        try
        {
            const long maxTotalExtractedBytes = 100L * 1024 * 1024 * 1024; // 100 GiB (issue #29)
            const int maxEntries = 10000;
            long totalExtractedBytes = 0;
            var entryCount = 0;

            var fullDestRoot = Path.GetFullPath(tempExtractDir + Path.DirectorySeparatorChar);
            // ZipArchive materializes the whole central directory before the
            // first iteration, so the per-loop entry cap alone does not bound
            // the allocation. Check the declared entry count from the
            // end-of-central-directory record first.
            PreValidateZipEntryCount(qvmFilePath, maxEntries);
            using (var zip = ZipFile.OpenRead(qvmFilePath))
            {
                foreach (var entry in zip.Entries)
                {
                    entryCount++;
                    if (entryCount > maxEntries)
                    {
                        throw new InvalidDataException($"Portable VM package exceeds the maximum of {maxEntries} entries.");
                    }

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }

                    // Strip any residual lock file (mirror the exporter, issue #29).
                    // Win32 strips trailing dots/spaces at create time, so
                    // "vm.lock.json. " would still land as vm.lock.json.
                    var entryLeaf = Path.GetFileName(entry.FullName.Replace('/', '\\')).TrimEnd('.', ' ');
                    if (string.Equals(entryLeaf, VmDirectoryLayout.LockFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.Equals(entryLeaf, Path.GetFileName(entry.FullName.Replace('/', '\\')), StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"Archive entry '{entry.FullName}' has a trailing dot or space in its name, which Windows would silently rename on extraction.");
                    }

                    // Protect against Zip-Slip path traversal (§56)
                    var destinationPath = Path.GetFullPath(Path.Combine(tempExtractDir, entry.FullName));
                    if (!destinationPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new SecurityException($"Unsafe archive entry path detected: {entry.FullName}");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                    await using var inStream = entry.Open();
                    await using var outStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await inStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        totalExtractedBytes += read;
                        if (totalExtractedBytes > maxTotalExtractedBytes)
                        {
                            throw new InvalidDataException("Portable VM package exceeds the maximum extracted size of 100 GiB.");
                        }

                        await outStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            var vm = await LoadAsync(tempExtractDir, cancellationToken).ConfigureAwait(false);
            ValidateImportedVmConfiguration(vm, tempExtractDir, allowExternalHostPathsAndRawArgs);
            await ValidateImageBackingChainsAsync(vm, tempExtractDir, importWarnings, cancellationToken).ConfigureAwait(false);

            vm.Identity.Id = Guid.NewGuid().ToString("D");
            vm.Metadata.CreatedAtUtc = DateTimeOffset.UtcNow;
            vm.Metadata.UpdatedAtUtc = DateTimeOffset.UtcNow;

            var finalFolderName = SanitizeFolderName(vm.Identity.Name, vm.Identity.Id);
            var finalDir = Path.Combine(targetLibraryDirectory, finalFolderName);
            if (Directory.Exists(finalDir))
            {
                finalDir = Path.Combine(targetLibraryDirectory, $"{finalFolderName}-{GetShortIdPrefix(vm.Identity.Id)}");
            }

            MoveDirectorySafe(tempExtractDir, finalDir);
            RetargetDirectoryPaths(vm, tempExtractDir, finalDir);
            await SaveAsync(vm, finalDir, cancellationToken).ConfigureAwait(false);
            return vm;
        }
        catch
        {
            if (Directory.Exists(tempExtractDir))
            {
                try { Directory.Delete(tempExtractDir, recursive: true); } catch { }
            }
            throw;
        }
    }

    // Core has no reference to the Qemu project, so qemu-img inspection/rebase
    // here mirrors QemuImgClient's process patterns (ArgumentList, redirected
    // streams, exit-code checks) against a qemu-img located from the managed
    // runtime / Program Files candidates (issue #8 decision: Core cannot
    // reference WinQemu.Qemu; when no qemu-img is found, import is allowed
    // with a recorded warning instead of a hard block).
    private string? ResolveQemuImgExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(QemuImgPathOverride) && File.Exists(QemuImgPathOverride))
        {
            // The app's selected runtime is authoritative (a custom install
            // may be the only qemu-img on the machine).
            return QemuImgPathOverride;
        }

        var candidates = new List<string>
        {
            Path.Combine(AppSettings.GetDefaultManagedQemuDirectory(), "qemu-img.exe"),
            Path.Combine(AppContext.BaseDirectory, "Runtime", "qemu", "qemu-img.exe"),
            @"C:\Program Files\qemu\qemu-img.exe",
            @"C:\Program Files (x86)\qemu\qemu-img.exe",
            @"C:\msys64\ucrt64\bin\qemu-img.exe",
            @"C:\msys64\mingw64\bin\qemu-img.exe"
        };

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            candidates.Add(Path.Combine(userProfile, "scoop", "apps", "qemu", "current", "qemu-img.exe"));
        }

        // Deliberately no PATH search: a PATH-resolved qemu-img would be a
        // same-user hijack vector (audit #31). Explicit absolute install
        // locations only, matching QemuRuntimeLocator's candidate policy.

        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<string> RunQemuImgAsync(string qemuImgPath, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = qemuImgPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start qemu-img process.");

        // Deadline for the whole helper: a stalled qemu-img must not block the
        // UI forever (callers currently pass no cancellation token).
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stderr = await stderrTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"qemu-img exited with code {proc.ExitCode}: {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}");
            }

            return stdout;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("qemu-img operation timed out after 10 minutes.");
        }
        finally
        {
            // Cancelling the wait does not terminate the child; kill and reap it
            // before callers start cleanup or reverse rebases.
            try
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    using var killWaitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await proc.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }

            try { await stdoutTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
    }

    private sealed record QemuImgInspection(bool Succeeded, string? BackingFile, string? DataFile, string? Format);

    private static async Task<QemuImgInspection> InspectQemuImgAsync(
        string qemuImgPath,
        string imagePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var output = await RunQemuImgAsync(
                qemuImgPath,
                ["info", "--output=json", Path.GetFullPath(imagePath)],
                cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(output) is not JsonObject obj)
            {
                return new QemuImgInspection(false, null, null, null);
            }

            static string? ReadString(JsonObject source, string name) =>
                source[name] is JsonValue node && node.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
                    ? text
                    : null;

            // qemu-img 11.x reports qcow2 data-file metadata under
            // "format-specific": { "data": { "data-file": ... } }; older
            // versions may still expose a top-level property.
            var formatSpecificData = (obj["format-specific"] as JsonObject)?["data"] as JsonObject;

            return new QemuImgInspection(
                Succeeded: true,
                BackingFile: ReadString(obj, "backing-filename"),
                DataFile: ReadString(obj, "data-file") ??
                          (formatSpecificData is null ? null : ReadString(formatSpecificData, "data-file")),
                Format: ReadString(obj, "format"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new QemuImgInspection(false, null, null, null);
        }
    }

    private static async Task<string?> TryGetQemuImgImageFormatAsync(
        string qemuImgPath,
        string imagePath,
        CancellationToken cancellationToken)
    {
        var inspection = await InspectQemuImgAsync(qemuImgPath, imagePath, cancellationToken).ConfigureAwait(false);
        return inspection.Format;
    }

    private async Task RebaseOverlayAsync(
        string overlayPath,
        string newBackingPath,
        string? verifiedBackingFormat,
        CancellationToken cancellationToken)
    {
        var qemuImgPath = ResolveQemuImgExecutablePath()
            ?? throw new InvalidOperationException("qemu-img executable not found; cannot rebase linked-clone overlay.");

        // Preserve the real backing format: a raw base recorded as qcow2 in the
        // overlay header becomes unopenable. The format captured before the
        // move is authoritative in both directions; probing the new location
        // fails during rollback because the directory has not moved back yet.
        var backingFormat = verifiedBackingFormat;
        if (string.IsNullOrWhiteSpace(backingFormat))
        {
            backingFormat = await TryGetQemuImgImageFormatAsync(qemuImgPath, newBackingPath, cancellationToken)
                .ConfigureAwait(false) ?? "qcow2";
        }

        await RunQemuImgAsync(
            qemuImgPath,
            ["rebase", "-u", "-b", Path.GetFullPath(newBackingPath), "-F", backingFormat, Path.GetFullPath(overlayPath)],
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ValidateImageBackingChainsAsync(
        VirtualMachine vm,
        string extractDir,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var extractFull = Path.GetFullPath(extractDir);
        var qemuImgPath = ResolveQemuImgExecutablePath();

        foreach (var disk in vm.Storage)
        {
            if (string.Equals(disk.Media, "cdrom", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(disk.Path))
            {
                continue;
            }

            var diskFull = Path.IsPathRooted(disk.Path)
                ? Path.GetFullPath(disk.Path)
                : Path.GetFullPath(Path.Combine(extractFull, disk.Path));
            if (!File.Exists(diskFull))
            {
                continue;
            }

            // Trust content, not the declared format or extension: a qcow2
            // image renamed to disk.img with Format="" is opened as qcow2 by
            // the builder (empty format defaults to qcow2).
            if (!HasQcow2Magic(diskFull))
            {
                continue;
            }

            if (qemuImgPath is null)
            {
                // Fail closed: an uninspectable qcow2 could hide a backing
                // reference to any host file.
                throw new InvalidDataException(
                    $"Imported package contains the qcow2 image '{diskFull}' but qemu-img is not available to verify its backing chain. " +
                    "Install QEMU (Settings > Install QEMU) and retry the import.");
            }

            // Walk the whole chain, not just the first level. Every image in
            // the chain must be inspected and terminate in an image with no
            // backing file; depth exhaustion and cycles are rejected.
            const int maxChainDepth = 16;
            var current = diskFull;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
            var terminated = false;
            for (var depth = 0; ; depth++)
            {
                if (depth >= maxChainDepth)
                {
                    throw new InvalidDataException(
                        $"Imported qcow2 disk '{diskFull}' has a backing chain deeper than {maxChainDepth} images; refusing to import an unverified chain.");
                }

                var inspection = await InspectQemuImgAsync(qemuImgPath, current, cancellationToken).ConfigureAwait(false);
                if (!inspection.Succeeded)
                {
                    // A failed inspection is not "standalone": fail closed.
                    throw new InvalidDataException(
                        $"Imported qcow2 image '{current}' could not be inspected with qemu-img; refusing to import an unverified image.");
                }

                // An external data file is opened by QEMU during normal use but
                // not by qemu-img info -- treat it like an external backing file.
                if (!string.IsNullOrWhiteSpace(inspection.DataFile))
                {
                    var resolvedDataFile = Path.IsPathRooted(inspection.DataFile)
                        ? Path.GetFullPath(inspection.DataFile)
                        : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current)!, inspection.DataFile));
                    if (!IsUnderDirectory(extractFull, resolvedDataFile))
                    {
                        throw new InvalidDataException(
                            $"Imported qcow2 disk '{diskFull}' has an external data file outside the package: '{resolvedDataFile}'. " +
                            "Refusing to import an image that references a host file.");
                    }
                }

                if (string.IsNullOrWhiteSpace(inspection.BackingFile))
                {
                    terminated = true;
                    break;
                }

                var resolved = Path.IsPathRooted(inspection.BackingFile)
                    ? Path.GetFullPath(inspection.BackingFile)
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current)!, inspection.BackingFile));
                if (!IsUnderDirectory(extractFull, resolved))
                {
                    throw new InvalidDataException(
                        $"Imported qcow2 disk '{diskFull}' has an embedded backing file outside the package: '{resolved}'. " +
                        "Refusing to import a linked overlay that references a host file.");
                }

                if (!File.Exists(resolved))
                {
                    throw new InvalidDataException(
                        $"Imported qcow2 disk '{diskFull}' references backing file '{resolved}' that is missing from the package.");
                }

                if (!visited.Add(resolved))
                {
                    throw new InvalidDataException(
                        $"Imported qcow2 disk '{diskFull}' has a cyclic backing chain at '{resolved}'.");
                }

                current = resolved;
            }

            if (!terminated)
            {
                throw new InvalidDataException(
                    $"Imported qcow2 disk '{diskFull}' has an unterminated backing chain.");
            }
        }
    }

    public static bool HasQcow2Magic(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> magic = stackalloc byte[4];
            if (stream.Read(magic) != 4)
            {
                return false;
            }

            return magic[0] == (byte)'Q' && magic[1] == (byte)'F' &&
                   magic[2] == (byte)'I' && magic[3] == 0xfb;
        }
        catch
        {
            return false;
        }
    }

    private static string GetShortIdPrefix(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "00000000";
        }

        var trimmed = id.Trim();
        return trimmed.Length <= 8 ? trimmed : trimmed[..8];
    }

    private static void MoveDirectorySafe(string sourceDir, string destinationDir)
    {
        var fullSrc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDir));
        var fullDst = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDir));

        if (string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase) ||
            fullDst.StartsWith(fullSrc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cannot move directory '{fullSrc}' into itself or its subdirectory '{fullDst}'.");
        }

        if (Directory.Exists(fullDst) || File.Exists(fullDst))
        {
            throw new IOException($"Destination path '{fullDst}' already exists.");
        }

        if (string.Equals(Path.GetPathRoot(fullSrc), Path.GetPathRoot(fullDst), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.Move(fullSrc, fullDst);
                return;
            }
            catch (IOException) when (!Directory.Exists(fullDst) && !File.Exists(fullDst))
            {
                // Fall back to copy + delete (e.g. reparse points / mount junctions across volumes).
            }
        }

        CopyDirectoryRecursive(fullSrc, fullDst);
        Directory.Delete(fullSrc, recursive: true);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        var createdDestination = !Directory.Exists(destinationDir);
        Directory.CreateDirectory(destinationDir);
        try
        {
            foreach (var file in Directory.EnumerateFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: false);
            }

            foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
            {
                CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
            }
        }
        catch
        {
            if (createdDestination)
            {
                try
                {
                    if (Directory.Exists(destinationDir))
                    {
                        Directory.Delete(destinationDir, recursive: true);
                    }
                }
                catch
                {
                }
            }
            throw;
        }
    }

    public static string SanitizeFolderName(string vmName, string fallbackId)
    {
        if (string.IsNullOrWhiteSpace(vmName))
        {
            return $"VM-{GetShortIdPrefix(fallbackId)}";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(vmName.Length);
        foreach (var ch in vmName.Trim())
        {
            if (Array.IndexOf(invalidChars, ch) >= 0 || ch is '.' or '/' or '\\')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var result = sb.ToString().Trim('_', ' ');
        if (string.IsNullOrWhiteSpace(result) ||
            IsReservedWindowsDeviceName(result))
        {
            return $"VM-{fallbackId[..Math.Min(8, fallbackId.Length)]}";
        }

        return result.Length > 64 ? result[..64] : result;
    }

    private static bool IsReservedWindowsDeviceName(string name)
    {
        string[] reserved =
        [
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        ];
        return reserved.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsUnderDirectory(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var normalizedPath = Path.GetFullPath(path);
        return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string? RetargetPathIfUnderDirectory(string? path, string oldDir, string newDir)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsUnderDirectory(oldDir, path))
        {
            return path;
        }

        var relative = Path.GetRelativePath(Path.GetFullPath(oldDir), Path.GetFullPath(path));
        return Path.GetFullPath(Path.Combine(newDir, relative));
    }

    private static void RetargetDirectoryPaths(VirtualMachine vm, string oldDir, string newDir)
    {
        foreach (var disk in vm.Storage)
        {
            disk.Path = RetargetPathIfUnderDirectory(disk.Path, oldDir, newDir) ?? string.Empty;
            disk.ParentBackingFilePath = RetargetPathIfUnderDirectory(disk.ParentBackingFilePath, oldDir, newDir);
        }

        vm.Firmware.VarsFilePath = RetargetPathIfUnderDirectory(vm.Firmware.VarsFilePath, oldDir, newDir);
        vm.Firmware.CustomCodePath = RetargetPathIfUnderDirectory(vm.Firmware.CustomCodePath, oldDir, newDir);
        vm.Firmware.CustomVarsTemplatePath = RetargetPathIfUnderDirectory(vm.Firmware.CustomVarsTemplatePath, oldDir, newDir);
        vm.Metadata.LastScreenshotPath = RetargetPathIfUnderDirectory(vm.Metadata.LastScreenshotPath, oldDir, newDir);
        vm.Integration.UnattendedInstall.GeneratedSeedMediaPath =
            RetargetPathIfUnderDirectory(vm.Integration.UnattendedInstall.GeneratedSeedMediaPath, oldDir, newDir);
        vm.Boot.DirectKernelPath = RetargetPathIfUnderDirectory(vm.Boot.DirectKernelPath, oldDir, newDir);
        vm.Boot.InitrdPath = RetargetPathIfUnderDirectory(vm.Boot.InitrdPath, oldDir, newDir);
        vm.DirectoryPath = Path.GetFullPath(newDir);
    }

    private static void ValidateImportedVmConfiguration(
        VirtualMachine vm,
        string extractDir,
        bool allowExternalHostPathsAndRawArgs)
    {
        if (!allowExternalHostPathsAndRawArgs)
        {
            foreach (var disk in vm.Storage)
            {
                if (!string.IsNullOrWhiteSpace(disk.Path) && !IsUnderDirectory(extractDir, disk.Path))
                {
                    throw new SecurityException($"Imported VM configuration references an external disk path '{disk.Path}' without explicit user approval (§58).");
                }

                if (!string.IsNullOrWhiteSpace(disk.ParentBackingFilePath) && !IsUnderDirectory(extractDir, disk.ParentBackingFilePath))
                {
                    throw new SecurityException($"Imported VM configuration references an external backing disk path '{disk.ParentBackingFilePath}' without explicit user approval (§58).");
                }
            }

            string?[] sensitivePaths =
            [
                vm.Firmware.VarsFilePath,
                vm.Firmware.CustomCodePath,
                vm.Firmware.CustomVarsTemplatePath,
                vm.Boot.DirectKernelPath,
                vm.Boot.InitrdPath,
                vm.Integration.UnattendedInstall.GeneratedSeedMediaPath
            ];

            foreach (var p in sensitivePaths)
            {
                if (!string.IsNullOrWhiteSpace(p) && !IsUnderDirectory(extractDir, p))
                {
                    throw new SecurityException($"Imported VM configuration references an external host path '{p}' without explicit user approval (§58).");
                }
            }

            if (vm.AdvancedQemuArgs.Count > 0)
            {
                throw new SecurityException(
                    $"Imported VM configuration contains raw QEMU arguments ({string.Join(" ", vm.AdvancedQemuArgs)}) which require explicit user approval before import (§58).");
            }
        }

        // Strip any residual host-specific optional references outside the package directory
        if (!string.IsNullOrWhiteSpace(vm.GuestProfile.InstallerIsoPath) && !IsUnderDirectory(extractDir, vm.GuestProfile.InstallerIsoPath))
        {
            vm.GuestProfile.InstallerIsoPath = null;
        }
        if (!string.IsNullOrWhiteSpace(vm.Integration.VirtioWinDriverIsoPath) && !IsUnderDirectory(extractDir, vm.Integration.VirtioWinDriverIsoPath))
        {
            vm.Integration.VirtioWinDriverIsoPath = null;
        }
        if (!string.IsNullOrWhiteSpace(vm.SharedServices.HostFolderPath) && !IsUnderDirectory(extractDir, vm.SharedServices.HostFolderPath))
        {
            vm.SharedServices.HostFolderPath = null;
        }
        if (!string.IsNullOrWhiteSpace(vm.Metadata.LastScreenshotPath) && !IsUnderDirectory(extractDir, vm.Metadata.LastScreenshotPath))
        {
            vm.Metadata.LastScreenshotPath = null;
        }
    }

    private static void RebaseRelativePaths(VirtualMachine vm, string vmDir)
    {
        foreach (var disk in vm.Storage)
        {
            if (!string.IsNullOrWhiteSpace(disk.Path) && !Path.IsPathRooted(disk.Path))
            {
                var resolved = Path.GetFullPath(Path.Combine(vmDir, disk.Path));
                if (!IsUnderDirectory(vmDir, resolved))
                {
                    throw new SecurityException($"Relative disk path '{disk.Path}' escapes the VM directory (§58).");
                }
                disk.Path = resolved;
            }
            else if (!string.IsNullOrWhiteSpace(disk.Path) && !File.Exists(disk.Path))
            {
                var candidateInDisks = Path.Combine(vmDir, VmDirectoryLayout.DisksSubdir, Path.GetFileName(disk.Path));
                if (File.Exists(candidateInDisks))
                {
                    disk.Path = candidateInDisks;
                }
            }
        }

        // Resolve every other stored path type against the VM directory too;
        // otherwise relative values silently resolve against the process CWD
        // later (e.g. seed media, kernel/initrd, custom firmware files).
        string? ResolveRelative(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(vmDir, path));
        }

        foreach (var disk in vm.Storage)
        {
            disk.ParentBackingFilePath = ResolveRelative(disk.ParentBackingFilePath);
        }

        vm.Boot.DirectKernelPath = ResolveRelative(vm.Boot.DirectKernelPath);
        vm.Boot.InitrdPath = ResolveRelative(vm.Boot.InitrdPath);
        vm.Firmware.CustomCodePath = ResolveRelative(vm.Firmware.CustomCodePath);
        vm.Firmware.CustomVarsTemplatePath = ResolveRelative(vm.Firmware.CustomVarsTemplatePath);
        if (vm.Integration?.UnattendedInstall is { } unattended)
        {
            unattended.GeneratedSeedMediaPath = ResolveRelative(unattended.GeneratedSeedMediaPath);
        }

        if (!string.IsNullOrWhiteSpace(vm.Firmware.VarsFilePath) && !Path.IsPathRooted(vm.Firmware.VarsFilePath))
        {
            var resolvedVars = Path.GetFullPath(Path.Combine(vmDir, vm.Firmware.VarsFilePath));
            if (!IsUnderDirectory(vmDir, resolvedVars))
            {
                throw new SecurityException($"Relative firmware vars path '{vm.Firmware.VarsFilePath}' escapes the VM directory (§58).");
            }
            vm.Firmware.VarsFilePath = resolvedVars;
        }
        else if (!string.IsNullOrWhiteSpace(vm.Firmware.VarsFilePath) && !File.Exists(vm.Firmware.VarsFilePath))
        {
            var candidateVars = VmDirectoryLayout.GetDefaultVarsPath(vmDir);
            if (File.Exists(candidateVars))
            {
                vm.Firmware.VarsFilePath = candidateVars;
            }
        }
    }
}

public static class SchemaMigrator
{
    public static string MigrateJsonIfNeeded(string rawJson) =>
        MigrateJsonIfNeeded(rawJson, sourceDirectory: null);

    public static string MigrateJsonIfNeeded(string rawJson, string? sourceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);

        var node = JsonNode.Parse(rawJson) as JsonObject
            ?? throw new InvalidDataException("VM configuration root must be a JSON object.");

        var version = TryGetInt32(node["schemaVersion"]) ?? 0;
        if (version >= VirtualMachine.CurrentSchemaVersion)
        {
            return rawJson;
        }

        // Migrate v0 / v1 -> v2 (§11)
        if (version < 1)
        {
            // v0 legacy flat fields support: name, ramMb, cpus, arch
            if (node["identity"] is null)
            {
                var legacyName = TryGetString(node["name"]) ?? "Migrated VM";
                var legacyId = TryGetString(node["id"]) ?? DeriveStableId(sourceDirectory, rawJson);
                node["identity"] = new JsonObject
                {
                    ["id"] = legacyId,
                    ["name"] = legacyName,
                    ["description"] = "Migrated from schema v0"
                };
            }

            if (node["memory"] is null && TryGetInt32(node["ramMb"]) is int ramMb)
            {
                node["memory"] = new JsonObject
                {
                    ["memoryMiB"] = ramMb,
                    ["enableBallooning"] = true
                };
            }

            if (node["cpu"] is null && TryGetInt32(node["cpus"]) is int cpus)
            {
                node["cpu"] = new JsonObject
                {
                    ["vcpuCount"] = cpus,
                    ["sockets"] = 1,
                    ["cores"] = cpus,
                    ["threads"] = 1,
                    ["cpuModel"] = "max"
                };
            }

            version = 1;
        }

        if (version == 1)
        {
            // Ensure v2 developer, security, and integration sections exist
            node["developer"] ??= new JsonObject
            {
                ["enableDeveloperMode"] = false,
                ["enableSerialConsole"] = true,
                ["enableQmpInspector"] = true
            };
            node["security"] ??= new JsonObject
            {
                ["enableTpm2"] = false,
                ["tpmDeviceModel"] = "tpm-crb",
                ["enableSecureBoot"] = false
            };
            node["schemaVersion"] = VirtualMachine.CurrentSchemaVersion;
        }

        return node.ToJsonString(VmConfigurationStore.JsonOptions);
    }

    private static int? TryGetInt32(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<int>(out var intValue))
        {
            return intValue;
        }

        if (value.TryGetValue<long>(out var longValue))
        {
            // Reject out-of-range legacy numbers instead of silently wrapping
            // (e.g. 4294967297 would otherwise become 1 vCPU).
            return longValue is >= int.MinValue and <= int.MaxValue ? (int)longValue : null;
        }

        if (value.TryGetValue<string>(out var stringValue) &&
            int.TryParse(stringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? TryGetString(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return null;
    }

    private static string DeriveStableId(string? sourceDirectory, string rawJson)
    {
        // Stable identity for v0 configs without an id: derive from the VM
        // directory full path so repeated loads keep the same Guid (issue
        // #34). Without a directory the raw JSON is the deterministic seed.
        var seed = !string.IsNullOrWhiteSpace(sourceDirectory)
            ? Path.GetFullPath(sourceDirectory)
            : rawJson.Trim();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }
}
