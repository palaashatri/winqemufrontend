using WinQemu.Core.Configuration;
using WinQemu.Core.Lifecycle;
using WinQemu.Core.Models;
using WinQemu.Core.Presets;
using WinQemu.Display;
using WinQemu.Firmware;
using WinQemu.Integration;
using WinQemu.Qemu.Acceleration;
using WinQemu.Qemu.Capabilities;
using WinQemu.Qemu.CommandBuilder;
using WinQemu.Qemu.Processes;
using WinQemu.Qemu.QemuImg;
using WinQemu.Qemu.Runtime;
using WinQemu.Storage;
using Xunit;

namespace WinQemu.Tests.QemuIntegration;

public sealed class RequiresQemuFactAttribute : FactAttribute
{
    public RequiresQemuFactAttribute(
        bool requireX86_64 = true,
        bool requireQemuImg = false,
        bool requireAnyMultiArchTarget = false)
    {
        var runtime = QemuRuntimeLocator.Discover();
        if (!runtime.IsAvailable)
        {
            Skip = "QEMU runtime is not installed on this machine.";
            return;
        }

        if (requireX86_64 && string.IsNullOrWhiteSpace(runtime.QemuSystemX86_64Path))
        {
            Skip = "qemu-system-x86_64 binary is not installed on this machine.";
            return;
        }

        if (requireQemuImg && string.IsNullOrWhiteSpace(runtime.QemuImgPath))
        {
            Skip = "qemu-img binary is not installed on this machine.";
            return;
        }

        if (requireAnyMultiArchTarget)
        {
            var multiArchTargets = new[]
            {
                VmArchitecture.I386,
                VmArchitecture.Aarch64,
                VmArchitecture.Riscv64,
                VmArchitecture.Ppc64
            };
            if (!multiArchTargets.Any(a =>
                    runtime.TargetBinaries.TryGetValue(a, out var path) &&
                    !string.IsNullOrWhiteSpace(path) &&
                    File.Exists(path)))
            {
                Skip = "None of the non-x86_64 multi-architecture QEMU target binaries are installed on this machine.";
            }
        }
    }
}

/// <summary>
/// Issue #46 (verified against xunit 2.9.2): xUnit v2 has no usable runtime
/// skip API usable from a test body — <c>Xunit.Sdk.SkipException</c> has only
/// a private constructor and there is no <c>Assert.Skip</c> — so the WHPX
/// probe runs at discovery time here and the test is reported as Skipped
/// (counted in the CI TRX gate) whenever WHPX is not Working.
/// </summary>
public sealed class RequiresWorkingWhpxFactAttribute : FactAttribute
{
    public RequiresWorkingWhpxFactAttribute()
    {
        var runtime = QemuRuntimeLocator.Discover();
        if (!runtime.IsAvailable || string.IsNullOrWhiteSpace(runtime.QemuSystemX86_64Path))
        {
            Skip = "QEMU runtime is not installed on this machine.";
            return;
        }

        WhpxProbeReport report;
        try
        {
            report = WhpxDetector.ProbeAsync(runtime.QemuSystemX86_64Path).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Skip = "WHPX probe failed on this host: " + ex.Message;
            return;
        }

        if (report.Status != WhpxAccelerationStatus.Working)
        {
            Skip = "WHPX not working on this host: " + report.Status;
        }
    }
}

public sealed class RealQemuIntegrationTests
{
    [RequiresQemuFact(requireX86_64: true, requireQemuImg: true)]
    public async Task RealQemu_TcgLifecycle_DiskSnapshotCloneAndVncFramebufferTest()
    {
        var runtime = QemuRuntimeLocator.Discover();
        Assert.True(runtime.IsAvailable && runtime.QemuSystemX86_64Path is not null && runtime.QemuImgPath is not null);

        var testRoot = Path.Combine(Path.GetTempPath(), $"winqemu-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);

        try
        {
            var vmDir = Path.Combine(testRoot, "LinuxTestVm");
            VmDirectoryLayout.EnsureStructure(vmDir);

            var isoPath = Path.Combine(testRoot, "linux-boot.iso");
            MultiArchBootImageFactory.CreateBootableElToritoIso(
                isoPath,
                "LINUX_X86_64",
                "Ubuntu Linux 24.04 LTS (6.8.0-generic x86_64)",
                "WinQEMU Real-QEMU Integration Verification Guest",
                "x86_64 (64-bit PC) · VirtIO Storage & Network",
                "ubuntu@winqemu-vm:~$ _");

            var preset = GuestPresetCatalog.GetByIdOrDefault("ubuntu");
            var vm = GuestPresetCatalog.CreateVmFromPreset(
                preset,
                "Integration Ubuntu",
                vmDir,
                isoPath,
                customMemoryMiB: 256,
                customVcpus: 1,
                customDiskGiB: 1);

            vm.Accelerator = VmAcceleratorMode.Tcg;
            vm.Firmware.FirmwareType = VmFirmwareType.Bios;
            // CI runners have no sound driver and QEMU exits when the audio
            // backend cannot initialize; these tests do not exercise audio.
            vm.Audio.Enabled = false;

            var qemuImg = new QemuImgClient(runtime.QemuImgPath);
            await qemuImg.CreateDiskAsync(vm.Storage[0].Path, 64L * 1024 * 1024, "qcow2");

            var inspection = await qemuImg.InspectAsync(vm.Storage[0].Path);
            Assert.Equal("QCOW2", inspection.Format);
            Assert.Equal(64L * 1024 * 1024, inspection.VirtualSizeBytes);

            var store = new VmConfigurationStore();
            await store.SaveAsync(vm, vmDir);

            var prober = new QemuCapabilityProber();
            var caps = await prober.ProbeAsync(VmArchitecture.X86_64, runtime.QemuSystemX86_64Path, runtime.VersionString);
            var endpoints = QemuCommandBuilder.AllocateLocalEndpoints(vm);
            var spec = QemuCommandBuilder.Build(vm, runtime.QemuSystemX86_64Path, caps, isWhpxWorking: false, endpoints);

            await using var procManager = new QemuProcessManager();
            var session = await procManager.StartVmAsync(vm, spec, qmpConnectTimeout: TimeSpan.FromSeconds(45));
            Assert.Equal(VmState.Running, session.StateMachine.State);

            // Connect VNC client and verify real framebuffer updates arrive
            await using var vnc = new RfbVncClient();
            await vnc.ConnectLocalhostAsync(endpoints.VncPort!.Value, password: session.VncPassword);
            await Task.Delay(600);
            Assert.True(vnc.FramebufferWidth > 0);
            Assert.True(vnc.FramebufferHeight > 0);

            // Pause & Resume via QMP (§71)
            await session.PauseAsync();
            Assert.Equal(VmState.Paused, session.StateMachine.State);
            var pausedStatus = await session.Qmp.QueryStatusAsync();
            Assert.False(pausedStatus.Running);

            await session.ResumeAsync();
            Assert.Equal(VmState.Running, session.StateMachine.State);
            var runningStatus = await session.Qmp.QueryStatusAsync();
            Assert.True(runningStatus.Running);

            // Reset via QMP
            await session.RestartAsync();
            await Task.Delay(300);

            // Stop VM and verify exit
            await session.ForceStopAsync();
            Assert.Equal(VmState.Stopped, session.StateMachine.State);

            // Offline Snapshot create -> restore -> delete (§44)
            var snapManager = new SnapshotManager();
            var snap = await snapManager.CreateSnapshotAsync(vm, "Clean Install", "Baseline snapshot", qemuImg);
            Assert.Equal("Clean Install", snap.DisplayName);

            await snapManager.RestoreSnapshotAsync(vm, snap.Id, qemuImg);

            // Clone VM (Linked Clone & Full Clone) (§45)
            var cloneManager = new CloneManager(store);
            var linkedClone = await cloneManager.CloneVmAsync(vm, "Linked Ubuntu", VmCloneKind.LinkedClone, testRoot, qemuImg);
            Assert.True(File.Exists(linkedClone.Storage[0].Path));
            Assert.NotNull(linkedClone.Storage[0].ParentBackingFilePath);

            // Verify dependency guard blocks deleting parent while linked clone exists
            var deps = CloneManager.GetDependentLinkedCloneNames(vm, [vm, linkedClone]);
            Assert.Contains("Linked Ubuntu", deps);

            await snapManager.DeleteSnapshotAsync(vm, snap.Id, qemuImg);
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    [RequiresWorkingWhpxFact]
    public async Task RealQemu_WhpxProbeAndHardwareAcceleratedSmokeTest()
    {
        var runtime = QemuRuntimeLocator.Discover();
        Assert.True(runtime.IsAvailable && runtime.QemuSystemX86_64Path is not null);

        var report = await WhpxDetector.ProbeAsync(runtime.QemuSystemX86_64Path);
        Assert.NotNull(report.UserFriendlyTitle);

        // Issue #46: no silent early-pass. RequiresWorkingWhpxFact already
        // marked this test Skipped at discovery time if WHPX is not Working
        // on this host (xUnit v2 has no usable runtime-skip API - see the
        // attribute), so reaching here with a non-Working status is a failure.
        Assert.Equal(WhpxAccelerationStatus.Working, report.Status);

        {
            var testRoot = Path.Combine(Path.GetTempPath(), $"winqemu-whpx-{Guid.NewGuid():N}");
            Directory.CreateDirectory(testRoot);
            try
            {
                var isoPath = Path.Combine(testRoot, "whpx-boot.iso");
                MultiArchBootImageFactory.CreateBootableElToritoIso(
                    isoPath,
                    "WHPX_TEST",
                    "Windows 11 Pro (x86_64 WHPX Hardware Accelerated)",
                    "WHPX Partition Active",
                    "x86_64 · WHPX",
                    "PS C:\\Windows\\System32> _");

                var preset = GuestPresetCatalog.GetByIdOrDefault("windows-10");
                var vm = GuestPresetCatalog.CreateVmFromPreset(preset, "WHPX Smoke VM", testRoot, isoPath, 256, 2, 1);
                vm.Accelerator = VmAcceleratorMode.Whpx;
                vm.Firmware.FirmwareType = VmFirmwareType.Bios;
                // No sound driver on CI runners; QEMU exits if audio init fails.
                vm.Audio.Enabled = false;
                vm.Storage.RemoveAll(d => d.Media == "disk");

                var endpoints = QemuCommandBuilder.AllocateLocalEndpoints(vm);
                var spec = QemuCommandBuilder.Build(vm, runtime.QemuSystemX86_64Path, null, isWhpxWorking: true, endpoints);
                Assert.Equal("whpx", spec.ActiveAccelerator);

                await using var procManager = new QemuProcessManager();
                var session = await procManager.StartVmAsync(vm, spec, qmpConnectTimeout: TimeSpan.FromSeconds(45));
                Assert.Equal(VmState.Running, session.StateMachine.State);
                await Task.Delay(500);
                await session.ForceStopAsync();
                Assert.Equal(VmState.Stopped, session.StateMachine.State);
            }
            finally
            {
                try { Directory.Delete(testRoot, recursive: true); } catch { }
            }
        }
    }

    [RequiresQemuFact(requireX86_64: false, requireQemuImg: false, requireAnyMultiArchTarget: true)]
    public async Task RealQemu_MultiArchitectureBoot_I386_Aarch64_Riscv64_Ppc64Test()
    {
        var runtime = QemuRuntimeLocator.Discover();
        Assert.True(runtime.IsAvailable);

        var testRoot = Path.Combine(Path.GetTempPath(), $"winqemu-multiarch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);

        try
        {
            var presetIds = new[] { "generic-i386", "generic-aarch64", "generic-riscv64", "macos-ppc64" };
            var bootedCount = 0;
            await using var procManager = new QemuProcessManager();

            foreach (var presetId in presetIds)
            {
                var preset = GuestPresetCatalog.GetByIdOrDefault(presetId);
                if (!runtime.TargetBinaries.TryGetValue(preset.Architecture, out var binPath) || !File.Exists(binPath))
                {
                    continue;
                }

                var vmDir = Path.Combine(testRoot, presetId);
                VmDirectoryLayout.EnsureStructure(vmDir);
                var vm = GuestPresetCatalog.CreateVmFromPreset(preset, $"Test-{presetId}", vmDir, null, 256, 1, 1);
                vm.Storage.Clear();
                // No sound driver on CI runners; QEMU exits if audio init fails.
                vm.Audio.Enabled = false;

                var fw = FirmwareManager.PrepareFirmwareForVm(vm, runtime);
                var endpoints = QemuCommandBuilder.AllocateLocalEndpoints(vm);
                var spec = QemuCommandBuilder.Build(vm, binPath, null, isWhpxWorking: false, endpoints, fw);

                ManagedVmSession session;
                try
                {
                    session = await procManager.StartVmAsync(vm, spec, qmpConnectTimeout: TimeSpan.FromSeconds(45));
                }
                catch (Exception ex)
                {
                    // One architecture failing to start (cold-runner pipe
                    // timeouts, missing firmware) must not hide the others;
                    // the >= 3 assertion below keeps the test meaningful.
                    Console.WriteLine($"[multiarch] {presetId} did not start: {ex.Message}");
                    continue;
                }

                Assert.Equal(VmState.Running, session.StateMachine.State);
                var qmpStatus = await session.Qmp.QueryStatusAsync();
                Assert.True(qmpStatus.Running);

                await session.ForceStopAsync();
                Assert.Equal(VmState.Stopped, session.StateMachine.State);
                bootedCount++;
            }
            // Issue #46: booting a single architecture is not a pass.
            Assert.True(bootedCount >= 3,
                $"Expected at least 3 multi-arch targets to boot, but only {bootedCount} did.");
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    [RequiresQemuFact(requireX86_64: true, requireQemuImg: false)]
    public async Task RealQemu_InteractiveX86VncKeyboard_EchoesToSerialCom1Test()
    {
        var runtime = QemuRuntimeLocator.Discover();
        Assert.True(runtime.IsAvailable && runtime.QemuSystemX86_64Path is not null);

        var testRoot = Path.Combine(Path.GetTempPath(), $"winqemu-vnc-kbd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);

        ManagedVmSession? session = null;
        QemuProcessManager? procManager = null;
        var vmId = string.Empty;
        try
        {
            var isoPath = Path.Combine(testRoot, "interactive-boot.iso");
            MultiArchBootImageFactory.CreateBootableElToritoIso(
                isoPath,
                "INTERACTIVE_KBD",
                "Ubuntu Linux 24.04 LTS (Interactive Console)",
                "WinQEMU VNC Keyboard -> COM1 Verification Guest",
                "x86_64 · BIOS Interactive Console",
                "guest@winqemu:~$ ");

            var preset = GuestPresetCatalog.GetByIdOrDefault("ubuntu");
            var vm = GuestPresetCatalog.CreateVmFromPreset(
                preset,
                "Interactive Kbd Test",
                testRoot,
                isoPath,
                customMemoryMiB: 256,
                customVcpus: 1,
                customDiskGiB: 1);
            vmId = vm.Identity.Id;

            vm.Accelerator = VmAcceleratorMode.Tcg;
            vm.Firmware.FirmwareType = VmFirmwareType.Bios;
            // CI runners have no sound driver and QEMU exits when the audio
            // backend cannot initialize; these tests do not exercise audio.
            vm.Audio.Enabled = false;
            vm.Developer.EnableSerialConsole = true;
            vm.Graphics.Transport = VmDisplayTransport.VncEmbedded;
            vm.Storage.RemoveAll(d => d.Media == "disk");

            var endpoints = QemuCommandBuilder.AllocateLocalEndpoints(vm);
            var spec = QemuCommandBuilder.Build(vm, runtime.QemuSystemX86_64Path, capabilities: null, isWhpxWorking: false, endpoints);

            procManager = new QemuProcessManager();
            session = await procManager.StartVmAsync(vm, spec, qmpConnectTimeout: TimeSpan.FromSeconds(45));
            Assert.Equal(VmState.Running, session.StateMachine.State);

            await using var vnc = new RfbVncClient();
            await vnc.ConnectLocalhostAsync(endpoints.VncPort!.Value, password: session.VncPassword);

            var readyDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(12);
            while (DateTimeOffset.UtcNow < readyDeadline &&
                   !session.GetSerialConsoleHistory().Contains("guest@winqemu:~$ ", StringComparison.Ordinal))
            {
                await Task.Delay(100);
            }

            Assert.Contains("INTERACTIVE CONSOLE READY", session.GetSerialConsoleHistory(), StringComparison.Ordinal);

            // Send "hello" + Enter via RFB VNC key events (SendAsciiTextAsync maps '\n' -> XK_Return)
            await vnc.SendAsciiTextAsync("hello\r\n");

            var echoDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(6);
            while (DateTimeOffset.UtcNow < echoDeadline)
            {
                var serialNow = session.GetSerialConsoleHistory();
                if (serialNow.Contains("hello\r\n> ", StringComparison.Ordinal))
                {
                    break;
                }
                await Task.Delay(100);
            }

            var serialOutput = session.GetSerialConsoleHistory();
            Assert.Contains("hello", serialOutput, StringComparison.Ordinal);
            Assert.Contains("hello\r\n> ", serialOutput, StringComparison.Ordinal);

            await session.ForceStopAsync();
            Assert.Equal(VmState.Stopped, session.StateMachine.State);
        }
        finally
        {
            // Always stop the guest, even when an assert above failed: a
            // leaked QEMU keeps inherited stdout handles open and hangs the
            // surrounding test pipeline long after the testhost has exited.
            // StartVmAsync may have thrown while retaining a live session, so
            // look it up by VM id instead of trusting the local variable.
            try { session ??= procManager?.GetSession(vmId); } catch { }
            try { if (session is not null) await session.ForceStopAsync(); } catch { }
            try { if (procManager is not null) await procManager.DisposeAsync(); } catch { }
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    // Issue #47(e): offline snapshot must cover every qcow2 disk, not just
    // the primary one. Requires a real qemu-img; skipped (not passed) when
    // absent. In CI QEMU is installed before this suite runs (issue #46).
    [RequiresQemuFact(requireX86_64: false, requireQemuImg: true)]
    public async Task RealQemu_OfflineSnapshot_CoversAllQcow2DisksTest()
    {
        var runtime = QemuRuntimeLocator.Discover();
        // RequiresQemuFact(requireQemuImg: true) above already skips this
        // test at discovery time when qemu-img is absent (xUnit v2 has no
        // usable runtime-skip API - see RequiresWorkingWhpxFactAttribute).
        Assert.False(string.IsNullOrWhiteSpace(runtime.QemuImgPath));

        var testRoot = Path.Combine(Path.GetTempPath(), $"winqemu-multidisk-snap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);

        try
        {
            var vmDir = Path.Combine(testRoot, "MultiDiskVm");
            VmDirectoryLayout.EnsureStructure(vmDir);

            var preset = GuestPresetCatalog.GetByIdOrDefault("ubuntu");
            var vm = GuestPresetCatalog.CreateVmFromPreset(preset, "MultiDisk Snap VM", vmDir, null, 256, 1, 1);

            var secondDiskPath = Path.Combine(vmDir, VmDirectoryLayout.DisksSubdir, "data.qcow2");
            vm.Storage[0].Format = "qcow2";
            vm.Storage.Add(new VmStorageDevice
            {
                Id = "disk1",
                Name = "Data Disk",
                Media = "disk",
                Format = "qcow2",
                Path = secondDiskPath
            });

            var qemuImg = new QemuImgClient(runtime.QemuImgPath);
            await qemuImg.CreateDiskAsync(vm.Storage[0].Path, 64L * 1024 * 1024, "qcow2");
            await qemuImg.CreateDiskAsync(secondDiskPath, 64L * 1024 * 1024, "qcow2");

            var snapManager = new SnapshotManager();
            var snap = await snapManager.CreateSnapshotAsync(vm, "MultiDisk Baseline", "Both disks", qemuImg);

            foreach (var disk in vm.Storage.Where(d => string.Equals(d.Media, "disk", StringComparison.OrdinalIgnoreCase)))
            {
                var inspection = await qemuImg.InspectAsync(disk.Path);
                Assert.Contains(inspection.Snapshots, s => string.Equals(s.Name, snap.Tag, StringComparison.Ordinal));
            }
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    // Review: the portable-package round-trip for a real qcow2 disk needs
    // qemu-img coverage, because export fails closed when an image cannot be
    // verified as standalone (the unit test covers the raw-disk path instead).
    [RequiresQemuFact(requireX86_64: false, requireQemuImg: true)]
    public async Task RealQemu_PortablePackage_Qcow2ExportAndImportRoundTripsTest()
    {
        var runtime = QemuRuntimeLocator.Discover();
        Assert.False(string.IsNullOrWhiteSpace(runtime.QemuImgPath));

        var testRoot = Path.Combine(Path.GetTempPath(), $"winqemu-qvm-qcow2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);

        try
        {
            var vmDir = Path.Combine(testRoot, "SourceVm");
            var libDir = Path.Combine(testRoot, "ImportedLib");
            var qvmFile = Path.Combine(testRoot, "Exported.qvm");
            VmDirectoryLayout.EnsureStructure(vmDir);

            var preset = GuestPresetCatalog.GetByIdOrDefault("ubuntu");
            var vm = GuestPresetCatalog.CreateVmFromPreset(preset, "Portable Qcow2", vmDir, null, 256, 1, 1);
            vm.Storage[0].Format = "qcow2";

            var qemuImg = new QemuImgClient(runtime.QemuImgPath);
            await qemuImg.CreateDiskAsync(vm.Storage[0].Path, 64L * 1024 * 1024, "qcow2");

            var store = new VmConfigurationStore { QemuImgPathOverride = runtime.QemuImgPath };
            await store.SaveAsync(vm, vmDir);

            await store.ExportPortablePackageAsync(vm, qvmFile);
            Assert.True(File.Exists(qvmFile));

            var imported = await store.ImportPortablePackageAsync(qvmFile, libDir);
            Assert.Equal("Portable Qcow2", imported.Identity.Name);
            Assert.True(File.Exists(imported.Storage[0].Path));
            var importedInspection = await qemuImg.InspectAsync(imported.Storage[0].Path);
            Assert.Equal("QCOW2", importedInspection.Format);
        }
        finally
        {
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }
}
