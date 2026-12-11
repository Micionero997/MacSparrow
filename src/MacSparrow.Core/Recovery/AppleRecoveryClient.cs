using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MacSparrow.Core.Models;

namespace MacSparrow.Core.Recovery;

/// <summary>
/// Metadati dell'immagine di ripristino restituiti dai server Apple Internet Recovery.
/// </summary>
public sealed record AppleRecoveryPayloadInfo(
    Uri ImageUrl,
    string ImageToken,
    Uri? ChunklistUrl,
    string? ChunklistToken);

/// <summary>
/// Percorsi locali dei file scaricati e verificati dai server Apple.
/// </summary>
public sealed record DownloadedRecoveryAssets(
    string BaseSystemDmgPath,
    string? BaseSystemChunklistPath,
    bool WasReusedFromCache);

/// <summary>
/// Client nativo C# per il protocollo ufficiale Apple Internet Recovery (osrecovery.apple.com).
/// Non richiede Python né script esterni: scarica direttamente BaseSystem.dmg e BaseSystem.chunklist da Apple.
/// </summary>
public sealed class AppleRecoveryClient : IDisposable
{
    private const string RecoveryBaseUrl = "http://osrecovery.apple.com";
    private const string RecoveryPayloadEndpoint = "http://osrecovery.apple.com/InstallationPayload/RecoveryImage";
    private const string UserAgent = "InternetRecovery/1.0";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public AppleRecoveryClient(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                UseCookies = false, // Gestiamo esplicitamente session e AssetToken come il firmware EFI Apple
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(20)
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsClient = true;
        }
    }

    public async Task<AppleRecoveryPayloadInfo> QueryRecoveryImageAsync(
        MacOsRelease release,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!release.SupportsAppleOnlineRecovery || string.IsNullOrWhiteSpace(release.RecoveryBoardId))
        {
            throw new InvalidOperationException($"{release.FullDisplayName} non supporta il download tramite Apple Internet Recovery.");
        }

        string sessionCookie = await AcquireSessionCookieAsync(cancellationToken);

        string cid = RandomHex(8);   // 16 caratteri esadecimali
        string k = RandomHex(32);    // 64 caratteri esadecimali
        string fg = RandomHex(32);   // 64 caratteri esadecimali
        string mlb = string.IsNullOrWhiteSpace(release.RecoveryMlb) ? "00000000000000000" : release.RecoveryMlb;
        string osType = string.IsNullOrWhiteSpace(release.RecoveryOsType) ? "default" : release.RecoveryOsType;

        string body = string.Join("\n",
            $"cid={cid}",
            $"sn={mlb}",
            $"bid={release.RecoveryBoardId}",
            $"k={k}",
            $"fg={fg}",
            $"os={osType}");

        using var request = new HttpRequestMessage(HttpMethod.Post, RecoveryPayloadEndpoint);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Cookie", $"session={sessionCookie}");
        request.Content = new ByteArrayContent(Encoding.ASCII.GetBytes(body));
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        string payloadText = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Il server Apple Recovery ha risposto con stato {(int)response.StatusCode} ({response.ReasonPhrase}) per Board-ID {release.RecoveryBoardId}.");
        }

        var fields = ParseKeyValuePayload(payloadText);
        if (!fields.TryGetValue("AU", out string? assetUrl) || string.IsNullOrWhiteSpace(assetUrl))
        {
            throw new InvalidDataException("Risposta Apple Recovery incompleta: URL immagine 'AU' mancante.");
        }

        fields.TryGetValue("AT", out string? assetToken);
        fields.TryGetValue("CU", out string? chunklistUrl);
        fields.TryGetValue("CT", out string? chunklistToken);

        return new AppleRecoveryPayloadInfo(
            ImageUrl: new Uri(assetUrl),
            ImageToken: assetToken ?? string.Empty,
            ChunklistUrl: !string.IsNullOrWhiteSpace(chunklistUrl) ? new Uri(chunklistUrl) : null,
            ChunklistToken: chunklistToken);
    }

    public async Task<DownloadedRecoveryAssets> DownloadRecoveryAsync(
        MacOsRelease release,
        string cacheRootDirectory,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        string targetFolder = Path.Combine(cacheRootDirectory, $"{release.Id}_{release.VersionNumber}");
        Directory.CreateDirectory(targetFolder);

        string dmgPath = Path.Combine(targetFolder, "BaseSystem.dmg");
        string chunklistPath = Path.Combine(targetFolder, "BaseSystem.chunklist");

        // Se i file sono già in cache e la verifica SHA-256 chunklist ha successo, li riutilizziamo subito
        if (File.Exists(dmgPath) && File.Exists(chunklistPath))
        {
            logger?.Invoke($"Trovata immagine in cache per {release.FullDisplayName}. Verifica integrità SHA-256...");
            bool cacheValid = await ChunklistVerifier.VerifyFileAsync(dmgPath, chunklistPath, progress, cancellationToken);
            if (cacheValid)
            {
                logger?.Invoke("Immagine in cache integra e verificata con successo.");
                return new DownloadedRecoveryAssets(dmgPath, chunklistPath, WasReusedFromCache: true);
            }

            logger?.Invoke("Cache locale incompleta o corrotta: avvio nuovo download dai server Apple.");
        }

        progress?.Report(new OperationProgress("Connessione Apple", $"Richiesta sessione Internet Recovery per {release.FullDisplayName}...", 2));
        logger?.Invoke($"Connessione a osrecovery.apple.com (Board-ID: {release.RecoveryBoardId})...");

        var info = await QueryRecoveryImageAsync(release, cancellationToken);
        logger?.Invoke($"URL CDN Apple ottenuto: {info.ImageUrl.Host}");

        string? downloadedChunklist = null;
        if (info.ChunklistUrl is not null)
        {
            progress?.Report(new OperationProgress("Download Chunklist", "Scaricamento manifesto SHA-256 BaseSystem.chunklist...", 5));
            await DownloadAssetWithTokenAsync(
                info.ChunklistUrl,
                info.ChunklistToken,
                chunklistPath,
                "Download Chunklist",
                progress: null,
                cancellationToken);
            downloadedChunklist = chunklistPath;
            logger?.Invoke("BaseSystem.chunklist scaricato.");
        }

        logger?.Invoke("Avvio download di BaseSystem.dmg dai server Apple...");
        await DownloadAssetWithTokenAsync(
            info.ImageUrl,
            info.ImageToken,
            dmgPath,
            $"Download {release.Name}",
            progress,
            cancellationToken);

        if (downloadedChunklist is not null)
        {
            logger?.Invoke("Verifica crittografica SHA-256 dei blocchi scaricati...");
            bool valid = await ChunklistVerifier.VerifyFileAsync(dmgPath, downloadedChunklist, progress, cancellationToken);
            if (!valid)
            {
                throw new InvalidDataException("La verifica SHA-256 di BaseSystem.dmg rispetto a BaseSystem.chunklist non è riuscita.");
            }
            logger?.Invoke("Verifica SHA-256 completata: immagine autentica Apple al 100%.");
        }

        return new DownloadedRecoveryAssets(dmgPath, downloadedChunklist, WasReusedFromCache: false);
    }

    private async Task<string> AcquireSessionCookieAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{RecoveryBaseUrl}/");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (string header in cookies)
            {
                foreach (string part in header.Split(';', StringSplitOptions.TrimEntries))
                {
                    if (part.StartsWith("session=", StringComparison.OrdinalIgnoreCase))
                    {
                        return part["session=".Length..];
                    }
                }
            }
        }

        throw new InvalidOperationException("Impossibile ottenere il cookie 'session' da osrecovery.apple.com.");
    }

    private async Task DownloadAssetWithTokenAsync(
        Uri url,
        string? assetToken,
        string destinationPath,
        string stageName,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string tempPath = destinationPath + ".part";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (!string.IsNullOrWhiteSpace(assetToken))
        {
            request.Headers.TryAddWithoutValidation("Cookie", $"AssetToken={assetToken}");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        await using var networkStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1024 * 1024, useAsync: true))
        {
            byte[] buffer = new byte[256 * 1024];
            long downloaded = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;

            while (true)
            {
                int read = await networkStream.ReadAsync(buffer, cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                downloaded += read;

                long elapsedMs = sw.ElapsedMilliseconds;
                if (progress is not null && (elapsedMs - lastReportMs >= 120 || downloaded == totalBytes))
                {
                    lastReportMs = elapsedMs;
                    double speedMb = elapsedMs > 0 ? (downloaded / (1024.0 * 1024.0)) / (elapsedMs / 1000.0) : 0;
                    double pct = totalBytes is > 0 ? Math.Clamp(downloaded * 100.0 / totalBytes.Value, 0, 100) : 50;
                    string mbText = totalBytes is > 0
                        ? $"{downloaded / (1024.0 * 1024.0):0.0} / {totalBytes.Value / (1024.0 * 1024.0):0.0} MB ({speedMb:0.1} MB/s)"
                        : $"{downloaded / (1024.0 * 1024.0):0.0} MB ({speedMb:0.1} MB/s)";

                    progress.Report(new OperationProgress(stageName, mbText, pct, downloaded, totalBytes, speedMb));
                }
            }

            await fileStream.FlushAsync(cancellationToken);
        }

        File.Move(tempPath, destinationPath, overwrite: true);
    }

    public static Dictionary<string, string> ParseKeyValuePayload(string payload)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in payload.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = rawLine.IndexOf(':');
            if (idx <= 0)
            {
                continue;
            }

            string key = rawLine[..idx].Trim();
            string val = rawLine[(idx + 1)..].Trim();
            dict[key] = val;
        }
        return dict;
    }

    private static string RandomHex(int byteCount)
    {
        Span<byte> bytes = stackalloc byte[byteCount];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
