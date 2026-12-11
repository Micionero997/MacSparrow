using MacSparrow.Core.Models;

namespace MacSparrow.Core.Catalog;

/// <summary>
/// Catalogo ufficiale di tutte le versioni di OS X / macOS per Mac Intel,
/// inclusi i parametri Board-ID e MLB per il protocollo Apple Internet Recovery.
/// </summary>
public static class MacOsCatalog
{
    public static IReadOnlyList<MacOsRelease> All { get; } =
    [
        new(
            MacOsVersionId.SnowLeopard,
            "Mac OS X Snow Leopard",
            "10.6.8",
            2009,
            "HFS+",
            string.Empty,
            string.Empty,
            "default",
            SupportsAppleOnlineRecovery: false,
            MinimumUsbSizeGb: 8,
            Notes: "Distribuito originariamente su DVD retail; richiede file .dmg o .iso locale."),

        new(
            MacOsVersionId.Lion,
            "Mac OS X Lion",
            "10.7.5",
            2011,
            "HFS+",
            "Mac-2E6FAB96566FE58C",
            "00000000000F25Y00",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 8,
            Notes: "Prima versione con Internet Recovery; richiede CPU Intel Core 2 Duo o superiore (64-bit)."),

        new(
            MacOsVersionId.MountainLion,
            "OS X Mountain Lion",
            "10.8.5",
            2012,
            "HFS+",
            "Mac-7DF2A3B5E5D671ED",
            "00000000000F65100",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 8,
            Notes: "Richiede firmware EFI a 64-bit e GPU compatibile a 64-bit."),

        new(
            MacOsVersionId.Mavericks,
            "OS X Mavericks",
            "10.9.5",
            2013,
            "HFS+",
            "Mac-F60DEB81FF30ACF6",
            "00000000000FNN100",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 8,
            Notes: "Primo aggiornamento gratuito di OS X; ottima stabilità su Mac 2007–2013."),

        new(
            MacOsVersionId.Yosemite,
            "OS X Yosemite",
            "10.10.5",
            2014,
            "HFS+",
            "Mac-E43C1C25D4880AD6",
            "00000000000GDVW00",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 8,
            Notes: "Nuovo design flat e funzioni Continuity."),

        new(
            MacOsVersionId.ElCapitan,
            "OS X El Capitan",
            "10.11.6",
            2015,
            "HFS+",
            "Mac-FFE5EF870D7BA81A",
            "00000000000GQRX00",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 8,
            Notes: "Ultimo sistema ufficiale per molti Mac Intel 2007–2009; introduce SIP e Metal."),

        new(
            MacOsVersionId.Sierra,
            "macOS Sierra",
            "10.12.6",
            2016,
            "HFS+",
            "Mac-77F17D7DA9285301",
            "00000000000J0DX00",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 8,
            Notes: "Primo rilascio denominato macOS; introduce Siri su Mac."),

        new(
            MacOsVersionId.HighSierra,
            "macOS High Sierra",
            "10.13.6",
            2017,
            "HFS+ / APFS",
            "Mac-7BA5B2D9E42DDD94",
            "00000000000J80300",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 8,
            Notes: "Ultimo macOS ufficiale per Mac 2010–2011; introduce APFS su unità SSD."),

        new(
            MacOsVersionId.Mojave,
            "macOS Mojave",
            "10.14.6",
            2018,
            "APFS",
            "Mac-7BA5B2DFE22DDD8C",
            "00000000000KXPG00",
            "default",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Ultimo macOS con supporto alle applicazioni a 32-bit; richiede GPU compatibile Metal."),

        new(
            MacOsVersionId.Catalina,
            "macOS Catalina",
            "10.15.7",
            2019,
            "APFS",
            "Mac-00BE6ED71E35EB86",
            "00000000000000000",
            "latest",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Solo applicazioni a 64-bit; volume di sistema separato in sola lettura. Ultimo per Mac 2012."),

        new(
            MacOsVersionId.BigSur,
            "macOS Big Sur",
            "11.7.10",
            2020,
            "APFS",
            "Mac-2BD1B31983FE1663",
            "00000000000000000",
            "latest",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Redesign grafico macOS 11; ultimo macOS ufficiale per Mac Late 2013 e Mid 2014."),

        new(
            MacOsVersionId.Monterey,
            "macOS Monterey",
            "12.7.6",
            2021,
            "APFS",
            "Mac-E43C1C25D4880AD6",
            "00000000000000000",
            "latest",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Ultimo macOS ufficiale per Mac 2015–2016 e Mac Pro 2013."),

        new(
            MacOsVersionId.Ventura,
            "macOS Ventura",
            "13.7.8",
            2022,
            "APFS",
            "Mac-B4831CEBD52A0C4C",
            "00000000000000000",
            "latest",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Introduce Stage Manager; ultimo macOS ufficiale per Mac 2017 (escluso iMac Pro)."),

        new(
            MacOsVersionId.Sonoma,
            "macOS Sonoma",
            "14.8",
            2023,
            "APFS",
            "Mac-827FAC58A8FDFA22",
            "00000000000000000",
            "latest",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Ultimo macOS ufficiale per MacBook Air Retina 2018–2019."),

        new(
            MacOsVersionId.Sequoia,
            "macOS Sequoia",
            "15.7",
            2024,
            "APFS",
            "Mac-937A206F2EE63C01",
            "00000000000000000",
            "latest",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Ultimo macOS ufficiale per Mac mini 2018, iMac Pro 2017, iMac 2019, MacBook Air 2020 e MacBook Pro 2018/2019 (13\"/15\")."),

        new(
            MacOsVersionId.Tahoe,
            "macOS Tahoe",
            "26.0",
            2025,
            "APFS",
            "Mac-E1008331FDC96864",
            "00000000000000000",
            "latest",
            SupportsAppleOnlineRecovery: true,
            MinimumUsbSizeGb: 16,
            Notes: "Ultima release storica di macOS con supporto nativo per Mac Intel (MacBook Pro 16\" 2019, 13\" 4-TB3 2020, iMac 2020, Mac Pro 2019).")
    ];

    public static MacOsRelease GetById(MacOsVersionId id) =>
        All.First(r => r.Id == id);
}
