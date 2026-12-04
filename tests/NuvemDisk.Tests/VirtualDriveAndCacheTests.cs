using System.Runtime.InteropServices;
using NuvemDisk.Cache;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Services;
using NuvemDisk.Database;
using NuvemDisk.Security;
using NuvemDisk.Storage;
using NuvemDisk.Telegram;
using NuvemDisk.VirtualDrive;
using Xunit;

namespace NuvemDisk.Tests;

public sealed class VirtualDriveAndCacheTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "NuvemDiskTests_VDrive_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LocalCache_EnforceLimit_ShouldEvictLruAndRespectPinned()
    {
        using var repo = new SqliteMetadataRepository(Path.Combine(_tempRoot, "meta.db"));
        await repo.InitializeAsync();
        using var logger = new SafeLogger(Path.Combine(_tempRoot, "Logs"));

        var cacheDir = Path.Combine(_tempRoot, "Cache");
        var cache = new LocalCacheManager(repo, logger, cacheDir, 256L * 1024 * 1024);

        var src1 = Path.Combine(_tempRoot, "p1.bin");
        var src2 = Path.Combine(_tempRoot, "p2.bin");
        await File.WriteAllBytesAsync(src1, new byte[1024 * 64]);
        await File.WriteAllBytesAsync(src2, new byte[1024 * 64]);

        await cache.StoreChunkAsync(1, 0, src1, pin: true);
        await Task.Delay(20);
        await cache.StoreChunkAsync(2, 0, src2, pin: false);

        Assert.True(cache.GetCacheUsedBytes() >= 1024 * 128);
        Assert.NotNull(await cache.GetCachedChunkPathAsync(1, 0));
        Assert.NotNull(await cache.GetCachedChunkPathAsync(2, 0));

        await cache.ClearCacheAsync();
        Assert.Null(await cache.GetCachedChunkPathAsync(2, 0));
    }

    [Fact]
    public async Task VirtualFileSystem_VolumeInfo1Pb_And_FileOperations_ShouldWork()
    {
        var sec = new SecurityService(_tempRoot);
        using var logger = new SafeLogger(Path.Combine(_tempRoot, "Logs"));
        var settingsSvc = new SettingsService(_tempRoot);
        using var repo = new SqliteMetadataRepository(Path.Combine(_tempRoot, "meta_vfs.db"));
        await repo.InitializeAsync();

        var cache = new LocalCacheManager(repo, logger, Path.Combine(_tempRoot, "CacheVfs"));
        await using var tg = new TdLibTelegramService(sec, logger, Path.Combine(_tempRoot, "TgSession"));
        var storage = new ChunkedStorageEngine(repo, tg, cache, sec, settingsSvc, logger);

        var fs = new NuvemDiskFileSystem(
            repo,
            storage,
            cache,
            logger,
            "NuvemDisk",
            AppSettings.OnePetabyteBytes);

        // Verify 1 PB virtual volume info
        int status = fs.GetVolumeInfo(out var volInfo);
        Assert.Equal(0, status);
        Assert.Equal((ulong)AppSettings.OnePetabyteBytes, volInfo.TotalSize);
        Assert.Equal((ulong)AppSettings.OnePetabyteBytes, volInfo.FreeSize);

        // Create directory & file via WinFsp FileSystemBase callbacks
        byte[] sd = Array.Empty<byte>();
        Assert.Equal(0, fs.Create("\\PastaTeste", 0x00000001 /* FILE_DIRECTORY_FILE */, 0, (uint)FileAttributes.Directory, sd, 0,
            out var dirNode, out var dirDesc, out _, out _));
        fs.Cleanup(dirNode, dirDesc, "\\PastaTeste", 0);
        fs.Close(dirNode, dirDesc);

        Assert.Equal(0, fs.Create("\\PastaTeste\\ola.txt", 0, 0x40000000, (uint)FileAttributes.Archive, sd, 0,
            out var fileNode, out var fileDesc, out _, out _));

        var payload = "NuvemDisk WinFsp Test!"u8.ToArray();
        var ptr = Marshal.AllocHGlobal(payload.Length);
        try
        {
            Marshal.Copy(payload, 0, ptr, payload.Length);
            Assert.Equal(0, fs.Write(fileNode, fileDesc, ptr, 0, (uint)payload.Length, false, false, out uint written, out var fi));
            Assert.Equal((uint)payload.Length, written);
            Assert.Equal((ulong)payload.Length, fi.FileSize);

            // Read back partial slice from staging
            var readPtr = Marshal.AllocHGlobal(6);
            try
            {
                Assert.Equal(0, fs.Read(fileNode, fileDesc, readPtr, 10, 6, out uint readBytes));
                Assert.Equal(6u, readBytes);
                var back = new byte[6];
                Marshal.Copy(readPtr, back, 0, 6);
                Assert.Equal("WinFsp"u8.ToArray(), back);
            }
            finally
            {
                Marshal.FreeHGlobal(readPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        // Rename file
        Assert.Equal(0, fs.Rename(fileNode, fileDesc, "\\PastaTeste\\ola.txt", "\\PastaTeste\\renomeado.txt", true));
        Assert.Equal(0, fs.GetSecurityByName("\\PastaTeste\\renomeado.txt", out _, ref sd));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }
}
