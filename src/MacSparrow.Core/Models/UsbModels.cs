namespace MacSparrow.Core.Models;

/// <summary>
/// Modalità di scrittura del supporto USB.
/// </summary>
public enum UsbCreationMode
{
    /// <summary>
    /// Decomprime l'immagine UDIF/DMG e scrive la partizione HFS+/APFS nativa con tabella GPT Apple.
    /// Avviabile nativamente su qualsiasi vero Mac Intel tenendo premuto il tasto Opzione (Alt) all'avvio.
    /// </summary>
    NativeAppleGptRaw = 0,

    /// <summary>
    /// Formatta l'unità USB in GPT + FAT32 e copia BaseSystem.dmg e BaseSystem.chunklist
    /// nella cartella \com.apple.recovery.boot\ (compatibile con OpenCore / recovery boot).
    /// </summary>
    Fat32RecoveryFolder = 1
}

/// <summary>
/// Sorgente dell'immagine di installazione macOS.
/// </summary>
public enum InstallerSourceKind
{
    AppleOnlineRecovery = 0,
    LocalDiskImage = 1
}

/// <summary>
/// Informazioni su un'unità USB rimovibile rilevata nel sistema operativo ospite.
/// </summary>
public sealed record UsbDiskInfo(
    string DeviceId,
    int DiskNumber,
    string FriendlyName,
    long SizeBytes,
    string BusType,
    string PartitionStyle,
    string[] MountedDriveLetters,
    bool IsRemovable,
    bool IsSystemOrBootDisk)
{
    public double SizeGb => Math.Round(SizeBytes / (1024.0 * 1024.0 * 1024.0), 1);

    public string MountSummary => MountedDriveLetters.Length > 0
        ? string.Join(", ", MountedDriveLetters)
        : "Nessuna lettera";

    public string DisplayLabel => $"{FriendlyName} — {SizeGb:0.0} GB ({MountSummary}) [{BusType}]";
}

/// <summary>
/// Parametri completi per un'operazione di creazione USB macOS.
/// </summary>
public sealed record UsbCreationRequest(
    IntelMacModel TargetMac,
    MacOsRelease SelectedOs,
    InstallerSourceKind SourceKind,
    string? LocalImagePath,
    UsbDiskInfo TargetUsb,
    UsbCreationMode CreationMode,
    string CacheDirectory);

/// <summary>
/// Stato di avanzamento in tempo reale per download, verifica e scrittura USB.
/// </summary>
public sealed record OperationProgress(
    string Stage,
    string Detail,
    double Percentage,
    long BytesProcessed = 0,
    long? TotalBytes = null,
    double? SpeedMegabytesPerSecond = null);
