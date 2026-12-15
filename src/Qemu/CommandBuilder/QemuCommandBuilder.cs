using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using WinQemu.Core.Models;
using WinQemu.Qemu.Capabilities;

namespace WinQemu.Qemu.CommandBuilder;

public sealed record QemuRuntimeEndpoints(
    int QmpPort,
    int? VncPort,
    int? SerialPort,
    int? GuestAgentPort,
    int? TpmEmulatorPort,
    string? TpmSocketPath = null)
{
    public string QmpPipeName { get; init; } = "";
}

public sealed record QemuFirmwareResolution(
    string? CodeFilePath,
    string? WritableVarsFilePath,
    bool UsePflash,
    bool IsSecureBootCode = false);

public sealed record QemuLaunchSpec(
    string ExecutablePath,
    IReadOnlyList<string> ArgumentList,
    string WorkingDirectory,
    string ActiveAccelerator,
    QemuRuntimeEndpoints Endpoints,
    string FormattedCommandLine)
{
    /// <summary>
    /// True when QEMU was started paused (-S) solely so the serial console
    /// client can attach before the guest emits boot output (socket chardevs
    /// drop pre-connect output). The process manager waits for the serial
    /// connection, then issues QMP "cont". Never set when the user explicitly
    /// requested PauseAtStartup -- that pause is theirs to release.
    /// </summary>
    public bool StartsPausedForSerialAttach { get; init; }

    /// <summary>
    /// Per-boot VNC password for an embedded VNC display, held in memory and
    /// never logged. The process manager writes it to
    /// <see cref="VncPasswordFilePath"/> immediately before QEMU starts and
    /// deletes that file once the launch attempt ends. Null when VNC is not
    /// embedded.
    /// </summary>
    public string? VncPassword { get; init; }

    /// <summary>
    /// Path of the secret file QEMU reads the VNC password from at startup
    /// (keeps the password out of argv). Written by the process manager, not
    /// by <see cref="QemuCommandBuilder.Build"/>.
    /// </summary>
    public string? VncPasswordFilePath { get; init; }
}

public static class QemuCommandBuilder
{
    public static QemuLaunchSpec Build(
        VirtualMachine vm,
        string executablePath,
        QemuTargetCapabilities? capabilities,
        bool isWhpxWorking,
        QemuRuntimeEndpoints endpoints,
        QemuFirmwareResolution? firmware = null,
        VmAcceleratorMode? acceleratorOverride = null)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(endpoints);

        var args = new List<string>();

        // 1. VM Identity & UUID
        args.Add("-name");
        args.Add(SanitizeArgumentValue(vm.Identity.Name));

        if (Guid.TryParse(vm.Identity.Id, out var uuid))
        {
            args.Add("-uuid");
            args.Add(uuid.ToString("D"));
        }

        // 2. Machine & Accelerator (§7, §11, §12) — NEVER HAXM
        var activeAccel = ResolveAccelerator(vm, capabilities, isWhpxWorking, acceleratorOverride);
        var machineType = ResolveMachineType(vm, capabilities);
        var requiresSmm = RequiresSmmForSecureBoot(vm, firmware);

        args.Add("-machine");
        var machineSpec = new StringBuilder(machineType);
        if (vm.Architecture is VmArchitecture.X86_64 or VmArchitecture.I386)
        {
            machineSpec.Append(vm.Machine.EnableAcpi ? ",acpi=on" : ",acpi=off");
            if (requiresSmm)
            {
                machineSpec.Append(",smm=on");
            }
        }
        args.Add(machineSpec.ToString());

        args.Add("-accel");
        if (activeAccel == "whpx")
        {
            // kernel-irqchip=off improves compatibility across Windows 11 24H2/25H2 WHPX builds
            args.Add("whpx,kernel-irqchip=off");
        }
        else
        {
            args.Add("tcg");
        }

        // 3. CPU (§17)
        var cpuModel = ResolveCpuModel(vm, activeAccel, capabilities);
        if (!string.IsNullOrWhiteSpace(cpuModel))
        {
            args.Add("-cpu");
            if (vm.Cpu.CpuFlags.Count > 0)
            {
                var flags = vm.Cpu.CpuFlags.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
                foreach (var flag in flags)
                {
                    RequireSafeToken(flag, "CPU flag");
                }
                args.Add(flags.Count > 0 ? $"{cpuModel},{string.Join(",", flags)}" : cpuModel);
            }
            else
            {
                args.Add(cpuModel);
            }
        }

        args.Add("-smp");
        var vcpus = string.Equals(machineType, "mac99", StringComparison.OrdinalIgnoreCase)
            ? 1
            : Math.Max(1, vm.Cpu.VcpuCount);
        var sockets = Math.Max(1, vm.Cpu.Sockets);
        var threads = Math.Max(1, vm.Cpu.Threads);
        if (vcpus % (sockets * threads) != 0)
        {
            // Fall back to a flat topology that always matches the CPU count.
            sockets = 1;
            threads = 1;
        }
        var cores = vcpus / (sockets * threads);
        args.Add($"cpus={vcpus},sockets={sockets},cores={cores},threads={threads}");

        // 4. Memory (§16, §17)
        args.Add("-m");
        args.Add($"{Math.Max(64, vm.Memory.MemoryMiB)}M");

        if (vm.Memory.EnableBallooning &&
            DeviceSupported(capabilities, "virtio-balloon-pci") &&
            vm.Architecture is VmArchitecture.X86_64 or VmArchitecture.Aarch64)
        {
            args.Add("-device");
            args.Add("virtio-balloon-pci,id=balloon0");
        }

        // 5. RTC Clock
        if (vm.Architecture is VmArchitecture.X86_64 or VmArchitecture.I386)
        {
            args.Add("-rtc");
            args.Add($"base={(string.Equals(vm.Machine.RtcBase, "localtime", StringComparison.OrdinalIgnoreCase) ? "localtime" : "utc")},clock=host");
        }

        // 6. Firmware / UEFI pflash (§22, §23)
        if (firmware is not null && !string.IsNullOrWhiteSpace(firmware.CodeFilePath))
        {
            if (firmware.UsePflash)
            {
                if (requiresSmm)
                {
                    args.Add("-global");
                    args.Add("driver=cfi.pflash01,property=secure,value=on");
                }
                args.Add("-drive");
                args.Add($"if=pflash,format=raw,unit=0,file={EscapeQemuCommaValue(firmware.CodeFilePath)},readonly=on");
                if (!string.IsNullOrWhiteSpace(firmware.WritableVarsFilePath))
                {
                    args.Add("-drive");
                    args.Add($"if=pflash,format=raw,unit=1,file={EscapeQemuCommaValue(firmware.WritableVarsFilePath)}");
                }
            }
            else
            {
                args.Add("-bios");
                args.Add(firmware.CodeFilePath);
            }
        }

        // 7. TPM 2.0 (§24)
        if (vm.Security.EnableTpm2 && (!string.IsNullOrWhiteSpace(endpoints.TpmSocketPath) || endpoints.TpmEmulatorPort is > 0))
        {
            var tpmDevice = string.IsNullOrWhiteSpace(vm.Security.TpmDeviceModel)
                ? (vm.Architecture == VmArchitecture.Aarch64 ? "tpm-tis-device" : "tpm-crb")
                : vm.Security.TpmDeviceModel;
            RequireSafeToken(tpmDevice, "TPM device model");
            var tpmAllowed = capabilities is null
                ? vm.Architecture is VmArchitecture.X86_64 or VmArchitecture.I386 or VmArchitecture.Aarch64
                : DeviceSupported(capabilities, tpmDevice);
            if (tpmAllowed)
            {
                args.Add("-chardev");
                if (!string.IsNullOrWhiteSpace(endpoints.TpmSocketPath))
                {
                    args.Add($"socket,id=chrtpm,path={EscapeQemuCommaValue(endpoints.TpmSocketPath)}");
                }
                else
                {
                    args.Add($"socket,id=chrtpm,host=127.0.0.1,port={endpoints.TpmEmulatorPort!.Value}");
                }
                args.Add("-tpmdev");
                args.Add("emulator,id=tpm0,chardev=chrtpm");
                args.Add("-device");
                args.Add($"{tpmDevice},tpmdev=tpm0");
            }
        }

        // 8. USB Controller & Input (§31, §35)
        var isMac99 = vm.Architecture == VmArchitecture.Ppc64 ||
            string.Equals(machineType, "mac99", StringComparison.OrdinalIgnoreCase);
        var hasUsbController = false;
        if (!string.IsNullOrWhiteSpace(vm.Usb.ControllerModel) &&
            !string.Equals(vm.Usb.ControllerModel, "none", StringComparison.OrdinalIgnoreCase))
        {
            RequireSafeToken(vm.Usb.ControllerModel, "USB controller model");
        }
        if (isMac99)
        {
            // Apple mac99 includes a built-in pci-ohci controller with QEMU USB Keyboard (Port 1) and Mouse (Port 2)
            // that OpenBIOS polls natively; adding qemu-xhci or a second usb-kbd/usb-mouse moves input behind a hub
            // where OpenBIOS ignores it and starves the built-in Port 1/2 HID devices.
            hasUsbController = true;
        }
        else if (!string.IsNullOrWhiteSpace(vm.Usb.ControllerModel) &&
            !string.Equals(vm.Usb.ControllerModel, "none", StringComparison.OrdinalIgnoreCase) &&
            DeviceSupported(capabilities, vm.Usb.ControllerModel))
        {
            RequireSafeToken(vm.Usb.ControllerModel, "USB controller model");
            args.Add("-device");
            args.Add($"{vm.Usb.ControllerModel},id=usb0");
            hasUsbController = true;
        }
        else if (vm.Input.EnableUsbTablet || vm.Input.EnableUsbKeyboard)
        {
            args.Add("-usb");
            hasUsbController = true;
        }

        if (hasUsbController)
        {
            if (vm.Input.EnableUsbTablet && DeviceSupported(capabilities, "usb-tablet"))
            {
                args.Add("-device");
                args.Add("usb-tablet,id=input-tablet0");
            }
            if (!isMac99 && vm.Input.EnableUsbKeyboard && DeviceSupported(capabilities, "usb-kbd"))
            {
                args.Add("-device");
                args.Add("usb-kbd,id=input-kbd0");
            }
            if (!isMac99 && vm.Input.EnableUsbMouse && DeviceSupported(capabilities, "usb-mouse"))
            {
                args.Add("-device");
                args.Add("usb-mouse,id=input-mouse0");
            }

            foreach (var usbDev in vm.Usb.AttachedDevices.Where(d => d.Attached))
            {
                if (!string.IsNullOrWhiteSpace(usbDev.VendorId) && !string.IsNullOrWhiteSpace(usbDev.ProductId))
                {
                    var vendorId = NormalizeUsbId(usbDev.VendorId, "USB vendor id");
                    var productId = NormalizeUsbId(usbDev.ProductId, "USB product id");
                    args.Add("-device");
                    args.Add($"usb-host,vendorid={vendorId},productid={productId}");
                }
            }
        }

        // 9. Storage Drives & Removable Media (§20, §34)
        AppendStorageArguments(args, vm, capabilities, machineType);

        // 10. Networking & Port Forwarding (§25, §26, §27)
        AppendNetworkArguments(args, vm, capabilities);

        // 11. Graphics & Display Transport (§28, §29)
        string? vncPassword = null;
        string? vncPasswordFilePath = null;
        if (vm.Graphics.Transport == VmDisplayTransport.VncEmbedded && endpoints.VncPort is >= 5900)
        {
            var secret = TryCreateVncPasswordSecret(vm);
            if (secret is { } created)
            {
                vncPassword = created.Password;
                vncPasswordFilePath = created.FilePath;
            }
        }

        AppendGraphicsArguments(args, vm, capabilities, endpoints, vncPasswordFilePath);

        // 12. Audio (§33)
        AppendAudioArguments(args, vm, capabilities);

        // 13. QEMU Guest Agent channel (§36)
        if (vm.Integration.EnableGuestAgent &&
            endpoints.GuestAgentPort is > 0 &&
            DeviceSupported(capabilities, "virtio-serial-pci"))
        {
            args.Add("-chardev");
            args.Add($"socket,id=qga0,host=127.0.0.1,port={endpoints.GuestAgentPort.Value},server=on,wait=off");
            args.Add("-device");
            args.Add("virtio-serial-pci,id=virtio-serial0");
            args.Add("-device");
            args.Add("virtserialport,chardev=qga0,name=org.qemu.guest_agent.0");
        }

        // 14. Serial Console (§52)
        if (vm.Developer.EnableSerialConsole && endpoints.SerialPort is > 0)
        {
            args.Add("-chardev");
            args.Add($"socket,id=charserial0,host=127.0.0.1,port={endpoints.SerialPort.Value},server=on,wait=off,nodelay=on");
            args.Add("-serial");
            args.Add("chardev:charserial0");
        }

        // 15. QMP Control Socket - named pipe preferred, loopback TCP fallback
        if (!string.IsNullOrWhiteSpace(endpoints.QmpPipeName))
        {
            var pipeName = Path.GetFileName(endpoints.QmpPipeName.Trim());
            if (string.IsNullOrWhiteSpace(pipeName) ||
                pipeName.Any(c => c is ',' or '=' or ':' or '\\' or '/' || char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                throw new ArgumentException(
                    $"Invalid QMP pipe name '{endpoints.QmpPipeName}': a bare pipe name without path separators, comma, equals, colon, whitespace, or control characters is required.", nameof(endpoints));
            }
            args.Add("-chardev");
            args.Add($"pipe,id=qmp0,path={pipeName}");
            args.Add("-object");
            args.Add("monitor-qmp,chardev=qmp0,id=mon0");
        }
        else
        {
            args.Add("-qmp");
            args.Add($"tcp:127.0.0.1:{endpoints.QmpPort},server=on,wait=off");
        }

        // 16. Direct Kernel Boot & Developer Options (§51)
        if (!string.IsNullOrWhiteSpace(vm.Boot.DirectKernelPath))
        {
            args.Add("-kernel");
            args.Add(vm.Boot.DirectKernelPath);

            if (!string.IsNullOrWhiteSpace(vm.Boot.InitrdPath))
            {
                args.Add("-initrd");
                args.Add(vm.Boot.InitrdPath);
            }

            if (!string.IsNullOrWhiteSpace(vm.Boot.KernelCommandLine))
            {
                args.Add("-append");
                args.Add(vm.Boot.KernelCommandLine);
            }
        }

        var pauseForSerialAttach = vm.Developer.EnableSerialConsole &&
                                   endpoints.SerialPort is > 0 &&
                                   !vm.Boot.PauseAtStartup;
        if (vm.Boot.PauseAtStartup || pauseForSerialAttach)
        {
            args.Add("-S");
        }

        // The hardware editor persists the toggle on Developer; Security is the
        // newer home for it. Honour either so the checkbox is never a no-op.
        if ((vm.Security.EnableGdbStub || vm.Developer.EnableGdbStub) && vm.Developer.GdbPort > 0)
        {
            args.Add("-gdb");
            args.Add($"tcp:127.0.0.1:{vm.Developer.GdbPort}");
        }

        // 17. Raw QEMU Escape Hatch (§18)
        ValidateAdvancedArgsOrThrow(vm.AdvancedQemuArgs, args);
        foreach (var rawArg in vm.AdvancedQemuArgs)
        {
            if (!string.IsNullOrWhiteSpace(rawArg))
            {
                args.Add(rawArg.Trim());
            }
        }

        var workingDir = !string.IsNullOrWhiteSpace(vm.DirectoryPath) && Directory.Exists(vm.DirectoryPath)
            ? vm.DirectoryPath
            : Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory;

        return new QemuLaunchSpec(
            ExecutablePath: executablePath,
            ArgumentList: args,
            WorkingDirectory: workingDir,
            ActiveAccelerator: activeAccel,
            Endpoints: endpoints,
            FormattedCommandLine: FormatCommandLineForDisplay(executablePath, args))
        {
            StartsPausedForSerialAttach = pauseForSerialAttach,
            VncPassword = vncPassword,
            VncPasswordFilePath = vncPasswordFilePath
        };
    }

    public static QemuRuntimeEndpoints AllocateLocalEndpoints(VirtualMachine vm)
    {
        var qmpPort = AllocateFreeLoopbackPort();
        int? vncPort = vm.Graphics.Transport == VmDisplayTransport.VncEmbedded
            ? AllocateFreeVncLoopbackPort()
            : null;
        int? serialPort = vm.Developer.EnableSerialConsole
            ? AllocateFreeLoopbackPort()
            : null;
        int? qgaPort = vm.Integration.EnableGuestAgent
            ? AllocateFreeLoopbackPort()
            : null;
        int? tpmPort = vm.Security.EnableTpm2
            ? AllocateFreeLoopbackPort()
            : null;

        return new QemuRuntimeEndpoints(qmpPort, vncPort, serialPort, qgaPort, tpmPort)
        {
            QmpPipeName = $"winqemu-qmp-{Guid.NewGuid():N}"
        };
    }

    public static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static int AllocateFreeVncLoopbackPort()
    {
        // QEMU -vnc 127.0.0.1:<N> listens on TCP port 5900 + N.
        for (var display = 10; display < 600; display++)
        {
            var port = 5900 + display;
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch
            {
            }
        }

        return AllocateFreeLoopbackPort();
    }

    public static string FormatCommandLineForDisplay(string executablePath, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        sb.Append(QuoteIfNeeded(executablePath));
        foreach (var arg in args)
        {
            sb.Append(' ');
            sb.Append(QuoteIfNeeded(arg));
        }
        return sb.ToString();
    }

    public static IReadOnlyList<string> ValidateCustomArguments(IReadOnlyList<string> customArgs)
    {
        var warnings = new List<string>();
        for (var i = 0; i < customArgs.Count; i++)
        {
            var arg = customArgs[i].Trim();
            var isInlineHax = arg.StartsWith("-accel=", StringComparison.OrdinalIgnoreCase) &&
                              arg.Contains("hax", StringComparison.OrdinalIgnoreCase);
            if (isInlineHax ||
                (string.Equals(arg, "-accel", StringComparison.OrdinalIgnoreCase) &&
                 i + 1 < customArgs.Count &&
                 customArgs[i + 1].Contains("hax", StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add("HAXM is discontinued and unsupported (§7). Use WHPX or TCG instead.");
            }

            if (arg.Contains("0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
                arg.Contains("[::]", StringComparison.OrdinalIgnoreCase) ||
                HasWildcardOrEmptyHostFwd(arg))
            {
                warnings.Add($"Argument '{arg}' binds to a wildcard or empty host interface, which exposes VM services outside localhost (§10, §56).");
            }
        }
        return warnings;
    }

    /// <summary>
    /// Detects hostfwd forms whose host part is empty or a wildcard, e.g.
    /// "-netdev user,id=n0,hostfwd=tcp::2222-:22" (empty host means 0.0.0.0)
    /// or hostfwd=udp:*:5353-:53. QEMU parses the host as everything between
    /// the protocol colon and the final port-colon.
    /// </summary>
    private static bool HasWildcardOrEmptyHostFwd(string arg)
    {
        var index = 0;
        while ((index = arg.IndexOf("hostfwd=", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var valueStart = index + "hostfwd=".Length;
            var valueEnd = arg.IndexOf(',', valueStart);
            var value = valueEnd < 0 ? arg[valueStart..] : arg[valueStart..valueEnd];

            // An omitted protocol ("hostfwd=::2222-:22") starts with ':' --
            // treat index 0 as "empty protocol, parse the host".
            var protoColon = value.IndexOf(':');
            if (protoColon >= 0)
            {
                var afterProto = value[(protoColon + 1)..];
                string host;
                if (afterProto.StartsWith('['))
                {
                    var close = afterProto.IndexOf(']');
                    host = close >= 0 ? afterProto[1..close] : afterProto[1..];
                }
                else
                {
                    var hostColon = afterProto.IndexOf(':');
                    host = hostColon >= 0 ? afterProto[..hostColon] : afterProto;
                }

                if (string.IsNullOrWhiteSpace(host) || host is "*" or "0.0.0.0" or "::")
                {
                    return true;
                }
            }

            index = valueStart;
        }

        return false;
    }

    private static bool RequiresSmmForSecureBoot(VirtualMachine vm, QemuFirmwareResolution? firmware)
    {
        if (vm.Architecture is not (VmArchitecture.X86_64 or VmArchitecture.I386))
        {
            return false;
        }

        if (firmware is not { UsePflash: true } || string.IsNullOrWhiteSpace(firmware.CodeFilePath))
        {
            return false;
        }

        var fileName = Path.GetFileName(firmware.CodeFilePath);
        return (vm.Firmware.EnableSecureBoot || vm.Security.EnableSecureBoot) &&
               (firmware.IsSecureBootCode ||
                fileName.Contains("secure", StringComparison.OrdinalIgnoreCase) ||
                fileName.Contains("secboot", StringComparison.OrdinalIgnoreCase));
    }

    public static string PredictAccelerator(
        VirtualMachine vm,
        QemuTargetCapabilities? capabilities,
        bool isWhpxWorking)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return ResolveAccelerator(vm, capabilities, isWhpxWorking, null);
    }

    private static string ResolveAccelerator(
        VirtualMachine vm,
        QemuTargetCapabilities? capabilities,
        bool isWhpxWorking,
        VmAcceleratorMode? acceleratorOverride = null)
    {
        var effectiveMode = acceleratorOverride ?? vm.Accelerator;
        bool archSupportsWhpx = vm.Architecture.SupportsWhpxOnX64Host();
        bool binarySupportsWhpx = capabilities is not null
            ? capabilities.SupportsAccelerator("whpx")
            : vm.Architecture == VmArchitecture.X86_64;
        bool whpxUsable = archSupportsWhpx && isWhpxWorking && binarySupportsWhpx;

        if (effectiveMode == VmAcceleratorMode.Whpx && !whpxUsable)
        {
            var reason = !archSupportsWhpx
                ? "this guest architecture does not support WHPX on an x64 host"
                : !binarySupportsWhpx
                    ? "the selected QEMU binary does not list the whpx accelerator"
                    : "the WHPX smoke probe is not working";
            throw new InvalidOperationException(
                $"WHPX requested but unavailable: {reason}; running explicitly-requested WHPX would fail; choose Auto/TCG instead.");
        }

        return effectiveMode switch
        {
            VmAcceleratorMode.Whpx when whpxUsable => "whpx",
            VmAcceleratorMode.Auto when whpxUsable => "whpx",
            _ => "tcg"
        };
    }

    private static string ResolveMachineType(VirtualMachine vm, QemuTargetCapabilities? capabilities)
    {
        if (!string.IsNullOrWhiteSpace(vm.Machine.MachineType))
        {
            RequireSafeToken(vm.Machine.MachineType, "machine type");
        }

        var requested = string.IsNullOrWhiteSpace(vm.Machine.MachineType)
            ? GetDefaultMachineForArch(vm.Architecture)
            : vm.Machine.MachineType;

        if (capabilities is not null && !MachineSupported(capabilities, requested))
        {
            return GetDefaultMachineForArch(vm.Architecture);
        }

        return requested;
    }

    private static string GetDefaultMachineForArch(VmArchitecture arch) => arch switch
    {
        VmArchitecture.X86_64 => "q35",
        VmArchitecture.I386 => "pc",
        VmArchitecture.Aarch64 => "virt",
        VmArchitecture.Riscv64 => "virt",
        VmArchitecture.Ppc64 => "mac99",
        VmArchitecture.S390x => "s390-ccw-virtio",
        VmArchitecture.Mips64el => "malta",
        VmArchitecture.Sparc64 => "sun4u",
        _ => "q35"
    };

    private static string ResolveCpuModel(
        VirtualMachine vm,
        string activeAccel,
        QemuTargetCapabilities? capabilities)
    {
        var model = vm.Cpu.CpuModel;
        if (!string.IsNullOrWhiteSpace(model))
        {
            RequireSafeToken(model, "CPU model");
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            model = GetDefaultCpuModelForArch(vm.Architecture);
        }
        else if (string.Equals(model, "host", StringComparison.OrdinalIgnoreCase) && activeAccel != "whpx")
        {
            throw new ArgumentException(
                "CPU model 'host' is only valid with WHPX acceleration on a matching host; choose a concrete CPU model such as 'max' for TCG or cross-architecture guests.", nameof(vm));
        }
        else if (capabilities is not null &&
                 !string.Equals(model, "host", StringComparison.OrdinalIgnoreCase) &&
                 !CpuSupported(capabilities, model))
        {
            model = GetDefaultCpuModelForArch(vm.Architecture);
        }

        if (activeAccel == "whpx" &&
            (string.Equals(model, "max", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(model, "Penryn", StringComparison.OrdinalIgnoreCase)))
        {
            // Under WHPX on Windows 11, qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt
            // avoids unsupported MSR faults that -cpu max / Penryn can trigger on hybrid Intel CPUs.
            return "qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt";
        }

        return model;
    }

    private static string GetDefaultCpuModelForArch(VmArchitecture arch) => arch switch
    {
        VmArchitecture.Aarch64 => "cortex-a72",
        VmArchitecture.Riscv64 => "rv64",
        VmArchitecture.Ppc64 => "970fx",
        _ => "max"
    };

    private static void AppendStorageArguments(
        List<string> args,
        VirtualMachine vm,
        QemuTargetCapabilities? capabilities,
        string resolvedMachineType)
    {
        var needsVirtioScsiController = vm.Storage.Any(d =>
            string.Equals(d.Bus, "virtio-scsi", StringComparison.OrdinalIgnoreCase));
        var scsiControllerEmitted = false;

        if (needsVirtioScsiController && DeviceSupported(capabilities, "virtio-scsi-pci"))
        {
            args.Add("-device");
            args.Add("virtio-scsi-pci,id=scsi0");
            scsiControllerEmitted = true;
        }

        // Compute bootindex based on vm.Boot.BootOrder ("cdrom", "disk", "network")
        var cdromOrderBase = GetBootOrderPriority(vm.Boot, "cdrom") * 10;
        var diskOrderBase = GetBootOrderPriority(vm.Boot, "disk") * 10;

        var diskIndex = 0;
        var cdIndex = 0;
        var ahciBusIndex = 0;
        var isQ35 = resolvedMachineType.Equals("q35", StringComparison.OrdinalIgnoreCase) ||
                    resolvedMachineType.StartsWith("pc-q35", StringComparison.OrdinalIgnoreCase);

        foreach (var dev in vm.Storage)
        {
            var isCdrom = string.Equals(dev.Media, "cdrom", StringComparison.OrdinalIgnoreCase);
            if (!isCdrom && string.IsNullOrWhiteSpace(dev.Path))
            {
                continue;
            }

            var driveId = string.IsNullOrWhiteSpace(dev.Id)
                ? (isCdrom ? $"cdrom{cdIndex}" : $"disk{diskIndex}")
                : SanitizeIdentifier(dev.Id);

            if (isCdrom)
            {
                cdIndex++;
                var bootIndex = cdromOrderBase + cdIndex;
                var driveSpec = new StringBuilder($"if=none,id={driveId},media=cdrom,readonly=on");
                if (!string.IsNullOrWhiteSpace(dev.Path))
                {
                    driveSpec.Append($",file={EscapeQemuCommaValue(dev.Path)},format=raw");
                }
                args.Add("-drive");
                args.Add(driveSpec.ToString());

                args.Add("-device");
                if (vm.Architecture == VmArchitecture.S390x)
                {
                    args.Add($"virtio-blk-ccw,drive={driveId},id=dev-{driveId},bootindex={bootIndex}");
                }
                else if (vm.Architecture is VmArchitecture.Aarch64 or VmArchitecture.Riscv64)
                {
                    if (DeviceSupported(capabilities, "virtio-scsi-pci"))
                    {
                        if (!scsiControllerEmitted)
                        {
                            args.Insert(args.Count - 1, "-device");
                            args.Insert(args.Count - 1, "virtio-scsi-pci,id=scsi0");
                            scsiControllerEmitted = true;
                        }
                        args.Add($"scsi-cd,drive={driveId},id=dev-{driveId},bootindex={bootIndex}");
                    }
                    else
                    {
                        args.Add($"ide-cd,drive={driveId},id=dev-{driveId},bootindex={bootIndex}");
                    }
                }
                else
                {
                    var busAttr = NextAhciBusAttribute(isQ35, ref ahciBusIndex);
                    args.Add($"ide-cd,drive={driveId},id=dev-{driveId}{busAttr},bootindex={bootIndex}");
                }
                continue;
            }

            diskIndex++;
            var diskBootIdx = (dev.IsBootDrive ? diskOrderBase : diskOrderBase + 5) + diskIndex;
            var requestedFormat = string.IsNullOrWhiteSpace(dev.Format) ? "qcow2" : dev.Format.Trim().ToLowerInvariant();
            if (requestedFormat == "vhd")
            {
                // QEMU's name for the VHD container is "vpc"; keep accepting
                // the legacy "vhd" spelling from older vm.json files.
                requestedFormat = "vpc";
            }

            var format = RequireAllowedDriveValue(
                requestedFormat,
                dev.Format,
                "storage drive Format",
                ["qcow2", "raw", "vpc", "vhdx", "vmdk"]);
            var cache = RequireAllowedDriveValue(
                string.IsNullOrWhiteSpace(dev.CacheMode) ? "writeback" : dev.CacheMode.Trim().ToLowerInvariant(),
                dev.CacheMode,
                "storage drive CacheMode",
                ["writeback", "writethrough", "none", "directsync", "unsafe"]);
            var discard = RequireAllowedDriveValue(
                string.IsNullOrWhiteSpace(dev.Discard) ? "unmap" : dev.Discard.Trim().ToLowerInvariant(),
                dev.Discard,
                "storage drive Discard",
                ["unmap", "ignore"]);

            args.Add("-drive");
            args.Add($"if=none,id={driveId},file={EscapeQemuCommaValue(dev.Path)},format={EscapeQemuCommaValue(format)},cache={EscapeQemuCommaValue(cache)},discard={EscapeQemuCommaValue(discard)}");

            var bus = dev.Bus?.ToLowerInvariant() ?? "virtio-blk";
            var defaultBlkDev = vm.Architecture == VmArchitecture.S390x ? "virtio-blk-ccw" : "virtio-blk-pci";
            args.Add("-device");
            if (vm.Architecture == VmArchitecture.S390x)
            {
                args.Add($"{defaultBlkDev},drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
            }
            else switch (bus)
            {
                case "virtio-scsi":
                    if (scsiControllerEmitted)
                    {
                        args.Add($"scsi-hd,drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
                    }
                    else
                    {
                        args.Add($"{defaultBlkDev},drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
                    }
                    break;
                case "nvme":
                    if (DeviceSupported(capabilities, "nvme"))
                    {
                        args.Add($"nvme,drive={driveId},serial=nvme{diskIndex},id=dev-{driveId},bootindex={diskBootIdx}");
                    }
                    else
                    {
                        args.Add($"{defaultBlkDev},drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
                    }
                    break;
                case "sata" or "ide":
                    if (DeviceSupported(capabilities, "ide-hd"))
                    {
                        var ahciAttr = NextAhciBusAttribute(isQ35, ref ahciBusIndex);
                        args.Add($"ide-hd,drive={driveId},id=dev-{driveId}{ahciAttr},bootindex={diskBootIdx}");
                    }
                    else
                    {
                        args.Add($"{defaultBlkDev},drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
                    }
                    break;
                case "usb-storage":
                    if (DeviceSupported(capabilities, "usb-storage"))
                    {
                        args.Add($"usb-storage,drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
                    }
                    else
                    {
                        args.Add($"{defaultBlkDev},drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
                    }
                    break;
                default:
                    args.Add($"{defaultBlkDev},drive={driveId},id=dev-{driveId},bootindex={diskBootIdx}");
                    break;
            }
        }

        // Attach Unattended Seed ISO if enabled and present (§37)
        if (vm.Integration.UnattendedInstall.Enabled &&
            !string.IsNullOrWhiteSpace(vm.Integration.UnattendedInstall.GeneratedSeedMediaPath) &&
            File.Exists(vm.Integration.UnattendedInstall.GeneratedSeedMediaPath))
        {
            args.Add("-drive");
            args.Add($"if=none,id=seediso0,media=cdrom,readonly=on,file={EscapeQemuCommaValue(vm.Integration.UnattendedInstall.GeneratedSeedMediaPath)},format=raw");
            args.Add("-device");
            if (vm.Architecture == VmArchitecture.S390x)
            {
                args.Add("virtio-blk-ccw,drive=seediso0,id=dev-seediso0");
            }
            else if (vm.Architecture is VmArchitecture.Aarch64 or VmArchitecture.Riscv64)
            {
                if (DeviceSupported(capabilities, "virtio-scsi-pci"))
                {
                    if (!scsiControllerEmitted)
                    {
                        args.Insert(args.Count - 1, "-device");
                        args.Insert(args.Count - 1, "virtio-scsi-pci,id=scsi0");
                        scsiControllerEmitted = true;
                    }
                    args.Add("scsi-cd,drive=seediso0,id=dev-seediso0");
                }
                else
                {
                    args.Add("ide-cd,drive=seediso0,id=dev-seediso0");
                }
            }
            else
            {
                var seedBusAttr = NextAhciBusAttribute(isQ35, ref ahciBusIndex);
                args.Add($"ide-cd,drive=seediso0,id=dev-seediso0{seedBusAttr}");
            }
        }
    }

    private static int GetBootOrderPriority(VmBootConfig boot, string targetMedia)
    {
        if (!string.IsNullOrWhiteSpace(boot.TemporaryBootOverride) &&
            string.Equals(boot.TemporaryBootOverride, targetMedia, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var idx = boot.BootOrder.FindIndex(b => string.Equals(b, targetMedia, StringComparison.OrdinalIgnoreCase));
        return idx >= 0 ? idx + 1 : 5;
    }

    private static void AppendNetworkArguments(
        List<string> args,
        VirtualMachine vm,
        QemuTargetCapabilities? capabilities)
    {
        if (vm.Network.Count == 0)
        {
            args.Add("-nic");
            args.Add("none");
            return;
        }

        for (var i = 0; i < vm.Network.Count; i++)
        {
            var nic = vm.Network[i];
            var netId = $"net{i}";
            if (!string.IsNullOrWhiteSpace(nic.Model))
            {
                RequireSafeToken(nic.Model, "NIC model");
            }
            var model = string.IsNullOrWhiteSpace(nic.Model)
                ? (vm.Architecture == VmArchitecture.S390x ? "virtio-net-ccw" : "virtio-net-pci")
                : nic.Model;
            if (vm.Architecture == VmArchitecture.S390x &&
                model is "virtio-net-pci" or "e1000" or "e1000e")
            {
                model = "virtio-net-ccw";
            }
            if (capabilities is not null && !DeviceSupported(capabilities, model))
            {
                model = vm.Architecture == VmArchitecture.Ppc64
                    ? "sungem"
                    : vm.Architecture == VmArchitecture.S390x
                        ? "virtio-net-ccw"
                        : "e1000";
            }

            if (nic.Mode == VmNetworkMode.TapBridged && !string.IsNullOrWhiteSpace(nic.TapInterfaceName))
            {
                RequireSafeToken(nic.TapInterfaceName, "tap interface name");
                args.Add("-netdev");
                args.Add($"tap,id={netId},ifname={nic.TapInterfaceName}");
            }
            else
            {
                var netdevSpec = new StringBuilder($"user,id={netId}");
                if (nic.Mode == VmNetworkMode.Isolated || vm.Security.IsolateFromHostNetwork)
                {
                    netdevSpec.Append(",restrict=on");
                }

                foreach (var rule in nic.PortForwards.Where(r => r.Enabled && r.HostPort is > 0 and <= 65535 && r.GuestPort is > 0 and <= 65535))
                {
                    var proto = string.Equals(rule.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
                    // Bind only to loopback for security; anything else is substituted with 127.0.0.1.
                    var rawBind = rule.HostBindAddress?.Trim();
                    var bindAddr = "127.0.0.1";
                    if (!string.IsNullOrWhiteSpace(rawBind) &&
                        IPAddress.TryParse(rawBind.Trim('[', ']'), out var bindIp) &&
                        IPAddress.IsLoopback(bindIp))
                    {
                        // QEMU's Windows hostfwd rejects IPv6 literals (even
                        // bracketed), so IPv6 loopback is canonicalized to IPv4.
                        bindAddr = bindIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                            ? bindIp.ToString()
                            : "127.0.0.1";
                    }
                    netdevSpec.Append($",hostfwd={proto}:{EscapeQemuCommaValue(bindAddr)}:{rule.HostPort}-:{rule.GuestPort}");
                }

                args.Add("-netdev");
                args.Add(netdevSpec.ToString());
            }

            args.Add("-device");
            if (!string.IsNullOrWhiteSpace(nic.MacAddress))
            {
                RequireValidMacAddress(nic.MacAddress, "NIC MAC address");
            }
            var macPart = !string.IsNullOrWhiteSpace(nic.MacAddress) ? $",mac={nic.MacAddress}" : string.Empty;
            var romPart = vm.Architecture is VmArchitecture.Aarch64 or VmArchitecture.Riscv64
                ? ",romfile="
                : string.Empty;
            args.Add($"{model},netdev={netId},id=nic{i}{macPart}{romPart}");
        }
    }

    private static void AppendGraphicsArguments(
        List<string> args,
        VirtualMachine vm,
        QemuTargetCapabilities? capabilities,
        QemuRuntimeEndpoints endpoints,
        string? vncPasswordFilePath = null)
    {
        var gpu = vm.Graphics.GpuModel;
        if (!string.IsNullOrWhiteSpace(gpu) && !string.Equals(gpu, "none", StringComparison.OrdinalIgnoreCase))
        {
            RequireSafeToken(gpu, "GPU model");
        }
        if (!string.IsNullOrWhiteSpace(gpu) && !string.Equals(gpu, "none", StringComparison.OrdinalIgnoreCase) &&
            vm.Architecture != VmArchitecture.S390x)
        {
            if (capabilities is not null && !DeviceSupported(capabilities, gpu) && gpu != "std" && gpu != "VGA")
            {
                gpu = vm.Architecture is VmArchitecture.Aarch64 or VmArchitecture.Riscv64
                    ? "virtio-gpu-pci"
                    : "VGA";
            }

            if (string.Equals(gpu, "std", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(gpu, "VGA", StringComparison.OrdinalIgnoreCase))
            {
                if (vm.Architecture is VmArchitecture.Aarch64 or VmArchitecture.Riscv64)
                {
                    args.Add("-device");
                    args.Add("virtio-gpu-pci");
                }
                else
                {
                    args.Add("-vga");
                    args.Add("std");
                }
            }
            else
            {
                args.Add("-device");
                args.Add(gpu);
            }
        }

        switch (vm.Graphics.Transport)
        {
            case VmDisplayTransport.VncEmbedded when endpoints.VncPort is >= 5900:
                var displayIndex = endpoints.VncPort.Value - 5900;
                args.Add("-display");
                args.Add("none");
                if (vncPasswordFilePath is not null)
                {
                    // QEMU 11 removed the QMP/HMP set-password commands; the
                    // supported mechanism is a secret object referenced by the
                    // VNC display. The file= form keeps the password out of
                    // argv (visible to other local users via process queries).
                    args.Add("-object");
                    args.Add($"secret,id=vncsecret,file={EscapeQemuCommaValue(vncPasswordFilePath)}");
                    args.Add("-vnc");
                    args.Add($"127.0.0.1:{displayIndex},password-secret=vncsecret");
                }
                else
                {
                    args.Add("-vnc");
                    args.Add($"127.0.0.1:{displayIndex}");
                }

                break;

            case VmDisplayTransport.QemuWindow:
                string preferredGui;
                if (capabilities is null)
                {
                    preferredGui = "gtk";
                }
                else if (capabilities.DisplayBackends.Contains("sdl", StringComparer.OrdinalIgnoreCase))
                {
                    preferredGui = "sdl";
                }
                else if (capabilities.DisplayBackends.Contains("gtk", StringComparer.OrdinalIgnoreCase))
                {
                    preferredGui = "gtk";
                }
                else
                {
                    preferredGui = "none";
                }
                args.Add("-display");
                args.Add(preferredGui);
                break;

            case VmDisplayTransport.Headless:
            default:
                args.Add("-display");
                args.Add("none");
                break;
        }
    }

    private static void AppendAudioArguments(
        List<string> args,
        VirtualMachine vm,
        QemuTargetCapabilities? capabilities)
    {
        if (!vm.Audio.Enabled ||
            string.IsNullOrWhiteSpace(vm.Audio.DeviceModel) ||
            string.Equals(vm.Audio.DeviceModel, "none", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var backend = capabilities?.SelectBestAudioBackend(vm.Audio.HostBackend) ?? "dsound";
        if (string.Equals(backend, "none", StringComparison.OrdinalIgnoreCase) || vm.Audio.Muted)
        {
            backend = "none";
        }

        RequireSafeToken(vm.Audio.DeviceModel, "audio device model");

        if (!DeviceSupported(capabilities, vm.Audio.DeviceModel))
        {
            return;
        }

        args.Add("-audiodev");
        args.Add($"{backend},id=snd0");

        args.Add("-device");
        if (vm.Audio.DeviceModel is "ich9-intel-hda" or "intel-hda")
        {
            args.Add($"{vm.Audio.DeviceModel},id=sound0");
            args.Add("-device");
            args.Add("hda-duplex,audiodev=snd0");
        }
        else
        {
            args.Add($"{vm.Audio.DeviceModel},audiodev=snd0");
        }
    }

    private static string EscapeQemuCommaValue(string value) =>
        value.Replace(",", ",,", StringComparison.Ordinal);

    private static string SanitizeArgumentValue(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? "vm"
            : value.Replace("\r", string.Empty).Replace("\n", " ").Trim();

    private static string SanitizeIdentifier(string id)
    {
        var chars = id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length == 0 ? "dev0" : new string(chars);
    }

    private static bool DeviceSupported(QemuTargetCapabilities? capabilities, string deviceName) =>
        capabilities is null || (capabilities.Devices.Count > 0 && capabilities.SupportsDevice(deviceName));

    private static bool MachineSupported(QemuTargetCapabilities? capabilities, string machineName) =>
        capabilities is null || (capabilities.Machines.Count > 0 && capabilities.SupportsMachine(machineName));

    private static bool CpuSupported(QemuTargetCapabilities? capabilities, string cpuModel) =>
        capabilities is not null && capabilities.CpuModels.Count > 0 &&
        capabilities.CpuModels.Contains(cpuModel, StringComparer.OrdinalIgnoreCase);

    private static void RequireSafeToken(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Any(c => c is ',' or '=' or ':' || char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ArgumentException(
                $"Unsafe {field} value '{value}': value must be a single token and must not contain comma, equals, colon, whitespace, or control characters.");
        }
    }

    private static void RequireValidMacAddress(string value, string field)
    {
        var hasForbidden = value.Any(c => c is ',' or '=' || char.IsWhiteSpace(c) || char.IsControl(c));
        var separator = value.Contains(':') ? ':' : value.Contains('-') ? '-' : '\0';
        var parts = separator == '\0' ? [] : value.Split(separator);
        var valid = !hasForbidden &&
                    parts.Length == 6 &&
                    parts.All(p => p.Length == 2 && p.All(Uri.IsHexDigit));
        if (!valid)
        {
            throw new ArgumentException(
                $"Invalid {field} value '{value}': expected six hexadecimal octets separated by ':' or '-'.");
        }
    }

    private static string NormalizeUsbId(string value, string field)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        RequireSafeToken(trimmed, field);
        int parsed;
        bool ok = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed)
            : int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
        if (!ok || parsed is < 0 or > 65535)
        {
            throw new ArgumentException(
                $"Invalid {field} value '{value}': expected a decimal or 0x-prefixed hexadecimal USB id in range 0-65535.");
        }
        return parsed.ToString(CultureInfo.InvariantCulture);
    }

    private static string RequireAllowedDriveValue(
        string normalizedValue,
        string? originalValue,
        string field,
        IReadOnlyCollection<string> allowedValues)
    {
        if (!allowedValues.Contains(normalizedValue, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Invalid {field} value '{originalValue ?? normalizedValue}': value must be one of {string.Join(", ", allowedValues)} and must not contain comma, equals, or whitespace.");
        }
        return normalizedValue;
    }

    private static string NextAhciBusAttribute(bool isQ35, ref int ahciBusIndex)
    {
        if (!isQ35)
        {
            return string.Empty;
        }
        if (ahciBusIndex > 5)
        {
            throw new InvalidOperationException(
                $"Too many IDE/AHCI devices for q35: bus ide.{ahciBusIndex} exceeds the built-in AHCI range ide.0-ide.5; consolidate disks and CD-ROMs onto fewer IDE buses.");
        }
        return $",bus=ide.{ahciBusIndex++}";
    }

    private static (string Password, string FilePath)? TryCreateVncPasswordSecret(VirtualMachine vm)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
        var chars = new char[20];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        var password = new string(chars);

        // Unique per launch: a shared file would let concurrent starts read
        // each other's password. The file itself is written by the process
        // manager immediately before QEMU starts and deleted afterwards --
        // a Build (including hardware-editor previews) must not touch disk.
        string filePath;
        if (!string.IsNullOrWhiteSpace(vm.DirectoryPath) && Directory.Exists(vm.DirectoryPath))
        {
            filePath = Path.Combine(vm.DirectoryPath, "security", $"vnc-password-{Guid.NewGuid():N}.txt");
        }
        else
        {
            filePath = Path.Combine(Path.GetTempPath(), $"winqemu-vnc-{Guid.NewGuid():N}.pw");
        }

        return (password, filePath);
    }

    private static void ValidateAdvancedArgsOrThrow(
        IReadOnlyList<string> rawArgs,
        IReadOnlyList<string>? structuredArgs = null)
    {
        ArgumentNullException.ThrowIfNull(rawArgs);

        var tokens = new List<string>();
        foreach (var entry in rawArgs)
        {
            if (!string.IsNullOrWhiteSpace(entry))
            {
                tokens.AddRange(TokenizeAdvancedArg(entry));
            }
        }

        foreach (var token in tokens)
        {
            if (IsAdvancedOptionToken(token, "accel"))
            {
                throw new ArgumentException(
                    $"Advanced QEMU argument '{token}' sets -accel, which conflicts with the structured Accelerator setting; configure acceleration in the VM settings instead of raw arguments.");
            }

            // -chardev and -object are repeatable (the builder emits several
            // itself); their ids are checked against structured ids below.
            foreach (var singleton in new[] { "m", "machine", "bios", "kernel", "smp", "display", "vnc", "qmp", "gdb" })
            {
                if (IsAdvancedOptionToken(token, singleton))
                {
                    throw new ArgumentException(
                        $"Advanced QEMU argument '{token}' duplicates the structured -{singleton} option already emitted by WinQemu; configure it via the structured VM settings instead.");
                }
            }
        }

        ValidateAdvancedSocketEndpoints(tokens);

        var structuredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (structuredArgs is not null)
        {
            foreach (var structuredArg in structuredArgs)
            {
                foreach (var id in ExtractIds(structuredArg))
                {
                    structuredIds.Add(id);
                }
            }
        }

        var rawIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in tokens)
        {
            foreach (var id in ExtractIds(token))
            {
                if (structuredIds.Contains(id))
                {
                    throw new ArgumentException(
                        $"Advanced QEMU argument '{token}' reuses id '{id}' already emitted by WinQemu structured options; choose a different id or remove the raw argument.");
                }
                if (!rawIds.Add(id))
                {
                    throw new ArgumentException(
                        $"Advanced QEMU arguments reuse id '{id}' more than once; each raw argument id must be unique.");
                }
            }
        }

        var warnings = ValidateCustomArguments(rawArgs);
        if (warnings.Count > 0)
        {
            throw new ArgumentException(
                $"Invalid advanced QEMU arguments: {string.Join(" ", warnings)}");
        }
    }

    /// <summary>
    /// Rejects raw arguments that would expose QMP/HMP, a monitor, or another
    /// service socket outside localhost. QEMU treats an omitted listening host
    /// as 0.0.0.0, so an id-conflict check alone is not enough (§9-10, §56).
    /// Repeatable local channels (pipe, unix, stdio, chardev bound to loopback)
    /// remain valid.
    /// </summary>
    private static void ValidateAdvancedSocketEndpoints(IReadOnlyList<string> tokens)
    {
        var socketChardevs = new Dictionary<string, (bool Listening, string? Host, bool UsesFd)>(StringComparer.OrdinalIgnoreCase);
        var endpoints = new List<(string Option, string Value)>();

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Length < 2 || token[0] != '-')
            {
                continue;
            }

            var stripped = token.TrimStart('-');
            var separator = stripped.IndexOf('=');
            var option = (separator >= 0 ? stripped[..separator] : stripped).ToLowerInvariant();
            string? value = separator >= 0 ? stripped[(separator + 1)..] : null;
            if (value is null && i + 1 < tokens.Count && !tokens[i + 1].StartsWith('-'))
            {
                value = tokens[++i];
            }

            if (value is null)
            {
                continue;
            }

            if (option == "chardev")
            {
                var fields = ParseOptionFields(value);
                var type = value.Split(',')[0];
                if (string.Equals(type, "socket", StringComparison.OrdinalIgnoreCase) &&
                    fields.TryGetValue("id", out var id))
                {
                    socketChardevs[id] = (
                        Listening: IsEnabledOption(fields.GetValueOrDefault("server")) ||
                                   IsEnabledOption(fields.GetValueOrDefault("listen")),
                        Host: fields.GetValueOrDefault("host"),
                        UsesFd: !string.IsNullOrWhiteSpace(fields.GetValueOrDefault("fd")));
                }
            }
            else if (option is "monitor" or "qmp" or "mon" or "serial" or "parallel" ||
                     (option == "object" && value.StartsWith("monitor", StringComparison.OrdinalIgnoreCase)))
            {
                endpoints.Add((option, value));
            }
        }

        foreach (var (id, chardev) in socketChardevs)
        {
            if (chardev.Listening && !chardev.UsesFd && !IsLoopbackHost(chardev.Host))
            {
                throw new ArgumentException(
                    $"Advanced QEMU argument '-chardev socket,id={id}' listens on '{chardev.Host ?? "0.0.0.0"}' (an omitted host means every interface); bind the extra channel to 127.0.0.1 or remove it (§9-10, §56).");
            }
        }

        foreach (var (option, value) in endpoints)
        {
            var fields = ParseOptionFields(value);
            if (fields.TryGetValue("chardev", out var chardevId))
            {
                if (socketChardevs.TryGetValue(chardevId, out var chardev) &&
                    chardev.Listening && !chardev.UsesFd && !IsLoopbackHost(chardev.Host))
                {
                    throw new ArgumentException(
                        $"Advanced QEMU argument '-{option} {value}' attaches to socket chardev '{chardevId}' listening on '{chardev.Host ?? "0.0.0.0"}'; the monitor must stay on localhost (§9-10, §56).");
                }

                continue;
            }

            if (value.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            {
                var host = ExtractTcpHost(value["tcp:".Length..].Split(',')[0]);
                if (!IsLoopbackHost(host))
                {
                    throw new ArgumentException(
                        $"Advanced QEMU argument '-{option} {value}' exposes the interface on '{host}' instead of localhost; use 127.0.0.1 (§9-10, §56).");
                }
            }
        }
    }

    private static Dictionary<string, string> ParseOptionFields(string value)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in value.Split(','))
        {
            var separator = part.IndexOf('=');
            if (separator > 0)
            {
                fields[part[..separator]] = part[(separator + 1)..];
            }
        }

        return fields;
    }

    private static bool IsEnabledOption(string? value) =>
        value is not null &&
        (value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
         value == "1");

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    private static string ExtractTcpHost(string endpoint)
    {
        if (endpoint.StartsWith('['))
        {
            var close = endpoint.IndexOf(']');
            return close > 0 ? endpoint[1..close] : endpoint[1..];
        }

        var lastColon = endpoint.LastIndexOf(':');
        return lastColon > 0 ? endpoint[..lastColon] : string.Empty;
    }

    private static bool IsAdvancedOptionToken(string token, string optionName)
    {
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith('-'))
        {
            return false;
        }
        var stripped = token.StartsWith("--", StringComparison.Ordinal) ? token[2..] : token[1..];
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return false;
        }
        var namePart = stripped.Split('=')[0];
        return string.Equals(namePart, optionName, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> TokenizeAdvancedArg(string entry)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var ch in entry)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }
            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }
            current.Append(ch);
            hasToken = true;
        }
        if (hasToken)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }

    private static IEnumerable<string> ExtractIds(string token)
    {
        var index = 0;
        while (index < token.Length)
        {
            var hit = token.IndexOf("id=", index, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                yield break;
            }
            if (hit == 0 || token[hit - 1] is ',' or ' ')
            {
                var start = hit + 3;
                var end = start;
                while (end < token.Length && token[end] is not (',' or ' ' or '\t'))
                {
                    end++;
                }
                if (end > start)
                {
                    yield return token[start..end];
                }
                index = end;
            }
            else
            {
                index = hit + 3;
            }
        }
    }

    private static string QuoteIfNeeded(string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            return "\"\"";
        }

        if (arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return $"\"{arg.Replace("\"", "\\\"")}\"";
        }

        return arg;
    }
}
