using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MacSparrow.Core.Imaging;
using MacSparrow.Core.Models;
using MacSparrow.Core.Services;

namespace MacSparrow.Platform.MacOs;

/// <summary>
/// Implementazione nativa per macOS Intel (osx-x64) tramite diskutil e dispositivi raw /dev/rdiskN.
/// Permette il porting diretto dell'applicazione su Mac con processore Intel senza modifiche alla UI o al Core.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacOsUsbDiskService : IUsbDiskService
{
    public string PlatformName => "macOS Intel (diskutil + /dev/rdisk Engine)";

    public bool HasAdministrativePrivileges() => geteuid() == 0;

    public bool TryRestartElevated()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            string escaped = exePath.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/osascript",
                ArgumentList =
                {
                    "-e",
                    $"do shell script \"\\\"{escaped}\\\" >/dev/null 2>&1 &\" with administrator privileges"
                },
                UseShellExecute = false
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<UsbDiskInfo>> ListRemovableUsbDisksAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<UsbDiskInfo>();

        string plistXml = await RunCommandCaptureAsync("/usr/sbin/diskutil", ["list", "-plist", "external", "physical"], cancellationToken);
        if (string.IsNullOrWhiteSpace(plistXml))
        {
            return results;
        }

        var doc = XDocument.Parse(plistXml);
        var wholeDisksArray = doc.Descendants("key")
            .FirstOrDefault(k => k.Value == "WholeDisks")?
            .ElementsAfterSelf("array")
            .FirstOrDefault();

        if (wholeDisksArray is null)
        {
            return results;
        }

        foreach (var diskNode in wholeDisksArray.Elements("string"))
        {
            string bsdName = diskNode.Value.Trim(); // es. "disk2"
            if (string.IsNullOrWhiteSpace(bsdName) || bsdName is "disk0" or "disk1")
            {
                continue;
            }

            var match = DiskNumberRegex().Match(bsdName);
            int diskNum = match.Success ? int.Parse(match.Groups[1].Value) : -1;
            if (diskNum <= 0)
            {
                continue;
            }

            string infoXml = await RunCommandCaptureAsync("/usr/sbin/diskutil", ["info", "-plist", bsdName], cancellationToken);
            var infoDict = ParseSimplePlistDict(infoXml);

            bool isInternal = infoDict.TryGetValue("Internal", out string? intVal) && intVal == "true";
            if (isInternal)
            {
                continue;
            }

            string mediaName = infoDict.GetValueOrDefault("MediaName") ?? $"External USB ({bsdName})";
            string busProtocol = infoDict.GetValueOrDefault("BusProtocol") ?? "USB";
            long totalSize = long.TryParse(infoDict.GetValueOrDefault("TotalSize"), out long sz) ? sz : 0;
            if (totalSize < 1_000_000_000L)
            {
                continue;
            }
            string content = infoDict.GetValueOrDefault("Content") ?? "GPT";

            results.Add(new UsbDiskInfo(
                DeviceId: $"/dev/{bsdName}",
                DiskNumber: diskNum,
                FriendlyName: mediaName,
                SizeBytes: totalSize,
                BusType: busProtocol,
                PartitionStyle: content,
                MountedDriveLetters: [$"/dev/{bsdName}"],
                IsRemovable: true,
                IsSystemOrBootDisk: false));
        }

        return results;
    }

    public async Task WriteNativeBootableImageAsync(
        UsbDiskInfo targetUsb,
        string sourceImagePath,
        string volumeLabel,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (targetUsb.IsSystemOrBootDisk || targetUsb.DiskNumber <= 0)
        {
            throw new InvalidOperationException("Rifiutata scrittura sul disco interno di sistema macOS.");
        }

        string bsdDisk = $"disk{targetUsb.DiskNumber}";
        string rawDevice = $"/dev/r{bsdDisk}";

        logger?.Invoke($"Smontaggio di /dev/{bsdDisk} tramite diskutil...");
        await RunCommandCaptureAsync("/usr/sbin/diskutil", ["unmountDisk", "force", $"/dev/{bsdDisk}"], cancellationToken);

        using var openedImage = DiskImageReader.Open(sourceImagePath);
        using var rawHandle = File.OpenHandle(rawDevice, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await RawUsbImageWriter.WriteImageToPhysicalHandleAsync(
            openedImage,
            rawHandle,
            targetUsb.SizeBytes,
            volumeLabel,
            progress,
            logger,
            cancellationToken);

        await RunCommandCaptureAsync("/usr/sbin/diskutil", ["unmountDisk", $"/dev/{bsdDisk}"], cancellationToken);
    }

    public async Task WriteFat32RecoveryFolderAsync(
        UsbDiskInfo targetUsb,
        string baseSystemDmgPath,
        string? chunklistPath,
        IProgress<OperationProgress>? progress = null,
        Action<string>? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (targetUsb.IsSystemOrBootDisk || targetUsb.DiskNumber <= 0)
        {
            throw new InvalidOperationException("Rifiutata scrittura sul disco interno di sistema macOS.");
        }

        string bsdDisk = $"disk{targetUsb.DiskNumber}";
        logger?.Invoke($"Inizializzazione di /dev/{bsdDisk} in GPT + FAT32 (MACRECOVERY)...");
        await RunCommandCaptureAsync("/usr/sbin/diskutil", ["eraseDisk", "FAT32", "MACRECOVERY", "GPT", $"/dev/{bsdDisk}"], cancellationToken);

        string recoveryFolder = "/Volumes/MACRECOVERY/com.apple.recovery.boot";
        Directory.CreateDirectory(recoveryFolder);

        string dstDmg = Path.Combine(recoveryFolder, "BaseSystem.dmg");
        File.Copy(baseSystemDmgPath, dstDmg, overwrite: true);

        if (!string.IsNullOrWhiteSpace(chunklistPath) && File.Exists(chunklistPath))
        {
            File.Copy(chunklistPath, Path.Combine(recoveryFolder, "BaseSystem.chunklist"), overwrite: true);
        }

        progress?.Report(new OperationProgress("Completato", "Cartella com.apple.recovery.boot creata su /Volumes/MACRECOVERY.", 100));
    }

    private static async Task<string> RunCommandCaptureAsync(string fileName, string[] args, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Impossibile eseguire {fileName}.");
        string stdout = await proc.StandardOutput.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken);
        return stdout;
    }

    private static Dictionary<string, string> ParseSimplePlistDict(string plistXml)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(plistXml))
        {
            return dict;
        }

        var doc = XDocument.Parse(plistXml);
        var rootDict = doc.Root?.Element("dict");
        if (rootDict is null)
        {
            return dict;
        }

        var elements = rootDict.Elements().ToList();
        for (int i = 0; i < elements.Count - 1; i++)
        {
            if (elements[i].Name == "key")
            {
                string key = elements[i].Value;
                var valElem = elements[i + 1];
                dict[key] = valElem.Name.LocalName switch
                {
                    "true" => "true",
                    "false" => "false",
                    _ => valElem.Value
                };
                i++;
            }
        }
        return dict;
    }

    [GeneratedRegex(@"^disk(\d+)$")]
    private static partial Regex DiskNumberRegex();

    [DllImport("libc")]
    private static extern uint geteuid();
}
