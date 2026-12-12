using MacSparrow.Core.Models;

namespace MacSparrow.App.ViewModels;

public sealed record FamilyFilterOption(string Label, MacFamily? Family, int Count)
{
    public string DisplayWithCount => Family is null ? $"{Label} ({Count})" : Label;
    public override string ToString() => DisplayWithCount;
}

public sealed record CreationModeOption(string ShortLabel, string Description, UsbCreationMode Mode)
{
    public override string ToString() => ShortLabel;
}

public sealed class CompatibleOsItemViewModel
{
    public MacOsRelease Release { get; }
    public bool IsRecommendedLatest { get; }
    public bool IsMinimumShipped { get; }

    public string DisplayHeadline => IsRecommendedLatest
        ? $"{Release.FullDisplayName}  ★ Ultimo ufficiale"
        : (IsMinimumShipped ? $"{Release.FullDisplayName}  • Originale" : Release.FullDisplayName);

    public string DetailedSubtitle =>
        $"{Release.ReleaseYear} • {Release.FileSystem} • USB min. {Release.MinimumUsbSizeGb} GB • {Release.OnlineAvailabilityBadge}";

    public string Notes => Release.Notes;

    public CompatibleOsItemViewModel(MacOsRelease release, bool isRecommendedLatest, bool isMinimumShipped)
    {
        Release = release;
        IsRecommendedLatest = isRecommendedLatest;
        IsMinimumShipped = isMinimumShipped;
    }
}
