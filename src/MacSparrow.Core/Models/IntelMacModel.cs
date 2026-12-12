namespace MacSparrow.Core.Models;

/// <summary>
/// Rappresenta un modello o generazione specifica di Mac con processore Intel.
/// </summary>
public sealed record IntelMacModel(
    string Id,
    MacFamily Family,
    string DisplayName,
    string[] ModelIdentifiers,
    int Year,
    string CpuArchitecture,
    MacOsVersionId MinimumOs,
    MacOsVersionId MaximumOfficialOs,
    string? HardwareNotes = null)
{
    public string IdentifiersSummary => string.Join(", ", ModelIdentifiers);

    public string CompactMetaLine => $"{IdentifiersSummary} • {Year} • {CpuArchitecture}";

    public string FamilyDisplayName => Family switch
    {
        MacFamily.MacBook => "MacBook",
        MacFamily.MacBookAir => "MacBook Air",
        MacFamily.MacBookPro => "MacBook Pro",
        MacFamily.MacMini => "Mac mini",
        MacFamily.iMac => "iMac",
        MacFamily.iMacPro => "iMac Pro",
        MacFamily.MacPro => "Mac Pro",
        _ => Family.ToString()
    };

    public bool MatchesQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var trimmed = query.Trim();
        return DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || FamilyDisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || Year.ToString().Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || CpuArchitecture.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || ModelIdentifiers.Any(m => m.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
