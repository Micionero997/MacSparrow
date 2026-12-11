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
/// Costruttore conforme a UEFI / Apple EFI per tabelle di partizione GUID (GPT) e Protective MBR.
/// Consente di incapsulare volumi HFS+ o APFS nudi in un disco GPT avviabile nativamente sui Mac Intel,
/// oppure di rilocare l'header GPT secondario alla fine fisica della chiavetta USB.
/// </summary>
public static class GptDiskBuilder
{
    public const int SectorSize = 512;
    public const int PartitionEntrySize = 128;
    public const int PartitionEntryCount = 128;
    public const int PartitionArraySectors = (PartitionEntryCount * PartitionEntrySize) / SectorSize; // 32 settori
    public const ulong FirstUsableLba = 34;
    public const ulong DefaultFirstPartitionLba = 2048; // Allineamento a 1 MiB
    private const ulong EfiPartSignature = 0x5452415020494645UL; // "EFI PART" LE

    public static readonly Guid AppleHfsPlusTypeGuid = Guid.Parse("48465300-0000-11AA-AA11-00306543ECAC");
    public static readonly Guid AppleApfsTypeGuid = Guid.Parse("7C3457EF-0000-11AA-AA11-00306543ECAC");

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    /// <summary>
    /// Analizza i primi 2048 byte di uno stream immagine decompresso per identificarne il layout.
    /// </summary>
    public static DetectedImagePayloadLayout DetectPayloadLayout(ReadOnlySpan<byte> first2048Bytes)
    {
        if (first2048Bytes.Length >= 1024)
        {
            // GPT Header a LBA 1 (offset 512): "EFI PART"
            ulong lba1Sig = BinaryPrimitives.ReadUInt64LittleEndian(first2048Bytes.Slice(512, 8));
            if (lba1Sig == EfiPartSignature)
            {
                return DetectedImagePayloadLayout.CompleteGptDisk;
            }

            // Apple Partition Map (APM): "ER" (0x4552) a offset 0 o "PM" (0x504D) a offset 512
            ushort apmSig0 = BinaryPrimitives.ReadUInt16BigEndian(first2048Bytes.Slice(0, 2));
            ushort apmSig1 = BinaryPrimitives.ReadUInt16BigEndian(first2048Bytes.Slice(512, 2));
            if (apmSig0 == 0x4552 || apmSig1 == 0x504D)
            {
                return DetectedImagePayloadLayout.CompleteApplePartitionMapDisk;
            }
        }

        if (first2048Bytes.Length >= 1028)
        {
            // Volume HFS+ / HFSX nudo: magic "H+" (0x482B) o "HX" (0x4858) a offset 1024
            ushort hfsMagic = BinaryPrimitives.ReadUInt16BigEndian(first2048Bytes.Slice(1024, 2));
            if (hfsMagic is 0x482B or 0x4858)
            {
                return DetectedImagePayloadLayout.RawHfsPlusVolume;
            }
        }

        if (first2048Bytes.Length >= 36)
        {
            // Contenitore APFS nudo: magic "NXSB" a offset 32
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
    /// Costruisce i blocchi GPT primari (LBA 0..33) e secondari (ultimi 33 settori del disco USB)
    /// per ospitare una singola partizione Apple HFS+ o APFS avviabile a partire da LBA 2048.
    /// </summary>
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

        // 1. Array delle 128 voci di partizione (16.384 byte = 32 settori)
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

        // 2. Regione primaria: LBA 0 (Protective MBR) + LBA 1 (Primary GPT Header) + LBA 2..33 (Partition Array)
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

        // 3. Regione secondaria: ultimi 33 settori = Backup Partition Array (32 settori) + Backup GPT Header (ultimo LBA)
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

    /// <summary>
    /// Dato i primi 34 settori di un'immagine disco già dotata di GPT, aggiorna l'header primario (LBA 1)
    /// con la reale dimensione finale dell'unità USB e genera i 33 settori GPT di backup per la fine del disco.
    /// </summary>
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

        // Aggiorna Protective MBR
        WriteProtectiveMbr(first34Sectors.Slice(0, SectorSize), totalSectors);

        var primaryHeader = first34Sectors.Slice(SectorSize, SectorSize);
        var partArray = first34Sectors.Slice(2 * SectorSize, 32 * SectorSize);
        uint partArrayCrc = ComputeCrc32(partArray);

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(primaryHeader.Slice(12, 4));
        if (headerSize < 92 || headerSize > SectorSize)
        {
            headerSize = 92;
        }

        // Aggiorna puntatori nell'header primario
        BinaryPrimitives.WriteUInt64LittleEndian(primaryHeader.Slice(24, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(primaryHeader.Slice(32, 8), backupHeaderLba);
        BinaryPrimitives.WriteUInt64LittleEndian(primaryHeader.Slice(48, 8), lastUsableLba);
        BinaryPrimitives.WriteUInt32LittleEndian(primaryHeader.Slice(88, 4), partArrayCrc);

        // Ricalcola CRC32 dell'header primario
        BinaryPrimitives.WriteUInt32LittleEndian(primaryHeader.Slice(16, 4), 0U);
        uint primaryCrc = ComputeCrc32(primaryHeader.Slice(0, (int)headerSize));
        BinaryPrimitives.WriteUInt32LittleEndian(primaryHeader.Slice(16, 4), primaryCrc);

        // Costruisci regione secondaria (32 settori array + 1 settore backup header)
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

    private static void WriteProtectiveMbr(Span<byte> sector0, ulong totalDiskSectors)
    {
        sector0.Clear();
        var entry1 = sector0.Slice(446, 16);
        entry1[0] = 0x00; // Status
        entry1[1] = 0x00; // Start CHS
        entry1[2] = 0x02;
        entry1[3] = 0x00;
        entry1[4] = 0xEE; // GPT Protective MBR Partition Type
        entry1[5] = 0xFF; // End CHS
        entry1[6] = 0xFF;
        entry1[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(entry1.Slice(8, 4), 1U); // Start LBA = 1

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
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(8, 4), 0x00010000U); // Revision 1.0
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(12, 4), 92U);        // HeaderSize = 92
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(16, 4), 0U);         // CRC32 placeholder
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(20, 4), 0U);         // Reserved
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
