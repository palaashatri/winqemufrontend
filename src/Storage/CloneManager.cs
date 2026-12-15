using System.Text.Json;
using WinQemu.Core.Configuration;
using WinQemu.Core.Lifecycle;
using WinQemu.Core.Models;
using WinQemu.Qemu.QemuImg;
using WinQemu.Qemu.Runtime;

namespace WinQemu.Storage;

public enum VmCloneKind
{
    FullClone,
    LinkedClone
}

/// <summary>
/// Implements full and linked VM cloning, cloning from a specific snapshot, and
/// explicit backing-file dependency graph protection so parent disks with dependent
/// linked clones can never be accidentally deleted or modified in-place (§44, §45).
/// </summary>
public sealed class CloneManager
{
    private readonly VmConfigurationStore _configStore;

    public CloneManager(VmConfigurationStore configStore)
    {
        _configStore = configStore;
    }

    public async Task<VirtualMachine> CloneVmAsync(
        VirtualMachine sourceVm,
        string cloneName,
        VmCloneKind cloneKind,
        string targetLibraryDirectory,
        QemuImgClient qemuImg,
        string? fromSnapshotTag = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceVm);
        ArgumentException.ThrowIfNullOrWhiteSpace(cloneName);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLibraryDirectory);
        ArgumentNullException.ThrowIfNull(qemuImg);

        if (!string.IsNullOrWhiteSpace(sourceVm.DirectoryPath))
        {
            var activeLock = await VmLockManager.TryReadActiveLockAsync(sourceVm.DirectoryPath, cancellationToken).ConfigureAwait(false);
            if (activeLock is not null)
            {
                throw new InvalidOperationException(
                    $"Cannot clone '{sourceVm.Identity.Name}' while it is running (PID {activeLock.ProcessId}). Shut down or stop the source VM before cloning its disks (section 45).");
            }
        }

        // Deep copy configuration via JSON round-trip
        var clonedVm = JsonSerializer.Deserialize<VirtualMachine>(
            JsonSerializer.Serialize(sourceVm, VmConfigurationStore.JsonOptions),
            VmConfigurationStore.JsonOptions)!;

        clonedVm.Identity.Id = Guid.NewGuid().ToString("D");
        clonedVm.Identity.Name = cloneName.Trim();
        clonedVm.Metadata.CreatedAtUtc = DateTimeOffset.UtcNow;
        clonedVm.Metadata.UpdatedAtUtc = DateTimeOffset.UtcNow;
        clonedVm.Metadata.LastStartedAtUtc = null;
        clonedVm.Metadata.ClonedFromVmId = sourceVm.Identity.Id;
        clonedVm.Metadata.ClonedFromSnapshotName = fromSnapshotTag;

        var folderName = VmConfigurationStore.SanitizeFolderName(clonedVm.Identity.Name, clonedVm.Identity.Id);
        var cloneDir = ReserveCloneDirectory(targetLibraryDirectory, folderName, clonedVm.Identity.Id);

        try
        {
        VmDirectoryLayout.EnsureStructure(cloneDir);
        clonedVm.DirectoryPath = cloneDir;

        // Regenerate MAC addresses on all network adapters so clones do not collide
        foreach (var nic in clonedVm.Network)
        {
            nic.Id = Guid.NewGuid().ToString("N")[..8];
            nic.MacAddress = VmNetworkAdapter.GenerateRandomMacAddress();
        }

        // Copy per-VM UEFI NVRAM vars file so VMs never share a mutable vars store (§22)
        if (!string.IsNullOrWhiteSpace(sourceVm.Firmware.VarsFilePath) && File.Exists(sourceVm.Firmware.VarsFilePath))
        {
            var destVars = VmDirectoryLayout.GetDefaultVarsPath(cloneDir);
            File.Copy(sourceVm.Firmware.VarsFilePath, destVars, overwrite: true);
            clonedVm.Firmware.VarsFilePath = destVars;
        }
        else if (clonedVm.Firmware.FirmwareType == VmFirmwareType.Uefi)
        {
            clonedVm.Firmware.VarsFilePath = VmDirectoryLayout.GetDefaultVarsPath(cloneDir);
        }

        // Clone storage disks
        for (var i = 0; i < clonedVm.Storage.Count; i++)
        {
            var srcDisk = sourceVm.Storage[i];
            var dstDisk = clonedVm.Storage[i];

            if (!string.Equals(srcDisk.Media, "disk", StringComparison.OrdinalIgnoreCase))
            {
                // CD-ROM media may legitimately be shared by reference.
                continue;
            }

            if (string.IsNullOrWhiteSpace(srcDisk.Path) || !File.Exists(srcDisk.Path))
            {
                throw new InvalidOperationException(
                    $"Cannot clone '{sourceVm.Identity.Name}': source disk '{srcDisk.Name}' file is missing" +
                    $"{(string.IsNullOrWhiteSpace(srcDisk.Path) ? "." : $": '{srcDisk.Path}'.")} " +
                    "Refusing to alias the source disk path into the clone.");
            }

            var dstDiskFileName = Path.GetFileName(srcDisk.Path);
            var dstDiskPath = Path.Combine(cloneDir, VmDirectoryLayout.DisksSubdir, dstDiskFileName);

            if (cloneKind == VmCloneKind.LinkedClone && string.IsNullOrWhiteSpace(fromSnapshotTag))
            {
                // Create qcow2 overlay backed by source disk (section 45)
                dstDiskPath = Path.ChangeExtension(dstDiskPath, ".qcow2");
                await qemuImg.CreateDiskAsync(
                    filePath: dstDiskPath,
                    sizeBytes: 0,
                    format: "qcow2",
                    backingFilePath: Path.GetFullPath(srcDisk.Path),
                    backingFormat: srcDisk.Format,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                dstDisk.Path = dstDiskPath;
                dstDisk.Format = "qcow2";
                dstDisk.ParentBackingFilePath = Path.GetFullPath(srcDisk.Path);
            }
            else
            {
                // Independent full clone via qemu-img convert (section 45)
                dstDiskPath = Path.ChangeExtension(dstDiskPath, ".qcow2");
                await qemuImg.ConvertAsync(
                    sourcePath: srcDisk.Path,
                    destinationPath: dstDiskPath,
                    destinationFormat: "qcow2",
                    compress: false,
                    cancellationToken: cancellationToken,
                    snapshotTag: fromSnapshotTag).ConfigureAwait(false);

                dstDisk.Path = dstDiskPath;
                dstDisk.Format = "qcow2";
                dstDisk.ParentBackingFilePath = null;
            }
        }

        // Never persist a clone whose disk-media paths alias the source (issue #12).
        var cloneDirFull = Path.GetFullPath(cloneDir);
        foreach (var disk in clonedVm.Storage.Where(d =>
                     string.Equals(d.Media, "disk", StringComparison.OrdinalIgnoreCase)))
        {
            if (string.IsNullOrWhiteSpace(disk.Path) ||
                !VmConfigurationStore.IsUnderDirectory(cloneDirFull, disk.Path))
            {
                throw new InvalidOperationException(
                    $"Cannot clone '{sourceVm.Identity.Name}': cloned disk '{disk.Name}' path '{disk.Path}' " +
                    $"is outside the clone directory '{cloneDirFull}'.");
            }
        }

        await _configStore.SaveAsync(clonedVm, cloneDir, cancellationToken).ConfigureAwait(false);
        // vm.json now identifies the directory's owner, so the reservation is
        // no longer needed.
        try { File.Delete(Path.Combine(cloneDir, ".clone-reservation")); } catch { }
        return clonedVm;
        }
        catch
        {
            if (Directory.Exists(cloneDir))
            {
                try { Directory.Delete(cloneDir, recursive: true); } catch { }
            }
            throw;
        }
    }

    /// <summary>
    /// Creates and reserves a clone directory. The reservation file is created
    /// with <see cref="FileMode.CreateNew"/>, so two concurrent clones that
    /// picked the same name cannot both write into it (the loser retries with a
    /// suffixed name). An existing directory is never reused: it may belong to
    /// another VM.
    /// </summary>
    private static string ReserveCloneDirectory(string libraryDirectory, string folderName, string cloneId)
    {
        Directory.CreateDirectory(libraryDirectory);
        var shortId = cloneId.Length >= 8 ? cloneId[..8] : cloneId;
        for (var suffix = 0; suffix < 100; suffix++)
        {
            var candidate = suffix switch
            {
                0 => Path.Combine(libraryDirectory, folderName),
                1 => Path.Combine(libraryDirectory, $"{folderName}-{shortId}"),
                _ => Path.Combine(libraryDirectory, $"{folderName}-{shortId}-{suffix}")
            };

            if (Directory.Exists(candidate))
            {
                continue;
            }

            Directory.CreateDirectory(candidate);
            try
            {
                using var reservation = new FileStream(
                    Path.Combine(candidate, ".clone-reservation"),
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None);
                return candidate;
            }
            catch (IOException)
            {
                // Another clone reserved this name first; try the next suffix.
            }
        }

        throw new IOException(
            $"Could not reserve a clone directory for '{folderName}' under '{libraryDirectory}'.");
    }

    // Field-only check kept for compatibility. The async overloads below are
    // authoritative: they also union in the backing file recorded inside each
    // qcow2 image (issue #11), which the JSON field alone can miss.
    public static void EnsureNoDependentLinkedClones(
        VirtualMachine targetVm,
        IReadOnlyList<VirtualMachine>? allVms,
        string operationName)
    {
        if (allVms is null || allVms.Count == 0)
        {
            return;
        }

        var dependents = GetDependentLinkedCloneNames(targetVm, allVms);
        if (dependents.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cannot {operationName} '{targetVm.Identity.Name}' because linked clone(s) depend on its base disk: {string.Join(", ", dependents)} (section 45).");
        }
    }

    public static async Task EnsureNoDependentLinkedClonesAsync(
        VirtualMachine targetVm,
        IReadOnlyList<VirtualMachine>? allVms,
        string operationName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetVm);

        // Locate qemu-img through the runtime candidate directories; when no
        // runtime is present the check degrades to the config-field test.
        QemuImgClient? qemuImg = null;
        foreach (var dir in QemuRuntimeLocator.GetCandidateDirectories())
        {
            var imgPath = Path.Combine(dir, "qemu-img.exe");
            if (File.Exists(imgPath))
            {
                qemuImg = new QemuImgClient(imgPath);
                break;
            }
        }

        await EnsureNoDependentLinkedClonesAsync(targetVm, allVms, operationName, qemuImg, cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task EnsureNoDependentLinkedClonesAsync(
        VirtualMachine targetVm,
        IReadOnlyList<VirtualMachine>? allVms,
        string operationName,
        QemuImgClient? qemuImg,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetVm);
        if (allVms is null || allVms.Count == 0)
        {
            return;
        }

        var targetDiskPaths = targetVm.Storage
            .Where(d => string.Equals(d.Media, "disk", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(d.Path))
            .Select(d => ResolveDiskPath(d.Path, targetVm.DirectoryPath)!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (targetDiskPaths.Count == 0)
        {
            return;
        }

        var dependents = new List<string>();
        foreach (var otherVm in allVms)
        {
            if (string.Equals(otherVm.Identity.Id, targetVm.Identity.Id, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(otherVm.Identity.Id))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(otherVm.DirectoryPath) &&
                !string.IsNullOrWhiteSpace(targetVm.DirectoryPath) &&
                string.Equals(Path.GetFullPath(otherVm.DirectoryPath), Path.GetFullPath(targetVm.DirectoryPath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isDependent = false;
            foreach (var disk in otherVm.Storage)
            {
                var fieldBacking = ResolveDiskPath(disk.ParentBackingFilePath, otherVm.DirectoryPath);
                if (fieldBacking is not null && targetDiskPaths.Contains(fieldBacking))
                {
                    isDependent = true;
                    break;
                }

                var diskPath = ResolveDiskPath(disk.Path, otherVm.DirectoryPath);
                if (string.Equals(disk.Media, "disk", StringComparison.OrdinalIgnoreCase) &&
                    diskPath is not null &&
                    File.Exists(diskPath))
                {
                    if (qemuImg is null)
                    {
                        // Fail closed: a qcow2 image can hide a backing file that
                        // the config field does not record. Without qemu-img the
                        // dependency cannot be ruled out.
                        if (VmConfigurationStore.HasQcow2Magic(diskPath))
                        {
                            throw new InvalidOperationException(
                                $"Cannot {operationName} '{targetVm.Identity.Name}': qemu-img is unavailable, so the backing chain of '{disk.Name}' in '{otherVm.Identity.Name}' cannot be verified. Configure a QEMU runtime (Settings) and retry.");
                        }
                    }
                    else
                    {
                        string? backing;
                        try
                        {
                            backing = await qemuImg.GetBackingFileAsync(diskPath, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException(
                                $"Cannot {operationName} '{targetVm.Identity.Name}': the backing chain of '{disk.Name}' in '{otherVm.Identity.Name}' could not be inspected. Verify the image with qemu-img and retry.", ex);
                        }

                        if (!string.IsNullOrWhiteSpace(backing) &&
                            targetDiskPaths.Contains(Path.GetFullPath(backing)))
                        {
                            isDependent = true;
                            break;
                        }
                    }
                }
            }

            if (isDependent)
            {
                dependents.Add(otherVm.Identity.Name);
            }
        }

        if (dependents.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cannot {operationName} '{targetVm.Identity.Name}' because linked clone(s) depend on its base disk: {string.Join(", ", dependents)} (section 45).");
        }
    }

    /// <summary>
    /// Resolves a disk-related path against the owning VM's directory (not the
    /// process working directory): imported configs may store relative paths.
    /// </summary>
    public static string? ResolveDiskPath(string? path, string? vmDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (Path.IsPathRooted(path))
        {
            return Path.GetFullPath(path);
        }

        var baseDirectory = !string.IsNullOrWhiteSpace(vmDirectory) ? vmDirectory : Environment.CurrentDirectory;
        return Path.GetFullPath(Path.Combine(baseDirectory, path));
    }

    public static IReadOnlyList<DiskDependencyNode> BuildDependencyGraph(IReadOnlyList<VirtualMachine> allVms)
    {
        var nodesByPath = new Dictionary<string, DiskDependencyNode>(StringComparer.OrdinalIgnoreCase);

        foreach (var vm in allVms)
        {
            foreach (var disk in vm.Storage.Where(d => d.Media == "disk" && !string.IsNullOrWhiteSpace(d.Path)))
            {
                var fullPath = ResolveDiskPath(disk.Path, vm.DirectoryPath)!;
                var parentPath = ResolveDiskPath(disk.ParentBackingFilePath, vm.DirectoryPath);

                nodesByPath[fullPath] = new DiskDependencyNode
                {
                    VmId = vm.Identity.Id,
                    VmName = vm.Identity.Name,
                    DiskPath = fullPath,
                    ParentDiskPath = parentPath
                };
            }
        }

        foreach (var node in nodesByPath.Values)
        {
            if (!string.IsNullOrWhiteSpace(node.ParentDiskPath) &&
                nodesByPath.TryGetValue(node.ParentDiskPath, out var parentNode))
            {
                parentNode.ChildDiskPaths.Add(node.DiskPath);
            }
        }

        return nodesByPath.Values.ToList();
    }

    /// <summary>
    /// Verifies whether a VM can be safely deleted without breaking linked clones (section 45).
    /// Returns the names of any dependent child VMs that would be broken.
    /// </summary>
    public static IReadOnlyList<string> GetDependentLinkedCloneNames(
        VirtualMachine targetVm,
        IReadOnlyList<VirtualMachine> allVms)
    {
        var targetDiskPaths = targetVm.Storage
            .Where(d => d.Media == "disk" && !string.IsNullOrWhiteSpace(d.Path))
            .Select(d => Path.GetFullPath(d.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (targetDiskPaths.Count == 0)
        {
            return [];
        }

        var dependentVms = new List<string>();
        foreach (var otherVm in allVms)
        {
            if (string.Equals(otherVm.Identity.Id, targetVm.Identity.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var disk in otherVm.Storage)
            {
                if (!string.IsNullOrWhiteSpace(disk.ParentBackingFilePath) &&
                    targetDiskPaths.Contains(Path.GetFullPath(disk.ParentBackingFilePath)))
                {
                    dependentVms.Add(otherVm.Identity.Name);
                    break;
                }
            }
        }

        return dependentVms;
    }
}
