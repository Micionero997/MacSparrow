using MacSparrow.Core.Models;

namespace MacSparrow.Core.Services;

/// <summary>
/// Astrazione multipiattaforma per il rilevamento e la scrittura sicura delle unità USB
/// (implementata nativamente su Windows e su macOS Intel).
/// </summary>
public interface IUsbDiskService
{
    string PlatformName { get; }

    /// <summary>
    /// Indica se il processo corrente dispone dei privilegi amministrativi (Administrator su Windows, root su macOS)
    /// necessari per scrivere direttamente sui settori fisici dell'unità USB.
    /// </summary>
    bool HasAdministrativePrivileges();

    /// <summary>
    /// Tenta di rilanciare l'applicazione richiedendo l'elevazione dei privilegi (UAC su Windows / osascript su macOS).
    /// </summary>
    bool TryRestartElevated();

    /// <summary>
    /// Rileva esclusivamente le chiavette/unità USB esterne rimovibili, escludendo il disco di sistema.
    /// </summary>
    Task<IReadOnlyList<UsbDiskInfo>> ListRemovableUsbDisksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Scrive un'immagine disco avviabile Apple (UDIF DMG, HFS+, APFS o ISO/RAW) in modalità nativa GPT sull'unità USB.
    /// </summary>
    Task WriteNativeBootableImageAsync(
        UsbDiskInfo targetUsb,
        string sourceImagePath,
        string volumeLabel,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Formatta l'unità USB in GPT + FAT32 e copia BaseSystem.dmg (+ eventuale BaseSystem.chunklist)
    /// nella directory \com.apple.recovery.boot\.
    /// </summary>
    Task WriteFat32RecoveryFolderAsync(
        UsbDiskInfo targetUsb,
        string baseSystemDmgPath,
        string? chunklistPath,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default);
}
