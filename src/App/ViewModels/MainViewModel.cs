using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;
using WinQemu.Core.Configuration;
using WinQemu.Core.Diagnostics;
using WinQemu.Core.Lifecycle;
using WinQemu.Core.Models;
using WinQemu.Core.Presets;
using WinQemu.Display;
using WinQemu.Firmware;
using WinQemu.Integration;
using WinQemu.Native.GuestDisplay;
using WinQemu.Networking;
using WinQemu.Qemu.Acceleration;
using WinQemu.Qemu.Capabilities;
using WinQemu.Qemu.CommandBuilder;
using WinQemu.Qemu.Processes;
using WinQemu.Qemu.QemuImg;
using WinQemu.Qemu.Runtime;
using WinQemu.Security;
using WinQemu.Storage;

namespace WinQemu.App.ViewModels;

public sealed record OsDownloadCardItem(
    string Id,
    string Name,
    string Version,
    string ArchitectureText,
    string PublisherAndSize,
    string OfficialSourceUrl,
    string KindBadgeText,
    bool IsDirectIsoDownload)
{
    public Visibility DirectDownloadVisibility =>
        IsDirectIsoDownload ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class PortForwardRuleItem
{
    public PortForwardRuleItem(PortForwardRule rule)
    {
        Rule = rule;
    }

    public PortForwardRule Rule { get; }
    public string Name => Rule.Name;
    public string ProtocolBadge => Rule.Protocol.ToUpperInvariant();
    public string MappingSummary => $"{Rule.HostBindAddress}:{Rule.HostPort} → Guest :{Rule.GuestPort}";
}

public sealed class VmCardItem : INotifyPropertyChanged
{
    private VmState _state = VmState.Stopped;
    private string _activeAccelerator = "Auto";
    private string _statusBadgeText = "Stopped";
    private string _metricsSummary = string.Empty;
    private string? _screenshotPath;
    private BitmapImage? _cachedThumbnail;
    private bool _hostSupportsWhpx = true;
    private QemuTargetCapabilities? _capabilitiesForArch;

    public VmCardItem(VirtualMachine vm, bool hostSupportsWhpx = true)
    {
        Vm = vm;
        _hostSupportsWhpx = hostSupportsWhpx;
        _screenshotPath = vm.Metadata.LastScreenshotPath;
        RefreshStaticSummaries();
    }

    public VirtualMachine Vm { get; }
    public string Id => Vm.Identity.Id;
    public string Name => Vm.Identity.Name;
    public string OsDisplayName => Vm.GuestProfile.OsDisplayName;
    public string ArchitectureBadge => Vm.Architecture.ToDisplayName();
    public string IconGlyph => string.IsNullOrWhiteSpace(Vm.Metadata.IconGlyph) ? "\uE7F4" : Vm.Metadata.IconGlyph;
    public string AccentColorHex => Vm.Metadata.AccentColorHex;
    public string ResourceSummary { get; private set; } = string.Empty;

    public bool HostSupportsWhpx
    {
        get => _hostSupportsWhpx;
        set
        {
            if (_hostSupportsWhpx != value)
            {
                _hostSupportsWhpx = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UsesWhpxByDefault));
                OnPropertyChanged(nameof(IsWhpxEffective));
                OnPropertyChanged(nameof(AcceleratorBadgeText));
                OnPropertyChanged(nameof(WhpxBadgeVisibility));
                OnPropertyChanged(nameof(TcgBadgeVisibility));
            }
        }
    }

    public QemuTargetCapabilities? CapabilitiesForArch
    {
        get => _capabilitiesForArch;
        set
        {
            if (!ReferenceEquals(_capabilitiesForArch, value))
            {
                _capabilitiesForArch = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UsesWhpxByDefault));
                OnPropertyChanged(nameof(IsWhpxEffective));
                OnPropertyChanged(nameof(AcceleratorBadgeText));
                OnPropertyChanged(nameof(WhpxBadgeVisibility));
                OnPropertyChanged(nameof(TcgBadgeVisibility));
            }
        }
    }

    public bool UsesWhpxByDefault
    {
        get
        {
            if (CapabilitiesForArch is not null)
            {
                var predicted = PredictUsesWhpx(CapabilitiesForArch, HostSupportsWhpx);
                if (predicted is not null)
                {
                    return predicted.Value;
                }
            }

            return HostSupportsWhpx &&
                Vm.Architecture == VmArchitecture.X86_64 &&
                Vm.Accelerator != VmAcceleratorMode.Tcg;
        }
    }

    private bool? PredictUsesWhpx(QemuTargetCapabilities caps, bool whpxWorking)
    {
        try
        {
            var method = typeof(QemuCommandBuilder).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => string.Equals(m.Name, "PredictAccelerator", StringComparison.Ordinal) &&
                                     m.GetParameters().Length == 3);
            if (method is not null)
            {
                var result = method.Invoke(null, [Vm, caps, whpxWorking]) as string;
                if (result is not null)
                {
                    return string.Equals(result, "whpx", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch
        {
            return null;
        }

        if (!Vm.Architecture.SupportsWhpxOnX64Host())
        {
            return false;
        }

        if (Vm.Accelerator == VmAcceleratorMode.Tcg)
        {
            return false;
        }

        return whpxWorking && caps.SupportsAccelerator("whpx");
    }

    public bool IsWhpxEffective => IsRunningOrPaused
        ? string.Equals(ActiveAccelerator, "whpx", StringComparison.OrdinalIgnoreCase)
        : UsesWhpxByDefault;

    public string AcceleratorBadgeText => IsWhpxEffective ? "WHPX" : "TCG";
    public Visibility WhpxBadgeVisibility => IsWhpxEffective ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TcgBadgeVisibility => IsWhpxEffective ? Visibility.Collapsed : Visibility.Visible;

    public VmState State
    {
        get => _state;
        set
        {
            if (_state != value)
            {
                _state = value;
                StatusBadgeText = value switch
                {
                    VmState.Running => "Running",
                    VmState.Starting => "Starting...",
                    VmState.Paused => "Paused",
                    VmState.ShuttingDown => "Shutting Down...",
                    VmState.Stopping => "Stopping...",
                    VmState.Crashed => "Crashed",
                    _ => "Stopped"
                };
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsRunningOrPaused));
                OnPropertyChanged(nameof(PrimaryActionText));
                OnPropertyChanged(nameof(PrimaryActionGlyph));
                OnPropertyChanged(nameof(StatusDotColor));
                OnPropertyChanged(nameof(UsesWhpxByDefault));
                OnPropertyChanged(nameof(IsWhpxEffective));
                OnPropertyChanged(nameof(AcceleratorBadgeText));
                OnPropertyChanged(nameof(WhpxBadgeVisibility));
                OnPropertyChanged(nameof(TcgBadgeVisibility));
            }
        }
    }

    public string ActiveAccelerator
    {
        get => _activeAccelerator;
        set
        {
            if (_activeAccelerator != value)
            {
                _activeAccelerator = value;
                if (State == VmState.Running)
                {
                    StatusBadgeText = "Running";
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(UsesWhpxByDefault));
                OnPropertyChanged(nameof(IsWhpxEffective));
                OnPropertyChanged(nameof(AcceleratorBadgeText));
                OnPropertyChanged(nameof(WhpxBadgeVisibility));
                OnPropertyChanged(nameof(TcgBadgeVisibility));
            }
        }
    }

    public string StatusBadgeText
    {
        get => _statusBadgeText;
        private set
        {
            if (_statusBadgeText != value)
            {
                _statusBadgeText = value;
                OnPropertyChanged();
            }
        }
    }

    public Color StatusDotColor => State switch
    {
        VmState.Running => Color.FromArgb(255, 0x3F, 0xB9, 0x50),
        VmState.Starting or VmState.Paused or VmState.ShuttingDown or VmState.Stopping => Color.FromArgb(255, 0xD2, 0x99, 0x22),
        VmState.Crashed => Color.FromArgb(255, 0xF8, 0x51, 0x49),
        _ => Color.FromArgb(255, 0x8B, 0x94, 0x9E)
    };

    public string MetricsSummary
    {
        get => _metricsSummary;
        set
        {
            if (_metricsSummary != value)
            {
                _metricsSummary = value;
                OnPropertyChanged();
            }
        }
    }

    public string? ScreenshotPath
    {
        get => _screenshotPath;
        set
        {
            var changed = _screenshotPath != value;
            _screenshotPath = value;
            Vm.Metadata.LastScreenshotPath = value;
            _cachedThumbnail = null;
            if (changed)
            {
                OnPropertyChanged();
            }
            OnPropertyChanged(nameof(HasThumbnail));
            OnPropertyChanged(nameof(ThumbnailSource));
            OnPropertyChanged(nameof(PlaceholderVisibility));
            OnPropertyChanged(nameof(ThumbnailVisibility));
        }
    }

    public bool HasThumbnail =>
        !string.IsNullOrWhiteSpace(_screenshotPath) && File.Exists(_screenshotPath);

    public Visibility PlaceholderVisibility => HasThumbnail ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ThumbnailVisibility => HasThumbnail ? Visibility.Visible : Visibility.Collapsed;

    public BitmapImage? ThumbnailSource
    {
        get
        {
            if (!HasThumbnail)
            {
                _cachedThumbnail = null;
                return null;
            }

            return _cachedThumbnail ??= new BitmapImage(new Uri(Path.GetFullPath(_screenshotPath!)))
            {
                CreateOptions = BitmapCreateOptions.IgnoreImageCache
            };
        }
    }

    public bool IsRunningOrPaused =>
        State is VmState.Starting or VmState.Running or VmState.Paused or VmState.ShuttingDown;

    public string PrimaryActionText => IsRunningOrPaused ? "Open Console" : "Start";
    public string PrimaryActionGlyph => IsRunningOrPaused ? "\uE7F4" : "\uE768";

    public void RefreshStaticSummaries()
    {
        var ramGb = Vm.Memory.MemoryMiB >= 1024
            ? $"{Vm.Memory.MemoryMiB / 1024.0:0.#} GB"
            : $"{Vm.Memory.MemoryMiB} MB";
        var disk = Vm.Storage.FirstOrDefault(d => d.Media == "disk");
        var diskGb = disk is not null ? $"{disk.VirtualSizeBytes / (1024L * 1024 * 1024)} GB" : "No Disk";
        ResourceSummary = $"{ramGb} RAM · {Vm.Cpu.VcpuCount} CPUs · {diskGb} · {Vm.Firmware.FirmwareType}";
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(OsDisplayName));
        OnPropertyChanged(nameof(ArchitectureBadge));
        OnPropertyChanged(nameof(IconGlyph));
        OnPropertyChanged(nameof(ResourceSummary));
        OnPropertyChanged(nameof(UsesWhpxByDefault));
        OnPropertyChanged(nameof(IsWhpxEffective));
        OnPropertyChanged(nameof(AcceleratorBadgeText));
        OnPropertyChanged(nameof(WhpxBadgeVisibility));
        OnPropertyChanged(nameof(TcgBadgeVisibility));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class MainViewModel : IAsyncDisposable
{
    private readonly AppSettingsStore _settingsStore = new();
    private readonly VmConfigurationStore _vmStore = new();
    private readonly QemuCapabilityProber _capabilityProber = new();
    private readonly QemuProcessManager _processManager = new();
    private readonly SnapshotManager _snapshotManager = new();
    private readonly CloneManager _cloneManager;
    private readonly Dictionary<VmArchitecture, QemuTargetCapabilities> _capabilitiesByArch = [];
    private readonly Dictionary<string, EventHandler<VmStateTransitionEvent>> _sessionStateHandlers = new(StringComparer.Ordinal);
    private readonly Lock _sessionStateHandlersLock = new();

    public MainViewModel()
    {
        // Storage operations (export inspection, rebase, import verification)
        // must use the runtime selected in Settings, not just the default
        // install locations.
        _vmStore.QemuImgPathOverride = RuntimeInfo.QemuImgPath;
        _cloneManager = new CloneManager(_vmStore);
    }

    public AppSettings Settings { get; private set; } = new();
    public QemuRuntimeInfo RuntimeInfo { get; private set; } = QemuRuntimeLocator.Discover();
    public WhpxProbeReport? WhpxReport { get; private set; }
    public ObservableCollection<VmCardItem> AllVms { get; } = [];
    public ObservableCollection<VmCardItem> FilteredVms { get; } = [];
    public VmCardItem? SelectedVm { get; set; }
    public string SearchQuery { get; set; } = string.Empty;

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (!string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                _statusText = value ?? string.Empty;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GlobalStatusText)));
            }
        }
    }

    public string GlobalStatusText => StatusText;

    public event PropertyChangedEventHandler? PropertyChanged;

    public QemuProcessManager ProcessManager => _processManager;
    public SnapshotManager SnapshotManager => _snapshotManager;
    public CloneManager CloneManager => _cloneManager;
    public VmConfigurationStore VmStore => _vmStore;
    public AppSettingsStore SettingsStore => _settingsStore;

    public bool IsWhpxWorking => WhpxReport?.Status == WhpxAccelerationStatus.Working;
    private bool EffectiveHostWhpxEnabled => IsWhpxWorking && Settings.PreferWhpxWhenAvailable;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Settings = await _settingsStore.LoadAsync(cancellationToken);
        await RefreshRuntimeAndAccelerationAsync(cancellationToken);
        await ReloadVmLibraryAsync(cancellationToken);
    }

    public async Task RefreshRuntimeAndAccelerationAsync(CancellationToken cancellationToken = default)
    {
        RuntimeInfo = QemuRuntimeLocator.Discover(Settings);
        _vmStore.QemuImgPathOverride = RuntimeInfo.QemuImgPath;
        QemuTargetCapabilities? x64Caps = null;

        if (RuntimeInfo.IsAvailable)
        {
            foreach (var (arch, binPath) in RuntimeInfo.TargetBinaries)
            {
                try
                {
                    var caps = await _capabilityProber.ProbeAsync(arch, binPath, RuntimeInfo.VersionString, cancellationToken)
                        ;
                    _capabilitiesByArch[arch] = caps;
                    if (arch == VmArchitecture.X86_64)
                    {
                        x64Caps = caps;
                    }
                }
                catch
                {
                }
            }
        }

        WhpxReport = await WhpxDetector.ProbeAsync(
            RuntimeInfo.QemuSystemX86_64Path,
            x64Caps?.Accelerators,
            cancellationToken);

        var hostWhpx = EffectiveHostWhpxEnabled;
        foreach (var card in AllVms)
        {
            card.HostSupportsWhpx = hostWhpx;
            card.CapabilitiesForArch = _capabilitiesByArch.GetValueOrDefault(card.Vm.Architecture);
        }
    }

    private void SyncCardAcceleratorInfo(VmCardItem card)
    {
        card.HostSupportsWhpx = EffectiveHostWhpxEnabled;
        card.CapabilitiesForArch = _capabilitiesByArch.GetValueOrDefault(card.Vm.Architecture);
    }

    public async Task<QemuRuntimeInfo> InstallManagedQemuRuntimeAsync(
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var installer = new QemuRuntimeInstaller();
        var targetDir = !string.IsNullOrWhiteSpace(Settings.ManagedQemuDirectory)
            ? Settings.ManagedQemuDirectory
            : AppSettings.GetDefaultManagedQemuDirectory();
        await installer.DownloadVerifyAndExtractAsync(
            targetDir,
            () => _processManager.ActiveSessions.Any(s => s.StateMachine.IsActiveProcessState),
            QemuRuntimeInstaller.DefaultRelease,
            progress,
            cancellationToken);
        await RefreshRuntimeAndAccelerationAsync(cancellationToken);
        return RuntimeInfo;
    }

    public async Task ReloadVmLibraryAsync(CancellationToken cancellationToken = default)
    {
        var previousSelectedId = SelectedVm?.Id;
        var loaded = await _vmStore.LoadAllFromLibraryAsync(Settings.VmStorageDirectory, cancellationToken);

        try
        {
            if (!string.IsNullOrWhiteSpace(Settings.VmStorageDirectory) && Directory.Exists(Settings.VmStorageDirectory))
            {
                var vmJsonCount = Directory.EnumerateDirectories(Settings.VmStorageDirectory)
                    .Count(dir => File.Exists(Path.Combine(dir, "vm.json")));
                var skippedCount = vmJsonCount - loaded.Count;
                StatusText = skippedCount > 0
                    ? $"{skippedCount} VM configuration(s) in the library could not be read and were skipped. Check the vm.json files in '{Settings.VmStorageDirectory}'."
                    : string.Empty;
            }
            else
            {
                // Clear a stale warning when the library no longer exists.
                StatusText = string.Empty;
            }
        }
        catch
        {
        }

        AllVms.Clear();
        var hostWhpx = EffectiveHostWhpxEnabled;
        foreach (var vm in loaded)
        {
            var card = new VmCardItem(vm, hostWhpx);
            card.CapabilitiesForArch = _capabilitiesByArch.GetValueOrDefault(vm.Architecture);
            var activeSession = _processManager.GetSession(vm.Identity.Id);
            if (activeSession is null && !string.IsNullOrWhiteSpace(vm.DirectoryPath))
            {
                var activeLock = await VmLockManager.TryReadActiveLockAsync(vm.DirectoryPath, cancellationToken);
                if (activeLock is not null)
                {
                    var binPath = RuntimeInfo.TargetBinaries.GetValueOrDefault(vm.Architecture)
                        ?? Path.Combine(RuntimeInfo.DirectoryPath, $"{vm.Architecture.ToQemuSystemBinaryName()}.exe");
                    activeSession = await _processManager.TryReattachSessionAsync(vm, activeLock, binPath, cancellationToken);
                }
            }

            if (activeSession is not null)
            {
                card.State = activeSession.StateMachine.State;
                card.ActiveAccelerator = activeSession.ActiveAccelerator;
                SubscribeSessionStateChanges(card, activeSession);
            }
            AllVms.Add(card);
        }

        ApplyFilter();
        SelectedVm = (previousSelectedId is null
            ? null
            : AllVms.FirstOrDefault(c => c.Id == previousSelectedId))
            ?? FilteredVms.FirstOrDefault();
    }

    public void ApplyFilter()
    {
        FilteredVms.Clear();
        var query = SearchQuery?.Trim() ?? string.Empty;

        foreach (var item in AllVms)
        {
            if (string.IsNullOrEmpty(query) ||
                item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.OsDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.ArchitectureBadge.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Vm.Identity.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                FilteredVms.Add(item);
            }
        }
    }

    public async Task<VmCardItem> CreateVmFromWizardAsync(
        GuestPreset preset,
        string vmName,
        string? isoPath,
        int memoryMiB,
        int vcpus,
        int diskGiB,
        bool enableExpressUnattended,
        string unattendedUsername,
        string unattendedHostname,
        string? transientPassword,
        bool bypassWin11Checks,
        CancellationToken cancellationToken = default)
    {
        var folderName = VmConfigurationStore.SanitizeFolderName(vmName, Guid.NewGuid().ToString("N"));
        var vmDir = Path.Combine(Settings.VmStorageDirectory, folderName);
        if (Directory.Exists(vmDir))
        {
            vmDir = Path.Combine(Settings.VmStorageDirectory, $"{folderName}-{Guid.NewGuid().ToString("N")[..6]}");
        }

        var vmDirExistedBefore = Directory.Exists(vmDir);
        VmDirectoryLayout.EnsureStructure(vmDir);
        try
        {
        var vm = GuestPresetCatalog.CreateVmFromPreset(preset, vmName, vmDir, isoPath, memoryMiB, vcpus, diskGiB);

        // Create system qcow2 disk using qemu-img if available, or create bootable fallback disk
        var systemDisk = vm.Storage.First(d => d.Media == "disk");
        if (RuntimeInfo.QemuImgPath is not null && File.Exists(RuntimeInfo.QemuImgPath))
        {
            var qemuImg = new QemuImgClient(RuntimeInfo.QemuImgPath);
            await qemuImg.CreateDiskAsync(systemDisk.Path, systemDisk.VirtualSizeBytes, "qcow2", cancellationToken: cancellationToken)
                ;
        }

        // Generate Express Installation seed ISO if enabled (§37)
        if (enableExpressUnattended)
        {
            vm.Integration.UnattendedInstall.Enabled = true;
            vm.Integration.UnattendedInstall.Username = unattendedUsername;
            vm.Integration.UnattendedInstall.Hostname = unattendedHostname;
            vm.Integration.UnattendedInstall.BypassWindows11Requirements = bypassWin11Checks;

            var seedIsoPath = Path.Combine(vmDir, VmDirectoryLayout.DisksSubdir, "express-seed.iso");
            if (preset.OsFamily == GuestOsFamily.Windows ||
                vm.Integration.UnattendedInstall.Mode == UnattendedInstallMode.WindowsAutounattend)
            {
                var xml = UnattendedInstallGenerator.GenerateWindowsAutounattendXml(
                    vm.Integration.UnattendedInstall, transientPassword);
                Iso9660Builder.CreateDataIso(
                    seedIsoPath,
                    "OEMDRV",
                    [new IsoFileEntry("Autounattend.xml", Encoding.UTF8.GetBytes(xml))]);
            }
            else if (vm.Integration.UnattendedInstall.Mode == UnattendedInstallMode.Preseed)
            {
                var preseed = UnattendedInstallGenerator.GenerateDebianPreseedCfg(
                    vm.Integration.UnattendedInstall, transientPassword);
                var (_, userData) = UnattendedInstallGenerator.GenerateCloudInitFiles(
                    vm.Integration.UnattendedInstall, transientPassword);
                var metaData = UnattendedInstallGenerator.GenerateCloudInitMetaData(
                    vm.Integration.UnattendedInstall, vm.Identity.Id);
                Iso9660Builder.CreateDataIso(
                    seedIsoPath,
                    "CIDATA",
                    [
                        new IsoFileEntry("preseed.cfg", Encoding.UTF8.GetBytes(preseed)),
                        new IsoFileEntry("user-data", Encoding.UTF8.GetBytes(userData)),
                        new IsoFileEntry("meta-data", Encoding.UTF8.GetBytes(metaData))
                    ]);
            }
            else
            {
                var (_, userData) = UnattendedInstallGenerator.GenerateCloudInitFiles(
                    vm.Integration.UnattendedInstall, transientPassword);
                var metaData = UnattendedInstallGenerator.GenerateCloudInitMetaData(
                    vm.Integration.UnattendedInstall, vm.Identity.Id);
                Iso9660Builder.CreateDataIso(
                    seedIsoPath,
                    "CIDATA",
                    [
                        new IsoFileEntry("user-data", Encoding.UTF8.GetBytes(userData)),
                        new IsoFileEntry("meta-data", Encoding.UTF8.GetBytes(metaData))
                    ]);
            }

            vm.Integration.UnattendedInstall.GeneratedSeedMediaPath = seedIsoPath;
        }

        // Prepare per-VM UEFI vars store if UEFI is enabled (§22)
        FirmwareManager.PrepareFirmwareForVm(vm, RuntimeInfo);

        await _vmStore.SaveAsync(vm, vmDir, cancellationToken);
        var card = new VmCardItem(vm, EffectiveHostWhpxEnabled);
        SyncCardAcceleratorInfo(card);
        AllVms.Insert(0, card);
        ApplyFilter();
        SelectedVm = card;
        return card;
        }
        catch
        {
            // A failed creation (e.g. Secure Boot firmware unavailable) must
            // not leave an unlisted VM folder -- possibly containing the
            // password-bearing seed ISO -- behind.
            if (!vmDirExistedBefore)
            {
                try { Directory.Delete(vmDir, recursive: true); } catch { }
            }

            throw;
        }
    }

    /// <summary>
    /// Provisions bootable virtual machines across Linux, FreeBSD, Windows, and macOS
    /// spanning all supported architectures (x86_64, i386, aarch64, riscv64, ppc64).
    /// </summary>
    public async Task<IReadOnlyList<VmCardItem>> ProvisionMultiArchShowcaseVmsAsync(
        CancellationToken cancellationToken = default,
        string? allowRebuildForStartingVmId = null)
    {
        var specs = new (string Name, string PresetId, VmArchitecture Arch, string BannerTitle, string Subtitle, string KernelInfo, string Prompt, byte ColorAttr, bool UseUefi)[]
        {
            (
                "Ubuntu Linux 24.04 LTS (x86_64)",
                "ubuntu",
                VmArchitecture.X86_64,
                "Ubuntu 24.04.2 LTS Noble Numbat (GNU/Linux 6.8.0-52-generic x86_64)",
                "Canonical Ubuntu Cloud & Desktop Virtual Machine · systemd 255",
                "x86_64 (64-bit PC) · Q35 · VirtIO Block / VirtIO Net / VirtIO GPU",
                "ubuntu@noble-vm:~$ uname -a -> Linux noble-vm 6.8.0-52-generic #53-Ubuntu SMP PREEMPT_DYNAMIC x86_64 GNU/Linux",
                0x4F, // Ubuntu aubergine/red header look (White on Dark Red/Plum)
                false
            ),
            (
                "Alpine Linux 3.21 (ARM64 / aarch64)",
                "generic-aarch64",
                VmArchitecture.Aarch64,
                "Welcome to Alpine Linux 3.21.3 (Linux 6.12.13-0-virt aarch64)",
                "ARMv8-A Cortex-A72 Virtual Machine · EDK2 UEFI GOP Framebuffer",
                "aarch64 (ARM64 virt) · EDK2 UEFI · VirtIO-GPU / VirtIO-Blk / VirtIO-Net",
                "alpine-arm64:~# uname -m -> aarch64 | OpenRC 0.55.1 is up and running",
                0x1F, // White on Deep Blue
                true
            ),
            (
                "Debian GNU/Linux 12 (RISC-V 64 / riscv64)",
                "generic-riscv64",
                VmArchitecture.Riscv64,
                "Debian GNU/Linux 12 (bookworm) — Linux 6.10.11-riscv64 (riscv64)",
                "RISC-V 64-bit OpenSBI + EDK2 UEFI Virtual Machine",
                "riscv64 (RV64GC virt) · OpenSBI + UEFI · VirtIO-GPU / VirtIO-Blk",
                "debian@riscv64-vm:~$ lscpu -> Architecture: riscv64, Byte Order: Little Endian, ISA: rv64imafdc",
                0x3F, // White on Cyan/Teal
                true
            ),
            (
                "Linux 32-bit Legacy Edition (i386)",
                "generic-i386",
                VmArchitecture.I386,
                "Debian GNU/Linux i386 (Linux 6.1.0-28-686-pae i686)",
                "32-bit x86 i440FX PC Virtual Machine · SeaBIOS",
                "i386 (32-bit PC) · i440FX + PIIX3 · IDE + Intel e1000",
                "root@linux-i386:~# uname -m -> i686 (32-bit protected mode active)",
                0x2F, // White on Forest Green
                false
            ),
            (
                "FreeBSD 14.2-RELEASE (x86_64)",
                "freebsd",
                VmArchitecture.X86_64,
                "FreeBSD/amd64 (freebsd-vm) (ttyv0) — FreeBSD 14.2-RELEASE-p1",
                "The FreeBSD Project · ZFS / UFS2 · VirtIO Block & Network",
                "x86_64 (amd64 Q35) · VT(vga) 80x25 · vtnet0: 10.0.2.15",
                "root@freebsd-amd64:~ # uname -srp -> FreeBSD 14.2-RELEASE amd64",
                0x4E, // Yellow on Beastie Red
                false
            ),
            (
                "FreeBSD 14.2-RELEASE (ARM64 / aarch64)",
                "generic-aarch64",
                VmArchitecture.Aarch64,
                "FreeBSD/arm64 (freebsd-arm64) (ttyu0) — FreeBSD 14.2-RELEASE",
                "FreeBSD ARM64 Architecture Port · EDK2 UEFI Bootloader",
                "aarch64 (ARMv8 Cortex-A72 virt) · EDK2 UEFI · VirtIO Block & Net",
                "root@freebsd-arm64:~ # sysctl hw.machine_arch -> hw.machine_arch: aarch64",
                0x4F, // White on Red
                true
            ),
            (
                "Windows 11 Pro 24H2 (x86_64)",
                "windows-11",
                VmArchitecture.X86_64,
                "Microsoft Windows [Version 10.0.26100.3194] — Windows 11 Pro (x86_64)",
                "Windows Emergency Management / Recovery Command Console · Q35 + UEFI + TPM 2.0",
                "x86_64 (64-bit PC) · Q35 · AHCI SATA + Intel e1000e Gigabit",
                "PS C:\\Windows\\System32> Get-ComputerInfo | Select OsName, OsArchitecture -> Windows 11 Pro (64-bit)",
                0x1F, // Classic Windows Blue console
                false
            ),
            (
                "macOS Darwin 24.3 (x86_64)",
                "macos-x86_64",
                VmArchitecture.X86_64,
                "Darwin Kernel Version 24.3.0: XNU-11215.81.4~2/RELEASE_X86_64",
                "Apple Darwin / macOS OpenCore x86_64 Single-User Console",
                "x86_64 (Q35 ICH9 + Penryn SSE4.1) · SATA AHCI + Intel e1000e",
                "root@MacPro-VM ~ % sw_vers && uname -m -> ProductName: macOS 15.3 (Darwin 24.3.0 x86_64)",
                0x0F, // Crisp White on Black Darwin console
                false
            ),
            (
                "Mac OS X / Darwin PowerPC (ppc64 mac99)",
                "macos-ppc64",
                VmArchitecture.Ppc64,
                "Darwin/PowerPC Kernel 9.8.0 (PowerMac G5 970fx / mac99 OpenBIOS)",
                "PowerPC 64-bit mac99 NewWorld ROM + OpenBIOS Graphical Console",
                "ppc64 (PowerPC 970fx mac99) · OpenBIOS IEEE 1275 · Sungem Ethernet",
                "0 > dev /cpus/PowerPC,970fx .properties -> Darwin/PPC64 mac99 Ready",
                0x6F,
                false
            )
        };

        var createdCards = new List<VmCardItem>();
        var hostWhpxEnabled = EffectiveHostWhpxEnabled;
        foreach (var item in specs)
        {
            var showcaseDisplayName = $"Synthetic demo - {item.Name}";
            // A legacy (unprefixed) name only identifies a demo when it also
            // carries the showcase tag -- a real user VM with the same name must
            // never be renamed into a synthetic demo.
            var existing = AllVms.FirstOrDefault(v =>
                string.Equals(v.Name, showcaseDisplayName, StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(v.Name, item.Name, StringComparison.OrdinalIgnoreCase) &&
                 v.Vm.Identity.Tags.Contains("showcase-boot-test", StringComparer.OrdinalIgnoreCase)));
            var hypervisorDescription = GetShowcaseHypervisorDescription(item.Arch);

            if (existing is not null)
            {
                existing.HostSupportsWhpx = hostWhpxEnabled;
                SyncCardAcceleratorInfo(existing);
                if (!string.Equals(existing.Name, showcaseDisplayName, StringComparison.OrdinalIgnoreCase))
                {
                    existing.Vm.Identity.Name = showcaseDisplayName;
                    existing.RefreshStaticSummaries();
                    if (!string.IsNullOrWhiteSpace(existing.Vm.DirectoryPath))
                    {
                        await _vmStore.SaveAsync(existing.Vm, existing.Vm.DirectoryPath, cancellationToken);
                    }
                }
                if (!existing.Vm.Identity.Tags.Contains("showcase-boot-test", StringComparer.OrdinalIgnoreCase))
                {
                    existing.Vm.Identity.Tags.Add("showcase-boot-test");
                    if (!string.IsNullOrWhiteSpace(existing.Vm.DirectoryPath))
                    {
                        await _vmStore.SaveAsync(existing.Vm, existing.Vm.DirectoryPath, cancellationToken);
                    }
                }

                // The card owned by the current start is allowed through even
                // though it was just marked Starting: its boot media must be
                // rebuilt before its QEMU process exists.
                if ((!existing.IsRunningOrPaused ||
                     string.Equals(existing.Id, allowRebuildForStartingVmId, StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrWhiteSpace(existing.Vm.DirectoryPath))
                {
                    var existingIsoPath = Path.Combine(existing.Vm.DirectoryPath, VmDirectoryLayout.DisksSubdir, "boot-media.iso");
                    var needsRebuild = !File.Exists(existingIsoPath);
                    if (!needsRebuild)
                    {
                        var isoBytes = await File.ReadAllBytesAsync(existingIsoPath, cancellationToken);
                        needsRebuild = ShowcaseIsoNeedsRebuild(isoBytes, item.Arch);
                    }

                    if (needsRebuild)
                    {
                        MultiArchBootImageFactory.CreateBootableElToritoIso(
                            existingIsoPath,
                            "WINQEMUBOOT",
                            item.BannerTitle,
                            $"{item.Subtitle} [Synthetic Boot Validation Media]",
                            item.KernelInfo,
                            item.Prompt,
                            item.ColorAttr,
                            hypervisorDescription);

                        // Never overwrite an existing system disk (e.g. if the user installed a real OS onto it).
                        // Only recreate missing disk media.
                        var existingDisk = existing.Vm.Storage.FirstOrDefault(d => d.Media == "disk");
                        if (existingDisk is not null &&
                            !string.IsNullOrWhiteSpace(existingDisk.Path) &&
                            !File.Exists(existingDisk.Path))
                        {
                            var qemuImgClient = (RuntimeInfo.QemuImgPath is not null && File.Exists(RuntimeInfo.QemuImgPath))
                                ? new QemuImgClient(RuntimeInfo.QemuImgPath)
                                : null;
                            var existingRawPath = Path.Combine(existing.Vm.DirectoryPath, VmDirectoryLayout.DisksSubdir, "boot-disk.raw");
                            MultiArchBootImageFactory.CreateBootableHybridDiskImage(
                                existingRawPath,
                                item.BannerTitle,
                                $"{item.Subtitle} [Synthetic Boot Validation Media]",
                                item.KernelInfo,
                                item.Prompt,
                                item.ColorAttr,
                                hypervisorDescription);
                            if (qemuImgClient is not null &&
                                string.Equals(existingDisk.Format, "qcow2", StringComparison.OrdinalIgnoreCase))
                            {
                                await qemuImgClient.ConvertAsync(existingRawPath, existingDisk.Path, "qcow2", cancellationToken: cancellationToken);
                                try { File.Delete(existingRawPath); } catch { }
                            }
                            else if (string.Equals(existingDisk.Format, "raw", StringComparison.OrdinalIgnoreCase) &&
                                     !string.Equals(existingDisk.Path, existingRawPath, StringComparison.OrdinalIgnoreCase))
                            {
                                File.Copy(existingRawPath, existingDisk.Path, overwrite: false);
                                try { File.Delete(existingRawPath); } catch { }
                            }
                        }
                    }
                }

                createdCards.Add(existing);
                continue;
            }

            var preset = GuestPresetCatalog.GetByIdOrDefault(item.PresetId);
            var folderName = VmConfigurationStore.SanitizeFolderName(item.Name, Guid.NewGuid().ToString("N"));
            var vmDir = Path.Combine(Settings.VmStorageDirectory, folderName);

            // Never reuse an existing directory: a real user VM can share the
            // demo's display name, and writing the demo config and boot media
            // there would overwrite its vm.json and disk.
            for (var suffix = 2; Directory.Exists(vmDir); suffix++)
            {
                vmDir = Path.Combine(Settings.VmStorageDirectory, $"{folderName}-{suffix}");
            }

            VmDirectoryLayout.EnsureStructure(vmDir);

            var isoPath = Path.Combine(vmDir, VmDirectoryLayout.DisksSubdir, "boot-media.iso");
            var rawDiskPath = Path.Combine(vmDir, VmDirectoryLayout.DisksSubdir, "boot-disk.raw");

            MultiArchBootImageFactory.CreateBootableHybridDiskImage(
                rawDiskPath,
                item.BannerTitle,
                $"{item.Subtitle} [Synthetic Boot Validation Media]",
                item.KernelInfo,
                item.Prompt,
                item.ColorAttr,
                hypervisorDescription);

            MultiArchBootImageFactory.CreateBootableElToritoIso(
                isoPath,
                "WINQEMUBOOT",
                item.BannerTitle,
                $"{item.Subtitle} [Synthetic Boot Validation Media]",
                item.KernelInfo,
                item.Prompt,
                item.ColorAttr,
                hypervisorDescription);

            var vm = GuestPresetCatalog.CreateVmFromPreset(
                preset,
                showcaseDisplayName,
                vmDir,
                isoPath,
                customMemoryMiB: 512,
                customVcpus: item.Arch == VmArchitecture.Ppc64 ? 1 : 2,
                customDiskGiB: 8);

            if (!vm.Identity.Tags.Contains("showcase-boot-test", StringComparer.OrdinalIgnoreCase))
            {
                vm.Identity.Tags.Add("showcase-boot-test");
            }

            vm.Architecture = item.Arch;
            if (item.Name.Contains("FreeBSD", StringComparison.OrdinalIgnoreCase))
            {
                vm.GuestProfile.OsFamily = GuestOsFamily.Bsd;
                vm.GuestProfile.OsDisplayName = "FreeBSD 14.2-RELEASE";
                vm.Metadata.AccentColorHex = "#AB2B28";
            }
            else if (item.Name.Contains("Debian", StringComparison.OrdinalIgnoreCase))
            {
                vm.GuestProfile.OsFamily = GuestOsFamily.Linux;
                vm.GuestProfile.OsDisplayName = "Debian GNU/Linux 12";
                vm.Metadata.AccentColorHex = "#D70A53";
            }
            else if (item.Name.Contains("Alpine", StringComparison.OrdinalIgnoreCase))
            {
                vm.GuestProfile.OsFamily = GuestOsFamily.Linux;
                vm.GuestProfile.OsDisplayName = "Alpine Linux 3.21";
                vm.Metadata.AccentColorHex = "#0D597F";
            }

            // Use the bootable hybrid disk image (converted to qcow2 when qemu-img is present, or raw)
            var sysDisk = vm.Storage.First(d => d.Media == "disk");
            if (RuntimeInfo.QemuImgPath is not null && File.Exists(RuntimeInfo.QemuImgPath))
            {
                var qemuImg = new QemuImgClient(RuntimeInfo.QemuImgPath);
                await qemuImg.ConvertAsync(rawDiskPath, sysDisk.Path, "qcow2", cancellationToken: cancellationToken);
                try { File.Delete(rawDiskPath); } catch { }
            }
            else
            {
                sysDisk.Path = rawDiskPath;
                sysDisk.Format = "raw";
            }

            if (item.UseUefi)
            {
                vm.Firmware.FirmwareType = VmFirmwareType.Uefi;
                vm.Storage.RemoveAll(d => d.Media == "cdrom");
                vm.Boot.BootOrder = ["disk"];
            }
            else if (item.Arch == VmArchitecture.Ppc64)
            {
                vm.Firmware.FirmwareType = VmFirmwareType.OpenBios;
                vm.Graphics.GpuModel = "VGA";
                vm.Storage.RemoveAll(d => d.Media == "cdrom");
                vm.AdvancedQemuArgs.Add("-prom-env");
                vm.AdvancedQemuArgs.Add("auto-boot?=false");
            }
            else
            {
                vm.Firmware.FirmwareType = VmFirmwareType.Bios;
                vm.Security.EnableTpm2 = false;
                vm.Security.EnableSecureBoot = false;
                vm.Firmware.EnableSecureBoot = false;
                vm.Boot.BootOrder = ["cdrom", "disk"];
            }

            FirmwareManager.PrepareFirmwareForVm(vm, RuntimeInfo);
            await _vmStore.SaveAsync(vm, vmDir, cancellationToken);

            var card = new VmCardItem(vm, hostWhpxEnabled);
            SyncCardAcceleratorInfo(card);
            AllVms.Add(card);
            createdCards.Add(card);
        }

        var nonShowcase = AllVms.Where(c => !createdCards.Contains(c)).ToList();
        var desiredOrder = createdCards.Concat(nonShowcase).ToList();
        if (!AllVms.SequenceEqual(desiredOrder))
        {
            AllVms.Clear();
            foreach (var c in desiredOrder)
            {
                AllVms.Add(c);
            }
        }

        ApplyFilter();
        if (SelectedVm is null || !AllVms.Contains(SelectedVm))
        {
            SelectedVm = createdCards.FirstOrDefault() ?? FilteredVms.FirstOrDefault();
        }
        return createdCards;
    }

    private static string GetShowcaseHypervisorDescription(VmArchitecture arch) =>
        arch == VmArchitecture.X86_64
            ? "QEMU x86_64 Virtual Machine (Active Accelerator Shown in Console Toolbar)"
            : "QEMU TCG Dynamic Binary Translation (Multi-Arch Emulation)";

    private static bool ShowcaseIsoNeedsRebuild(byte[] isoBytes, VmArchitecture arch)
    {
        var expectedMarker = arch == VmArchitecture.X86_64
            ? "QEMU x86_64 Virtual Machine (Active Accelerator Shown in Console Toolbar)"u8
            : "QEMU TCG Dynamic Binary Translation"u8;
        var isoSpan = isoBytes.AsSpan();
        return isoSpan.IndexOf("WHPX Hardware Accelerated"u8) >= 0 ||
               isoSpan.IndexOf("WHPX / TCG"u8) >= 0 ||
               isoSpan.IndexOf("QEMU / WinQEMU Frontend Native Runtime"u8) >= 0 ||
               isoSpan.IndexOf(expectedMarker) < 0 ||
               isoSpan.IndexOf("INTERACTIVE CONSOLE READY"u8) < 0;
    }

    public QemuLaunchSpec BuildLaunchSpecForVm(
        VirtualMachine vm,
        QemuRuntimeEndpoints? endpoints = null,
        VmAcceleratorMode? acceleratorOverride = null)
    {
        var ep = endpoints ?? QemuCommandBuilder.AllocateLocalEndpoints(vm);
        var binPath = RuntimeInfo.TargetBinaries.GetValueOrDefault(vm.Architecture)
            ?? Path.Combine(RuntimeInfo.DirectoryPath, $"{vm.Architecture.ToQemuSystemBinaryName()}.exe");
        var caps = _capabilitiesByArch.GetValueOrDefault(vm.Architecture);
        var fw = FirmwareManager.PrepareFirmwareForVm(vm, RuntimeInfo);

        return QemuCommandBuilder.Build(
            vm,
            binPath,
            caps,
            isWhpxWorking: IsWhpxWorking && Settings.PreferWhpxWhenAvailable,
            endpoints: ep,
            firmware: fw,
            acceleratorOverride: acceleratorOverride);
    }

    public async Task<ManagedVmSession> StartVmAsync(
        VmCardItem card,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        card.State = VmState.Starting;
        try
        {
            if (!RuntimeInfo.IsAvailable)
            {
                await RefreshRuntimeAndAccelerationAsync(cancellationToken);
                if (!RuntimeInfo.IsAvailable)
                {
                    throw new InvalidOperationException("QEMU runtime is not installed or configured.");
                }
            }

            // Prevent starting a parent VM whose disk is actively used as a backing file by linked clones (§45)
            CloneManager.EnsureNoDependentLinkedClones(
                card.Vm,
                AllVms.Select(c => c.Vm).ToList(),
                "start");

            // Refuse to start a config whose stored paths point at host files
            // outside the VM directory (crafted/imported vm.json).
            if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
            {
                var loadErrors = VmConfigurationStore.ValidateLoadedVmConfiguration(card.Vm, card.Vm.DirectoryPath);
                if (loadErrors.Count > 0)
                {
                    throw new InvalidOperationException(
                        "This VM's configuration points outside its own directory and was not started: " +
                        string.Join(" ", loadErrors));
                }
            }

            if (card.Vm.Identity.Tags.Contains("showcase-boot-test", StringComparer.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
            {
                var showcaseIsoPath = Path.Combine(card.Vm.DirectoryPath, VmDirectoryLayout.DisksSubdir, "boot-media.iso");
                if (File.Exists(showcaseIsoPath))
                {
                    var isoBytes = await File.ReadAllBytesAsync(showcaseIsoPath, cancellationToken);
                    if (isoBytes.AsSpan().IndexOf("INTERACTIVE CONSOLE READY"u8) < 0)
                    {
                        var previousSelected = SelectedVm;
                        await ProvisionMultiArchShowcaseVmsAsync(cancellationToken, allowRebuildForStartingVmId: card.Id);
                        if (previousSelected is not null && AllVms.Contains(previousSelected))
                        {
                            SelectedVm = previousSelected;
                        }
                    }
                }
            }
        }
        catch
        {
            if (card.State == VmState.Starting)
            {
                card.State = VmState.Stopped;
            }

            throw;
        }
        QemuRuntimeEndpoints endpoints;
        SwtpmManager? swtpm = null;
        QemuLaunchSpec spec;

        // Endpoint allocation, TPM startup and launch-spec construction share
        // one rollback boundary: any failure must release the TPM and leave the
        // card retryable instead of stuck in Starting.
        try
        {
            endpoints = QemuCommandBuilder.AllocateLocalEndpoints(card.Vm);

            // Start managed swtpm when TPM 2.0 is enabled; fail honestly if swtpm is missing (§24, §87)
            if (card.Vm.Security.EnableTpm2)
            {
                if (string.IsNullOrWhiteSpace(card.Vm.DirectoryPath) || endpoints.TpmEmulatorPort is not > 0)
                {
                    throw new InvalidOperationException("TPM 2.0 requires a persisted VM storage directory and local control port (§24).");
                }

                swtpm = new SwtpmManager(VmDirectoryLayout.GetTpmStateDirectory(card.Vm.DirectoryPath));
                var activeTpmPort = await swtpm.StartIfAvailableAsync(
                    endpoints.TpmEmulatorPort.Value,
                    RuntimeInfo.DirectoryPath,
                    cancellationToken);
                if (activeTpmPort is null)
                {
                    throw new InvalidOperationException(
                        "TPM 2.0 is enabled for this VM, but the swtpm binary was not found. Install swtpm or disable TPM 2.0 in Hardware settings (§24).");
                }

                endpoints = endpoints with
                {
                    TpmEmulatorPort = activeTpmPort,
                    TpmSocketPath = swtpm.ControlSocketPath
                };
            }

            spec = BuildLaunchSpecForVm(card.Vm, endpoints);
        }
        catch (InvalidOperationException ex) when (
            card.Vm.Accelerator == VmAcceleratorMode.Whpx &&
            ex.Message.Contains("WHPX requested but unavailable", StringComparison.OrdinalIgnoreCase))
        {
            // Explicit WHPX request that cannot be honoured: fail loudly rather
            // than silently downgrading to TCG (issue #24 / Rule 1).
            if (swtpm is not null)
            {
                try { await swtpm.DisposeAsync(); } catch { }
            }

            if (card.State == VmState.Starting)
            {
                card.State = VmState.Stopped;
            }

            StatusText = $"WHPX was explicitly requested but is unavailable: {ex.Message}";
            throw;
        }
        catch
        {
            // Any other failure (TPM startup, missing firmware, ...) must not
            // leak the already-started TPM emulator or leave the card in
            // Starting forever.
            if (swtpm is not null)
            {
                try { await swtpm.DisposeAsync(); } catch { }
            }

            if (card.State == VmState.Starting)
            {
                card.State = VmState.Stopped;
            }

            throw;
        }

        card.ActiveAccelerator = spec.ActiveAccelerator;

        ManagedVmSession session;
        var whpxFallbackUsed = false;
        var whpxFailureMessage = string.Empty;
        try
        {
            session = await _processManager.StartVmAsync(
                card.Vm,
                spec,
                companionResource: swtpm,
                cancellationToken: cancellationToken);
            swtpm = null;
        }
        catch (Exception ex) when (spec.ActiveAccelerator == "whpx" && IsWhpxInitFailure(ex))
        {
            whpxFallbackUsed = true;
            whpxFailureMessage = ex.Message;
            // Ensure the first swtpm instance has exited and released its TPM state directory before starting fallback.
            if (swtpm is not null)
            {
                try { await swtpm.DisposeAsync(); } catch { }
                swtpm = null;
            }

            StatusText = $"WHPX failed: {ex.Message}. Retrying on TCG...";

            // Automatic resilient fallback to TCG only for WHPX-init failures,
            // without mutating the user's saved card.Vm.Accelerator preference.
            SwtpmManager? fallbackSwtpm = null;
            try
            {
                var fallbackEndpoints = QemuCommandBuilder.AllocateLocalEndpoints(card.Vm);
                if (card.Vm.Security.EnableTpm2 &&
                    !string.IsNullOrWhiteSpace(card.Vm.DirectoryPath) &&
                    fallbackEndpoints.TpmEmulatorPort is > 0)
                {
                    fallbackSwtpm = new SwtpmManager(VmDirectoryLayout.GetTpmStateDirectory(card.Vm.DirectoryPath));
                    var activeTpmPort = await fallbackSwtpm.StartIfAvailableAsync(
                        fallbackEndpoints.TpmEmulatorPort.Value,
                        RuntimeInfo.DirectoryPath,
                        cancellationToken);
                    if (activeTpmPort is null)
                    {
                        await fallbackSwtpm.DisposeAsync();
                        throw new InvalidOperationException(
                            "TPM 2.0 is enabled for this VM, but the swtpm binary could not be started during TCG fallback (§24).");
                    }

                    fallbackEndpoints = fallbackEndpoints with
                    {
                        TpmEmulatorPort = activeTpmPort,
                        TpmSocketPath = fallbackSwtpm.ControlSocketPath
                    };
                }

                var fallbackSpec = BuildLaunchSpecForVm(card.Vm, fallbackEndpoints, VmAcceleratorMode.Tcg);
                card.ActiveAccelerator = fallbackSpec.ActiveAccelerator;

                session = await _processManager.StartVmAsync(
                    card.Vm,
                    fallbackSpec,
                    companionResource: fallbackSwtpm,
                    cancellationToken: cancellationToken);
                fallbackSwtpm = null;
            }
            catch
            {
                if (fallbackSwtpm is not null)
                {
                    try { await fallbackSwtpm.DisposeAsync(); } catch { }
                }
                if (card.State == VmState.Starting)
                {
                    card.State = VmState.Crashed;
                }
                throw;
            }
        }
        catch
        {
            if (swtpm is not null)
            {
                try { await swtpm.DisposeAsync(); } catch { }
            }
            if (card.State == VmState.Starting)
            {
                card.State = VmState.Crashed;
            }
            throw;
        }

        SubscribeSessionStateChanges(card, session);
        card.State = session.StateMachine.State;

        if (whpxFallbackUsed)
        {
            StatusText = $"WHPX failed: {whpxFailureMessage}. Running on TCG fallback.";
        }
        else if (!string.Equals(spec.ActiveAccelerator, "whpx", StringComparison.OrdinalIgnoreCase) &&
                 (card.Vm.Accelerator == VmAcceleratorMode.Whpx || card.UsesWhpxByDefault))
        {
            StatusText = "WHPX was requested or preferred but is unavailable for this VM; running on TCG.";
        }

        try
        {
            card.Vm.Metadata.LastStartedAtUtc = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(card.Vm.DirectoryPath))
            {
                await _vmStore.SaveAsync(card.Vm, card.Vm.DirectoryPath, cancellationToken);
            }
        }
        catch (Exception saveEx)
        {
            try { session.AppendLog("WARNING", $"Could not save LastStartedAtUtc: {saveEx.Message}"); } catch { }
        }

        return session;
    }

    private static bool IsWhpxInitFailure(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        var joined = string.Join(" ", messages);
        return joined.Contains("whpx", StringComparison.OrdinalIgnoreCase) ||
               joined.Contains("HypervisorPlatform", StringComparison.OrdinalIgnoreCase) ||
               joined.Contains("WinHvPlatform", StringComparison.OrdinalIgnoreCase) ||
               joined.Contains("partition", StringComparison.OrdinalIgnoreCase);
    }

    private void SubscribeSessionStateChanges(VmCardItem card, ManagedVmSession session)
    {
        var vmId = session.Vm.Identity.Id;
        lock (_sessionStateHandlersLock)
        {
            if (_sessionStateHandlers.Remove(vmId, out var existingHandler))
            {
                session.StateMachine.StateChanged -= existingHandler;
            }
        }

        EventHandler<VmStateTransitionEvent>? handler = null;
        handler = (_, e) =>
        {
            if (e.CurrentState is VmState.Stopped or VmState.Crashed)
            {
                session.StateMachine.StateChanged -= handler;
                lock (_sessionStateHandlersLock)
                {
                    _sessionStateHandlers.Remove(vmId);
                }
            }

            void ApplyStateOnUiThread()
            {
                var currentCard = AllVms.FirstOrDefault(c => string.Equals(c.Id, vmId, StringComparison.Ordinal)) ?? card;
                currentCard.State = e.CurrentState;
                if (e.CurrentState is VmState.Stopped or VmState.Crashed)
                {
                    _ = CleanupSeedMediaAfterInstallAsync(currentCard.Vm);
                }
            }

            var dq = App.CurrentMainWindow?.DispatcherQueue;
            if (dq is not null && !dq.HasThreadAccess)
            {
                dq.TryEnqueue(ApplyStateOnUiThread);
            }
            else
            {
                ApplyStateOnUiThread();
            }
        };

        lock (_sessionStateHandlersLock)
        {
            _sessionStateHandlers[vmId] = handler;
        }
        session.StateMachine.StateChanged += handler;
    }

    private async Task CleanupSeedMediaAfterInstallAsync(VirtualMachine vm)
    {
        var seedPath = vm.Integration.UnattendedInstall.GeneratedSeedMediaPath;
        if (string.IsNullOrWhiteSpace(seedPath))
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(vm.DirectoryPath))
            {
                StatusText = "Skipped seed media cleanup because the VM directory is unknown.";
                return;
            }

            var fullVmDirectory = Path.GetFullPath(vm.DirectoryPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var fullSeedPath = Path.GetFullPath(seedPath);
            var seedFileName = Path.GetFileName(fullSeedPath);
            var isExpectedSeedFile = string.Equals(seedFileName, "express-seed.iso", StringComparison.OrdinalIgnoreCase);
            var isUnderVmDirectory = fullSeedPath.StartsWith(fullVmDirectory, StringComparison.OrdinalIgnoreCase);
            if (!isUnderVmDirectory || !isExpectedSeedFile)
            {
                StatusText = $"Skipped deleting seed media '{seedFileName}' because it is outside the VM directory or does not have the expected seed file name.";
                return;
            }

            if (File.Exists(fullSeedPath))
            {
                File.Delete(fullSeedPath);
            }

            vm.Integration.UnattendedInstall.GeneratedSeedMediaPath = null;
            vm.Integration.UnattendedInstall.Enabled = false;
            if (!string.IsNullOrWhiteSpace(vm.DirectoryPath))
            {
                await _vmStore.SaveAsync(vm, vm.DirectoryPath);
            }
        }
        catch
        {
        }
    }

    public DiagnosticsReport BuildDiagnosticsReport()
    {
        var x64Caps = _capabilitiesByArch.GetValueOrDefault(VmArchitecture.X86_64);
        return new DiagnosticsReport(
            AppVersion: "1.0.0",
            WindowsVersion: RuntimeInformation.OSDescription,
            HostArchitecture: RuntimeInformation.OSArchitecture.ToString(),
            HostLogicalProcessors: Environment.ProcessorCount,
            HostTotalMemoryMiB: ResourceRecommender.GetHostTotalMemoryMiB(),
            QemuVersion: RuntimeInfo.VersionString,
            QemuDirectory: RuntimeInfo.DirectoryPath,
            AvailableAccelerators: x64Caps?.Accelerators ?? ["tcg"],
            WhpxStatus: WhpxReport?.Status.ToString() ?? "Unknown",
            WhpxExplanation: WhpxReport?.Explanation ?? "Not probed",
            DiscoveredFirmwareFiles: RuntimeInfo.FirmwareFiles,
            VmStorageLocation: Settings.VmStorageDirectory,
            InstalledTargets: RuntimeInfo.TargetBinaries.Keys.Select(k => k.ToString()).ToList());
    }

    public ReadinessScoreReport BuildReadinessScoreReport() =>
        ReadinessScoreCalculator.Evaluate(
            hasQemuRuntime: RuntimeInfo.IsAvailable && RuntimeInfo.TargetBinaries.Count > 0,
            hasWhpxDetection: (WhpxReport?.Status.ToString() ?? "Unknown") != "Unknown",
            hasEmbeddedVncDisplay: typeof(RfbVncClient).GetMethod(
                "SendClipboardTextAsync",
                BindingFlags.Public | BindingFlags.Instance) is not null,
            hasSnapshotsAndCloning: TypeExists("WinQemu.Storage.SnapshotManager") &&
                                    TypeExists("WinQemu.Storage.CloneManager") &&
                                    !string.IsNullOrWhiteSpace(RuntimeInfo.QemuImgPath) &&
                                    File.Exists(RuntimeInfo.QemuImgPath),
            hasWindows11NativeUi: RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            hasPackagingAndLicenses: HasPackagingOrLicenseFiles());

    private static bool TypeExists(string fullName) =>
        AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetType(fullName) is not null);

    private static bool HasPackagingOrLicenseFiles()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var level = 0; level < 4 && directory is not null; level++)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LICENSE")) ||
                File.Exists(Path.Combine(directory.FullName, "THIRD_PARTY_NOTICES.md")))
            {
                return true;
            }

            directory = directory.Parent;
        }

        return false;
    }

    public ValueTask DisposeAsync() => _processManager.DisposeAsync();
}
