namespace MacSparrow.Core.Models;

/// <summary>
/// Descrive una release ufficiale di OS X / macOS scaricabile o installabile su Mac Intel.
/// </summary>
public sealed record MacOsRelease(
    MacOsVersionId Id,
    string Name,
    string VersionNumber,
    int ReleaseYear,
    string FileSystem,
    string RecoveryBoardId,
    string RecoveryMlb,
    string RecoveryOsType,
    bool SupportsAppleOnlineRecovery,
    int MinimumUsbSizeGb,
    string Notes)
{
    public string FullDisplayName => $"{Name} ({VersionNumber})";

    public string OnlineAvailabilityBadge => SupportsAppleOnlineRecovery
        ? "Download Apple Recovery"
        : "Solo immagine locale (.dmg/.iso)";
}
