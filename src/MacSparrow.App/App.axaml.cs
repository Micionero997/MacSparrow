using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MacSparrow.App.Services;
using MacSparrow.App.ViewModels;
using MacSparrow.App.Views;

namespace MacSparrow.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var usbService = PlatformServiceFactory.CreateUsbDiskService();
            var viewModel = new MainWindowViewModel(usbService);
            var mainWindow = new MainWindow
            {
                DataContext = viewModel
            };

            viewModel.CloseApplicationAction = () => desktop.Shutdown();
            desktop.MainWindow = mainWindow;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
