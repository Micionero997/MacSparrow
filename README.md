# MacSparrow

**MacSparrow** è una utility desktop multipiattaforma (scritta in **C# / .NET 10** con **Avalonia UI**) progettata per creare chiavette USB d'installazione avviabili di **OS X / macOS** per computer **Apple Mac con processore Intel (2006–2020)** partendo da **Windows** — con supporto nativo già integrato per il porting su **macOS Intel (`osx-x64`)**.

---

## Funzionalità Principali

- **Selezione Modello Mac Intel (2006–2020)**:
  - Database completo di tutte le famiglie Intel (`MacBook`, `MacBook Air`, `MacBook Pro`, `Mac mini`, `iMac`, `iMac Pro`, `Mac Pro`).
  - Ricerca rapida per nome, anno, architettura CPU, presenza chip T2 o identificatore modello (es. `MacBookPro11,1`, `iMac20,1`, `MacPro5,1`).
- **Filtro Automatico di Compatibilità macOS**:
  - Mostra **esclusivamente** i sistemi operativi ufficialmente compatibili con il Mac Intel selezionato (da *Mac OS X Snow Leopard 10.6* / *Lion 10.7* fino a *macOS Sequoia 15* e *macOS Tahoe 26*, ultima release con supporto nativo Intel).
  - Avvisi contestuali automatici per modelli con **Chip Apple T2** (avvio da supporti esterni), **MacPro5,1** (requisito GPU Metal per Mojave) e modelli Core Duo a 32-bit.
- **Doppia Sorgente d'Installazione**:
  1. **Download diretto dai server Apple (`osrecovery.apple.com`)**: scarica `BaseSystem.dmg` e `BaseSystem.chunklist` senza richiedere Python o tool esterni, verificando ogni blocco tramite hash crittografico **SHA-256 (`CNKL`)**.
  2. **Immagine Disco Locale**: supporta file `.dmg` (inclusi UDIF compressi con zlib, LZFSE, bzip2, ADC), `.iso`, `.raw` e `.img`.
- **Scrittura USB Nativa Avviabile senza TransMac**:
  - **Modalità Nativa Mac Intel (Consigliata)**: decomprime al volo il `.dmg`, rileva il volume `HFS+` / `APFS` o la tabella partizioni e costruisce una **GUID Partition Table (GPT)** conforme ad Apple EFI con backup header rilocato alla fine fisica della USB — avviabile direttamente su qualsiasi vero Mac Intel tenendo premuto `Opzione (⌥ / Alt)` all'accensione.
  - **Modalità Cartella Recovery FAT32**: formatta la chiavetta in `GPT + FAT32` e predispone `\com.apple.recovery.boot\BaseSystem.dmg`.
- **Protezioni di Sicurezza Integrate**:
  - Esclusione automatica del disco di sistema (`Disk 0` / partizione Windows su Windows, `disk0`/`disk1` interni su macOS).

---

## Architettura Multipiattaforma (Windows + Porting Mac Intel)

```text
MacSparrow.sln
├── src/
│   ├── MacSparrow.Core/               # Database Mac Intel, catalogo macOS, client Apple Recovery,
│   │                                  # verifica SHA-256 chunklist, lettore UDIF DMG e builder GPT
│   ├── MacSparrow.Platform.Windows/   # Motore USB Windows (Storage WMI + Win32 Raw Disk IOCTL)
│   ├── MacSparrow.Platform.MacOs/     # Motore USB macOS Intel (diskutil plist + /dev/rdiskN)
│   └── MacSparrow.App/                # Interfaccia desktop Avalonia UI (Windows + macOS Intel)
└── tests/
    └── MacSparrow.Tests/              # Test automatici xUnit (compatibilità, chunklist, GPT layout)
```

---

## Compilazione ed Esecuzione

### Prerequisiti
- [.NET 10 SDK](https://dotnet.microsoft.com/download) (o superiore)

### Avvio in sviluppo
```powershell
dotnet restore MacSparrow.sln
dotnet test MacSparrow.sln
dotnet run --project src/MacSparrow.App/MacSparrow.App.csproj
```

### Pubblicazione eseguibile singolo portatile per Windows (x64)
```powershell
dotnet publish src/MacSparrow.App/MacSparrow.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish/win-x64
```

### Pubblicazione bundle `.app` per Mac Intel (`osx-x64`)
Su macOS (o Linux/CI):
```bash
bash ./scripts/package-macos-intel.sh
```
Genera il bundle applicativo completo `publish/osx-x64/MacSparrow.app` (con richiesta automatica dei privilegi di Amministratore all'avvio tramite finestra nativa macOS).
*(Se compili il bundle da Windows e lo copi su un Mac Intel, esegui una sola volta nel Terminale del Mac: `chmod +x MacSparrow.app/Contents/MacOS/MacSparrow && xattr -cr MacSparrow.app`).*

---

## Come avviare il Mac Intel dalla USB creata

1. Inserisci la chiavetta USB nel Mac Intel da spento.
2. Premi il tasto di accensione e **tieni subito premuto il tasto `Opzione` (`⌥` / `Alt`)**.
3. Seleziona l'icona della chiavetta (**macOS Base System** / **Install macOS**) nello Startup Manager e premi Invio.
   *(Nota: sui Mac Intel 2018–2020 dotati di chip **Apple T2**, assicurati di aver consentito l'avvio da supporti esterni in **Utility Sicurezza Avvio** da `Cmd + R`).*

---

## Licenza

Distribuito sotto licenza [MIT](LICENSE).
