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
/// Implementazione nativa per macOS Intel (osx-x64) tramite diskutil, dispositivi raw /dev/rdiskN e fsync.
/// Allineata con tutti i fix del motore Windows:
/// - filtro slot SDXC/USB vuoti da 0 GB e immagini disco virtuali montate (.dmg);
/// - smontaggio forzato completo dell'albero volumi/contenitori APFS prima della scrittura;
/// - lettura capacità fisica esatta in byte da diskutil info;
/// - scrittura fisica diretta non bufferizzata allineata a 4096 byte (ESP FAT32 200 MiB + Apple_HFS/APFS) + fsync;
/// - copia asincrona con barra di avanzamento in tempo reale anche in modalità FAT32.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacOsUsbDiskService : IUsbDiskService
{
    private const long MinimumValidUsbBytes = 1_000_000_000L; // Ignora slot SD vuoti (0 GB) o supporti < 1 GB

    public string PlatformName => "macOS Intel (diskutil + /dev/rdisk Direct Engine)";

    public bool HasAdministrativePrivileges() => geteuid() == 0;

    public bool TryRestartElevated() => TryRestartElevated([]);

    public bool TryRestartElevated(IReadOnlyList<string> extraArgs)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            string escapedExe = EscapeForAppleScriptShell(exePath);
            string joinedArgs = extraArgs.Count > 0
                ? " " + string.Join(" ", extraArgs.Select(a => $"\\\"{EscapeForAppleScriptShell(a)}\\\""))
                : string.Empty;

            // Esegue osascript in modo sincrono finché l'utente conferma la password macOS;
            // se l'utente preme Annulla, osascript restituisce codice != 0 e l'app prosegue in modalità standard.
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/osascript",
                ArgumentList =
                {
                    "-e",
                    $"do shell script \"\\\"{escapedExe}\\\"{joinedArgs} >/dev/null 2>&1 &\" with administrator privileges"
                },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit();
            return proc.ExitCode == 0;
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
            cancellationToken.ThrowIfCancellationRequested();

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

            // Esclude dischi interni, sintetizzati APFS o immagini DMG virtuali montate su macOS
            bool isInternal = infoDict.TryGetValue("Internal", out string? intVal) && intVal == "true";
            bool isVirtual = infoDict.TryGetValue("VirtualOrPhysical", out string? vpVal) &&
                             vpVal.Equals("Virtual", StringComparison.OrdinalIgnoreCase);
            string busProtocol = infoDict.GetValueOrDefault("BusProtocol") ?? "USB";
            if (isInternal || isVirtual || busProtocol.Equals("Disk Image", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long totalSize = ParseExactSizeBytes(infoDict);
            if (totalSize < MinimumValidUsbBytes)
            {
                // Ignora lettori SDXC/USB vuoti (0 GB) o supporti troppo piccoli
                continue;
            }

            string mediaName = (infoDict.GetValueOrDefault("MediaName") ?? $"External USB ({bsdName})").Trim();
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

        return results.OrderBy(d => d.DiskNumber).ToList();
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
            throw new InvalidOperationException("Protezione attiva: rifiutata scrittura sul disco interno di sistema macOS.");
        }

        string bsdDisk = $"disk{targetUsb.DiskNumber}";
        string blockDevice = $"/dev/{bsdDisk}";
        string rawDevice = $"/dev/r{bsdDisk}";

        // Legge la capacità esatta in byte direttamente da diskutil info prima di scrivere la GPT
        string infoXml = await RunCommandCaptureAsync("/usr/sbin/diskutil", ["info", "-plist", bsdDisk], cancellationToken);
        var infoDict = ParseSimplePlistDict(infoXml);
        if (infoDict.TryGetValue("Internal", out string? intVal) && intVal == "true")
        {
            throw new InvalidOperationException($"Protezione attiva: {blockDevice} risulta un disco interno.");
        }

        long exactDiskBytes = ParseExactSizeBytes(infoDict);
        if (exactDiskBytes <= 0)
        {
            exactDiskBytes = targetUsb.SizeBytes;
        }

        logger?.Invoke($"Smontaggio completo di tutti i volumi su {blockDevice}...");
        await RunCommandCaptureAsync("/usr/sbin/diskutil", ["unmountDisk", "force", blockDevice], cancellationToken);

        using var openedImage = DiskImageReader.Open(sourceImagePath);
        using (var rawHandle = File.OpenHandle(rawDevice, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            logger?.Invoke($"Capacità fisica esatta rilevata su {rawDevice}: {exactDiskBytes:N0} byte ({exactDiskBytes / 512:N0} settori LBA).");

            await RawUsbImageWriter.WriteImageToPhysicalHandleAsync(
                openedImage,
                rawHandle,
                exactDiskBytes,
                volumeLabel,
                progress,
                logger,
                cancellationToken);

            // Forza il flush dei buffer kernel macOS sul dispositivo USB fisico prima della chiusura
            _ = fsync((int)rawHandle.DangerousGetHandle());
        }

        // Risincronizza e smonta i volumi in modo pulito così la chiavetta può essere estratta in sicurezza
        await RunCommandCaptureAsync("/usr/sbin/diskutil", ["unmountDisk", "force", blockDevice], cancellationToken);
        logger?.Invoke($"Scrittura completata e sincronizzata su {blockDevice}.");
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
            throw new InvalidOperationException("Protezione attiva: rifiutata scrittura sul disco interno di sistema macOS.");
        }

        string bsdDisk = $"disk{targetUsb.DiskNumber}";
        string blockDevice = $"/dev/{bsdDisk}";

        progress?.Report(new OperationProgress("Formattazione USB", $"Inizializzazione GPT + FAT32 su {blockDevice}...", 5));
        logger?.Invoke($"Inizializzazione di {blockDevice} in GPT + FAT32 (MACRECOVERY)...");
        await RunCommandCaptureAsync("/usr/sbin/diskutil", ["eraseDisk", "FAT32", "MACRECOVERY", "GPT", blockDevice], cancellationToken);

        string recoveryFolder = "/Volumes/MACRECOVERY/com.apple.recovery.boot";
        Directory.CreateDirectory(recoveryFolder);

        string dstDmg = Path.Combine(recoveryFolder, "BaseSystem.dmg");
        logger?.Invoke($"Copia di BaseSystem.dmg in {recoveryFolder}...");
        await CopyFileWithProgressAsync(baseSystemDmgPath, dstDmg, "Copia BaseSystem.dmg", progress, cancellationToken);

        if (!string.IsNullOrWhiteSpace(chunklistPath) && File.Exists(chunklistPath))
        {
            File.Copy(chunklistPath, Path.Combine(recoveryFolder, "BaseSystem.chunklist"), overwrite: true);
            logger?.Invoke("Copiato BaseSystem.chunklist.");
        }

        await RunCommandCaptureAsync("/usr/sbin/diskutil", ["unmountDisk", blockDevice], cancellationToken);
        progress?.Report(new OperationProgress("Completato", "Cartella com.apple.recovery.boot creata e sincronizzata.", 100));
    }

    private static long ParseExactSizeBytes(Dictionary<string, string> infoDict)
    {
        if (infoDict.TryGetValue("TotalSize", out string? ts) && long.TryParse(ts, out long total) && total > 0)
        {
            return total;
        }
        if (infoDict.TryGetValue("Size", out string? s) && long.TryParse(s, out long sz) && sz > 0)
        {
            return sz;
        }
        return 0;
    }

    private static string EscapeForAppleScriptShell(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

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

    [DllImport("libc")]
    private static extern int fsync(int fd);
}
