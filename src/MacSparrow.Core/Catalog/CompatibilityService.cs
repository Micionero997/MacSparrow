using MacSparrow.Core.Models;

namespace MacSparrow.Core.Catalog;

/// <summary>
/// Risultato di compatibilità tra un modello Mac Intel selezionato e una specifica release macOS.
/// </summary>
public sealed record CompatibleOsOption(
    MacOsRelease Release,
    bool IsRecommendedLatest,
    bool IsMinimumShipped);

/// <summary>
/// Servizio di filtro e risoluzione della compatibilità hardware/software per Mac Intel.
/// </summary>
public sealed class CompatibilityService
{
    public IReadOnlyList<IntelMacModel> SearchModels(MacFamily? familyFilter = null, string? searchQuery = null)
    {
        return IntelMacDatabase.AllModels
            .Where(m => familyFilter is null || m.Family == familyFilter.Value)
            .Where(m => m.MatchesQuery(searchQuery))
            .OrderByDescending(m => m.Year)
            .ThenBy(m => m.DisplayName)
            .ToList();
    }

    /// <summary>
    /// Restituisce esclusivamente i sistemi operativi compatibili ufficialmente con il Mac Intel scelto,
    /// ordinati dal più recente (consigliato) al meno recente.
    /// </summary>
    public IReadOnlyList<CompatibleOsOption> GetCompatibleSystems(IntelMacModel model, bool onlineOnly = false)
    {
        ArgumentNullException.ThrowIfNull(model);

        return MacOsCatalog.All
            .Where(os => os.Id >= model.MinimumOs && os.Id <= model.MaximumOfficialOs)
            .Where(os => !onlineOnly || os.SupportsAppleOnlineRecovery)
            .OrderByDescending(os => os.Id)
            .Select(os => new CompatibleOsOption(
                Release: os,
                IsRecommendedLatest: os.Id == model.MaximumOfficialOs,
                IsMinimumShipped: os.Id == model.MinimumOs))
            .ToList();
    }
}
