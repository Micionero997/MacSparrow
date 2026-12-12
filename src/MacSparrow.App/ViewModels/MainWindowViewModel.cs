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

    public ObservableCollection<FamilyFilterOption> FamilyFilters { get; }
    public ObservableCollection<CreationModeOption> CreationModes { get; } =
    [
        new(
            "Nativa Mac Intel (ESP EFI + Apple HFS+/APFS)",
            "Consigliata per tutti i veri Mac Intel: crea partizione EFI + volume Apple avviabile con Opzione (⌥ / Alt).",
            UsbCreationMode.NativeAppleGptRaw),
        new(
            "Cartella FAT32 (Solo OpenCore / OCLP)",
            "Copia BaseSystem.dmg in \\com.apple.recovery.boot\\ (richiede OpenCore sulla EFI, non avviabile da solo).",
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
    private bool _isLogExpanded;

    [ObservableProperty]
    private double _progressPercentage;

    [ObservableProperty]
    private string _progressStage = "Pronto";

    [ObservableProperty]
    private string _progressDetail = "Seleziona il modello Mac Intel, il sistema macOS e la chiavetta USB nella barra inferiore.";

    public string AdminBadgeText => IsAdmin ? "Amministratore Attivo" : "Privilegi Standard";
    public bool ShowElevateButton => !IsAdmin;

    public bool HasHardwareNotes => !string.IsNullOrWhiteSpace(SelectedMacModel?.HardwareNotes);
    public string SelectedMacHardwareNotes => SelectedMacModel?.HardwareNotes is { Length: > 0 } note
        ? $"⚠ {note}"
        : string.Empty;

    public string CompatibleHeaderTitle => $"2. Sistemi macOS Compatibili ({CompatibleSystems.Count})";

    public string SelectedMacSummary => SelectedMacModel?.DisplayName ?? "Nessun Mac selezionato";
    public string SelectedOsSummary => SelectedCompatibleSystem is not null
        ? $"{SelectedCompatibleSystem.Release.FullDisplayName} ({SelectedCompatibleSystem.Release.FileSystem})"
        : "Nessun sistema selezionato";
    public string SelectedSourceSummary => UseAppleOnlineDownload
        ? "Sorgente: Apple Recovery CDN"
        : (string.IsNullOrWhiteSpace(LocalImagePath)
            ? "Sorgente: File Locale (da scegliere)"
            : $"Sorgente: {Path.GetFileName(LocalImagePath)}");

    public string ConfirmEraseLabel => SelectedUsbDrive is not null
        ? $"Confermo formattazione\ncompleta di {SelectedUsbDrive.MountSummary} ({SelectedUsbDrive.SizeGb:0.0} GB)"
        : "Confermo formattazione\ncompleta dell'unità USB";

    public bool OnlineSourceAvailableForSelectedOs =>
        SelectedCompatibleSystem?.Release.SupportsAppleOnlineRecovery ?? true;

    public bool HasNoUsbDrives => UsbDrives.Count == 0;
    public bool ShowProgressStrip => IsBusy || ProgressPercentage > 0 || IsLogExpanded;
    public string ToggleLogButtonText => IsLogExpanded ? "Nascondi Log ▾" : "Log Diagnostico ▴";

    public bool CanStartCreation =>
        !IsBusy &&
        SelectedMacModel is not null &&
        SelectedCompatibleSystem is not null &&
        SelectedUsbDrive is not null &&
        ConfirmEraseUsb &&
        (UseAppleOnlineDownload
            ? SelectedCompatibleSystem.Release.SupportsAppleOnlineRecovery
            : !string.IsNullOrWhiteSpace(LocalImagePath));

    public Func<Task<string?>>? PickLocalImageFileAsync { get; set; }
    public Action? CloseApplicationAction { get; set; }

    public MainWindowViewModel(IUsbDiskService usbDiskService)
    {
        _usbDiskService = usbDiskService;
        _orchestrator = new MacInstallMediaOrchestrator(usbDiskService);

        var all = IntelMacDatabase.AllModels;
        FamilyFilters =
        [
            new("Tutte le famiglie", null, all.Count),
            new("MacBook Pro", MacFamily.MacBookPro, all.Count(m => m.Family == MacFamily.MacBookPro)),
            new("MacBook Air", MacFamily.MacBookAir, all.Count(m => m.Family == MacFamily.MacBookAir)),
            new("MacBook", MacFamily.MacBook, all.Count(m => m.Family == MacFamily.MacBook)),
            new("iMac", MacFamily.iMac, all.Count(m => m.Family == MacFamily.iMac)),
            new("iMac Pro", MacFamily.iMacPro, all.Count(m => m.Family == MacFamily.iMacPro)),
            new("Mac mini", MacFamily.MacMini, all.Count(m => m.Family == MacFamily.MacMini)),
            new("Mac Pro", MacFamily.MacPro, all.Count(m => m.Family == MacFamily.MacPro))
        ];

        _selectedFamilyFilter = FamilyFilters[0];
        _selectedCreationMode = CreationModes[0];
        _isAdmin = _usbDiskService.HasAdministrativePrivileges();

        RefreshMacModelsList();
        AppendLog($"MacSparrow avviato su {_usbDiskService.PlatformName} (Admin: {(_isAdmin ? "Sì" : "No")}).");
        AppendLog($"Database pronto: {all.Count} generazioni Mac Intel (2006–2020) e {MacOsCatalog.All.Count} release macOS.");
    }

    partial void OnSelectedFamilyFilterChanged(FamilyFilterOption? value) => RefreshMacModelsList();
    partial void OnSearchQueryChanged(string value) => RefreshMacModelsList();

    partial void OnSelectedMacModelChanged(IntelMacModel? value)
    {
        OnPropertyChanged(nameof(HasHardwareNotes));
        OnPropertyChanged(nameof(SelectedMacHardwareNotes));
        OnPropertyChanged(nameof(SelectedMacSummary));
        RefreshCompatibleSystems();
        OnPropertyChanged(nameof(CompatibleHeaderTitle));
        NotifyCanStartChanged();
    }

    partial void OnSelectedCompatibleSystemChanged(CompatibleOsItemViewModel? value)
    {
        OnPropertyChanged(nameof(OnlineSourceAvailableForSelectedOs));
        OnPropertyChanged(nameof(SelectedOsSummary));
        if (value is not null && !value.Release.SupportsAppleOnlineRecovery)
        {
            UseLocalDiskImage = true;
            UseAppleOnlineDownload = false;
        }
        NotifyCanStartChanged();
    }

    partial void OnUseAppleOnlineDownloadChanged(bool value)
    {
        if (value && UseLocalDiskImage) UseLocalDiskImage = false;
        else if (!value && !UseLocalDiskImage) UseLocalDiskImage = true;
        OnPropertyChanged(nameof(SelectedSourceSummary));
        NotifyCanStartChanged();
    }

    partial void OnUseLocalDiskImageChanged(bool value)
    {
        if (value && UseAppleOnlineDownload) UseAppleOnlineDownload = false;
        else if (!value && !UseAppleOnlineDownload) UseAppleOnlineDownload = true;
        OnPropertyChanged(nameof(SelectedSourceSummary));
        NotifyCanStartChanged();
    }

    partial void OnLocalImagePathChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedSourceSummary));
        NotifyCanStartChanged();
    }

    partial void OnSelectedUsbDriveChanged(UsbDiskInfo? value)
    {
        ConfirmEraseUsb = false;
        OnPropertyChanged(nameof(ConfirmEraseLabel));
        NotifyCanStartChanged();
    }

    partial void OnConfirmEraseUsbChanged(bool value) => NotifyCanStartChanged();

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowProgressStrip));
        NotifyCanStartChanged();
    }

    partial void OnProgressPercentageChanged(double value) => OnPropertyChanged(nameof(ShowProgressStrip));

    partial void OnIsLogExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowProgressStrip));
        OnPropertyChanged(nameof(ToggleLogButtonText));
    }

    [RelayCommand]
    private void SelectOnlineSource()
    {
        if (OnlineSourceAvailableForSelectedOs)
        {
            UseAppleOnlineDownload = true;
        }
    }

    [RelayCommand]
    private void SelectLocalSource()
    {
        UseLocalDiskImage = true;
    }

    [RelayCommand]
    private void ToggleLogDrawer()
    {
        IsLogExpanded = !IsLogExpanded;
    }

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
            OnPropertyChanged(nameof(ConfirmEraseLabel));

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
            ProgressDetail = "Esegui MacSparrow come Amministratore per scrivere sui settori fisici della USB.";
            IsLogExpanded = true;
            AppendLog("ATTENZIONE: privilegi di Amministratore richiesti.");
            return;
        }

        IsBusy = true;
        ProgressPercentage = 1;
        ProgressStage = "Avvio...";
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
            AppendLog($"=== Creazione USB: {SelectedCompatibleSystem.Release.FullDisplayName} -> {SelectedUsbDrive.DisplayLabel} ===");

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
            IsLogExpanded = true;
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
