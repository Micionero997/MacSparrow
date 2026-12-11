using System.Runtime.InteropServices;
using MacSparrow.Core.Services;
using MacSparrow.Platform.MacOs;
using MacSparrow.Platform.Windows;

namespace MacSparrow.App.Services;

/// <summary>
/// Risolve automaticamente il motore USB nativo in base al sistema operativo in esecuzione
/// (Windows x64 o macOS Intel x64).
/// </summary>
public static class PlatformServiceFactory
{
    public static IUsbDiskService CreateUsbDiskService()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new WindowsUsbDiskService();
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return new MacOsUsbDiskService();
        }

        throw new PlatformNotSupportedException(
            "MacSparrow supporta attualmente Windows e macOS Intel.");
    }
}
