using MacSparrow.Core.Models;

namespace MacSparrow.App.ViewModels;

public sealed record FamilyFilterOption(string Label, MacFamily? Family)
{
    public override string ToString() => Label;
}

public sealed record CreationModeOption(string Label, string Description, UsbCreationMode Mode)
{
    public override string ToString() => Label;
}

public sealed class CompatibleOsItemViewModel
{
    public MacOsRelease Release { get; }
    public bool IsRecommendedLatest { get; }
    public bool IsMinimumShipped { get; }

    public string Title => Release.FullDisplayName;
    public string MetaLine => $"{Release.ReleaseYear}  •  {Release.FileSystem}  •  USB min. {Release.MinimumUsbSizeGb} GB";
    public string AvailabilityText => Release.OnlineAvailabilityBadge;
    public string Notes => Release.Notes;
    public bool ShowOriginalBadge => IsMinimumShipped && !IsRecommendedLatest;

    public CompatibleOsItemViewModel(MacOsRelease release, bool isRecommendedLatest, bool isMinimumShipped)
    {
        Release = release;
        IsRecommendedLatest = isRecommendedLatest;
        IsMinimumShipped = isMinimumShipped;
    }
}
