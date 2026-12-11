namespace MacSparrow.Core.Models;

/// <summary>
/// Categorie principali dei computer Mac con processore Intel (2006–2020).
/// </summary>
public enum MacFamily
{
    MacBook,
    MacBookAir,
    MacBookPro,
    MacMini,
    iMac,
    iMacPro,
    MacPro
}

/// <summary>
/// Versioni ufficiali di OS X / macOS compatibili con architettura Intel x86 / x86_64.
/// L'ordine numerico riflette la cronologia ufficiale dei rilasci Apple.
/// </summary>
public enum MacOsVersionId
{
    SnowLeopard = 1006,   // 10.6 (solo riferimento storico / DVD)
    Lion = 1007,          // 10.7
    MountainLion = 1008,  // 10.8
    Mavericks = 1009,     // 10.9
    Yosemite = 1010,      // 10.10
    ElCapitan = 1011,     // 10.11
    Sierra = 1012,        // 10.12
    HighSierra = 1013,    // 10.13
    Mojave = 1014,        // 10.14
    Catalina = 1015,      // 10.15
    BigSur = 1100,        // 11
    Monterey = 1200,      // 12
    Ventura = 1300,       // 13
    Sonoma = 1400,        // 14
    Sequoia = 1500,       // 15
    Tahoe = 2600          // 26 (Ultimo macOS con supporto nativo Intel)
}
