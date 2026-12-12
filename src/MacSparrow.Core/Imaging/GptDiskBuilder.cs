using System.Buffers.Binary;
using System.Text;

namespace MacSparrow.Core.Imaging;

/// <summary>
/// Tipo di contenuto rilevato all'interno di un'immagine disco macOS decompressa.
/// </summary>
public enum DetectedImagePayloadLayout
{
    CompleteGptDisk,
    CompleteApplePartitionMapDisk,
    CompleteMbrOrIsoDisk,
    RawHfsPlusVolume,
    RawApfsContainer,
    UnknownRawVolume
}

/// <summary>
/// Descrive una partizione estratta da una tabella GPT esistente (es. dentro BaseSystem.dmg).
/// </summary>
public readonly record struct GptPartitionSlice(
    Guid TypeGuid,
    ulong FirstLba,
    ulong LastLba,
    string Name)
{
    public long OffsetBytes => (long)(FirstLba * GptDiskBuilder.SectorSize);
    public long LengthBytes => (long)((LastLba - FirstLba + 1UL) * GptDiskBuilder.SectorSize);
}

/// <summary>
/// Costruttore conforme a UEFI / Apple EFI per tabelle di partizione GUID (GPT), Protective MBR
/// e partizione EFI System Partition (ESP FAT32 da 200 MiB).
/// </summary>
public static class GptDiskBuilder
{
    public const int SectorSize = 512;
    public const int PhysicalAlignmentBytes = 4096; // 8 settori da 512 byte per I/O raw compatibile 512e/4Kn
    public const int PartitionEntrySize = 128;
    public const int PartitionEntryCount = 128;
    public const int PartitionArraySectors = (PartitionEntryCount * PartitionEntrySize) / SectorSize; // 32 settori
    public const ulong FirstUsableLba = 34;

    // Layout standard Apple Mac:
    // Partizione 1 (EFI System Partition FAT32): LBA 2048 .. 411647 (200 MiB = 409.600 settori)
    // Partizione 2 (Apple_HFS / Apple_APFS):     LBA 411648 in poi (allineata a 1 MiB e 4096 byte)
    public const ulong EspStartLba = 2048;
    public const ulong EspSectorCount = 409_600; // 200 MiB
    public const ulong EspEndLba = EspStartLba + EspSectorCount - 1;
    public const ulong DefaultApplePartitionStartLba = EspEndLba + 1; // LBA 411648 (offset 201 MiB)

    // Compatibilità retroattiva per test su dischi piccoli (< 256 MiB) senza ESP da 200 MiB
    public const ulong DefaultFirstPartitionLba = 2048;

    private const ulong EfiPartSignature = 0x5452415020494645UL; // "EFI PART" LE

    public static readonly Guid EfiSystemPartitionTypeGuid = Guid.Parse("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    public static readonly Guid AppleHfsPlusTypeGuid = Guid.Parse("48465300-0000-11AA-AA11-00306543ECAC");
    public static readonly Guid AppleApfsTypeGuid = Guid.Parse("7C3457EF-0000-11AA-AA11-00306543ECAC");
    public static readonly Guid AppleBootTypeGuid = Guid.Parse("426F6F74-0000-11AA-AA11-00306543ECAC");

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    /// <summary>
    /// Analizza i primi 2048 byte di uno stream immagine decompresso per identificarne il layout.
    /// </summary>
    public static DetectedImagePayloadLayout DetectPayloadLayout(ReadOnlySpan<byte> first2048Bytes)
    {
        if (first2048Bytes.Length >= 1024)
        {
            ulong lba1Sig = BinaryPrimitives.ReadUInt64LittleEndian(first2048Bytes.Slice(512, 8));
            if (lba1Sig == EfiPartSignature)
            {
                return DetectedImagePayloadLayout.CompleteGptDisk;
            }

            ushort apmSig0 = BinaryPrimitives.ReadUInt16BigEndian(first2048Bytes.Slice(0, 2));
            ushort apmSig1 = BinaryPrimitives.ReadUInt16BigEndian(first2048Bytes.Slice(512, 2));
            if (apmSig0 == 0x4552 || apmSig1 == 0x504D)
            {
                return DetectedImagePayloadLayout.CompleteApplePartitionMapDisk;
            }
        }

        if (first2048Bytes.Length >= 1028)
        {
            ushort hfsMagic = BinaryPrimitives.ReadUInt16BigEndian(first2048Bytes.Slice(1024, 2));
            if (hfsMagic is 0x482B or 0x4858)
            {
                return DetectedImagePayloadLayout.RawHfsPlusVolume;
            }
        }

        if (first2048Bytes.Length >= 36)
        {
            if (first2048Bytes.Slice(32, 4).SequenceEqual("NXSB"u8))
            {
                return DetectedImagePayloadLayout.RawApfsContainer;
            }
        }

        if (first2048Bytes.Length >= 512 &&
            first2048Bytes[510] == 0x55 &&
            first2048Bytes[511] == 0xAA)
        {
            return DetectedImagePayloadLayout.CompleteMbrOrIsoDisk;
        }

        return DetectedImagePayloadLayout.UnknownRawVolume;
    }

    /// <summary>
    /// Legge le partizioni non vuote presenti nei primi 34 settori di un'immagine GPT.
    /// I file BaseSystem.dmg di Apple contengono tipicamente una GPT con una sola partizione Apple_HFS (LBA 40..)
    /// priva della EFI System Partition da 200 MiB richiesta da molti Mac Intel nello Startup Manager.
    /// </summary>
    public static IReadOnlyList<GptPartitionSlice> ParseGptPartitions(ReadOnlySpan<byte> first34Sectors)
    {
        var list = new List<GptPartitionSlice>();
        if (first34Sectors.Length < 34 * SectorSize)
        {
            return list;
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(first34Sectors.Slice(SectorSize, 8)) != EfiPartSignature)
        {
            return list;
        }

        var entriesArea = first34Sectors.Slice(2 * SectorSize, 32 * SectorSize);
        for (int i = 0; i < PartitionEntryCount; i++)
        {
            var entry = entriesArea.Slice(i * PartitionEntrySize, PartitionEntrySize);
            var typeGuid = new Guid(entry.Slice(0, 16));
            if (typeGuid == Guid.Empty)
            {
                continue;
            }

            ulong firstLba = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(32, 8));
            ulong lastLba = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(40, 8));
            if (lastLba < firstLba || firstLba == 0)
            {
                continue;
            }

            string name = Encoding.Unicode.GetString(entry.Slice(56, 72)).TrimEnd('\0');
            list.Add(new GptPartitionSlice(typeGuid, firstLba, lastLba, name));
        }

        return list;
    }

    /// <summary>
    /// Costruisce una tabella GPT standard Apple a 2 partizioni:
    /// 1) EFI System Partition (200 MiB FAT32, LBA 2048..411647)
    /// 2) Partizione Apple HFS+ o APFS avviabile (LBA 411648..)
    /// </summary>
    public static (byte[] PrimaryRegion34Sectors, byte[] SecondaryRegion33Sectors, ulong ApplePartitionStartLba) CreateAppleStandardDualPartitionGpt(
        long physicalDiskBytes,
        long applePartitionPayloadBytes,
        Guid applePartitionTypeGuid,
        string applePartitionName = "macOS Base System")
    {
        ulong totalSectors = (ulong)(physicalDiskBytes / SectorSize);
        ulong payloadSectors = (ulong)((applePartitionPayloadBytes + SectorSize - 1) / SectorSize);
        ulong lastUsableLba = totalSectors - 34;

        // Se il disco è abbastanza capiente (>= 512 MiB, come tutte le vere chiavette USB da 8/16+ GB),
        // includiamo la EFI System Partition standard Apple da 200 MiB prima della partizione macOS.
        bool includeEsp = totalSectors >= (DefaultApplePartitionStartLba + payloadSectors + 64);

        if (!includeEsp)
        {
            var (primSingle, secSingle) = CreateSingleApplePartitionGpt(
                physicalDiskBytes,
                applePartitionPayloadBytes,
                applePartitionTypeGuid,
                applePartitionName);
            return (primSingle, secSingle, DefaultFirstPartitionLba);
        }

        ulong appleStartLba = DefaultApplePartitionStartLba;
        ulong appleEndLba = appleStartLba + payloadSectors - 1;

        if (appleEndLba > lastUsableLba)
        {
            throw new InvalidOperationException(
                $"L'unità USB selezionata è troppo piccola per contenere la partizione EFI e l'immagine ({applePartitionPayloadBytes} byte).");
        }

        Guid diskGuid = Guid.NewGuid();
        byte[] partitionArray = new byte[PartitionEntryCount * PartitionEntrySize];

        // Voce 0: EFI System Partition (200 MiB FAT32)
        WritePartitionEntry(
            partitionArray.AsSpan(0, PartitionEntrySize),
            EfiSystemPartitionTypeGuid,
            Guid.NewGuid(),
            EspStartLba,
            EspEndLba,
            attributes: 0,
            "EFI System Partition");

        // Voce 1: Volume di avvio Apple (HFS+ / APFS)
        WritePartitionEntry(
            partitionArray.AsSpan(PartitionEntrySize, PartitionEntrySize),
            applePartitionTypeGuid,
            Guid.NewGuid(),
            appleStartLba,
            appleEndLba,
            attributes: 0,
            applePartitionName);

        uint partitionArrayCrc = ComputeCrc32(partitionArray);

        byte[] primaryRegion = new byte[34 * SectorSize];
        WriteProtectiveMbr(primaryRegion.AsSpan(0, SectorSize), totalSectors);
        WriteGptHeader(
            primaryRegion.AsSpan(SectorSize, SectorSize),
            currentLba: 1,
            backupLba: totalSectors - 1,
            firstUsableLba: FirstUsableLba,
            lastUsableLba: lastUsableLba,
            diskGuid: diskGuid,
            partitionEntriesStartLba: 2,
            partitionArrayCrc: partitionArrayCrc);
        partitionArray.CopyTo(primaryRegion.AsSpan(2 * SectorSize));

        byte[] secondaryRegion = new byte[33 * SectorSize];
        partitionArray.CopyTo(secondaryRegion.AsSpan(0, 32 * SectorSize));
        WriteGptHeader(
            secondaryRegion.AsSpan(32 * SectorSize, SectorSize),
            currentLba: totalSectors - 1,
            backupLba: 1,
            firstUsableLba: FirstUsableLba,
            lastUsableLba: lastUsableLba,
            diskGuid: diskGuid,
            partitionEntriesStartLba: totalSectors - 33,
            partitionArrayCrc: partitionArrayCrc);

        return (primaryRegion, secondaryRegion, appleStartLba);
    }

    /// <summary>
    /// Genera il primo MiB (1.048.576 byte, multiplo esatto di 4096) di una partizione EFI System Partition
    /// formattata in FAT32 conforme alle specifiche UEFI/Apple (200 MiB = 409.600 settori, 4 settori/cluster = 101.992 cluster >= 65.525).
    /// </summary>
    public static byte[] CreateFormattedFat32EspFirstMegabyte()
    {
        const int bufferBytes = 1024 * 1024; // 2048 settori (copre interamente BPB + 2 FAT da 800 settori + root dir a settore 1632)
        const ushort reservedSectors = 32;
        const byte numFats = 2;
        const byte sectorsPerCluster = 4; // 2048 byte/cluster -> ~101.992 cluster (> 65.525 = FAT32 autentico)
        const uint totalSectors = (uint)EspSectorCount; // 409.600
        const uint fatSectors = 800;
        const int rootDirSector = reservedSectors + (numFats * (int)fatSectors); // 1632
        const int efiDirSector = rootDirSector + sectorsPerCluster;              // 1636

        byte[] esp = new byte[bufferBytes];

        // 1. FAT32 Boot Sector (BPB) a settore 0 e copia di backup a settore 6
        WriteFat32BootSector(esp.AsSpan(0, SectorSize), totalSectors, fatSectors, reservedSectors, sectorsPerCluster);
        esp.AsSpan(0, SectorSize).CopyTo(esp.AsSpan(6 * SectorSize, SectorSize));

        // 2. FSInfo a settore 1 e copia di backup a settore 7
        uint totalClusters = (totalSectors - (uint)rootDirSector) / sectorsPerCluster;
        WriteFat32FsInfo(esp.AsSpan(1 * SectorSize, SectorSize), freeClusters: totalClusters - 2, nextFreeCluster: 4);
        esp.AsSpan(1 * SectorSize, SectorSize).CopyTo(esp.AsSpan(7 * SectorSize, SectorSize));

        // 3. Tabella FAT #1 (settore 32) e FAT #2 (settore 832)
        for (int fatIndex = 0; fatIndex < numFats; fatIndex++)
        {
            var fat = esp.AsSpan((reservedSectors + fatIndex * (int)fatSectors) * SectorSize, SectorSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fat.Slice(0, 4), 0x0FFFFFF8U); // Media descriptor
            BinaryPrimitives.WriteUInt32LittleEndian(fat.Slice(4, 4), 0x0FFFFFFFU); // EOC
            BinaryPrimitives.WriteUInt32LittleEndian(fat.Slice(8, 4), 0x0FFFFFFFU); // Cluster 2: Root Directory
            BinaryPrimitives.WriteUInt32LittleEndian(fat.Slice(12, 4), 0x0FFFFFFFU); // Cluster 3: Cartella \EFI
        }

        // 4. Root Directory (Cluster 2 = settore 1632): Volume Label "EFI" + directory "EFI"
        var rootDir = esp.AsSpan(rootDirSector * SectorSize, 64);
        Encoding.ASCII.GetBytes("EFI        ", rootDir.Slice(0, 11));
        rootDir[11] = 0x08; // ATTR_VOLUME_ID

        var efiEntry = rootDir.Slice(32, 32);
        Encoding.ASCII.GetBytes("EFI        ", efiEntry.Slice(0, 11));
        efiEntry[11] = 0x10; // ATTR_DIRECTORY
        BinaryPrimitives.WriteUInt16LittleEndian(efiEntry.Slice(26, 2), 3); // FirstClusterLow = 3

        // 5. Directory \EFI (Cluster 3 = settore 1636): voci "." e ".."
        var efiDir = esp.AsSpan(efiDirSector * SectorSize, 64);
        Encoding.ASCII.GetBytes(".          ", efiDir.Slice(0, 11));
        efiDir[11] = 0x10;
        BinaryPrimitives.WriteUInt16LittleEndian(efiDir.Slice(26, 2), 3);

        Encoding.ASCII.GetBytes("..         ", efiDir.Slice(32, 11));
        efiDir[32 + 11] = 0x10;
        BinaryPrimitives.WriteUInt16LittleEndian(efiDir.Slice(32 + 26, 2), 0);

        return esp;
    }

    public static (byte[] PrimaryRegion34Sectors, byte[] SecondaryRegion33Sectors) CreateSingleApplePartitionGpt(
        long physicalDiskBytes,
        long partitionPayloadBytes,
        Guid partitionTypeGuid,
        string partitionName = "macOS Base System")
    {
        ulong totalSectors = (ulong)(physicalDiskBytes / SectorSize);
        ulong payloadSectors = (ulong)((partitionPayloadBytes + SectorSize - 1) / SectorSize);
        ulong partitionStartLba = DefaultFirstPartitionLba;
        ulong partitionEndLba = partitionStartLba + payloadSectors - 1;
        ulong lastUsableLba = totalSectors - 34;

        if (partitionEndLba > lastUsableLba)
        {
            throw new InvalidOperationException(
                $"L'unità USB selezionata è troppo piccola per contenere l'immagine ({partitionPayloadBytes} byte).");
        }

        Guid diskGuid = Guid.NewGuid();
        Guid partUniqueGuid = Guid.NewGuid();

        byte[] partitionArray = new byte[PartitionEntryCount * PartitionEntrySize];
        WritePartitionEntry(
            partitionArray.AsSpan(0, PartitionEntrySize),
            partitionTypeGuid,
            partUniqueGuid,
            partitionStartLba,
            partitionEndLba,
            attributes: 0,
            partitionName);

        uint partitionArrayCrc = ComputeCrc32(partitionArray);

        byte[] primaryRegion = new byte[34 * SectorSize];
        WriteProtectiveMbr(primaryRegion.AsSpan(0, SectorSize), totalSectors);
        WriteGptHeader(
            primaryRegion.AsSpan(SectorSize, SectorSize),
            currentLba: 1,
            backupLba: totalSectors - 1,
            firstUsableLba: FirstUsableLba,
            lastUsableLba: lastUsableLba,
            diskGuid: diskGuid,
            partitionEntriesStartLba: 2,
            partitionArrayCrc: partitionArrayCrc);
        partitionArray.CopyTo(primaryRegion.AsSpan(2 * SectorSize));

        byte[] secondaryRegion = new byte[33 * SectorSize];
        partitionArray.CopyTo(secondaryRegion.AsSpan(0, 32 * SectorSize));
        WriteGptHeader(
            secondaryRegion.AsSpan(32 * SectorSize, SectorSize),
            currentLba: totalSectors - 1,
            backupLba: 1,
            firstUsableLba: FirstUsableLba,
            lastUsableLba: lastUsableLba,
            diskGuid: diskGuid,
            partitionEntriesStartLba: totalSectors - 33,
            partitionArrayCrc: partitionArrayCrc);

        return (primaryRegion, secondaryRegion);
    }

    public static byte[] RelocateExistingGptToDiskEnd(Span<byte> first34Sectors, long physicalDiskBytes)
    {
        if (first34Sectors.Length < 34 * SectorSize)
        {
            throw new ArgumentException("Servono almeno i primi 34 settori del disco GPT.", nameof(first34Sectors));
        }

        ulong totalSectors = (ulong)(physicalDiskBytes / SectorSize);
        ulong backupHeaderLba = totalSectors - 1;
        ulong backupEntriesLba = totalSectors - 33;
        ulong lastUsableLba = totalSectors - 34;

        WriteProtectiveMbr(first34Sectors.Slice(0, SectorSize), totalSectors);

        var primaryHeader = first34Sectors.Slice(SectorSize, SectorSize);
        var partArray = first34Sectors.Slice(2 * SectorSize, 32 * SectorSize);
        uint partArrayCrc = ComputeCrc32(partArray);

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(primaryHeader.Slice(12, 4));
        if (headerSize < 92 || headerSize > SectorSize)
        {
            headerSize = 92;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(primaryHeader.Slice(24, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(primaryHeader.Slice(32, 8), backupHeaderLba);
        BinaryPrimitives.WriteUInt64LittleEndian(primaryHeader.Slice(48, 8), lastUsableLba);
        BinaryPrimitives.WriteUInt32LittleEndian(primaryHeader.Slice(88, 4), partArrayCrc);

        BinaryPrimitives.WriteUInt32LittleEndian(primaryHeader.Slice(16, 4), 0U);
        uint primaryCrc = ComputeCrc32(primaryHeader.Slice(0, (int)headerSize));
        BinaryPrimitives.WriteUInt32LittleEndian(primaryHeader.Slice(16, 4), primaryCrc);

        byte[] secondaryRegion = new byte[33 * SectorSize];
        partArray.CopyTo(secondaryRegion.AsSpan(0, 32 * SectorSize));

        var backupHeader = secondaryRegion.AsSpan(32 * SectorSize, SectorSize);
        primaryHeader.CopyTo(backupHeader);
        BinaryPrimitives.WriteUInt64LittleEndian(backupHeader.Slice(24, 8), backupHeaderLba);
        BinaryPrimitives.WriteUInt64LittleEndian(backupHeader.Slice(32, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(backupHeader.Slice(72, 8), backupEntriesLba);
        BinaryPrimitives.WriteUInt32LittleEndian(backupHeader.Slice(16, 4), 0U);
        uint backupCrc = ComputeCrc32(backupHeader.Slice(0, (int)headerSize));
        BinaryPrimitives.WriteUInt32LittleEndian(backupHeader.Slice(16, 4), backupCrc);

        return secondaryRegion;
    }

    private static void WriteFat32BootSector(
        Span<byte> sector,
        uint totalSectors,
        uint fatSectors,
        ushort reservedSectors,
        byte sectorsPerCluster)
    {
        sector.Clear();
        sector[0] = 0xEB;
        sector[1] = 0x58;
        sector[2] = 0x90;
        Encoding.ASCII.GetBytes("MSDOS5.0", sector.Slice(3, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(sector.Slice(11, 2), SectorSize);
        sector[13] = sectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(sector.Slice(14, 2), reservedSectors);
        sector[16] = 2; // NumFATs
        sector[21] = 0xF8; // Media
        BinaryPrimitives.WriteUInt16LittleEndian(sector.Slice(24, 2), 63);
        BinaryPrimitives.WriteUInt16LittleEndian(sector.Slice(26, 2), 255);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(28, 4), (uint)EspStartLba);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(32, 4), totalSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(36, 4), fatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(44, 4), 2U); // RootClus = 2
        BinaryPrimitives.WriteUInt16LittleEndian(sector.Slice(48, 2), 1);  // FSInfo = 1
        BinaryPrimitives.WriteUInt16LittleEndian(sector.Slice(50, 2), 6);  // BkBootSec = 6
        sector[64] = 0x80;
        sector[66] = 0x29;
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(67, 4), 0x4D535052U);
        Encoding.ASCII.GetBytes("EFI        ", sector.Slice(71, 11));
        Encoding.ASCII.GetBytes("FAT32   ", sector.Slice(82, 8));
        sector[510] = 0x55;
        sector[511] = 0xAA;
    }

    private static void WriteFat32FsInfo(Span<byte> sector, uint freeClusters, uint nextFreeCluster)
    {
        sector.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(0, 4), 0x41615252U);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(484, 4), 0x61417272U);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(488, 4), freeClusters);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(492, 4), nextFreeCluster);
        sector[510] = 0x55;
        sector[511] = 0xAA;
    }

    private static void WriteProtectiveMbr(Span<byte> sector0, ulong totalDiskSectors)
    {
        sector0.Clear();
        var entry1 = sector0.Slice(446, 16);
        entry1[0] = 0x00;
        entry1[1] = 0x00;
        entry1[2] = 0x02;
        entry1[3] = 0x00;
        entry1[4] = 0xEE;
        entry1[5] = 0xFF;
        entry1[6] = 0xFF;
        entry1[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(entry1.Slice(8, 4), 1U);

        ulong protectiveSectors = totalDiskSectors > 1 ? totalDiskSectors - 1 : 1;
        uint clampedSectors = protectiveSectors > uint.MaxValue ? uint.MaxValue : (uint)protectiveSectors;
        BinaryPrimitives.WriteUInt32LittleEndian(entry1.Slice(12, 4), clampedSectors);

        sector0[510] = 0x55;
        sector0[511] = 0xAA;
    }

    private static void WriteGptHeader(
        Span<byte> sector,
        ulong currentLba,
        ulong backupLba,
        ulong firstUsableLba,
        ulong lastUsableLba,
        Guid diskGuid,
        ulong partitionEntriesStartLba,
        uint partitionArrayCrc)
    {
        sector.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(0, 8), EfiPartSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(8, 4), 0x00010000U);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(12, 4), 92U);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(16, 4), 0U);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(20, 4), 0U);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(24, 8), currentLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(32, 8), backupLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(40, 8), firstUsableLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(48, 8), lastUsableLba);
        diskGuid.ToByteArray().CopyTo(sector.Slice(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(72, 8), partitionEntriesStartLba);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(80, 4), PartitionEntryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(84, 4), PartitionEntrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(88, 4), partitionArrayCrc);

        uint headerCrc = ComputeCrc32(sector.Slice(0, 92));
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(16, 4), headerCrc);
    }

    private static void WritePartitionEntry(
        Span<byte> entry,
        Guid typeGuid,
        Guid uniqueGuid,
        ulong firstLba,
        ulong lastLba,
        ulong attributes,
        string name)
    {
        entry.Clear();
        typeGuid.ToByteArray().CopyTo(entry.Slice(0, 16));
        uniqueGuid.ToByteArray().CopyTo(entry.Slice(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(32, 8), firstLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(40, 8), lastLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(48, 8), attributes);

        string truncated = name.Length > 36 ? name[..36] : name;
        Encoding.Unicode.GetBytes(truncated, entry.Slice(56, 72));
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFU;
        foreach (byte b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320U ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }
}
