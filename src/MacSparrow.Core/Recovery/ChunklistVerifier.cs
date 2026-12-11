using System.Buffers.Binary;
using System.Security.Cryptography;
using MacSparrow.Core.Models;

namespace MacSparrow.Core.Recovery;

/// <summary>
/// Descrive un singolo blocco SHA-256 presente in un file Apple .chunklist (formato CNKL).
/// </summary>
public readonly record struct ChunklistEntry(uint ChunkSize, byte[] Sha256Hash);

/// <summary>
/// Parser e verificatore crittografico SHA-256 per i file ufficiali Apple BaseSystem.chunklist.
/// </summary>
public static class ChunklistVerifier
{
    private const uint ChunklistMagic = 0x4C4B4E43; // "CNKL" in little-endian
    private const int HeaderSize = 36;
    private const int Sha256Length = 32;

    public static IReadOnlyList<ChunklistEntry> ParseChunklist(Stream chunklistStream)
    {
        ArgumentNullException.ThrowIfNull(chunklistStream);

        Span<byte> header = stackalloc byte[HeaderSize];
        chunklistStream.ReadExactly(header);

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
        if (magic != ChunklistMagic)
        {
            throw new InvalidDataException($"Firma chunklist non valida: atteso 'CNKL' (0x{ChunklistMagic:X8}), trovato 0x{magic:X8}.");
        }

        uint declaredHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        byte fileVersion = header[8];
        byte chunkMethod = header[9];

        if (declaredHeaderSize < HeaderSize || fileVersion != 1 || chunkMethod != 1)
        {
            throw new InvalidDataException($"Versione chunklist non supportata (header={declaredHeaderSize}, ver={fileVersion}, method={chunkMethod}).");
        }

        ulong chunkCount = BinaryPrimitives.ReadUInt64LittleEndian(header[12..20]);
        ulong chunkOffset = BinaryPrimitives.ReadUInt64LittleEndian(header[20..28]);

        if (chunkCount == 0 || chunkCount > 1_000_000)
        {
            throw new InvalidDataException($"Numero di blocchi chunklist non valido: {chunkCount}.");
        }

        if (chunklistStream.CanSeek)
        {
            chunklistStream.Position = (long)chunkOffset;
        }
        else if (chunkOffset > HeaderSize)
        {
            long toSkip = (long)chunkOffset - HeaderSize;
            byte[] skipBuf = new byte[Math.Min(4096, toSkip)];
            while (toSkip > 0)
            {
                int read = chunklistStream.Read(skipBuf, 0, (int)Math.Min(skipBuf.Length, toSkip));
                if (read <= 0) throw new EndOfStreamException();
                toSkip -= read;
            }
        }

        var entries = new List<ChunklistEntry>((int)chunkCount);
        Span<byte> entryBuffer = stackalloc byte[4 + Sha256Length];

        for (ulong i = 0; i < chunkCount; i++)
        {
            chunklistStream.ReadExactly(entryBuffer);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(entryBuffer[0..4]);
            byte[] hash = entryBuffer[4..36].ToArray();
            entries.Add(new ChunklistEntry(size, hash));
        }

        return entries;
    }

    /// <summary>
    /// Verifica l'integrità completa di un file BaseSystem.dmg rispetto alla sua chunklist ufficiale Apple.
    /// </summary>
    public static async Task<bool> VerifyFileAsync(
        string dmgPath,
        string chunklistPath,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(dmgPath) || !File.Exists(chunklistPath))
        {
            return false;
        }

        IReadOnlyList<ChunklistEntry> chunks;
        await using (var clStream = File.OpenRead(chunklistPath))
        {
            chunks = ParseChunklist(clStream);
        }

        long expectedTotalBytes = chunks.Sum(c => (long)c.ChunkSize);
        var dmgInfo = new FileInfo(dmgPath);
        if (dmgInfo.Length != expectedTotalBytes)
        {
            return false;
        }

        await using var dmgStream = new FileStream(
            dmgPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 1024,
            useAsync: true);

        long processed = 0;
        byte[] buffer = new byte[chunks.Max(c => (int)c.ChunkSize)];

        for (int i = 0; i < chunks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var chunk = chunks[i];
            int remaining = (int)chunk.ChunkSize;
            int offset = 0;
            while (remaining > 0)
            {
                int read = await dmgStream.ReadAsync(buffer.AsMemory(offset, remaining), cancellationToken);
                if (read <= 0)
                {
                    return false;
                }
                offset += read;
                remaining -= read;
            }

            byte[] actualHash = SHA256.HashData(buffer.AsSpan(0, (int)chunk.ChunkSize));
            if (!CryptographicOperations.FixedTimeEquals(actualHash, chunk.Sha256Hash))
            {
                return false;
            }

            processed += chunk.ChunkSize;
            double pct = expectedTotalBytes > 0 ? (processed * 100.0 / expectedTotalBytes) : 100.0;
            progress?.Report(new OperationProgress(
                "Verifica SHA-256",
                $"Verifica blocco {i + 1} di {chunks.Count}...",
                pct,
                processed,
                expectedTotalBytes));
        }

        return true;
    }
}
