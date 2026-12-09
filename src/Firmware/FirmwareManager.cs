using WinQemu.Core.Configuration;
using WinQemu.Core.Models;
using WinQemu.Qemu.CommandBuilder;
using WinQemu.Qemu.Runtime;

namespace WinQemu.Firmware;

/// <summary>
/// Resolves architecture-appropriate UEFI (OVMF/EDK2), OpenSBI, OpenBIOS, and legacy BIOS firmware
/// and provisions isolated per-VM writable UEFI variable stores (`nvram/vars.fd`) (§22, §23).
/// </summary>
public static class FirmwareManager
{
    public static QemuFirmwareResolution? PrepareFirmwareForVm(
        VirtualMachine vm,
        QemuRuntimeInfo runtime)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(runtime);

        if (vm.Firmware.FirmwareType == VmFirmwareType.None ||
            !string.IsNullOrWhiteSpace(vm.Boot.DirectKernelPath))
        {
            return null;
        }

        if (vm.Firmware.FirmwareType == VmFirmwareType.Custom &&
            !string.IsNullOrWhiteSpace(vm.Firmware.CustomCodePath) &&
            File.Exists(vm.Firmware.CustomCodePath))
        {
            var varsPath = EnsureWritableVarsCopy(vm, vm.Firmware.CustomVarsTemplatePath);
            var isEdk2Pflash = vm.Firmware.CustomCodePath.EndsWith(".fd", StringComparison.OrdinalIgnoreCase);
            return new QemuFirmwareResolution(
                CodeFilePath: vm.Firmware.CustomCodePath,
                WritableVarsFilePath: varsPath,
                UsePflash: isEdk2Pflash || !string.IsNullOrWhiteSpace(varsPath),
                IsSecureBootCode: IsSecureBootCodeFileName(vm.Firmware.CustomCodePath));
        }

        if (vm.Firmware.FirmwareType == VmFirmwareType.Uefi)
        {
            // Architectures without a split UEFI firmware pair keep the legacy
            // QEMU-bundled default behaviour (null = no pflash arguments).
            if (!IsSupportedUefiArchitecture(vm.Architecture))
            {
                return null;
            }

            var preferSecureBoot = vm.Firmware.EnableSecureBoot || vm.Security.EnableSecureBoot;
            var (codeFile, varsTemplate) = FindUefiFirmwarePair(
                vm.Architecture,
                preferSecureBoot,
                runtime.FirmwareFiles);

            if (string.IsNullOrWhiteSpace(codeFile) || !File.Exists(codeFile))
            {
                // Secure Boot requested but only a non-secure code image exists:
                // report the secure-boot mismatch instead of a generic missing file.
                if (preferSecureBoot)
                {
                    var nonSecure = FindNonSecureCodeFile(vm.Architecture, runtime.FirmwareFiles);
                    if (nonSecure is not null)
                    {
                        throw new InvalidOperationException(
                            $"Secure Boot requested but only non-secure firmware is available for architecture {vm.Architecture} " +
                            $"(found '{Path.GetFileName(nonSecure)}'); refusing to boot with a non-secure (non-SMM) firmware image while Secure Boot is configured.");
                    }
                }

                var searched = string.Join(", ", GetCodeFileNames(vm.Architecture, preferSecureBoot));
                throw new InvalidOperationException(
                    $"UEFI firmware requested for architecture {vm.Architecture} but no code file was found " +
                    $"(searched for: {searched}). Refusing to silently fall back to legacy BIOS/default firmware.");
            }

            if (preferSecureBoot && !IsSecureBootCodeFileName(codeFile))
            {
                throw new InvalidOperationException(
                    $"Secure Boot requested but only non-secure firmware is available for architecture {vm.Architecture} " +
                    $"(matched '{Path.GetFileName(codeFile)}'); refusing to boot with a non-secure (non-SMM) firmware image while Secure Boot is configured.");
            }

            if (IsSplitCodeFileName(codeFile) &&
                (string.IsNullOrWhiteSpace(varsTemplate) || !File.Exists(varsTemplate)))
            {
                var searchedVars = string.Join(", ", GetVarsFileNames(vm.Architecture));
                throw new InvalidOperationException(
                    $"UEFI firmware for architecture {vm.Architecture} matched split code image '{Path.GetFileName(codeFile)}' " +
                    $"but no writable vars template was found (searched for: {searchedVars}); refusing code-only pflash with ephemeral NVRAM.");
            }

            var writableVars = EnsureWritableVarsCopy(vm, varsTemplate);
            return new QemuFirmwareResolution(
                CodeFilePath: codeFile,
                WritableVarsFilePath: writableVars,
                UsePflash: true,
                IsSecureBootCode: IsSecureBootCodeFileName(codeFile));
        }

        // Non-pflash architecture firmware defaults (QEMU automatically loads bundled OpenSBI/OpenBIOS/SeaBIOS from share/)
        return null;
    }

    public static (string? CodePath, string? VarsTemplatePath) FindUefiFirmwarePair(
        VmArchitecture architecture,
        bool preferSecureBoot,
        IReadOnlyList<string> discoveredFirmwareFiles)
    {
        if (discoveredFirmwareFiles.Count == 0)
        {
            return (null, null);
        }

        string? MatchFile(IReadOnlyList<string> fileNames)
        {
            foreach (var target in fileNames)
            {
                var hit = discoveredFirmwareFiles.FirstOrDefault(f =>
                    string.Equals(Path.GetFileName(f), target, StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    return hit;
                }
            }
            return null;
        }

        return (
            CodePath: MatchFile(GetCodeFileNames(architecture, preferSecureBoot)),
            VarsTemplatePath: MatchFile(GetVarsFileNames(architecture)));
    }

    public static bool IsSecureBootFirmwareAvailable(QemuRuntimeInfo runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return runtime.FirmwareFiles.Any(IsSecureBootCodeFileName);
    }

    public static bool IsSecureBootCodeFileName(string? filePathOrName)
    {
        if (string.IsNullOrWhiteSpace(filePathOrName))
        {
            return false;
        }

        var name = Path.GetFileName(filePathOrName);
        return string.Equals(name, "edk2-x86_64-secure-code.fd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "OVMF_CODE.secboot.fd", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSupportedUefiArchitecture(VmArchitecture architecture) =>
        architecture is VmArchitecture.X86_64 or VmArchitecture.I386 or
            VmArchitecture.Aarch64 or VmArchitecture.Riscv64;

    private static IReadOnlyList<string> GetCodeFileNames(VmArchitecture architecture, bool preferSecureBoot) =>
        architecture switch
        {
            VmArchitecture.X86_64 => preferSecureBoot
                ? ["edk2-x86_64-secure-code.fd", "OVMF_CODE.secboot.fd"]
                : ["edk2-x86_64-code.fd", "OVMF_CODE.fd", "edk2-x86_64-secure-code.fd", "OVMF_CODE.secboot.fd"],
            VmArchitecture.I386 => ["edk2-i386-code.fd"],
            VmArchitecture.Aarch64 => ["edk2-aarch64-code.fd", "QEMU_EFI.fd"],
            VmArchitecture.Riscv64 => ["edk2-riscv-code.fd"],
            _ => []
        };

    private static IReadOnlyList<string> GetVarsFileNames(VmArchitecture architecture) =>
        architecture switch
        {
            VmArchitecture.X86_64 => ["edk2-i386-vars.fd", "OVMF_VARS.fd"],
            VmArchitecture.I386 => ["edk2-i386-vars.fd"],
            VmArchitecture.Aarch64 => ["edk2-aarch64-vars.fd", "edk2-arm-vars.fd", "QEMU_VARS.fd"],
            VmArchitecture.Riscv64 => ["edk2-riscv-vars.fd", "QEMU_VARS.fd"],
            _ => []
        };

    private static string? FindNonSecureCodeFile(
        VmArchitecture architecture,
        IReadOnlyList<string> discoveredFirmwareFiles)
    {
        foreach (var target in GetCodeFileNames(architecture, preferSecureBoot: false))
        {
            if (IsSecureBootCodeFileName(target))
            {
                continue;
            }

            var hit = discoveredFirmwareFiles.FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), target, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    private static bool IsSplitCodeFileName(string filePath)
    {
        var name = Path.GetFileName(filePath);
        // Unified images (e.g. QEMU_EFI.fd) carry code+vars in one file and
        // legitimately have no separate vars template.
        return name.EndsWith("-code.fd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "OVMF_CODE.fd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "OVMF_CODE.secboot.fd", StringComparison.OrdinalIgnoreCase);
    }

    private static string? EnsureWritableVarsCopy(VirtualMachine vm, string? templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath) || !File.Exists(templatePath))
        {
            return null;
        }

        var vmDir = vm.DirectoryPath;
        if (string.IsNullOrWhiteSpace(vmDir))
        {
            return null;
        }

        VmDirectoryLayout.EnsureStructure(vmDir);
        var vmDirFull = Path.GetFullPath(vmDir);

        // The read-only runtime template may live outside the VM directory, but
        // the writable per-VM copy (a custom VarsFilePath override included)
        // must always resolve inside the VM directory (issue #9).
        var targetVars = !string.IsNullOrWhiteSpace(vm.Firmware.VarsFilePath)
            ? (Path.IsPathRooted(vm.Firmware.VarsFilePath)
                ? Path.GetFullPath(vm.Firmware.VarsFilePath)
                : Path.GetFullPath(Path.Combine(vmDirFull, vm.Firmware.VarsFilePath)))
            : VmDirectoryLayout.GetDefaultVarsPath(vmDirFull);

        if (!VmConfigurationStore.IsUnderDirectory(vmDirFull, targetVars))
        {
            throw new InvalidOperationException(
                $"Firmware vars path '{targetVars}' is outside the VM directory '{vmDirFull}'; refusing to use it as the writable NVRAM store.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetVars)!);
        if (!File.Exists(targetVars))
        {
            File.Copy(templatePath, targetVars, overwrite: false);
            // Ensure the per-VM copy is writable even if the template was read-only
            var attrs = File.GetAttributes(targetVars);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(targetVars, attrs & ~FileAttributes.ReadOnly);
            }
        }

        vm.Firmware.VarsFilePath = targetVars;
        return targetVars;
    }
}
