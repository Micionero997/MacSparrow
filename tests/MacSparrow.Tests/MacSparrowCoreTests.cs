using System.Buffers.Binary;
using System.Security.Cryptography;
using MacSparrow.Core.Catalog;
using MacSparrow.Core.Imaging;
using MacSparrow.Core.Models;
using MacSparrow.Core.Recovery;
using MacSparrow.Core.Services;
using Xunit;

namespace MacSparrow.Tests;

public class MacSparrowCoreTests
{
    private readonly CompatibilityService _compatibility = new();

    [Fact]
    public void AllIntelMacModels_HaveValidOsRangesAndIdentifiers()
    {
        Assert.NotEmpty(IntelMacDatabase.AllModels);

        foreach (var model in IntelMacDatabase.AllModels)
        {
            Assert.False(string.IsNullOrWhiteSpace(model.Id));
            Assert.False(string.IsNullOrWhiteSpace(model.DisplayName));
            Assert.NotEmpty(model.ModelIdentifiers);
            Assert.InRange(model.Year, 2006, 2020);
            Assert.True(model.MinimumOs <= model.MaximumOfficialOs,
                $"Range OS non valido per {model.DisplayName}: {model.MinimumOs} > {model.MaximumOfficialOs}");

            var compatible = _compatibility.GetCompatibleSystems(model);
            Assert.NotEmpty(compatible);
            Assert.Equal(model.MaximumOfficialOs, compatible[0].Release.Id);
            Assert.True(compatible[0].IsRecommendedLatest);
        }
    }

    [Fact]
    public void TahoeCompatibility_IncludesOnlySupported2019And2020IntelMacs()
    {
        var mbp16_2019 = _compatibility.SearchModels(searchQuery: "MacBookPro16,1").Single();
        var mbp13_4tb3 = _compatibility.SearchModels(searchQuery: "MacBookPro16,2").Single();
        var mbp13_2tb3 = _compatibility.SearchModels(searchQuery: "MacBookPro16,3").Single();
        var imac2020 = _compatibility.SearchModels(searchQuery: "iMac20,1").Single();
        var macPro2019 = _compatibility.SearchModels(searchQuery: "MacPro7,1").Single();
        var mba2020Intel = _compatibility.SearchModels(searchQuery: "MacBookAir9,1").Single();

        Assert.Equal(MacOsVersionId.Tahoe, mbp16_2019.MaximumOfficialOs);
        Assert.Equal(MacOsVersionId.Tahoe, mbp13_4tb3.MaximumOfficialOs);
        Assert.Equal(MacOsVersionId.Tahoe, imac2020.MaximumOfficialOs);
        Assert.Equal(MacOsVersionId.Tahoe, macPro2019.MaximumOfficialOs);

        // Il modello 13" 2020 a 2 porte TB3 e il MacBook Air 2020 Intel si fermano ufficialmente a Sequoia 15
        Assert.Equal(MacOsVersionId.Sequoia, mbp13_2tb3.MaximumOfficialOs);
        Assert.Equal(MacOsVersionId.Sequoia, mba2020Intel.MaximumOfficialOs);
    }

    [Fact]
    public void Mid2012MacBookPro_ShowsOnlyMountainLionThroughCatalina()
    {
        var mbp2012 = _compatibility.SearchModels(searchQuery: "MacBookPro9,2").Single();
        var systems = _compatibility.GetCompatibleSystems(mbp2012);

        Assert.Equal(MacOsVersionId.Catalina, systems.First().Release.Id);
        Assert.Equal(MacOsVersionId.MountainLion, systems.Last().Release.Id);
        Assert.DoesNotContain(systems, s => s.Release.Id == MacOsVersionId.BigSur);
        Assert.DoesNotContain(systems, s => s.Release.Id == MacOsVersionId.Lion);
    }

    [Fact]
    public void AppleRecoveryPayloadParser_PreservesFullHttpUrlsWithColons()
    {
        const string sample = """
            AU: http://oscdn.apple.com/content/downloads/12/34/BaseSystem.dmg
            AT: SECRET_ASSET_TOKEN_123
            CU: http://oscdn.apple.com/content/downloads/12/34/BaseSystem.chunklist
            CT: SECRET_CHUNK_TOKEN_456
            """;

        var parsed = AppleRecoveryClient.ParseKeyValuePayload(sample);

        Assert.Equal("http://oscdn.apple.com/content/downloads/12/34/BaseSystem.dmg", parsed["AU"]);
        Assert.Equal("SECRET_ASSET_TOKEN_123", parsed["AT"]);
        Assert.Equal("http://oscdn.apple.com/content/downloads/12/34/BaseSystem.chunklist", parsed["CU"]);
        Assert.Equal("SECRET_CHUNK_TOKEN_456", parsed["CT"]);
    }

    [Fact]
    public async Task ChunklistVerifier_ValidatesAuthenticChunksAndRejectsTamperedData()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MacSparrowTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            byte[] chunk1 = new byte[4096];
            byte[] chunk2 = new byte[2048];
            Random.Shared.NextBytes(chunk1);
            Random.Shared.NextBytes(chunk2);

            string dmgPath = Path.Combine(tempDir, "BaseSystem.dmg");
            string clPath = Path.Combine(tempDir, "BaseSystem.chunklist");

            await using (var dmgOut = File.Create(dmgPath))
            {
                await dmgOut.WriteAsync(chunk1);
                await dmgOut.WriteAsync(chunk2);
            }

            await using (var clOut = File.Create(clPath))
            {
                byte[] header = new byte[36];
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 0x4C4B4E43); // CNKL
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 36);
                header[8] = 1; // fileVersion
                header[9] = 1; // chunkMethod
                header[10] = 2; // sigMethod
                BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(12, 8), 2UL); // 2 chunks
                BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(20, 8), 36UL); // chunkOffset
                BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(28, 8), 36UL + 72UL);
                await clOut.WriteAsync(header);

                byte[] entry = new byte[36];
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0, 4), (uint)chunk1.Length);
                SHA256.HashData(chunk1).CopyTo(entry.AsSpan(4, 32));
                await clOut.WriteAsync(entry);

                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0, 4), (uint)chunk2.Length);
                SHA256.HashData(chunk2).CopyTo(entry.AsSpan(4, 32));
                await clOut.WriteAsync(entry);
            }

            Assert.True(await ChunklistVerifier.VerifyFileAsync(dmgPath, clPath));

            // Altera un singolo byte nel DMG e verifica che il controllo SHA-256 fallisca
            byte[] corrupted = await File.ReadAllBytesAsync(dmgPath);
            corrupted[500] ^= 0xFF;
            await File.WriteAllBytesAsync(dmgPath, corrupted);

            Assert.False(await ChunklistVerifier.VerifyFileAsync(dmgPath, clPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RawUsbImageWriter_WrapsBareHfsPlusVolumeInValidAppleGptLayout()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MacSparrowGpt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // Crea un volume HFS+ sintetico da 64 KiB (magic "H+" = 0x482B a offset 1024)
            byte[] fakeHfsVolume = new byte[64 * 1024];
            fakeHfsVolume[1024] = 0x48; // 'H'
            fakeHfsVolume[1025] = 0x2B; // '+'

            string imgPath = Path.Combine(tempDir, "BaseSystem_raw_hfs.dmg");
            await File.WriteAllBytesAsync(imgPath, fakeHfsVolume);

            using var opened = DiskImageReader.Open(imgPath);
            Assert.False(opened.IsCompressedUdifDmg);
            Assert.Equal(DetectedImagePayloadLayout.RawHfsPlusVolume, opened.Layout);

            // Simula una chiavetta USB fisica da 8 MiB
            const int virtualUsbSize = 8 * 1024 * 1024;
            byte[] usbBacking = new byte[virtualUsbSize];
            using var usbStream = new MemoryStream(usbBacking, writable: true);

            await RawUsbImageWriter.WriteImageToPhysicalStreamAsync(
                opened,
                usbStream,
                virtualUsbSize,
                "macOS Base System");

            // 1. Protective MBR a LBA 0
            Assert.Equal(0xEE, usbBacking[446 + 4]);
            Assert.Equal(0x55, usbBacking[510]);
            Assert.Equal(0xAA, usbBacking[511]);

            // 2. Primary GPT Header ("EFI PART") a LBA 1 (offset 512)
            Assert.Equal(0x5452415020494645UL, BinaryPrimitives.ReadUInt64LittleEndian(usbBacking.AsSpan(512, 8)));

            // 3. Prima voce di partizione a LBA 2 (offset 1024): Type GUID = Apple HFS+ e FirstLBA = 2048
            var typeGuid = new Guid(usbBacking.AsSpan(1024, 16));
            Assert.Equal(GptDiskBuilder.AppleHfsPlusTypeGuid, typeGuid);
            ulong firstLba = BinaryPrimitives.ReadUInt64LittleEndian(usbBacking.AsSpan(1024 + 32, 8));
            Assert.Equal(2048UL, firstLba);

            // 4. Il volume HFS+ ("H+") si trova esattamente a LBA 2048 + 1024 byte
            int payloadHfsMagicOffset = (2048 * 512) + 1024;
            Assert.Equal(0x48, usbBacking[payloadHfsMagicOffset]);
            Assert.Equal(0x2B, usbBacking[payloadHfsMagicOffset + 1]);

            // 5. Backup GPT Header nell'ultimo settore fisico del disco USB
            int lastSectorOffset = virtualUsbSize - 512;
            Assert.Equal(0x5452415020494645UL, BinaryPrimitives.ReadUInt64LittleEndian(usbBacking.AsSpan(lastSectorOffset, 8)));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SinglePartitionAppleGptDmg_IsConvertedToStandardDualPartitionEspPlusHfsWithStrict4KAlignment()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MacSparrowDualGpt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // Simula la struttura reale di BaseSystem.dmg di Apple Recovery:
            // un disco GPT da 2 MiB con una sola partizione Apple_HFS (senza EFI System Partition)
            const int sourceDiskBytes = 2 * 1024 * 1024;
            const int hfsPayloadBytes = 64 * 1024;
            byte[] sourceGptDisk = new byte[sourceDiskBytes];

            var (srcPrimary, srcSecondary) = GptDiskBuilder.CreateSingleApplePartitionGpt(
                sourceDiskBytes,
                hfsPayloadBytes,
                GptDiskBuilder.AppleHfsPlusTypeGuid,
                "disk image");

            srcPrimary.CopyTo(sourceGptDisk.AsSpan(0));
            // Inserisce magic HFS+ "H+" (0x482B) dentro la partizione sorgente (FirstLBA = 2048)
            int srcHfsOffset = (2048 * 512) + 1024;
            sourceGptDisk[srcHfsOffset] = 0x48;
            sourceGptDisk[srcHfsOffset + 1] = 0x2B;
            srcSecondary.CopyTo(sourceGptDisk.AsSpan(sourceDiskBytes - srcSecondary.Length));

            string srcPath = Path.Combine(tempDir, "Simulated_Apple_BaseSystem.dmg");
            await File.WriteAllBytesAsync(srcPath, sourceGptDisk);

            // Simula una chiavetta USB da 260 MiB (>= 201 MiB + payload, così attiva la ESP FAT32 da 200 MiB)
            string virtualUsbPath = Path.Combine(tempDir, "VirtualUsb300M.raw");
            const long usbBytes = 260L * 1024L * 1024L;
            using (var initFs = new FileStream(virtualUsbPath, FileMode.Create, FileAccess.ReadWrite))
            {
                initFs.SetLength(usbBytes);
            }

            using (var opened = DiskImageReader.Open(srcPath))
            using (var usbHandle = File.OpenHandle(virtualUsbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(DetectedImagePayloadLayout.CompleteGptDisk, opened.Layout);
                await RawUsbImageWriter.WriteImageToPhysicalHandleAsync(
                    opened,
                    usbHandle,
                    usbBytes,
                    "macOS Base System");
            }

            await using var verifyFs = File.OpenRead(virtualUsbPath);
            byte[] first34 = new byte[34 * 512];
            await verifyFs.ReadExactlyAsync(first34);

            var partitions = GptDiskBuilder.ParseGptPartitions(first34);
            Assert.Equal(2, partitions.Count);

            // Partizione 0: EFI System Partition (200 MiB FAT32 a LBA 2048..411647)
            Assert.Equal(GptDiskBuilder.EfiSystemPartitionTypeGuid, partitions[0].TypeGuid);
            Assert.Equal(2048UL, partitions[0].FirstLba);
            Assert.Equal(411647UL, partitions[0].LastLba);

            // Verifica Boot Sector FAT32 valido a LBA 2048
            verifyFs.Position = 2048L * 512L;
            byte[] espBootSector = new byte[512];
            await verifyFs.ReadExactlyAsync(espBootSector);
            Assert.Equal("FAT32   ", System.Text.Encoding.ASCII.GetString(espBootSector, 82, 8));
            Assert.Equal(0x55, espBootSector[510]);
            Assert.Equal(0xAA, espBootSector[511]);

            // Partizione 1: Apple_HFS a LBA 411648 con magic HFS+ "H+" preservato
            Assert.Equal(GptDiskBuilder.AppleHfsPlusTypeGuid, partitions[1].TypeGuid);
            Assert.Equal(411648UL, partitions[1].FirstLba);

            verifyFs.Position = (411648L * 512L) + 1024L;
            byte[] hfsMagic = new byte[2];
            await verifyFs.ReadExactlyAsync(hfsMagic);
            Assert.Equal(0x48, hfsMagic[0]);
            Assert.Equal(0x2B, hfsMagic[1]);

            // Verifica Backup GPT Header valido nell'ultimo settore assoluto (usbBytes - 512)
            verifyFs.Position = usbBytes - 512L;
            byte[] lastSector = new byte[512];
            await verifyFs.ReadExactlyAsync(lastSector);
            Assert.Equal(0x5452415020494645UL, BinaryPrimitives.ReadUInt64LittleEndian(lastSector.AsSpan(0, 8)));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
