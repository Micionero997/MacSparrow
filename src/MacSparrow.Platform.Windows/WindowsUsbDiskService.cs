using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using MacSparrow.Core.Imaging;
using MacSparrow.Core.Models;
using MacSparrow.Core.Services;
using Microsoft.Win32.SafeHandles;

namespace MacSparrow.Platform.Windows;

/// <summary>
/// Implementazione nativa Windows per il rilevamento sicuro (escludendo slot SD/USB fantasma da 0 GB)
/// e la scrittura fisica diretta non bufferizzata (RandomAccess + Win32 IOCTL) delle unità USB per Mac Intel.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUsbDiskService : IUsbDiskService
{
    // Scarta slot lettori di schede SD/MicroSD vuoti (Size = 0) o supporti < 1 GB inutilizzabili per macOS
    private const long MinimumValidUsbBytes = 1_000_000_000L;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagWriteThrough = 0x80000000;

    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlDismountVolume = 0x00090020;
    private const uint FsctlAllowExtendedDasdIo = 0x00090083;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint IoctlDiskDeleteDriveLayout = 0x0007C100;
    private const uint IoctlDiskUpdateProperties = 0x00070140;

    public string PlatformName => "Windows (Win32 Direct Raw Engine)";

    public bool HasAdministrativePrivileges()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public bool TryRestartElevated()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public Task<IReadOnlyList<UsbDiskInfo>> ListRemovableUsbDisksAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<UsbDiskInfo>>(() =>
        {
            var results = new List<UsbDiskInfo>();

            try
            {
                var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
                scope.Connect();

                // BusType = 7 corrisponde a USB in MSFT_Disk
                using var searcher = new ManagementObjectSearcher(
                    scope,
                    new ObjectQuery("SELECT Number, FriendlyName, Size, BusType, PartitionStyle, IsBoot, IsSystem FROM MSFT_Disk WHERE BusType = 7"));

                foreach (ManagementObject disk in searcher.Get())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int diskNumber = Convert.ToInt32(disk["Number"]);
                    bool isBoot = disk["IsBoot"] is bool b && b;
                    bool isSystem = disk["IsSystem"] is bool s && s;
                    if (isBoot || isSystem || diskNumber <= 0)
                    {
                        continue;
                    }

                    long sizeBytes = Convert.ToInt64(disk["Size"] ?? 0L);
                    if (sizeBytes < MinimumValidUsbBytes)
                    {
                        // Ignora lettori di schede USB vuoti (0 GB) o partizioni virtuali minuscole
                        continue;
                    }

                    string friendlyName = (disk["FriendlyName"]?.ToString() ?? $"USB Disk {diskNumber}").Trim();
                    ushort partStyleCode = Convert.ToUInt16(disk["PartitionStyle"] ?? 0);
                    string partStyle = partStyleCode switch
                    {
                        1 => "MBR",
                        2 => "GPT",
                        _ => "RAW"
                    };

                    string[] letters = GetDriveLettersForDiskFromStorageWmi(scope, diskNumber);
                    if (IsSystemDriveAmongLetters(letters))
                    {
                        continue;
                    }

                    results.Add(new UsbDiskInfo(
                        DeviceId: $@"\\.\PhysicalDrive{diskNumber}",
                        DiskNumber: diskNumber,
                        FriendlyName: friendlyName,
                        SizeBytes: sizeBytes,
                        BusType: "USB",
                        PartitionStyle: partStyle,
                        MountedDriveLetters: letters,
                        IsRemovable: true,
                        IsSystemOrBootDisk: false));
                }
            }
            catch
            {
                results.AddRange(QueryWin32DiskDriveFallback(cancellationToken));
            }

            return results.OrderBy(d => d.DiskNumber).ToList();
        }, cancellationToken);
    }

    public async Task WriteNativeBootableImageAsync(
        UsbDiskInfo targetUsb,
        string sourceImagePath,
        string volumeLabel,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        ValidateTargetSafety(targetUsb);

        using var openedImage = DiskImageReader.Open(sourceImagePath);

        logger?.Invoke($"Blocco e smontaggio di tutti i volumi (inclusi EFI/HFS+ privi di lettera) su Disco {targetUsb.DiskNumber}...");
        var lockedVolumes = LockAndDismountAllDiskVolumes(targetUsb.DiskNumber, targetUsb.MountedDriveLetters, logger);

        try
        {
            using SafeFileHandle diskHandle = CreateFileW(
                targetUsb.DeviceId,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                FileFlagWriteThrough,
                IntPtr.Zero);

            if (diskHandle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"Impossibile aprire {targetUsb.DeviceId} in scrittura (codice Win32 {err}).");
            }

            SendIoctl(diskHandle, FsctlAllowExtendedDasdIo);
            SendIoctl(diskHandle, IoctlDiskDeleteDriveLayout);
            SendIoctl(diskHandle, IoctlDiskUpdateProperties);

            long exactDiskBytes = TryGetExactDiskLengthBytes(diskHandle) ?? targetUsb.SizeBytes;
            logger?.Invoke($"Capacità fisica esatta rilevata dal kernel: {exactDiskBytes:N0} byte ({exactDiskBytes / 512:N0} settori LBA).");

            await RawUsbImageWriter.WriteImageToPhysicalHandleAsync(
                openedImage,
                diskHandle,
                exactDiskBytes,
                volumeLabel,
                progress,
                logger,
                cancellationToken);

            FlushFileBuffers(diskHandle);
            SendIoctl(diskHandle, IoctlDiskUpdateProperties);
        }
        finally
        {
            foreach (var h in lockedVolumes)
            {
                h.Dispose();
            }
        }
    }

    public async Task WriteFat32RecoveryFolderAsync(
        UsbDiskInfo targetUsb,
        string baseSystemDmgPath,
        string? chunklistPath,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        ValidateTargetSafety(targetUsb);

        progress?.Report(new OperationProgress("Formattazione USB", $"Inizializzazione GPT + FAT32 su Disco {targetUsb.DiskNumber}...", 5));
        logger?.Invoke($"Formattazione di Disco {targetUsb.DiskNumber} in GPT + FAT32 (MACRECOVERY)...");

        string driveLetter = await FormatUsbAsGptFat32PowerShellAsync(targetUsb.DiskNumber, cancellationToken);
        string recoveryDir = Path.Combine($"{driveLetter}:\\", "com.apple.recovery.boot");
        Directory.CreateDirectory(recoveryDir);

        string destDmg = Path.Combine(recoveryDir, "BaseSystem.dmg");
        logger?.Invoke($"Copia di BaseSystem.dmg in {recoveryDir}...");
        await CopyFileWithProgressAsync(baseSystemDmgPath, destDmg, "Copia BaseSystem.dmg", progress, cancellationToken);

        if (!string.IsNullOrWhiteSpace(chunklistPath) && File.Exists(chunklistPath))
        {
            string destCl = Path.Combine(recoveryDir, "BaseSystem.chunklist");
            File.Copy(chunklistPath, destCl, overwrite: true);
            logger?.Invoke("Copiato BaseSystem.chunklist.");
        }
    }

    private static void ValidateTargetSafety(UsbDiskInfo targetUsb)
    {
        if (targetUsb.IsSystemOrBootDisk || targetUsb.DiskNumber <= 0)
        {
            throw new InvalidOperationException("Protezione attiva: rifiutata scrittura sul disco 0 o disco di sistema.");
        }

        if (IsSystemDriveAmongLetters(targetUsb.MountedDriveLetters))
        {
            throw new InvalidOperationException("Protezione attiva: l'unità selezionata contiene la partizione di Windows.");
        }
    }

    private static bool IsSystemDriveAmongLetters(IEnumerable<string> letters)
    {
        string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', '/');
        if (string.IsNullOrWhiteSpace(sysRoot))
        {
            return false;
        }

        return letters.Any(l => string.Equals(l.TrimEnd('\\', '/'), sysRoot, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] GetDriveLettersForDiskFromStorageWmi(ManagementScope scope, int diskNumber)
    {
        var letters = new List<string>();
        using var partSearcher = new ManagementObjectSearcher(
            scope,
            new ObjectQuery($"SELECT DriveLetter FROM MSFT_Partition WHERE DiskNumber = {diskNumber}"));

        foreach (ManagementObject part in partSearcher.Get())
        {
            object? rawDl = part["DriveLetter"];
            if (rawDl is char c && char.IsLetter(c))
            {
                letters.Add($"{char.ToUpperInvariant(c)}:");
            }
            else if (rawDl is ushort code && ((code >= 'A' && code <= 'Z') || (code >= 'a' && code <= 'z')))
            {
                letters.Add($"{char.ToUpperInvariant((char)code)}:");
            }
            else if (rawDl is string s && s.Length > 0 && char.IsLetter(s[0]))
            {
                letters.Add($"{char.ToUpperInvariant(s[0])}:");
            }
        }
        return letters.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static List<string> GetAllVolumeDevicePathsForDisk(int diskNumber, string[] fallbackDriveLetters)
    {
        var devicePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLetter in fallbackDriveLetters)
        {
            string letter = rawLetter.TrimEnd('\\', '/');
            if (letter.Length == 2 && letter[1] == ':')
            {
                devicePaths.Add($@"\\.\{letter}");
            }
        }

        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();
            using var partSearcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery($"SELECT AccessPaths FROM MSFT_Partition WHERE DiskNumber = {diskNumber}"));

            foreach (ManagementObject part in partSearcher.Get())
            {
                if (part["AccessPaths"] is string[] accessPaths)
                {
                    foreach (string ap in accessPaths)
                    {
                        string trimmed = ap.TrimEnd('\\', '/');
                        if (trimmed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                        {
                            devicePaths.Add(@"\\.\" + trimmed[4..]);
                        }
                        else if (trimmed.Length == 2 && trimmed[1] == ':' && char.IsLetter(trimmed[0]))
                        {
                            devicePaths.Add($@"\\.\{trimmed}");
                        }
                    }
                }
            }
        }
        catch
        {
            // Se Storage WMI non risponde, restano attivi i path delle lettere unità
        }

        return devicePaths.ToList();
    }

    private static List<UsbDiskInfo> QueryWin32DiskDriveFallback(CancellationToken cancellationToken)
    {
        var list = new List<UsbDiskInfo>();
        using var searcher = new ManagementObjectSearcher(
            "SELECT Index, DeviceID, Model, Size, InterfaceType, MediaType FROM Win32_DiskDrive WHERE InterfaceType = 'USB'");

        foreach (ManagementObject drive in searcher.Get())
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = Convert.ToInt32(drive["Index"] ?? -1);
            if (index <= 0)
            {
                continue;
            }

            long size = Convert.ToInt64(drive["Size"] ?? 0L);
            if (size < MinimumValidUsbBytes)
            {
                continue;
            }

            string deviceId = drive["DeviceID"]?.ToString() ?? $@"\\.\PhysicalDrive{index}";
            string model = (drive["Model"]?.ToString() ?? $"USB Drive {index}").Trim();

            list.Add(new UsbDiskInfo(
                DeviceId: deviceId,
                DiskNumber: index,
                FriendlyName: model,
                SizeBytes: size,
                BusType: "USB",
                PartitionStyle: "USB",
                MountedDriveLetters: [],
                IsRemovable: true,
                IsSystemOrBootDisk: false));
        }

        return list;
    }

    private static List<SafeFileHandle> LockAndDismountAllDiskVolumes(
        int diskNumber,
        string[] driveLetters,
        Action<string>? logger)
    {
        var handles = new List<SafeFileHandle>();
        var volumePaths = GetAllVolumeDevicePathsForDisk(diskNumber, driveLetters);

        foreach (string volumePath in volumePaths)
        {
            SafeFileHandle volHandle = CreateFileW(
                volumePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (!volHandle.IsInvalid)
            {
                SendIoctl(volHandle, FsctlLockVolume);
                SendIoctl(volHandle, FsctlDismountVolume);
                handles.Add(volHandle);
                logger?.Invoke($"Volume smontato: {volumePath}");
            }
            else
            {
                volHandle.Dispose();
            }
        }
        return handles;
    }

    private static long? TryGetExactDiskLengthBytes(SafeFileHandle diskHandle)
    {
        IntPtr outBuf = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            if (DeviceIoControl(diskHandle, IoctlDiskGetLengthInfo, IntPtr.Zero, 0, outBuf, sizeof(long), out uint returned, IntPtr.Zero) &&
                returned >= sizeof(long))
            {
                long len = Marshal.ReadInt64(outBuf);
                if (len > 0)
                {
                    return len;
                }
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(outBuf);
        }
    }

    private static async Task<string> FormatUsbAsGptFat32PowerShellAsync(int diskNumber, CancellationToken cancellationToken)
    {
        string psScript =
            $"$ErrorActionPreference = 'Stop'; " +
            $"$d = Get-Disk -Number {diskNumber}; " +
            $"if ($d.BusType -ne 'USB' -or $d.IsSystem -or $d.IsBoot) {{ throw 'Disco non USB o di sistema!' }}; " +
            $"Clear-Disk -Number {diskNumber} -RemoveData -RemoveOEM -Confirm:$false; " +
            $"Initialize-Disk -Number {diskNumber} -PartitionStyle GPT; " +
            $"$maxFat32 = 32GB - 64MB; " +
            $"if ($d.Size -gt 32GB) {{ $p = New-Partition -DiskNumber {diskNumber} -Size $maxFat32 -AssignDriveLetter }} " +
            $"else {{ $p = New-Partition -DiskNumber {diskNumber} -UseMaximumSize -AssignDriveLetter }}; " +
            $"Format-Volume -Partition $p -FileSystem FAT32 -NewFileSystemLabel 'MACRECOVERY' -Confirm:$false | Out-Null; " +
            $"Write-Output $p.DriveLetter";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -Command \"{psScript}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Impossibile avviare PowerShell per formattare la USB.");
        string stdOut = await proc.StandardOutput.ReadToEndAsync(cancellationToken);
        string stdErr = await proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Errore durante la formattazione GPT/FAT32: {stdErr.Trim()}");
        }

        string letter = stdOut.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        if (letter.Length != 1 || !char.IsLetter(letter[0]))
        {
            throw new InvalidOperationException($"Impossibile determinare la lettera unità assegnata dopo la formattazione ('{stdOut.Trim()}').");
        }

        return letter.ToUpperInvariant();
    }

    private static async Task CopyFileWithProgressAsync(
        string sourcePath,
        string destinationPath,
        string stageName,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);

        long total = src.Length;
        long copied = 0;
        byte[] buffer = new byte[512 * 1024];
        var sw = Stopwatch.StartNew();

        while (true)
        {
            int read = await src.ReadAsync(buffer, cancellationToken);
            if (read <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            copied += read;

            double speed = sw.Elapsed.TotalSeconds > 0 ? (copied / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds : 0;
            double pct = total > 0 ? (copied * 100.0 / total) : 100;
            progress?.Report(new OperationProgress(
                stageName,
                $"{copied / (1024.0 * 1024.0):0.0} / {total / (1024.0 * 1024.0):0.0} MB ({speed:0.1} MB/s)",
                pct,
                copied,
                total,
                speed));
        }

        await dst.FlushAsync(cancellationToken);
    }

    private static bool SendIoctl(SafeFileHandle handle, uint controlCode)
    {
        return DeviceIoControl(handle, controlCode, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);
}
