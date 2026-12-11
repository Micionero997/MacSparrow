using MacSparrow.Core.Models;
using MacSparrow.Core.Recovery;

namespace MacSparrow.Core.Services;

/// <summary>
/// Coordina l'intero flusso di creazione USB per Mac Intel:
/// validazione sicurezza -> download Apple Recovery o caricamento file locale -> verifica SHA-256 -> scrittura su USB.
/// </summary>
public sealed class MacInstallMediaOrchestrator
{
    private readonly IUsbDiskService _usbDiskService;

    public MacInstallMediaOrchestrator(IUsbDiskService usbDiskService)
    {
        _usbDiskService = usbDiskService ?? throw new ArgumentNullException(nameof(usbDiskService));
    }

    public async Task CreateBootableUsbAsync(
        UsbCreationRequest request,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TargetUsb.IsSystemOrBootDisk)
        {
            throw new InvalidOperationException("Operazione bloccata per sicurezza: impossibile scrivere sul disco di sistema.");
        }

        if (!_usbDiskService.HasAdministrativePrivileges())
        {
            throw new UnauthorizedAccessException(
                "Privilegi di Amministratore richiesti per formattare e scrivere i settori fisici dell'unità USB.");
        }

        // Verifica compatibilità tra modello Mac Intel e sistema selezionato
        if (request.SelectedOs.Id < request.TargetMac.MinimumOs ||
            request.SelectedOs.Id > request.TargetMac.MaximumOfficialOs)
        {
            throw new InvalidOperationException(
                $"{request.SelectedOs.FullDisplayName} non rientra tra i sistemi ufficialmente compatibili con {request.TargetMac.DisplayName}.");
        }

        string imagePath;
        string? chunklistPath = null;

        if (request.SourceKind == InstallerSourceKind.AppleOnlineRecovery)
        {
            using var recoveryClient = new AppleRecoveryClient();
            var downloaded = await recoveryClient.DownloadRecoveryAsync(
                request.SelectedOs,
                request.CacheDirectory,
                progress,
                logger,
                cancellationToken);

            imagePath = downloaded.BaseSystemDmgPath;
            chunklistPath = downloaded.BaseSystemChunklistPath;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.LocalImagePath) || !File.Exists(request.LocalImagePath))
            {
                throw new FileNotFoundException("Seleziona un file immagine locale valido (.dmg, .iso, .raw, .img).", request.LocalImagePath);
            }

            imagePath = request.LocalImagePath;
            string siblingChunklist = Path.ChangeExtension(imagePath, ".chunklist");
            if (File.Exists(siblingChunklist))
            {
                chunklistPath = siblingChunklist;
                logger?.Invoke("Trovato file .chunklist affiancato all'immagine locale: verifica SHA-256 in corso...");
                bool ok = await ChunklistVerifier.VerifyFileAsync(imagePath, chunklistPath, progress, cancellationToken);
                if (!ok)
                {
                    throw new InvalidDataException("Il file immagine locale non ha superato la verifica SHA-256 della chunklist.");
                }
                logger?.Invoke("Verifica SHA-256 dell'immagine locale superata.");
            }
        }

        string label = $"Install {request.SelectedOs.Name}".Replace("Mac OS X ", "").Replace("OS X ", "").Replace("macOS ", "macOS ");
        if (label.Length > 24)
        {
            label = label[..24];
        }

        logger?.Invoke($"Preparazione unità USB: {request.TargetUsb.DisplayLabel}...");
        if (request.CreationMode == UsbCreationMode.Fat32RecoveryFolder)
        {
            await _usbDiskService.WriteFat32RecoveryFolderAsync(
                request.TargetUsb,
                imagePath,
                chunklistPath,
                progress,
                logger,
                cancellationToken);
        }
        else
        {
            await _usbDiskService.WriteNativeBootableImageAsync(
                request.TargetUsb,
                imagePath,
                label,
                progress,
                logger,
                cancellationToken);
        }

        progress?.Report(new OperationProgress(
            "Completato",
            $"USB avviabile per {request.TargetMac.DisplayName} ({request.SelectedOs.FullDisplayName}) creata con successo!",
            100));
        logger?.Invoke("Operazione completata! Scollega la USB, collegala al Mac Intel spento e accendilo tenendo premuto Opzione (⌥ / Alt).");
    }
}
