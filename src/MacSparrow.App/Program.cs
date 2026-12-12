using Avalonia;
using MacSparrow.Platform.MacOs;

namespace MacSparrow.App;

internal static class Program
{
    private const string ElevatedAttemptFlag = "--elevated-attempt";

    [STAThread]
    public static void Main(string[] args)
    {
        // Su Windows l'avvio come Amministratore è garantito da app.manifest (requireAdministrator).
        // Su macOS Intel (dove app.manifest non viene letto dal sistema) richiediamo automaticamente
        // l'elevazione amministrativa tramite la finestra nativa macOS all'avvio.
        if (OperatingSystem.IsMacOS() &&
            !args.Contains(ElevatedAttemptFlag, StringComparer.Ordinal))
        {
            var macService = new MacOsUsbDiskService();
            if (!macService.HasAdministrativePrivileges() &&
                macService.TryRestartElevated([ElevatedAttemptFlag]))
            {
                return;
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
