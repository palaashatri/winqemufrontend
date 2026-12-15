using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using WinQemu.Core.Configuration;
using WinQemu.Core.Lifecycle;
using WinQemu.Core.Models;
using WinQemu.Qemu.Processes;
using WinQemu.Qemu.QemuImg;

namespace WinQemu.Storage;

/// <summary>
/// Manages first-class VM snapshots (§44) across both offline (qemu-img snapshot) and
/// running (QMP human-monitor-command savevm/loadvm/delvm + QGA fsfreeze) states.
/// Never reports success unless confirmed by QEMU / qemu-img.
/// </summary>
public sealed class SnapshotManager
{
    // Serializes mutating snapshot operations per VM: two UI actions that
    // interleave disk writes would otherwise leave the catalog describing a
    // state that no disk actually has.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> OperationGates = new(StringComparer.OrdinalIgnoreCase);

    private sealed class OperationLease(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<OperationLease> AcquireOperationAsync(VirtualMachine vm, CancellationToken cancellationToken)
    {
        var key = !string.IsNullOrWhiteSpace(vm.DirectoryPath) ? vm.DirectoryPath : vm.Identity.Id;
        var gate = OperationGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new OperationLease(gate);
    }

    public async Task<VmSnapshotCatalog> LoadCatalogAsync(
        VirtualMachine vm,
        QemuImgClient? qemuImg = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var vmDir = vm.DirectoryPath
            ?? throw new InvalidOperationException("VM directory path is not set.");

        var metaPath = VmDirectoryLayout.GetSnapshotsMetadataPath(vmDir);
        VmSnapshotCatalog catalog;

        if (File.Exists(metaPath))
        {
            var json = await File.ReadAllTextAsync(metaPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            catalog = JsonSerializer.Deserialize<VmSnapshotCatalog>(json, VmConfigurationStore.JsonOptions)
                ?? new VmSnapshotCatalog { VmId = vm.Identity.Id };
        }
        else
        {
            catalog = new VmSnapshotCatalog { VmId = vm.Identity.Id };
        }

        // Drop catalog entries whose tags cannot safely reach HMP/qemu-img (issue #29).
        catalog.Snapshots.RemoveAll(s => !IsValidSnapshotTag(s.Tag));
        if (catalog.CurrentSnapshotId is not null &&
            !catalog.Snapshots.Any(s => string.Equals(s.Id, catalog.CurrentSnapshotId, StringComparison.Ordinal)))
        {
            catalog.CurrentSnapshotId = null;
        }

        // Reconcile against actual qcow2 disk snapshots when qemu-img is available and VM is offline
        var addedImportedSnapshots = false;
        var qcow2Disks = GetQcow2Disks(vm);
        var primaryDisk = qcow2Disks.FirstOrDefault();
        if (qemuImg is not null && primaryDisk is not null && File.Exists(primaryDisk.Path))
        {
            try
            {
                // Inspect every qcow2 disk: a tag present on only some disks is
                // the residue of a failed multi-disk creation (or a legacy
                // primary-only snapshot). Importing it would offer a restore
                // that mixes disk states, so only the intersection is imported.
                var inspections = new List<DiskImageInspection>();
                foreach (var disk in qcow2Disks)
                {
                    if (!File.Exists(disk.Path))
                    {
                        inspections.Clear();
                        break;
                    }

                    inspections.Add(await qemuImg.InspectAsync(disk.Path, cancellationToken).ConfigureAwait(false));
                }

                if (inspections.Count == qcow2Disks.Count)
                {
                    var commonTags = new HashSet<string>(
                        inspections[0].Snapshots.Select(s => s.Name),
                        StringComparer.Ordinal);
                    foreach (var inspection in inspections.Skip(1))
                    {
                        commonTags.IntersectWith(inspection.Snapshots.Select(s => s.Name));
                    }

                    foreach (var diskSnap in inspections[0].Snapshots.Where(s => commonTags.Contains(s.Name)))
                    {
                        if (!IsValidSnapshotTag(diskSnap.Name))
                        {
                            continue;
                        }

                        if (!catalog.Snapshots.Any(s => string.Equals(s.Tag, diskSnap.Name, StringComparison.Ordinal)))
                        {
                            var stableId = $"qcow2_{diskSnap.Name}";
                            catalog.Snapshots.Add(new VmSnapshotRecord
                            {
                                Id = stableId,
                                Tag = diskSnap.Name,
                                DisplayName = diskSnap.Name,
                                Description = "Imported from QCOW2 snapshot table",
                                CreatedAtUtc = diskSnap.CreatedAtUtc,
                                VmStateSizeBytes = diskSnap.VmStateSizeBytes,
                                IncludesRamState = diskSnap.VmStateSizeBytes > 0
                            });
                            addedImportedSnapshots = true;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (addedImportedSnapshots)
        {
            try { await SaveCatalogAsync(vm, catalog, cancellationToken).ConfigureAwait(false); } catch { }
        }

        foreach (var snap in catalog.Snapshots)
        {
            snap.IsCurrent = string.Equals(snap.Id, catalog.CurrentSnapshotId, StringComparison.Ordinal);
        }

        return catalog;
    }

    public async Task<VmSnapshotRecord> CreateSnapshotAsync(
        VirtualMachine vm,
        string displayName,
        string description,
        QemuImgClient qemuImg,
        ManagedVmSession? activeSession = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(qemuImg);

        await using var operationLease = await AcquireOperationAsync(vm, cancellationToken).ConfigureAwait(false);

        await EnsureNotLockedWithoutLiveSessionAsync(vm, activeSession, cancellationToken).ConfigureAwait(false);

        var qcow2Disks = GetQcow2Disks(vm);
        if (qcow2Disks.Count == 0)
        {
            var anyDisk = vm.Storage.FirstOrDefault(d => d.Media == "disk");
            if (anyDisk is null)
            {
                throw new InvalidOperationException("VM has no disk attached to snapshot.");
            }

            throw new InvalidOperationException($"Snapshots require a QCOW2 disk image (current format: {anyDisk.Format}).");
        }

        var catalog = await LoadCatalogAsync(vm, qemuImg, cancellationToken).ConfigureAwait(false);
        var snapId = Guid.NewGuid().ToString("N")[..10];
        var tag = $"snap_{snapId}";
        var includesRam = false;

        if (activeSession is not null && activeSession.StateMachine.IsActiveProcessState)
        {
            // Online live snapshot via QMP savevm with a mandatory QGA filesystem freeze (sections 36 and 44, issue #42)
            if (activeSession.GuestAgent is null)
            {
                throw new InvalidOperationException(
                    "Refusing to take a live snapshot without a successful guest filesystem freeze: the guest agent (QGA) is not available, so the snapshot would be unfrozen.");
            }

            var frozen = await activeSession.GuestAgent.FsFreezeAsync(cancellationToken).ConfigureAwait(false);
            if (!frozen)
            {
                throw new InvalidOperationException(
                    "Refusing to take a live snapshot without a successful guest filesystem freeze: QGA fsfreeze failed or was not acknowledged. Shut the VM down and take an offline snapshot instead.");
            }

            var snapshotTaken = false;
            var thawFailed = false;
            try
            {
                var hmpOut = await activeSession.Qmp.HumanMonitorCommandAsync($"savevm {tag}", cancellationToken)
                    .ConfigureAwait(false);
                if (hmpOut.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                    hmpOut.Contains("failed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"QEMU savevm reported an error: {hmpOut.Trim()}");
                }
                includesRam = true;
                snapshotTaken = true;
            }
            finally
            {
                var thawed = await activeSession.GuestAgent.FsThawAsync(cancellationToken).ConfigureAwait(false);
                if (!thawed)
                {
                    // Retry the thaw once before reporting the guest as still frozen.
                    thawed = await activeSession.GuestAgent.FsThawAsync(cancellationToken).ConfigureAwait(false);
                }

                thawFailed = !thawed;
            }

            if (thawFailed)
            {
                throw new InvalidOperationException(
                    snapshotTaken
                        ? "The snapshot already taken (savevm completed) but the guest filesystem thaw failed after one retry; the guest may still be frozen. Restart the guest agent/QEMU session and verify filesystem state."
                        : "The guest filesystem thaw failed after one retry; no snapshot was taken.");
            }
        }
        else
        {
            // Offline disk snapshot via qemu-img snapshot -c on every qcow2 disk (issue #14)
            var createdOn = new List<VmStorageDevice>();
            try
            {
                foreach (var disk in qcow2Disks)
                {
                    await qemuImg.CreateSnapshotAsync(disk.Path, tag, cancellationToken).ConfigureAwait(false);
                    createdOn.Add(disk);
                    var verify = await qemuImg.InspectAsync(disk.Path, cancellationToken).ConfigureAwait(false);
                    if (!verify.Snapshots.Any(s => string.Equals(s.Name, tag, StringComparison.Ordinal)))
                    {
                        throw new InvalidOperationException("QCOW2 image did not confirm creation of the snapshot.");
                    }
                }
            }
            catch (Exception creationFailure)
            {
                // Remove the partial tag from every disk it reached: a later
                // catalog reconciliation would otherwise import a snapshot that
                // covers only some disks.
                var cleanupFailures = new List<string>();
                foreach (var disk in createdOn)
                {
                    try
                    {
                        await qemuImg.DeleteSnapshotAsync(disk.Path, tag, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception cleanupEx)
                    {
                        cleanupFailures.Add($"'{disk.Name}' ({disk.Path}): {cleanupEx.Message}");
                    }
                }

                if (cleanupFailures.Count > 0)
                {
                    throw new AggregateException(
                        $"Snapshot creation failed and the partial tag '{tag}' could not be removed. Delete it manually with qemu-img before retrying.",
                        [creationFailure, .. cleanupFailures.Select(f => new InvalidOperationException(f))]);
                }

                throw;
            }
        }

        var record = new VmSnapshotRecord
        {
            Id = snapId,
            Tag = tag,
            DisplayName = displayName.Trim(),
            Description = description?.Trim() ?? string.Empty,
            ParentSnapshotId = catalog.CurrentSnapshotId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            IncludesRamState = includesRam,
            IsCurrent = true
        };

        foreach (var existing in catalog.Snapshots)
        {
            existing.IsCurrent = false;
        }

        catalog.Snapshots.Add(record);
        catalog.CurrentSnapshotId = record.Id;
        await SaveCatalogAsync(vm, catalog, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task RestoreSnapshotAsync(
        VirtualMachine vm,
        string snapshotId,
        QemuImgClient qemuImg,
        ManagedVmSession? activeSession = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<VirtualMachine>? allVms = null)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotId);
        ArgumentNullException.ThrowIfNull(qemuImg);

        await using var operationLease = await AcquireOperationAsync(vm, cancellationToken).ConfigureAwait(false);

        await EnsureNotLockedWithoutLiveSessionAsync(vm, activeSession, cancellationToken).ConfigureAwait(false);

        await CloneManager.EnsureNoDependentLinkedClonesAsync(vm, allVms, "restore a snapshot on", qemuImg, cancellationToken)
            .ConfigureAwait(false);

        var catalog = await LoadCatalogAsync(vm, qemuImg, cancellationToken).ConfigureAwait(false);
        var record = catalog.Snapshots.FirstOrDefault(s => string.Equals(s.Id, snapshotId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Snapshot '{snapshotId}' was not found.");

        if (vm.Storage.FirstOrDefault(d => d.Media == "disk") is null)
        {
            throw new InvalidOperationException("VM has no primary disk.");
        }

        var qcow2Disks = GetQcow2Disks(vm);
        if (qcow2Disks.Count == 0)
        {
            throw new InvalidOperationException("Snapshots require at least one QCOW2 disk image.");
        }

        if (activeSession is not null && activeSession.StateMachine.IsActiveProcessState)
        {
            var hmpOut = await activeSession.Qmp.HumanMonitorCommandAsync($"loadvm {record.Tag}", cancellationToken)
                .ConfigureAwait(false);
            if (hmpOut.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                hmpOut.Contains("does not have", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"QEMU loadvm failed: {hmpOut.Trim()}");
            }
        }
        else
        {
            // Preflight every disk before touching any of them: restoring disk
            // 1 and then failing on disk 2 would leave mixed disk states.
            var missing = new List<string>();
            foreach (var disk in qcow2Disks)
            {
                var inspection = await qemuImg.InspectAsync(disk.Path, cancellationToken).ConfigureAwait(false);
                if (!inspection.Snapshots.Any(s => string.Equals(s.Name, record.Tag, StringComparison.Ordinal)))
                {
                    missing.Add(disk.Path);
                }
            }

            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Snapshot '{record.DisplayName}' ({record.Tag}) is missing on {missing.Count} disk(s): {string.Join(", ", missing)}. Nothing was restored.");
            }

            foreach (var disk in qcow2Disks)
            {
                await qemuImg.ApplySnapshotAsync(disk.Path, record.Tag, cancellationToken).ConfigureAwait(false);
            }
        }

        catalog.CurrentSnapshotId = record.Id;
        foreach (var snap in catalog.Snapshots)
        {
            snap.IsCurrent = string.Equals(snap.Id, record.Id, StringComparison.Ordinal);
        }

        await SaveCatalogAsync(vm, catalog, cancellationToken).ConfigureAwait(false);
    }

    public async Task RenameSnapshotAsync(
        VirtualMachine vm,
        string snapshotId,
        string newDisplayName,
        string? newDescription = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentException.ThrowIfNullOrWhiteSpace(newDisplayName);

        await using var operationLease = await AcquireOperationAsync(vm, cancellationToken).ConfigureAwait(false);

        var catalog = await LoadCatalogAsync(vm, null, cancellationToken).ConfigureAwait(false);
        var record = catalog.Snapshots.FirstOrDefault(s => string.Equals(s.Id, snapshotId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Snapshot '{snapshotId}' was not found.");

        record.DisplayName = newDisplayName.Trim();
        if (newDescription is not null)
        {
            record.Description = newDescription.Trim();
        }

        await SaveCatalogAsync(vm, catalog, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteSnapshotAsync(
        VirtualMachine vm,
        string snapshotId,
        QemuImgClient qemuImg,
        ManagedVmSession? activeSession = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<VirtualMachine>? allVms = null)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(qemuImg);

        await using var operationLease = await AcquireOperationAsync(vm, cancellationToken).ConfigureAwait(false);

        await EnsureNotLockedWithoutLiveSessionAsync(vm, activeSession, cancellationToken).ConfigureAwait(false);

        await CloneManager.EnsureNoDependentLinkedClonesAsync(vm, allVms, "delete a snapshot on", qemuImg, cancellationToken)
            .ConfigureAwait(false);

        var catalog = await LoadCatalogAsync(vm, qemuImg, cancellationToken).ConfigureAwait(false);
        var record = catalog.Snapshots.FirstOrDefault(s => string.Equals(s.Id, snapshotId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Snapshot '{snapshotId}' was not found.");

        if (vm.Storage.FirstOrDefault(d => d.Media == "disk") is null)
        {
            throw new InvalidOperationException("VM has no primary disk.");
        }

        var qcow2Disks = GetQcow2Disks(vm);
        if (qcow2Disks.Count == 0)
        {
            throw new InvalidOperationException("Snapshots require at least one QCOW2 disk image.");
        }

        if (activeSession is not null && activeSession.StateMachine.IsActiveProcessState)
        {
            var hmpOut = await activeSession.Qmp.HumanMonitorCommandAsync($"delvm {record.Tag}", cancellationToken)
                .ConfigureAwait(false);
            if (hmpOut.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                hmpOut.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                hmpOut.Contains("does not", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"QEMU delvm failed: {hmpOut.Trim()}");
            }
        }
        else
        {
            foreach (var disk in qcow2Disks)
            {
                if (!File.Exists(disk.Path))
                {
                    // Never silently skip a participant and then drop the
                    // catalog record: the snapshot would still exist on that
                    // disk with no way to reach it.
                    throw new InvalidOperationException(
                        $"Cannot delete snapshot '{record.DisplayName}': disk '{disk.Name}' image '{disk.Path}' is missing. Reattach it before deleting the snapshot.");
                }

                var inspection = await qemuImg.InspectAsync(disk.Path, cancellationToken).ConfigureAwait(false);
                if (!inspection.Snapshots.Any(s => string.Equals(s.Name, record.Tag, StringComparison.Ordinal)))
                {
                    // An earlier attempt already deleted this participant:
                    // treat an absent tag as deleted so deletion is resumable.
                    continue;
                }

                await qemuImg.DeleteSnapshotAsync(disk.Path, record.Tag, cancellationToken).ConfigureAwait(false);
            }
        }

        // Re-parent any child snapshots to the deleted snapshot's parent
        foreach (var child in catalog.Snapshots.Where(s => string.Equals(s.ParentSnapshotId, record.Id, StringComparison.Ordinal)))
        {
            child.ParentSnapshotId = record.ParentSnapshotId;
        }

        catalog.Snapshots.Remove(record);
        if (string.Equals(catalog.CurrentSnapshotId, record.Id, StringComparison.Ordinal))
        {
            catalog.CurrentSnapshotId = record.ParentSnapshotId ?? catalog.Snapshots.LastOrDefault()?.Id;
        }

        await SaveCatalogAsync(vm, catalog, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsValidSnapshotTag(string? tag)
    {
        // ^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$
        if (string.IsNullOrEmpty(tag) || tag.Length > 64)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(tag[0]))
        {
            return false;
        }

        foreach (var ch in tag.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyList<VmStorageDevice> GetQcow2Disks(VirtualMachine vm) =>
        vm.Storage.Where(d =>
            string.Equals(d.Media, "disk", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(d.Path) &&
            (string.Equals(d.Format, "qcow2", StringComparison.OrdinalIgnoreCase) ||
             d.Path.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private static async Task EnsureNotLockedWithoutLiveSessionAsync(
        VirtualMachine vm,
        ManagedVmSession? activeSession,
        CancellationToken cancellationToken)
    {
        var isLive = activeSession is not null && activeSession.StateMachine.IsActiveProcessState;
        if (isLive || string.IsNullOrWhiteSpace(vm.DirectoryPath))
        {
            return;
        }

        var activeLock = await VmLockManager.TryReadActiveLockAsync(vm.DirectoryPath, cancellationToken).ConfigureAwait(false);
        if (activeLock is not null)
        {
            throw new InvalidOperationException(
                $"VM is running; live session required for snapshot operations (locked by QEMU process PID {activeLock.ProcessId}). " +
                "Refusing to run offline qemu-img snapshot commands against an in-use disk image.");
        }
    }

    private static async Task SaveCatalogAsync(
        VirtualMachine vm,
        VmSnapshotCatalog catalog,
        CancellationToken cancellationToken)
    {
        var vmDir = vm.DirectoryPath
            ?? throw new InvalidOperationException("VM directory path is not set.");

        VmDirectoryLayout.EnsureStructure(vmDir);
        var metaPath = VmDirectoryLayout.GetSnapshotsMetadataPath(vmDir);
        var tempPath = $"{metaPath}.{Guid.NewGuid():N}.tmp";

        var json = JsonSerializer.Serialize(catalog, VmConfigurationStore.JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, metaPath, overwrite: true);
    }
}
