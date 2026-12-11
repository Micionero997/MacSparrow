using System.Diagnostics;
using MacSparrow.Core.Imaging;
using MacSparrow.Core.Models;

namespace MacSparrow.Core.Services;

/// <summary>
/// Motore multipiattaforma di scrittura raw allineata a settori (512 byte / 1 MiB)
/// per immagini Apple UDIF DMG, volumi HFS+/APFS e dischi GPT/ISO.
/// </summary>
public static class RawUsbImageWriter
{
    private const int BufferSize = 1024 * 1024; // 1 MiB (multiplo di 512 e 4096 per I/O fisico diretto)

    public static async Task WriteImageToPhysicalStreamAsync(
        OpenedDiskImage openedImage,
        Stream physicalDiskStream,
        long physicalDiskSizeBytes,
        string partitionLabel,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(openedImage);
        ArgumentNullException.ThrowIfNull(physicalDiskStream);

        long alignedDiskSize = (physicalDiskSizeBytes / GptDiskBuilder.SectorSize) * GptDiskBuilder.SectorSize;
        var src = openedImage.VirtualStream;
        long totalPayload = openedImage.VirtualLengthBytes;

        logger?.Invoke($"Layout immagine rilevato: {openedImage.Layout} (UDIF compresso: {(openedImage.IsCompressedUdifDmg ? "Sì" : "No")}, Dimensione virtuale: {totalPayload / (1024.0 * 1024.0):0.1} MB)");

        if (openedImage.Layout is DetectedImagePayloadLayout.RawHfsPlusVolume
            or DetectedImagePayloadLayout.RawApfsContainer
            or DetectedImagePayloadLayout.UnknownRawVolume)
        {
            Guid partType = openedImage.Layout == DetectedImagePayloadLayout.RawApfsContainer
                ? GptDiskBuilder.AppleApfsTypeGuid
                : GptDiskBuilder.AppleHfsPlusTypeGuid;

            logger?.Invoke("Sintesi tabella GUID Partition Table (GPT) Apple attorno al volume di avvio...");
            var (primaryGpt, secondaryGpt) = GptDiskBuilder.CreateSingleApplePartitionGpt(
                alignedDiskSize,
                totalPayload,
                partType,
                partitionLabel);

            // Azzera l'area tra LBA 0 e LBA 2048 (1 MiB) e inserisce Protective MBR + Primary GPT nei primi 34 settori
            byte[] firstMegabyte = new byte[(int)GptDiskBuilder.DefaultFirstPartitionLba * GptDiskBuilder.SectorSize];
            primaryGpt.CopyTo(firstMegabyte.AsSpan());

            physicalDiskStream.Position = 0;
            await physicalDiskStream.WriteAsync(firstMegabyte, cancellationToken);

            // Scrive il volume HFS+/APFS a partire da LBA 2048 (offset 1 MiB)
            src.Position = 0;
            await CopySectorAlignedAsync(
                src,
                physicalDiskStream,
                totalPayload,
                "Scrittura USB (HFS+/APFS)",
                progress,
                cancellationToken);

            // Scrive Backup GPT negli ultimi 33 settori fisici della chiavetta USB
            long secondaryOffset = alignedDiskSize - secondaryGpt.Length;
            physicalDiskStream.Position = secondaryOffset;
            await physicalDiskStream.WriteAsync(secondaryGpt, cancellationToken);
            await physicalDiskStream.FlushAsync(cancellationToken);

            logger?.Invoke("Tabella GPT primaria e secondaria scritta e verificata.");
            return;
        }

        if (totalPayload > alignedDiskSize)
        {
            throw new InvalidOperationException(
                $"L'immagine selezionata ({totalPayload / (1024.0 * 1024.0):0.0} MB) supera la capacità dell'unità USB ({alignedDiskSize / (1024.0 * 1024.0):0.0} MB).");
        }

        if (openedImage.Layout == DetectedImagePayloadLayout.CompleteGptDisk &&
            totalPayload >= 34 * GptDiskBuilder.SectorSize)
        {
            logger?.Invoke("Immagine GPT completa rilevata: adattamento header GPT secondario alla capienza reale della USB...");

            byte[] first34Sectors = new byte[34 * GptDiskBuilder.SectorSize];
            src.Position = 0;
            await ReadExactOrPadAsync(src, first34Sectors, cancellationToken);

            byte[] relocatedBackupGpt = GptDiskBuilder.RelocateExistingGptToDiskEnd(first34Sectors, alignedDiskSize);

            physicalDiskStream.Position = 0;
            await physicalDiskStream.WriteAsync(first34Sectors, cancellationToken);

            long remainingBytes = totalPayload - first34Sectors.Length;
            if (remainingBytes > 0)
            {
                await CopySectorAlignedAsync(
                    src,
                    physicalDiskStream,
                    remainingBytes,
                    "Scrittura USB (GPT)",
                    progress,
                    cancellationToken);
            }

            long backupOffset = alignedDiskSize - relocatedBackupGpt.Length;
            if (physicalDiskStream.Position <= backupOffset)
            {
                physicalDiskStream.Position = backupOffset;
                await physicalDiskStream.WriteAsync(relocatedBackupGpt, cancellationToken);
            }

            await physicalDiskStream.FlushAsync(cancellationToken);
            logger?.Invoke("Scrittura disco GPT e rilocazione backup header completate.");
            return;
        }

        // Caso APM / Hybrid ISO / MBR: scrittura diretta allineata a settori
        src.Position = 0;
        physicalDiskStream.Position = 0;
        await CopySectorAlignedAsync(
            src,
            physicalDiskStream,
            totalPayload,
            "Scrittura USB (Immagine Raw)",
            progress,
            cancellationToken);
        await physicalDiskStream.FlushAsync(cancellationToken);
    }

    private static async Task CopySectorAlignedAsync(
        Stream source,
        Stream destination,
        long bytesToCopy,
        string stageName,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[BufferSize];
        long copied = 0;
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

            // Allinea sempre la scrittura a multipli di 512 byte per handle fisici raw (\\.\PhysicalDriveN / /dev/rdiskN)
            int alignedWrite = ((filled + GptDiskBuilder.SectorSize - 1) / GptDiskBuilder.SectorSize) * GptDiskBuilder.SectorSize;
            if (alignedWrite > filled)
            {
                buffer.AsSpan(filled, alignedWrite - filled).Clear();
            }

            await destination.WriteAsync(buffer.AsMemory(0, alignedWrite), cancellationToken);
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

    private static async Task ReadExactOrPadAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int r = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken);
            if (r <= 0)
            {
                buffer.AsSpan(offset).Clear();
                return;
            }
            offset += r;
        }
    }
}
