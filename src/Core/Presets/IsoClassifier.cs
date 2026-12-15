using System.Text;
using WinQemu.Core.Models;

namespace WinQemu.Core.Presets;

public enum IsoRecognitionConfidence
{
    Unknown,
    Low,
    High
}

public sealed record IsoRecognitionResult(
    bool IsRecognized,
    IsoRecognitionConfidence Confidence,
    string? MatchedPresetId,
    string SuggestedVmName,
    GuestOsFamily OsFamily,
    VmArchitecture Architecture,
    VmFirmwareType SuggestedFirmware,
    string? IsoVolumeLabel,
    string Explanation);

public static class IsoClassifier
{
    private const string CategoryWindows11 = "windows11";
    private const string CategoryWindows10 = "windows10";
    private const string CategoryUbuntu = "ubuntu";
    private const string CategoryFedora = "fedora";
    private const string CategoryDebian = "debian";
    private const string CategoryArch = "arch";
    private const string CategoryLinuxMint = "linuxmint";
    private const string CategoryAlpine = "alpine";
    private const string CategoryFreeBsd = "freebsd";
    private const string CategoryOpenBsd = "openbsd";
    private const string CategoryMacOs = "macos";

    // Priority order for strong-category detection within one signal source.
    private static readonly string[] CategoryPriority =
    [
        CategoryWindows11,
        CategoryWindows10,
        CategoryUbuntu,
        CategoryFedora,
        CategoryDebian,
        CategoryArch,
        CategoryLinuxMint,
        CategoryAlpine,
        CategoryFreeBsd,
        CategoryOpenBsd,
        CategoryMacOs
    ];

    public static IsoRecognitionResult ClassifyIso(string isoPath)
    {
        if (string.IsNullOrWhiteSpace(isoPath))
        {
            return UnknownResult("No ISO file selected.");
        }

        var fileName = Path.GetFileNameWithoutExtension(isoPath);
        var volumeLabel = TryReadIso9660VolumeIdentifier(isoPath);
        var fileSignal = (fileName ?? string.Empty).ToLowerInvariant();
        var labelSignal = (volumeLabel ?? string.Empty).ToLowerInvariant();
        var combinedSignal = $"{fileSignal} {labelSignal}";

        var (arch, hasExplicitArch) = InferArchitecture(combinedSignal);

        var fileCategories = StrongCategoriesInPriorityOrder(fileSignal);
        var labelCategories = StrongCategoriesInPriorityOrder(labelSignal);

        var selectedCategory = fileCategories.FirstOrDefault() ?? labelCategories.FirstOrDefault();
        if (selectedCategory is not null)
        {
            var confidence = DetermineConfidence(
                selectedCategory, fileCategories, labelCategories, fileSignal, labelSignal, combinedSignal, hasExplicitArch);

            var (presetId, suggestedName, description) = MapCategory(selectedCategory, arch, fileName);
            var explanation = confidence == IsoRecognitionConfidence.High
                ? description
                : $"{description} Confidence is reduced because the filename/volume-label evidence is weak or conflicting; verify the operating system and architecture manually.";
            return BuildResult(presetId, suggestedName, volumeLabel, arch, confidence, explanation);
        }

        // No strong distro/version token anywhere: a generic token alone
        // (linux / windows / opensuse / tinycore) is only Low confidence.
        var genericWindows = combinedSignal.Contains("windows");
        var genericLinux = combinedSignal.Contains("linux") ||
                           combinedSignal.Contains("opensuse") ||
                           combinedSignal.Contains("tinycore") ||
                           combinedSignal.Contains("suse");

        if (genericWindows && !genericLinux)
        {
            return BuildResult("windows-10", "Windows", volumeLabel, arch,
                IsoRecognitionConfidence.Low,
                "Detected generic Windows media only; the Windows version could not be identified confidently. Verify the version manually.");
        }

        if (genericLinux || genericWindows)
        {
            var presetId = arch switch
            {
                VmArchitecture.Aarch64 => "generic-aarch64",
                VmArchitecture.Riscv64 => "generic-riscv64",
                VmArchitecture.I386 => "generic-i386",
                _ => "ubuntu"
            };
            return BuildResult(presetId, BeautifyOsName(fileName, "Linux VM"), volumeLabel, arch,
                IsoRecognitionConfidence.Low,
                "Detected generic Linux media only; the distribution could not be identified confidently. Verify the operating system manually.");
        }

        // Per spec section 14: Never confidently invent an OS identity from weak evidence.
        return new IsoRecognitionResult(
            IsRecognized: false,
            Confidence: IsoRecognitionConfidence.Unknown,
            MatchedPresetId: null,
            SuggestedVmName: string.IsNullOrWhiteSpace(fileName) ? "New Virtual Machine" : fileName,
            OsFamily: GuestOsFamily.Other,
            Architecture: arch,
            SuggestedFirmware: arch == VmArchitecture.I386 ? VmFirmwareType.Bios : VmFirmwareType.Uefi,
            IsoVolumeLabel: volumeLabel,
            Explanation: "Operating system could not be identified. Choose Linux, Windows, BSD, macOS, or Other to continue.");
    }

    private static IsoRecognitionConfidence DetermineConfidence(
        string selectedCategory,
        IReadOnlyList<string> fileCategories,
        IReadOnlyList<string> labelCategories,
        string fileSignal,
        string labelSignal,
        string combinedSignal,
        bool hasExplicitArch)
    {
        var inFile = fileCategories.Contains(selectedCategory);
        var inLabel = labelCategories.Contains(selectedCategory);

        var contradictory = HasContradictorySignals(
            selectedCategory, fileCategories, labelCategories, fileSignal, labelSignal);
        if (contradictory)
        {
            return IsoRecognitionConfidence.Low;
        }

        var strongEnough = selectedCategory switch
        {
            // Windows 10 needs the version token corroborated in BOTH the
            // filename and the volume label for High confidence.
            CategoryWindows10 => inFile && inLabel,
            // Windows 11 needs both sources, or one source plus build/arch
            // corroboration (build number, release train, x64fre, arch token).
            CategoryWindows11 => (inFile && inLabel) || HasWindowsBuildCorroboration(combinedSignal, hasExplicitArch),
            _ => inFile || inLabel
        };

        if (!strongEnough || !hasExplicitArch)
        {
            // Without an explicit architecture token the X86_64 default is a
            // guess, so confidence is capped at Low.
            return IsoRecognitionConfidence.Low;
        }

        return IsoRecognitionConfidence.High;
    }

    private static bool HasContradictorySignals(
        string selectedCategory,
        IReadOnlyList<string> fileCategories,
        IReadOnlyList<string> labelCategories,
        string fileSignal,
        string labelSignal)
    {
        // Multiple distinct strong categories inside a single source.
        if (fileCategories.Count > 1 || labelCategories.Count > 1)
        {
            return true;
        }

        // Filename and label disagree on the strong category (e.g. renamed ISO).
        if (fileCategories.Count > 0 && labelCategories.Count > 0 &&
            !fileCategories.Contains(labelCategories[0]))
        {
            return true;
        }

        // A generic family token in one source contradicts the strong family in the other.
        var selectedFamily = FamilyOfCategory(selectedCategory);
        var fileGenericFamily = GenericFamilyOf(fileSignal);
        var labelGenericFamily = GenericFamilyOf(labelSignal);
        if (labelCategories.Count == 0 && fileCategories.Count > 0 &&
            labelGenericFamily is not null && labelGenericFamily != selectedFamily)
        {
            return true;
        }

        if (fileCategories.Count == 0 && labelCategories.Count > 0 &&
            fileGenericFamily is not null && fileGenericFamily != selectedFamily)
        {
            return true;
        }

        return false;
    }

    private static bool HasWindowsBuildCorroboration(string combinedSignal, bool hasExplicitArch)
    {
        if (hasExplicitArch)
        {
            return true;
        }

        string[] buildTokens =
        [
            "x64fre", "cccoma", "cpba", "24h2", "23h2", "22h2", "21h2",
            "26100", "22631", "22000", "19045", "19044", "18363", "build"
        ];
        return buildTokens.Any(t => combinedSignal.Contains(t));
    }

    private static string? FamilyOfCategory(string category) => category switch
    {
        CategoryWindows11 or CategoryWindows10 => "windows",
        CategoryUbuntu or CategoryFedora or CategoryDebian or CategoryArch or
            CategoryLinuxMint or CategoryAlpine => "linux",
        CategoryFreeBsd or CategoryOpenBsd => "bsd",
        CategoryMacOs => "macos",
        _ => null
    };

    private static string? GenericFamilyOf(string signal)
    {
        if (StrongCategoriesInPriorityOrder(signal).Count > 0)
        {
            return null;
        }

        if (signal.Contains("windows"))
        {
            return "windows";
        }

        if (signal.Contains("linux") || signal.Contains("opensuse") ||
            signal.Contains("tinycore") || signal.Contains("suse"))
        {
            return "linux";
        }

        return null;
    }

    private static List<string> StrongCategoriesInPriorityOrder(string signal)
    {
        var found = new List<string>();
        foreach (var category in CategoryPriority)
        {
            if (StrongTokensFor(category).Any(t => signal.Contains(t)))
            {
                found.Add(category);
            }
        }

        return found;
    }

    private static string[] StrongTokensFor(string category) => category switch
    {
        CategoryWindows11 => ["win11", "windows 11", "windows_11", "windows11", "cccoma_x64fre", "cpba_x64fre"],
        CategoryWindows10 => ["win10", "windows 10", "windows_10", "windows10", "esd-iso"],
        CategoryUbuntu => ["ubuntu"],
        CategoryFedora => ["fedora"],
        CategoryDebian => ["debian"],
        CategoryArch => ["archlinux", "arch-linux", "arch_linux", "cachyos", "manjaro"],
        CategoryLinuxMint => ["linuxmint", "linux-mint", "linux_mint", "mint"],
        CategoryAlpine => ["alpine"],
        CategoryFreeBsd => ["freebsd"],
        CategoryOpenBsd => ["openbsd"],
        CategoryMacOs => ["macos", "mac os", "darwin", "opencore", "osx"],
        _ => []
    };

    private static (string PresetId, string SuggestedName, string Explanation) MapCategory(
        string category,
        VmArchitecture arch,
        string? fileName) => category switch
    {
        CategoryWindows11 => ("windows-11", "Windows 11", "Detected Windows 11 installer media."),
        CategoryWindows10 => ("windows-10", "Windows 10", "Detected Windows 10 installer media."),
        CategoryUbuntu => (
            arch switch
            {
                VmArchitecture.Aarch64 => "generic-aarch64",
                VmArchitecture.Riscv64 => "generic-riscv64",
                _ => "ubuntu"
            },
            BeautifyOsName(fileName, "Ubuntu Linux"),
            "Detected Ubuntu installer media."),
        CategoryFedora => (
            arch == VmArchitecture.Aarch64 ? "generic-aarch64" : "fedora",
            BeautifyOsName(fileName, "Fedora Linux"),
            "Detected Fedora installer media."),
        CategoryDebian => (
            arch switch
            {
                VmArchitecture.Aarch64 => "generic-aarch64",
                VmArchitecture.Riscv64 => "generic-riscv64",
                VmArchitecture.I386 => "generic-i386",
                _ => "debian"
            },
            BeautifyOsName(fileName, "Debian GNU/Linux"),
            "Detected Debian installer media."),
        CategoryArch => ("arch", BeautifyOsName(fileName, "Arch Linux"), "Detected Arch-family Linux installer media."),
        CategoryLinuxMint => ("linux-mint", BeautifyOsName(fileName, "Linux Mint"), "Detected Linux Mint installer media."),
        CategoryAlpine => (
            arch switch
            {
                VmArchitecture.Aarch64 => "generic-aarch64",
                VmArchitecture.Riscv64 => "generic-riscv64",
                VmArchitecture.I386 => "generic-i386",
                _ => "ubuntu"
            },
            BeautifyOsName(fileName, "Alpine Linux"),
            "Detected Alpine Linux installer media."),
        CategoryFreeBsd => ("freebsd", BeautifyOsName(fileName, "FreeBSD"), "Detected FreeBSD installer media."),
        CategoryOpenBsd => ("openbsd", BeautifyOsName(fileName, "OpenBSD"), "Detected OpenBSD installer media."),
        CategoryMacOs => (
            arch == VmArchitecture.Ppc64 ? "macos-ppc64" : "macos-x86_64",
            BeautifyOsName(fileName, "macOS"),
            "Detected macOS / Darwin installer media."),
        _ => ("ubuntu", BeautifyOsName(fileName, "Linux VM"), "Detected Linux installer media.")
    };

    public static string? TryReadIso9660VolumeIdentifier(string isoPath)
    {
        try
        {
            if (!File.Exists(isoPath))
            {
                return null;
            }

            using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // Primary Volume Descriptor starts at sector 16 (0x8000)
            const long pvdOffset = 16L * 2048L;
            if (fs.Length < pvdOffset + 128)
            {
                return null;
            }

            fs.Seek(pvdOffset, SeekOrigin.Begin);
            Span<byte> header = stackalloc byte[72];
            var read = fs.Read(header);
            if (read < 72)
            {
                return null;
            }

            // Byte 0 = 1 (Primary Volume Descriptor), Bytes 1..5 = "CD001"
            if (header[0] != 0x01 ||
                header[1] != (byte)'C' ||
                header[2] != (byte)'D' ||
                header[3] != (byte)'0' ||
                header[4] != (byte)'0' ||
                header[5] != (byte)'1')
            {
                return null;
            }

            // Volume Identifier is at offset 40..71 (32 bytes ASCII)
            var label = Encoding.ASCII.GetString(header.Slice(40, 32)).Trim('\0', ' ');
            return string.IsNullOrWhiteSpace(label) ? null : label;
        }
        catch
        {
            return null;
        }
    }

    private static (VmArchitecture Architecture, bool HasExplicitToken) InferArchitecture(string signal)
    {
        if (signal.Contains("aarch64") || signal.Contains("arm64"))
        {
            return (VmArchitecture.Aarch64, true);
        }
        if (signal.Contains("riscv64"))
        {
            return (VmArchitecture.Riscv64, true);
        }
        if (signal.Contains("ppc64le") || signal.Contains("ppc64"))
        {
            return (VmArchitecture.Ppc64, true);
        }
        if (signal.Contains("s390x"))
        {
            return (VmArchitecture.S390x, true);
        }
        if (signal.Contains("i386") || signal.Contains("i686"))
        {
            return (VmArchitecture.I386, true);
        }
        if (signal.Contains("x86_64") || signal.Contains("x86-64") ||
            signal.Contains("amd64") || signal.Contains("x64"))
        {
            return (VmArchitecture.X86_64, true);
        }

        // No explicit architecture token: keep the X86_64 default, but the
        // caller caps confidence at Low for this guess.
        return (VmArchitecture.X86_64, false);
    }

    private static IsoRecognitionResult BuildResult(
        string presetId,
        string suggestedName,
        string? volumeLabel,
        VmArchitecture arch,
        IsoRecognitionConfidence confidence,
        string explanation)
    {
        var preset = GuestPresetCatalog.GetByIdOrDefault(presetId);
        return new IsoRecognitionResult(
            IsRecognized: true,
            Confidence: confidence,
            MatchedPresetId: preset.Id,
            SuggestedVmName: suggestedName,
            OsFamily: preset.OsFamily,
            Architecture: arch,
            SuggestedFirmware: preset.FirmwareType,
            IsoVolumeLabel: volumeLabel,
            Explanation: explanation);
    }

    private static IsoRecognitionResult UnknownResult(string explanation) =>
        new(
            IsRecognized: false,
            Confidence: IsoRecognitionConfidence.Unknown,
            MatchedPresetId: null,
            SuggestedVmName: "New Virtual Machine",
            OsFamily: GuestOsFamily.Other,
            Architecture: VmArchitecture.X86_64,
            SuggestedFirmware: VmFirmwareType.Uefi,
            IsoVolumeLabel: null,
            Explanation: explanation);

    private static string BeautifyOsName(string? rawName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        var cleaned = rawName.Replace('_', ' ').Replace('-', ' ').Trim();
        return cleaned.Length > 40 ? fallback : cleaned;
    }
}
