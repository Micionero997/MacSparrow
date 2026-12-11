using System.Buffers.Binary;
using DiscUtils.Streams;

namespace MacSparrow.Core.Imaging;

/// <summary>
/// Risultato dell'apertura e ispezione di un file immagine (.dmg UDIF, .iso, .raw, .img).
/// </summary>
public sealed class OpenedDiskImage : IDisposable
{
    private readonly IDisposable? _innerDisposable;
    private readonly FileStream _backingFileStream;

    public Stream VirtualStream { get; }
    public long VirtualLengthBytes { get; }
    public bool IsCompressedUdifDmg { get; }
    public DetectedImagePayloadLayout Layout { get; }

    public OpenedDiskImage(
        FileStream backingFileStream,
        Stream virtualStream,
        long virtualLengthBytes,
        bool isCompressedUdifDmg,
        DetectedImagePayloadLayout layout,
        IDisposable? innerDisposable = null)
    {
        _backingFileStream = backingFileStream;
        VirtualStream = virtualStream;
        VirtualLengthBytes = virtualLengthBytes;
        IsCompressedUdifDmg = isCompressedUdifDmg;
        Layout = layout;
        _innerDisposable = innerDisposable;
    }

    public void Dispose()
    {
        _innerDisposable?.Dispose();
        _backingFileStream.Dispose();
    }
}

/// <summary>
/// Apre trasparentemente sia immagini Apple DMG compresse (UDIF con trailer 'koly': zlib, LZFSE, bzip2, ADC)
/// sia immagini raw / ISO non compresse, esponendone lo stream lineare pronto per la scrittura su USB.
/// </summary>
public static class DiskImageReader
{
    private const uint KolyMagicBigEndian = 0x6B6F6C79; // "koly"
    private const int KolyFooterSize = 512;

    public static OpenedDiskImage Open(string imagePath)
    {
        if (!File.Exists(imagePath))
        {
            throw new FileNotFoundException("File immagine disco non trovato.", imagePath);
        }

        var fs = new FileStream(
            imagePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 1024,
            useAsync: false);

        try
        {
            bool isUdif = HasUdifKolyTrailer(fs);
            Stream contentStream;
            long capacity;
            IDisposable? dmgDisk = null;

            if (isUdif)
            {
                fs.Position = 0;
                var disk = new DiscUtils.Dmg.Disk(fs, Ownership.None);
                dmgDisk = disk;
                contentStream = disk.Content;
                capacity = disk.Capacity;
            }
            else
            {
                contentStream = fs;
                capacity = fs.Length;
            }

            contentStream.Position = 0;
            byte[] probe = new byte[Math.Min(2048, capacity)];
            int readTotal = 0;
            while (readTotal < probe.Length)
            {
                int r = contentStream.Read(probe, readTotal, probe.Length - readTotal);
                if (r <= 0) break;
                readTotal += r;
            }

            contentStream.Position = 0;
            var layout = GptDiskBuilder.DetectPayloadLayout(probe.AsSpan(0, readTotal));

            return new OpenedDiskImage(fs, contentStream, capacity, isUdif, layout, dmgDisk);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public static bool HasUdifKolyTrailer(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < KolyFooterSize)
        {
            return false;
        }

        long savedPos = stream.Position;
        try
        {
            stream.Position = stream.Length - KolyFooterSize;
            Span<byte> magic = stackalloc byte[4];
            stream.ReadExactly(magic);
            return BinaryPrimitives.ReadUInt32BigEndian(magic) == KolyMagicBigEndian;
        }
        finally
        {
            stream.Position = savedPos;
        }
    }
}
