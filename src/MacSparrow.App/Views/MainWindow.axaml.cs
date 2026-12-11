using Avalonia.Controls;
using Avalonia.Platform.Storage;
using MacSparrow.App.ViewModels;

namespace MacSparrow.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.PickLocalImageFileAsync = PickDiskImageAsync;
            await vm.RefreshUsbDrivesAsync();
        }
    }

    private async Task<string?> PickDiskImageAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Seleziona immagine macOS (.dmg, .iso, .raw, .img)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Immagini Disco macOS")
                {
                    Patterns = ["*.dmg", "*.iso", "*.raw", "*.img", "*.cdr"]
                },
                FilePickerFileTypes.All
            ]
        });

        var file = files.FirstOrDefault();
        return file?.TryGetLocalPath();
    }
}
