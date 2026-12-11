using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MacSparrow.Core.Catalog;
using MacSparrow.Core.Models;
using MacSparrow.Core.Services;

namespace MacSparrow.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly CompatibilityService _compatibilityService = new();
    private readonly IUsbDiskService _usbDiskService;
    private readonly MacInstallMediaOrchestrator _orchestrator;
    private CancellationTokenSource? _activeJobCts;

    public ObservableCollection<FamilyFilterOption> FamilyFilters { get; } =
    [
        new("Tutte le famiglie Mac Intel", null),
        new("MacBook Pro", MacFamily.MacBookPro),
        new("MacBook Air", MacFamily.MacBookAir),
        new("MacBook (12\" / 13\")", MacFamily.MacBook),
        new("iMac", MacFamily.iMac),
        new("iMac Pro", MacFamily.iMacPro),
        new("Mac mini", MacFamily.MacMini),
        new("Mac Pro", MacFamily.MacPro)
    ];

    public ObservableCollection<CreationModeOption> CreationModes { get; } =
    [
        new(
            "Nativa Mac Intel (Partizione GPT Apple HFS+/APFS)",
            "Consigliata: decomprime il DMG e scrive una partizione Apple nativa avviabile con il tasto Opzione (⌥ / Alt) su qualsiasi vero Mac Intel.",
            UsbCreationMode.NativeAppleGptRaw),
        new(
            "Cartella Recovery FAT32 (com.apple.recovery.boot)",
            "Formatta la USB in GPT + FAT32 e copia BaseSystem.dmg in \\com.apple.recovery.boot\\ (utile per OpenCore o boot ibrido).",
            UsbCreationMode.Fat32RecoveryFolder)
    ];

    public ObservableCollection<IntelMacModel> FilteredMacModels { get; } = [];
    public ObservableCollection<CompatibleOsItemViewModel> CompatibleSystems { get; } = [];
    public ObservableCollection<UsbDiskInfo> UsbDrives { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    [ObservableProperty]
    private FamilyFilterOption? _selectedFamilyFilter;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private IntelMacModel? _selectedMacModel;

    [ObservableProperty]
    private CompatibleOsItemViewModel? _selectedCompatibleSystem;

    [ObservableProperty]
    private bool _useAppleOnlineDownload = true;

    [ObservableProperty]
    private bool _useLocalDiskImage;

    [ObservableProperty]
    private string _localImagePath = string.Empty;

    [ObservableProperty]
    private CreationModeOption _selectedCreationMode;

    [ObservableProperty]
    private UsbDiskInfo? _selectedUsbDrive;

    [ObservableProperty]
    private bool _confirmEraseUsb;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isAdmin;

    [ObservableProperty]
    private double _progressPercentage;

    [ObservableProperty]
    private string _progressStage = "Pronto";

    [ObservableProperty]
    private string _progressDetail = "Seleziona un modello Mac Intel per visualizzare i sistemi macOS compatibili.";

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public string PlatformDisplay => _usbDiskService.PlatformName;

    public string AdminBadgeText => IsAdmin
        ? "Amministratore attivo"
        : "Modalità utente standard (elevazione richiesta per scrivere su USB)";

    public bool ShowElevateButton => !IsAdmin;

    public bool HasHardwareNotes => !string.IsNullOrWhiteSpace(SelectedMacModel?.HardwareNotes);

    public string SelectedMacHardwareNotes => SelectedMacModel?.HardwareNotes ?? string.Empty;

    public string CompatibleCountSummary => SelectedMacModel is null
        ? "Nessun Mac selezionato"
        : $"{CompatibleSystems.Count} sistemi ufficiali per {SelectedMacModel.DisplayName}";

    public bool OnlineSourceAvailableForSelectedOs =>
        SelectedCompatibleSystem?.Release.SupportsAppleOnlineRecovery ?? true;

    public bool HasNoUsbDrives => UsbDrives.Count == 0;

    public bool CanStartCreation =>
        !IsBusy &&
        SelectedMacModel is not null &&
        SelectedCompatibleSystem is not null &&
        SelectedUsbDrive is not null &&
        ConfirmEraseUsb &&
        (UseAppleOnlineDownload
            ? SelectedCompatibleSystem.Release.SupportsAppleOnlineRecovery
            : !string.IsNullOrWhiteSpace(LocalImagePath));

    /// <summary>
    /// Delegate iniettato dalla Window per aprire il selettore file nativo Avalonia StorageProvider.
    /// </summary>
    public Func<Task<string?>>? PickLocalImageFileAsync { get; set; }

    /// <summary>
    /// Delegate invocato dopo il riavvio con privilegi elevati per chiudere l'istanza corrente.
    /// </summary>
    public Action? CloseApplicationAction { get; set; }

    public MainWindowViewModel(IUsbDiskService usbDiskService)
    {
        _usbDiskService = usbDiskService;
        _orchestrator = new MacInstallMediaOrchestrator(usbDiskService);
        _selectedFamilyFilter = FamilyFilters[0];
        _selectedCreationMode = CreationModes[0];
        _isAdmin = _usbDiskService.HasAdministrativePrivileges();

        RefreshMacModelsList();
        AppendLog($"MacSparrow avviato su {_usbDiskService.PlatformName}.");
        AppendLog($"Database caricato: {IntelMacDatabase.AllModels.Count} generazioni Mac Intel (2006–2020) e {MacOsCatalog.All.Count} release macOS.");
    }

    partial void OnSelectedFamilyFilterChanged(FamilyFilterOption? value) => RefreshMacModelsList();

    partial void OnSearchQueryChanged(string value) => RefreshMacModelsList();

    partial void OnSelectedMacModelChanged(IntelMacModel? value)
    {
        OnPropertyChanged(nameof(HasHardwareNotes));
        OnPropertyChanged(nameof(SelectedMacHardwareNotes));
        RefreshCompatibleSystems();
        OnPropertyChanged(nameof(CompatibleCountSummary));
        NotifyCanStartChanged();
    }

    partial void OnSelectedCompatibleSystemChanged(CompatibleOsItemViewModel? value)
    {
        OnPropertyChanged(nameof(OnlineSourceAvailableForSelectedOs));
        if (value is not null && !value.Release.SupportsAppleOnlineRecovery)
        {
            UseLocalDiskImage = true;
            UseAppleOnlineDownload = false;
        }
        NotifyCanStartChanged();
    }

    partial void OnUseAppleOnlineDownloadChanged(bool value)
    {
        if (value && UseLocalDiskImage)
        {
            UseLocalDiskImage = false;
        }
        else if (!value && !UseLocalDiskImage)
        {
            UseLocalDiskImage = true;
        }
        NotifyCanStartChanged();
    }

    partial void OnUseLocalDiskImageChanged(bool value)
    {
        if (value && UseAppleOnlineDownload)
        {
            UseAppleOnlineDownload = false;
        }
        else if (!value && !UseAppleOnlineDownload)
        {
            UseAppleOnlineDownload = true;
        }
        NotifyCanStartChanged();
    }

    partial void OnLocalImagePathChanged(string value) => NotifyCanStartChanged();

    partial void OnSelectedUsbDriveChanged(UsbDiskInfo? value)
    {
        ConfirmEraseUsb = false;
        NotifyCanStartChanged();
    }

    partial void OnConfirmEraseUsbChanged(bool value) => NotifyCanStartChanged();

    partial void OnIsBusyChanged(bool value) => NotifyCanStartChanged();

    private void NotifyCanStartChanged()
    {
        OnPropertyChanged(nameof(CanStartCreation));
        StartUsbCreationCommand.NotifyCanExecuteChanged();
    }

    private void RefreshMacModelsList()
    {
        var previousId = SelectedMacModel?.Id;
        var matches = _compatibilityService.SearchModels(SelectedFamilyFilter?.Family, SearchQuery);

        FilteredMacModels.Clear();
        foreach (var model in matches)
        {
            FilteredMacModels.Add(model);
        }

        SelectedMacModel = FilteredMacModels.FirstOrDefault(m => m.Id == previousId)
                           ?? FilteredMacModels.FirstOrDefault();
    }

    private void RefreshCompatibleSystems()
    {
        CompatibleSystems.Clear();
        if (SelectedMacModel is null)
        {
            SelectedCompatibleSystem = null;
            return;
        }

        var options = _compatibilityService.GetCompatibleSystems(SelectedMacModel, onlineOnly: false);
        foreach (var opt in options)
        {
            CompatibleSystems.Add(new CompatibleOsItemViewModel(
                opt.Release,
                opt.IsRecommendedLatest,
                opt.IsMinimumShipped));
        }

        SelectedCompatibleSystem = CompatibleSystems.FirstOrDefault();
    }

    [RelayCommand]
    public async Task RefreshUsbDrivesAsync()
    {
        try
        {
            var previousDevice = SelectedUsbDrive?.DeviceId;
            var drives = await _usbDiskService.ListRemovableUsbDisksAsync();

            UsbDrives.Clear();
            foreach (var d in drives)
            {
                UsbDrives.Add(d);
            }

            OnPropertyChanged(nameof(HasNoUsbDrives));
            SelectedUsbDrive = UsbDrives.FirstOrDefault(d => d.DeviceId == previousDevice)
                               ?? UsbDrives.FirstOrDefault();

            AppendLog(UsbDrives.Count > 0
                ? $"Rilevate {UsbDrives.Count} unità USB rimovibili."
                : "Nessuna chiavetta USB rimovibile rilevata.");
        }
        catch (Exception ex)
        {
            AppendLog($"Errore durante la scansione USB: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task BrowseLocalImageAsync()
    {
        if (PickLocalImageFileAsync is null)
        {
            return;
        }

        string? picked = await PickLocalImageFileAsync();
        if (!string.IsNullOrWhiteSpace(picked))
        {
            LocalImagePath = picked;
            UseLocalDiskImage = true;
            AppendLog($"Immagine locale selezionata: {picked}");
        }
    }

    [RelayCommand]
    private void RestartAsAdministrator()
    {
        if (_usbDiskService.TryRestartElevated())
        {
            CloseApplicationAction?.Invoke();
        }
        else
        {
            AppendLog("Elevazione privilegi annullata o non riuscita.");
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartCreation))]
    private async Task StartUsbCreationAsync()
    {
        if (SelectedMacModel is null || SelectedCompatibleSystem is null || SelectedUsbDrive is null)
        {
            return;
        }

        if (!_usbDiskService.HasAdministrativePrivileges())
        {
            ProgressStage = "Privilegi richiesti";
            ProgressDetail = "Clicca su 'Riavvia come Amministratore' in alto a destra per scrivere sull'unità USB.";
            AppendLog("ATTENZIONE: per scrivere sui settori fisici della USB occorre eseguire MacSparrow come Amministratore.");
            return;
        }

        IsBusy = true;
        ProgressPercentage = 0;
        ProgressStage = "Avvio operazione...";
        ProgressDetail = $"Preparazione {SelectedCompatibleSystem.Release.FullDisplayName} per {SelectedMacModel.DisplayName}";

        _activeJobCts = new CancellationTokenSource();

        string cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MacSparrow",
            "RecoveryCache");

        var request = new UsbCreationRequest(
            TargetMac: SelectedMacModel,
            SelectedOs: SelectedCompatibleSystem.Release,
            SourceKind: UseAppleOnlineDownload ? InstallerSourceKind.AppleOnlineRecovery : InstallerSourceKind.LocalDiskImage,
            LocalImagePath: UseLocalDiskImage ? LocalImagePath : null,
            TargetUsb: SelectedUsbDrive,
            CreationMode: SelectedCreationMode.Mode,
            CacheDirectory: cacheDir);

        var progressReporter = new Progress<OperationProgress>(p =>
        {
            ProgressStage = p.Stage;
            ProgressDetail = p.Detail;
            ProgressPercentage = p.Percentage;
        });

        try
        {
            AppendLog($"=== Avvio creazione USB: {SelectedCompatibleSystem.Release.FullDisplayName} su {SelectedUsbDrive.DisplayLabel} ===");

            await Task.Run(() => _orchestrator.CreateBootableUsbAsync(
                request,
                progressReporter,
                msg => Dispatcher.UIThread.Post(() => AppendLog(msg)),
                _activeJobCts.Token));

            ConfirmEraseUsb = false;
        }
        catch (OperationCanceledException)
        {
            ProgressStage = "Annullato";
            ProgressDetail = "Operazione annullata dall'utente.";
            AppendLog("Operazione annullata dall'utente.");
        }
        catch (Exception ex)
        {
            ProgressStage = "Errore";
            ProgressDetail = ex.Message;
            AppendLog($"ERRORE: {ex.Message}");
        }
        finally
        {
            _activeJobCts?.Dispose();
            _activeJobCts = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelActiveJob()
    {
        _activeJobCts?.Cancel();
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogLines.Add(line);
        while (LogLines.Count > 250)
        {
            LogLines.RemoveAt(0);
        }
    }
}
