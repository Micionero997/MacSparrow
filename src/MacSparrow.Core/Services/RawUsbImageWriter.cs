using System.Diagnostics;
using MacSparrow.Core.Imaging;
using MacSparrow.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace MacSparrow.Core.Services;

/// <summary>
/// Delegato di scrittura fisica diretta ad offset esplicito (allineato a 4096 byte).
/// Evita qualsiasi buffer interno di FileStream su handle fisici raw (\\.\PhysicalDriveN / /dev/rdiskN).
/// </summary>
public delegate ValueTask AlignedPhysicalWriteAsync(
    long byteOffset,
    ReadOnlyMemory<byte> buffer,
    CancellationToken cancellationToken);

/// <summary>
/// Motore multipiattaforma di scrittura raw allineata a 4096 byte (compatibile 512n, 512e e 4Kn)
/// per immagini Apple UDIF DMG, volumi HFS+/APFS e dischi GPT/ISO.
/// </summary>
public static class RawUsbImageWriter
{
    private const int ChunkSize = 1024 * 1024; // 1 MiB (multiplo esatto di 4096 e 512)
    private const int Align4K = GptDiskBuilder.PhysicalAlignmentBytes; // 4096 byte

    public static Task WriteImageToPhysicalHandleAsync(
        OpenedDiskImage openedImage,
        SafeFileHandle physicalDiskHandle,
        long exactPhysicalDiskSizeBytes,
        string partitionLabel,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(physicalDiskHandle);

        return WriteImageCoreAsync(
            openedImage,
            (offset, data, ct) => RandomAccess.WriteAsync(physicalDiskHandle, data, offset, ct),
            exactPhysicalDiskSizeBytes,
            partitionLabel,
            progress,
            logger,
            cancellationToken);
    }

    public static async Task WriteImageToPhysicalStreamAsync(
        OpenedDiskImage openedImage,
        Stream physicalDiskStream,
        long physicalDiskSizeBytes,
        string partitionLabel,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(physicalDiskStream);

        await WriteImageCoreAsync(
            openedImage,
            async (offset, data, ct) =>
            {
                physicalDiskStream.Position = offset;
                await physicalDiskStream.WriteAsync(data, ct);
            },
            physicalDiskSizeBytes,
            partitionLabel,
            progress,
            logger,
            cancellationToken);

        await physicalDiskStream.FlushAsync(cancellationToken);
    }

    private static async Task WriteImageCoreAsync(
        OpenedDiskImage openedImage,
        AlignedPhysicalWriteAsync writeAtOffsetAsync,
        long physicalDiskSizeBytes,
        string partitionLabel,
        IProgress<OperationProgress>? progress,
        Action<string>? logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openedImage);
        ArgumentNullException.ThrowIfNull(writeAtOffsetAsync);

        long alignedDiskSize = (physicalDiskSizeBytes / GptDiskBuilder.SectorSize) * GptDiskBuilder.SectorSize;
        var src = openedImage.VirtualStream;
        long totalPayload = openedImage.VirtualLengthBytes;

        logger?.Invoke($"Immagine rilevata: {openedImage.Layout} (UDIF: {(openedImage.IsCompressedUdifDmg ? "Sì" : "No")}, Virtuale: {totalPayload / (1024.0 * 1024.0):0.1} MB)");

        // Caso 1: Immagine GPT (es. BaseSystem.dmg di Apple Internet Recovery).
        // I BaseSystem.dmg Apple contengono una sola partizione Apple_HFS/APFS a LBA 40 SENZA EFI System Partition (ESP).
        // Estraiamo la partizione Apple interna e costruiamo un vero disco GPT standard Apple (ESP FAT32 200 MiB + Apple_HFS/APFS).
        if (openedImage.Layout == DetectedImagePayloadLayout.CompleteGptDisk &&
            totalPayload >= 34 * GptDiskBuilder.SectorSize)
        {
            byte[] first34Sectors = new byte[34 * GptDiskBuilder.SectorSize];
            src.Position = 0;
            await ReadExactOrPadAsync(src, first34Sectors, cancellationToken);

            var partitions = GptDiskBuilder.ParseGptPartitions(first34Sectors);
            bool hasEsp = partitions.Any(p => p.TypeGuid == GptDiskBuilder.EfiSystemPartitionTypeGuid);

            if (!hasEsp && partitions.Count == 1 &&
                (partitions[0].TypeGuid == GptDiskBuilder.AppleHfsPlusTypeGuid ||
                 partitions[0].TypeGuid == GptDiskBuilder.AppleApfsTypeGuid ||
                 partitions[0].TypeGuid == GptDiskBuilder.AppleBootTypeGuid))
            {
                var slice = partitions[0];
                Guid bootType = slice.TypeGuid == GptDiskBuilder.AppleBootTypeGuid
                    ? GptDiskBuilder.AppleHfsPlusTypeGuid
                    : slice.TypeGuid;

                logger?.Invoke($"Estratta partizione di avvio Apple ({slice.LengthBytes / (1024.0 * 1024.0):0.1} MB) dal DMG: creazione layout standard Mac (ESP FAT32 200 MiB + Volume macOS)...");

                await WriteAppleDualPartitionLayoutAsync(
                    src,
                    sourcePayloadOffset: slice.OffsetBytes,
                    sourcePayloadLength: Math.Min(slice.LengthBytes, totalPayload - slice.OffsetBytes),
                    applePartitionTypeGuid: bootType,
                    partitionLabel,
                    alignedDiskSize,
                    writeAtOffsetAsync,
                    progress,
                    logger,
                    cancellationToken);
                return;
            }

            // Immagine GPT già multi-partizione (con ESP propria): scrittura allineata a 4096 byte + rilocazione Backup GPT
            if (totalPayload > alignedDiskSize)
            {
                throw new InvalidOperationException(
                    $"L'immagine selezionata ({totalPayload / (1024.0 * 1024.0):0.0} MB) supera la capacità dell'unità USB ({alignedDiskSize / (1024.0 * 1024.0):0.0} MB).");
            }

            logger?.Invoke("Immagine GPT multi-partizione rilevata: scrittura diretta allineata a 4K e rilocazione Backup GPT...");
            byte[] relocatedBackupGpt = GptDiskBuilder.RelocateExistingGptToDiskEnd(first34Sectors, alignedDiskSize);

            // Primo blocco da 1 MiB con i primi 34 settori aggiornati + resto dei dati da LBA 34
            byte[] firstChunk = new byte[(int)Math.Min(ChunkSize, ((totalPayload + Align4K - 1) / Align4K) * Align4K)];
            first34Sectors.CopyTo(firstChunk.AsSpan());
            int extraFirstRead = (int)Math.Min(firstChunk.Length - first34Sectors.Length, totalPayload - first34Sectors.Length);
            if (extraFirstRead > 0)
            {
                await ReadExactOrPadAsync(src, firstChunk.AsMemory(first34Sectors.Length, extraFirstRead), cancellationToken);
            }
            await writeAtOffsetAsync(0, firstChunk, cancellationToken);

            // Evita di copiare la vecchia Backup GPT del DMG in mezzo alla chiavetta USB
            long effectivePayloadEnd = totalPayload - (33 * GptDiskBuilder.SectorSize);
            long remaining = effectivePayloadEnd - firstChunk.Length;
            if (remaining > 0)
            {
                await CopyAlignedAtOffsetAsync(
                    src,
                    sourceOffset: firstChunk.Length,
                    destinationOffset: firstChunk.Length,
                    bytesToCopy: remaining,
                    writeAtOffsetAsync,
                    "Scrittura USB (GPT)",
                    progress,
                    cancellationToken);
            }

            await WriteBackupGpt4KAlignedAsync(relocatedBackupGpt, alignedDiskSize, writeAtOffsetAsync, cancellationToken);
            logger?.Invoke("Tabella GPT primaria e di backup scritta con allineamento 4K.");
            return;
        }

        // Caso 2: Volume HFS+ o APFS nudo (senza GPT esterna) -> Layout standard Mac (ESP FAT32 200 MiB + Apple_HFS/APFS)
        if (openedImage.Layout is DetectedImagePayloadLayout.RawHfsPlusVolume
            or DetectedImagePayloadLayout.RawApfsContainer
            or DetectedImagePayloadLayout.UnknownRawVolume)
        {
            Guid partType = openedImage.Layout == DetectedImagePayloadLayout.RawApfsContainer
                ? GptDiskBuilder.AppleApfsTypeGuid
                : GptDiskBuilder.AppleHfsPlusTypeGuid;

            logger?.Invoke("Creazione tabella GUID Partition Table (GPT) Apple con EFI System Partition + Volume macOS...");
            await WriteAppleDualPartitionLayoutAsync(
                src,
                sourcePayloadOffset: 0,
                sourcePayloadLength: totalPayload,
                applePartitionTypeGuid: partType,
                partitionLabel,
                alignedDiskSize,
                writeAtOffsetAsync,
                progress,
                logger,
                cancellationToken);
            return;
        }

        // Caso 3: APM / Hybrid ISO / MBR -> scrittura diretta allineata a 4096 byte
        if (totalPayload > alignedDiskSize)
        {
            throw new InvalidOperationException(
                $"L'immagine selezionata ({totalPayload / (1024.0 * 1024.0):0.0} MB) supera la capacità dell'unità USB ({alignedDiskSize / (1024.0 * 1024.0):0.0} MB).");
        }

        await CopyAlignedAtOffsetAsync(
            src,
            sourceOffset: 0,
            destinationOffset: 0,
            bytesToCopy: totalPayload,
            writeAtOffsetAsync,
            "Scrittura USB (Immagine Raw)",
            progress,
            cancellationToken);
    }

    private static async Task WriteAppleDualPartitionLayoutAsync(
        Stream sourceStream,
        long sourcePayloadOffset,
        long sourcePayloadLength,
        Guid applePartitionTypeGuid,
        string partitionLabel,
        long alignedDiskSize,
        AlignedPhysicalWriteAsync writeAtOffsetAsync,
        IProgress<OperationProgress>? progress,
        Action<string>? logger,
        CancellationToken cancellationToken)
    {
        var (primaryGpt, secondaryGpt, appleStartLba) = GptDiskBuilder.CreateAppleStandardDualPartitionGpt(
            alignedDiskSize,
            sourcePayloadLength,
            applePartitionTypeGuid,
            partitionLabel);

        // 1. Scrive il primo MiB (offset 0, lunghezza 1.048.576 = 256 * 4096): Protective MBR + Primary GPT + padding zero fino a LBA 2048
        byte[] firstMegabyte = new byte[ChunkSize];
        primaryGpt.CopyTo(firstMegabyte.AsSpan());
        await writeAtOffsetAsync(0, firstMegabyte, cancellationToken);

        // 2. Se è attiva la EFI System Partition da 200 MiB (appleStartLba == 411648), formatta in FAT32 LBA 2048
        if (appleStartLba == GptDiskBuilder.DefaultApplePartitionStartLba)
        {
            logger?.Invoke("Formattazione EFI System Partition (200 MiB FAT32) a LBA 2048...");
            byte[] espHeaderMb = GptDiskBuilder.CreateFormattedFat32EspFirstMegabyte();
            long espOffsetBytes = (long)(GptDiskBuilder.EspStartLba * GptDiskBuilder.SectorSize); // 1.048.576 (allineato a 1 MiB / 4K)
            await writeAtOffsetAsync(espOffsetBytes, espHeaderMb, cancellationToken);
        }

        // 3. Scrive il volume Apple HFS+ / APFS blessed a partire da appleStartLba (allineato a 1 MiB / 4K)
        long appleDestOffset = (long)(appleStartLba * GptDiskBuilder.SectorSize);
        logger?.Invoke($"Scrittura partizione macOS avviabile a LBA {appleStartLba} ({sourcePayloadLength / (1024.0 * 1024.0):0.1} MB)...");

        await CopyAlignedAtOffsetAsync(
            sourceStream,
            sourceOffset: sourcePayloadOffset,
            destinationOffset: appleDestOffset,
            bytesToCopy: sourcePayloadLength,
            writeAtOffsetAsync,
            "Scrittura USB (macOS Boot)",
            progress,
            cancellationToken);

        // 4. Scrive la Backup GPT negli ultimi 33 settori del disco con un'unica operazione allineata a 4096 byte
        await WriteBackupGpt4KAlignedAsync(secondaryGpt, alignedDiskSize, writeAtOffsetAsync, cancellationToken);
        logger?.Invoke("Tabella GPT primaria, EFI System Partition e Backup GPT finalizzate con successo.");
    }

    private static async Task WriteBackupGpt4KAlignedAsync(
        byte[] secondaryGpt33Sectors,
        long alignedDiskSize,
        AlignedPhysicalWriteAsync writeAtOffsetAsync,
        CancellationToken cancellationToken)
    {
        // Allinea l'offset di partenza a un multiplo di 4096 byte inferiore a (alignedDiskSize - 16896),
        // riempiendo con zeri i settori liberi precedenti agli ultimi 33 settori della Backup GPT.
        long rawBackupStart = alignedDiskSize - secondaryGpt33Sectors.Length;
        long alignedStart = (rawBackupStart / Align4K) * Align4K;
        int totalTailBytes = (int)(alignedDiskSize - alignedStart);

        byte[] tailBuffer = new byte[totalTailBytes];
        secondaryGpt33Sectors.CopyTo(tailBuffer.AsSpan(totalTailBytes - secondaryGpt33Sectors.Length));

        await writeAtOffsetAsync(alignedStart, tailBuffer, cancellationToken);
    }

    private static async Task CopyAlignedAtOffsetAsync(
        Stream source,
        long sourceOffset,
        long destinationOffset,
        long bytesToCopy,
        AlignedPhysicalWriteAsync writeAtOffsetAsync,
        string stageName,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        source.Position = sourceOffset;

        byte[] buffer = new byte[ChunkSize];
        long copied = 0;
        long currentDestOffset = destinationOffset;
        var sw = Stopwatch.StartNew();
        long lastReportMs = 0;

        while (copied < bytesToCopy)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int toRead = (int)Math.Min(buffer.Length, bytesToCopy - copied);
            int filled = 0;
            while (filled < toRead)
            {
                int r = await source.ReadAsync(buffer.AsMemory(filled, toRead - filled), cancellationToken);
                if (r <= 0)
                {
                    break;
                }
                filled += r;
            }

            if (filled == 0)
            {
                break;
            }

            // Allinea sempre la scrittura a multipli di 4096 byte per massima compatibilità con controller USB 512e / 4Kn su Windows
            int alignedWrite = ((filled + Align4K - 1) / Align4K) * Align4K;
            if (alignedWrite > filled)
            {
                buffer.AsSpan(filled, alignedWrite - filled).Clear();
            }

            await writeAtOffsetAsync(currentDestOffset, buffer.AsMemory(0, alignedWrite), cancellationToken);
            currentDestOffset += alignedWrite;
            copied += filled;

            long elapsedMs = sw.ElapsedMilliseconds;
            if (progress is not null && (elapsedMs - lastReportMs >= 120 || copied >= bytesToCopy))
            {
                lastReportMs = elapsedMs;
                double speedMb = elapsedMs > 0 ? (copied / (1024.0 * 1024.0)) / (elapsedMs / 1000.0) : 0;
                double pct = bytesToCopy > 0 ? Math.Clamp(copied * 100.0 / bytesToCopy, 0, 100) : 100;
                progress.Report(new OperationProgress(
                    stageName,
                    $"{copied / (1024.0 * 1024.0):0.0} / {bytesToCopy / (1024.0 * 1024.0):0.0} MB ({speedMb:0.1} MB/s)",
                    pct,
                    copied,
                    bytesToCopy,
                    speedMb));
            }
        }
    }

    private static async Task ReadExactOrPadAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int r = await stream.ReadAsync(buffer[offset..], cancellationToken);
            if (r <= 0)
            {
                buffer[offset..].Span.Clear();
                return;
            }
            offset += r;
        }
    }
}
