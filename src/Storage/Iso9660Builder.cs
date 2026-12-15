using System.Buffers.Binary;
using System.Text;

namespace WinQemu.Storage;

public sealed record IsoFileEntry(string FileName, byte[] Content);

/// <summary>
/// Pure C# ISO 9660 + El Torito bootable image builder.
/// Used both to package Cloud-Init (cidata) / Windows Autounattend (OEMDRV) seed ISOs (§37)
/// and to construct bootable El Torito CD-ROM images without external tools.
/// The primary tree keeps plain ISO names; a parallel Joliet tree (UCS-2BE) and
/// minimal Rock Ridge NM/SP system-use entries expose the original file names
/// (e.g. "Autounattend.xml", "user-data") to strict readers (issue #41).
/// </summary>
public static class Iso9660Builder
{
    private const int SectorSize = 2048;
    private const int MaxFilesPerDirectory = 255;
    private const int MaxDirectoryRecordLength = 254;

    private readonly record struct DirectoryRecordSpec(
        byte[] Identifier,
        int ExtentSector,
        int DataLength,
        bool IsDirectory,
        byte[] SystemUse);

    public static void CreateDataIso(
        string outputIsoPath,
        string volumeIdentifier,
        IReadOnlyList<IsoFileEntry> files,
        byte[]? elToritoBootImage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputIsoPath);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(volumeIdentifier);

        if (files.Count > MaxFilesPerDirectory)
        {
            throw new ArgumentException(
                $"An ISO directory may contain at most {MaxFilesPerDirectory} files (got {files.Count}).",
                nameof(files));
        }

        // Validate every name and pre-compute record sizes before writing anything.
        var cleanedNames = new List<string>(files.Count);
        var primaryIds = new List<byte[]>(files.Count);
        var primarySystemUse = new List<byte[]>(files.Count);
        var primaryRecordLengths = new List<int>(files.Count);
        var jolietIds = new List<byte[]>(files.Count);
        var jolietRecordLengths = new List<int>(files.Count);

        foreach (var entry in files)
        {
            if (entry is null || entry.Content is null)
            {
                throw new ArgumentException("ISO file entries and their content must not be null.", nameof(files));
            }

            var clean = string.IsNullOrWhiteSpace(entry.FileName)
                ? string.Empty
                : Path.GetFileName(entry.FileName).Trim();
            if (string.IsNullOrWhiteSpace(clean))
            {
                throw new ArgumentException("ISO file names must not be empty.", nameof(files));
            }

            cleanedNames.Add(clean);

            var isoIdBytes = Encoding.ASCII.GetBytes(FormatIsoFileName(clean));
            byte[] systemUse = [.. BuildPxSystemUse(isDirectory: false), .. BuildNmSystemUse(Encoding.UTF8.GetBytes(clean))];
            var primaryRecLen = DirectoryRecordLength(isoIdBytes.Length, systemUse.Length);
            if (primaryRecLen > MaxDirectoryRecordLength)
            {
                throw new ArgumentException(
                    $"File name '{clean}' produces an ISO directory record of {primaryRecLen} bytes, exceeding the {MaxDirectoryRecordLength}-byte limit.",
                    nameof(files));
            }

            primaryIds.Add(isoIdBytes);
            primarySystemUse.Add(systemUse);
            primaryRecordLengths.Add(primaryRecLen);

            var jolietIdBytes = Encoding.BigEndianUnicode.GetBytes(FormatIsoFileName(clean));
            // ECMA-119 Joliet file identifier limit is 128 bytes (64 UCS-2
            // characters) -- separate from the directory-record limit.
            if (jolietIdBytes.Length > 128)
            {
                throw new ArgumentException(
                    $"File name '{clean}' is {jolietIdBytes.Length} bytes as a Joliet identifier, exceeding the 128-byte identifier limit.",
                    nameof(files));
            }

            var jolietRecLen = DirectoryRecordLength(jolietIdBytes.Length, 0);
            if (jolietRecLen > MaxDirectoryRecordLength)
            {
                throw new ArgumentException(
                    $"File name '{clean}' produces a Joliet directory record of {jolietRecLen} bytes, exceeding the {MaxDirectoryRecordLength}-byte limit.",
                    nameof(files));
            }

            jolietIds.Add(jolietIdBytes);
            jolietRecordLengths.Add(jolietRecLen);
        }

        // Root "." record carries the SUSP "SP" check entry plus an "ER"
        // extensions-reference entry identifying RRIP_1991A; strict Rock
        // Ridge readers (pycdlib, libarchive) only honour NM entries when
        // both are present.
        // RRIP requires a PX (POSIX attributes) entry in every record once
        // Rock Ridge is advertised; SP/ER on the root identify the extension.
        // SUSP requires SP at the very start of the root System Use field:
        // libarchive disables Rock Ridge parsing when it is not there.
        var rootPx = BuildPxSystemUse(isDirectory: true);
        byte[] rootSystemUse =
        [
            (byte)'S', (byte)'P', 7, 1, 0xBE, 0xEF, 0x00,
            .. rootPx,
            (byte)'E', (byte)'R', 18, 1, 10, 0, 0, 1,
            (byte)'R', (byte)'R', (byte)'I', (byte)'P', (byte)'_',
            (byte)'1', (byte)'9', (byte)'9', (byte)'1', (byte)'A'
        ];

        // One ordered record list per directory, shared by sizing and writing:
        // sorting by identifier can change sector padding, so sizing the
        // unsorted input order can underestimate the written extent.
        var primaryOrderedIndexes = Enumerable.Range(0, files.Count)
            .OrderBy(i => primaryIds[i], ByteArrayComparer.Instance)
            .ToList();
        var jolietOrderedIndexes = Enumerable.Range(0, files.Count)
            .OrderBy(i => jolietIds[i], ByteArrayComparer.Instance)
            .ToList();

        var primaryDirBytes = ComputeDirectoryBytes(
        [
            DirectoryRecordLength(1, rootSystemUse.Length), // "."
            DirectoryRecordLength(1, rootPx.Length),       // ".."
            .. primaryOrderedIndexes.Select(i => primaryRecordLengths[i])
        ]);
        var primaryDirSectors = Math.Max(1, (primaryDirBytes + SectorSize - 1) / SectorSize);
        var jolietDirBytes = ComputeDirectoryBytes(
        [
            DirectoryRecordLength(1, 0), // "."
            DirectoryRecordLength(1, 0), // ".."
            .. jolietOrderedIndexes.Select(i => jolietRecordLengths[i])
        ]);
        var jolietDirSectors = Math.Max(1, (jolietDirBytes + SectorSize - 1) / SectorSize);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputIsoPath))!);

        // Layout:
        // Sectors 0..15: System Area (zeros)
        // Sector 16: Primary Volume Descriptor (PVD)
        // Sector 17: El Torito Boot Record Volume Descriptor (if bootable) else Joliet SVD
        // Next sector: Supplementary Volume Descriptor (Joliet SVD, if bootable)
        // Next sector: Volume Descriptor Set Terminator
        // Next sectors: Primary L/M path tables, Joliet L/M path tables
        // Next sectors: Primary root dir extent, Joliet root dir extent
        // Next sector (optional): El Torito Boot Catalog + El Torito Boot Image
        // Subsequent sectors: File extents

        var hasElTorito = elToritoBootImage is { Length: > 0 };
        // Readers expect the El Torito Boot Record immediately after the PVD
        // (sector 17); the Joliet SVD follows it.
        var bootRecordSector = hasElTorito ? 17 : 0;
        var supplementarySector = hasElTorito ? 18 : 17;
        var terminatorSector = hasElTorito ? 19 : 18;
        var lPathTableSector = terminatorSector + 1;
        var mPathTableSector = lPathTableSector + 1;
        var jolietLPathTableSector = mPathTableSector + 1;
        var jolietMPathTableSector = jolietLPathTableSector + 1;
        var rootDirSector = jolietMPathTableSector + 1;
        var jolietRootDirSector = rootDirSector + primaryDirSectors;
        var nextFreeSector = jolietRootDirSector + jolietDirSectors;

        var bootCatalogSector = 0;
        var bootImageSector = 0;
        var bootImageSectorCount = 0;

        if (hasElTorito)
        {
            bootCatalogSector = nextFreeSector++;
            bootImageSector = nextFreeSector;
            bootImageSectorCount = (elToritoBootImage!.Length + SectorSize - 1) / SectorSize;
            nextFreeSector += Math.Max(1, bootImageSectorCount);
        }

        var fileLocations = new List<(IsoFileEntry Entry, int StartSector)>();
        foreach (var file in files)
        {
            var start = nextFreeSector;
            var sectors = Math.Max(1, (file.Content.Length + SectorSize - 1) / SectorSize);
            fileLocations.Add((file, start));
            nextFreeSector += sectors;
        }

        var totalSectors = nextFreeSector;
        var image = new byte[totalSectors * SectorSize];

        // 1. Write Primary Root Directory Extent. Records must be ordered by
        // identifier (ECMA-119 9.3); the same ordered list was used for sizing
        // above, so the extent can never be too small.
        var primarySpecs = new List<DirectoryRecordSpec>
        {
            new([0x00], rootDirSector, primaryDirSectors * SectorSize, true, rootSystemUse),
            new([0x01], rootDirSector, primaryDirSectors * SectorSize, true, rootPx)
        };
        foreach (var i in primaryOrderedIndexes)
        {
            primarySpecs.Add(new DirectoryRecordSpec(
                primaryIds[i], fileLocations[i].StartSector, files[i].Content.Length, false, primarySystemUse[i]));
        }

        WriteDirectoryExtent(
            image.AsSpan(rootDirSector * SectorSize, primaryDirSectors * SectorSize),
            primarySpecs);

        // 2. Write Joliet Root Directory Extent (UCS-2BE names, no system use)
        var jolietSpecs = new List<DirectoryRecordSpec>
        {
            new([0x00], jolietRootDirSector, jolietDirSectors * SectorSize, true, []),
            new([0x01], jolietRootDirSector, jolietDirSectors * SectorSize, true, [])
        };
        // Joliet directory records are likewise ordered by identifier: a
        // cloud-init seed passing user-data before meta-data was out of order.
        foreach (var i in jolietOrderedIndexes)
        {
            jolietSpecs.Add(new DirectoryRecordSpec(
                jolietIds[i], fileLocations[i].StartSector, files[i].Content.Length, false, []));
        }

        WriteDirectoryExtent(
            image.AsSpan(jolietRootDirSector * SectorSize, jolietDirSectors * SectorSize),
            jolietSpecs);

        // 3. Write Path Tables (primary and Joliet)
        WritePathTable(image.AsSpan(lPathTableSector * SectorSize, SectorSize), rootDirSector, bigEndian: false);
        WritePathTable(image.AsSpan(mPathTableSector * SectorSize, SectorSize), rootDirSector, bigEndian: true);
        WritePathTable(image.AsSpan(jolietLPathTableSector * SectorSize, SectorSize), jolietRootDirSector, bigEndian: false);
        WritePathTable(image.AsSpan(jolietMPathTableSector * SectorSize, SectorSize), jolietRootDirSector, bigEndian: true);

        // 4. Write Primary Volume Descriptor at Sector 16
        var pvd = image.AsSpan(16 * SectorSize, SectorSize);
        pvd[0] = 0x01; // Type: Primary Volume Descriptor
        Encoding.ASCII.GetBytes("CD001").CopyTo(pvd[1..6]);
        pvd[6] = 0x01; // Version 1
        WritePaddedAscii(pvd.Slice(8, 32), "WINQEMU");
        WritePaddedAscii(pvd.Slice(40, 32), volumeIdentifier.ToUpperInvariant());
        WriteBothEndianInt32(pvd.Slice(80, 8), totalSectors); // Volume Space Size
        WriteBothEndianInt16(pvd.Slice(120, 4), 1); // Volume Set Size
        WriteBothEndianInt16(pvd.Slice(124, 4), 1); // Volume Sequence Number
        WriteBothEndianInt16(pvd.Slice(128, 4), (short)SectorSize); // Logical Block Size
        WriteBothEndianInt32(pvd.Slice(132, 8), 10); // Path Table Size (10 bytes for root)
        BinaryPrimitives.WriteInt32LittleEndian(pvd.Slice(140, 4), lPathTableSector);
        BinaryPrimitives.WriteInt32BigEndian(pvd.Slice(148, 4), mPathTableSector);
        // Root Directory Record at offset 156 (34 bytes, no system use in the descriptor copy)
        WriteDirectoryRecord(pvd.Slice(156, 34), new byte[] { 0x00 }, rootDirSector, primaryDirSectors * SectorSize, isDirectory: true);
        WritePaddedAscii(pvd.Slice(190, 128), volumeIdentifier.ToUpperInvariant());
        WritePaddedAscii(pvd.Slice(318, 128), "WINQEMU FRONTEND");
        WriteDecDateTime(pvd.Slice(813, 17));
        WriteDecDateTime(pvd.Slice(830, 17));
        WriteUnspecifiedDecDateTime(pvd.Slice(847, 17)); // Expiration: none
        WriteUnspecifiedDecDateTime(pvd.Slice(864, 17)); // Effective: immediately
        pvd[881] = 0x01; // File Structure Version

        // 5. Write Joliet Supplementary Volume Descriptor
        WriteSupplementaryVolumeDescriptor(
            image.AsSpan(supplementarySector * SectorSize, SectorSize),
            volumeIdentifier,
            totalSectors,
            jolietLPathTableSector,
            jolietMPathTableSector,
            jolietRootDirSector,
            jolietDirSectors * SectorSize);

        // 6. Write El Torito Boot Record + Catalog + Image if present
        if (hasElTorito)
        {
            var brvd = image.AsSpan(bootRecordSector * SectorSize, SectorSize);
            brvd[0] = 0x00; // Boot Record
            Encoding.ASCII.GetBytes("CD001").CopyTo(brvd[1..6]);
            brvd[6] = 0x01;
            WritePaddedAscii(brvd.Slice(7, 32), "EL TORITO SPECIFICATION", padChar: '\0');
            BinaryPrimitives.WriteInt32LittleEndian(brvd.Slice(71, 4), bootCatalogSector);

            var cat = image.AsSpan(bootCatalogSector * SectorSize, SectorSize);
            // Validation Entry (32 bytes)
            cat[0] = 0x01; // Header ID
            cat[1] = 0x00; // Platform ID: 80x86
            cat[30] = 0x55;
            cat[31] = 0xAA;
            // Compute 16-bit checksum so sum of all 16-bit words in validation entry == 0
            ushort sum = 0;
            for (var i = 0; i < 32; i += 2)
            {
                sum += BinaryPrimitives.ReadUInt16LittleEndian(cat.Slice(i, 2));
            }
            var checksum = (ushort)(0 - sum);
            BinaryPrimitives.WriteUInt16LittleEndian(cat.Slice(28, 2), checksum);

            // Initial/Default Entry (32 bytes at offset 32)
            var initEntry = cat.Slice(32, 32);
            initEntry[0] = 0x88; // Bootable
            initEntry[1] = 0x00; // No emulation
            BinaryPrimitives.WriteUInt16LittleEndian(initEntry.Slice(2, 2), 0x0000); // Load segment (default 0x07C0)
            var virtualSectors = (ushort)Math.Clamp((elToritoBootImage!.Length + 511) / 512, 1, 64);
            BinaryPrimitives.WriteUInt16LittleEndian(initEntry.Slice(6, 2), virtualSectors);
            BinaryPrimitives.WriteInt32LittleEndian(initEntry.Slice(8, 4), bootImageSector);

            elToritoBootImage.CopyTo(image.AsSpan(bootImageSector * SectorSize));
        }

        // 7. Write Volume Descriptor Set Terminator
        var term = image.AsSpan(terminatorSector * SectorSize, SectorSize);
        term[0] = 0xFF;
        Encoding.ASCII.GetBytes("CD001").CopyTo(term[1..6]);
        term[6] = 0x01;

        // 8. Write File Extents
        foreach (var (entry, startSector) in fileLocations)
        {
            entry.Content.CopyTo(image.AsSpan(startSector * SectorSize));
        }

        File.WriteAllBytes(outputIsoPath, image);
    }

    private static int DirectoryRecordSystemUseStart(int identifierLength) =>
        33 + identifierLength + ((identifierLength & 1) == 0 ? 1 : 0);

    private static int DirectoryRecordLength(int identifierLength, int systemUseLength)
    {
        var length = DirectoryRecordSystemUseStart(identifierLength) + systemUseLength;
        return (length & 1) != 0 ? length + 1 : length;
    }

    private static int ComputeDirectoryBytes(IReadOnlyList<int> recordLengths)
    {
        var offset = 0;
        foreach (var recordLength in recordLengths)
        {
            var inSector = offset % SectorSize;
            if (inSector + recordLength > SectorSize)
            {
                offset += SectorSize - inSector;
            }

            offset += recordLength;
        }

        return offset;
    }

    private static byte[] BuildNmSystemUse(byte[] nameBytes)
    {
        // SUSP NM entries: "NM", length, version 1, flags (bit 0 = continues in
        // the next NM entry), then the name component bytes.
        var result = new List<byte>();
        var offset = 0;
        do
        {
            var chunk = Math.Min(nameBytes.Length - offset, 100);
            var continues = offset + chunk < nameBytes.Length;
            result.Add((byte)'N');
            result.Add((byte)'M');
            result.Add((byte)(5 + chunk));
            result.Add(1);
            result.Add(continues ? (byte)1 : (byte)0);
            result.AddRange(nameBytes.AsSpan(offset, chunk).ToArray());
            offset += chunk;
        }
        while (offset < nameBytes.Length);

        return result.ToArray();
    }

    // SUSP PX entry (RRIP 4.1.1): POSIX mode, link count, uid, gid, serial, each
    // stored both-endian as 8 bytes. Total entry length is 36.
    private static byte[] BuildPxSystemUse(bool isDirectory)
    {
        var entry = new byte[36];
        entry[0] = (byte)'P';
        entry[1] = (byte)'X';
        entry[2] = 36;
        entry[3] = 1;
        var span = entry.AsSpan(4);
        WriteBothEndianUInt32(span[..8], isDirectory ? 0x41EDu : 0x81A4u); // 040755 / 0100644
        WriteBothEndianUInt32(span.Slice(8, 8), isDirectory ? 2u : 1u);     // nlink
        WriteBothEndianUInt32(span.Slice(16, 8), 0);                        // uid
        WriteBothEndianUInt32(span.Slice(24, 8), 0);                        // gid
        return entry;
    }

    private static void WriteBothEndianUInt32(Span<byte> target, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target[..4], value);
        BinaryPrimitives.WriteUInt32BigEndian(target.Slice(4, 4), value);
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            return x.AsSpan().SequenceCompareTo(y.AsSpan());
        }
    }

    private static int WriteDirectoryExtent(Span<byte> extent, IReadOnlyList<DirectoryRecordSpec> records)
    {
        var cursor = 0;
        foreach (var record in records)
        {
            var recordLength = DirectoryRecordLength(record.Identifier.Length, record.SystemUse.Length);
            var inSector = cursor % SectorSize;
            if (inSector + recordLength > SectorSize)
            {
                // Directory records must not cross a logical sector boundary.
                cursor += SectorSize - inSector;
            }

            cursor += WriteDirectoryRecord(
                extent.Slice(cursor),
                record.Identifier,
                record.ExtentSector,
                record.DataLength,
                record.IsDirectory,
                record.SystemUse);
        }

        return cursor;
    }

    private static int WriteDirectoryRecord(
        Span<byte> target,
        string identifier,
        int extentSector,
        int dataLength,
        bool isDirectory) =>
        WriteDirectoryRecord(target, Encoding.ASCII.GetBytes(identifier), extentSector, dataLength, isDirectory, default);

    private static int WriteDirectoryRecord(
        Span<byte> target,
        byte[] identifierBytes,
        int extentSector,
        int dataLength,
        bool isDirectory,
        ReadOnlySpan<byte> systemUse = default)
    {
        var recLen = DirectoryRecordLength(identifierBytes.Length, systemUse.Length);
        var rec = target[..recLen];
        rec.Clear();
        rec[0] = (byte)recLen;
        WriteBothEndianInt32(rec.Slice(2, 8), extentSector);
        WriteBothEndianInt32(rec.Slice(10, 8), dataLength);

        var now = DateTime.UtcNow;
        rec[18] = (byte)(now.Year - 1900);
        rec[19] = (byte)now.Month;
        rec[20] = (byte)now.Day;
        rec[21] = (byte)now.Hour;
        rec[22] = (byte)now.Minute;
        rec[23] = (byte)now.Second;
        rec[25] = isDirectory ? (byte)0x02 : (byte)0x00;

        WriteBothEndianInt16(rec.Slice(28, 4), 1); // Volume Sequence Number
        rec[32] = (byte)identifierBytes.Length;
        identifierBytes.CopyTo(rec.Slice(33, identifierBytes.Length));
        if (systemUse.Length > 0)
        {
            systemUse.CopyTo(rec.Slice(DirectoryRecordSystemUseStart(identifierBytes.Length), systemUse.Length));
        }

        return recLen;
    }

    private static void WriteSupplementaryVolumeDescriptor(
        Span<byte> svd,
        string volumeIdentifier,
        int totalSectors,
        int lPathTableSector,
        int mPathTableSector,
        int rootDirSector,
        int rootDirDataLength)
    {
        svd.Clear();
        svd[0] = 0x02; // Type: Supplementary Volume Descriptor (Joliet)
        Encoding.ASCII.GetBytes("CD001").CopyTo(svd[1..6]);
        svd[6] = 0x01; // Version 1
        svd[7] = 0x00; // Volume flags: registered escape sequences
        WritePaddedUcs2(svd.Slice(8, 32), "WINQEMU");
        WritePaddedUcs2(svd.Slice(40, 32), volumeIdentifier.ToUpperInvariant());
        WriteBothEndianInt32(svd.Slice(80, 8), totalSectors); // Volume Space Size
        // UCS-2 level-3 escape sequence at offset 88, zero padded. Readers use
        // the FIRST sequence, so declaring level 1 ("%/@") while writing
        // long Joliet names would apply level-1 length limits to them.
        Encoding.ASCII.GetBytes("%/E").CopyTo(svd.Slice(88, 32));
        WriteBothEndianInt16(svd.Slice(120, 4), 1); // Volume Set Size
        WriteBothEndianInt16(svd.Slice(124, 4), 1); // Volume Sequence Number
        WriteBothEndianInt16(svd.Slice(128, 4), (short)SectorSize); // Logical Block Size
        WriteBothEndianInt32(svd.Slice(132, 8), 10); // Path Table Size (10 bytes for root)
        BinaryPrimitives.WriteInt32LittleEndian(svd.Slice(140, 4), lPathTableSector);
        BinaryPrimitives.WriteInt32BigEndian(svd.Slice(148, 4), mPathTableSector);
        WriteDirectoryRecord(svd.Slice(156, 34), new byte[] { 0x00 }, rootDirSector, rootDirDataLength, isDirectory: true);
        WritePaddedUcs2(svd.Slice(190, 128), "WINQEMU FRONTEND");
        WritePaddedUcs2(svd.Slice(318, 128), "WINQEMU FRONTEND");
        WriteDecDateTime(svd.Slice(813, 17));
        WriteDecDateTime(svd.Slice(830, 17));
        WriteUnspecifiedDecDateTime(svd.Slice(847, 17)); // Expiration: none
        WriteUnspecifiedDecDateTime(svd.Slice(864, 17)); // Effective: immediately
        svd[881] = 0x01; // File Structure Version
    }

    private static void WritePathTable(Span<byte> sector, int rootExtentSector, bool bigEndian)
    {
        sector.Clear();
        sector[0] = 1; // Length of Directory Identifier
        sector[1] = 0; // Extended Attribute Record Length
        if (bigEndian)
        {
            BinaryPrimitives.WriteInt32BigEndian(sector.Slice(2, 4), rootExtentSector);
            BinaryPrimitives.WriteInt16BigEndian(sector.Slice(6, 2), 1);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(sector.Slice(2, 4), rootExtentSector);
            BinaryPrimitives.WriteInt16LittleEndian(sector.Slice(6, 2), 1);
        }
        sector[8] = 0; // Root identifier
        sector[9] = 0; // Padding
    }

    private static string FormatIsoFileName(string name)
    {
        var clean = Path.GetFileName(name).Trim();
        return clean + ";1";
    }

    private static void WritePaddedAscii(Span<byte> target, string text, char padChar = ' ')
    {
        target.Fill((byte)padChar);
        var bytes = Encoding.ASCII.GetBytes(text);
        bytes.AsSpan(0, Math.Min(bytes.Length, target.Length)).CopyTo(target);
    }

    private static void WritePaddedUcs2(Span<byte> target, string text)
    {
        for (var i = 0; i < target.Length; i++)
        {
            target[i] = (i & 1) == 0 ? (byte)0x00 : (byte)0x20;
        }

        var charCount = Math.Min(text.Length, target.Length / 2);
        if (charCount > 0)
        {
            Encoding.BigEndianUnicode.GetBytes(text.Substring(0, charCount)).CopyTo(target);
        }
    }

    private static void WriteBothEndianInt32(Span<byte> target, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(target[..4], value);
        BinaryPrimitives.WriteInt32BigEndian(target.Slice(4, 4), value);
    }

    private static void WriteBothEndianInt16(Span<byte> target, short value)
    {
        BinaryPrimitives.WriteInt16LittleEndian(target[..2], value);
        BinaryPrimitives.WriteInt16BigEndian(target.Slice(2, 2), value);
    }

    private static void WriteDecDateTime(Span<byte> target)
    {
        var str = DateTime.UtcNow.ToString("yyyyMMddHHmmss00");
        Encoding.ASCII.GetBytes(str).CopyTo(target[..16]);
        target[16] = 0;
    }

    // ECMA-119: an unspecified volume date is sixteen ASCII '0' characters
    // followed by a zero GMT offset byte -- not binary zeroes.
    private static void WriteUnspecifiedDecDateTime(Span<byte> target)
    {
        target[..17].Fill((byte)'0');
        target[16] = 0;
    }
}
