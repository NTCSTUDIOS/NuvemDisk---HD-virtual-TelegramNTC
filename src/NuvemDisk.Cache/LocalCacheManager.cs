using System.Collections.Concurrent;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;

namespace NuvemDisk.Cache;

public sealed class LocalCacheManager : ICacheManager
{
    private static readonly TimeSpan TouchThrottleWindow = TimeSpan.FromSeconds(60);

    private readonly IMetadataRepository _repository;
    private readonly ISafeLogger _logger;
    private readonly SemaphoreSlim _evictionLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyLocks = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastTouchUtc = new();

    public string CacheDirectory { get; private set; }
    public long MaxCacheBytes { get; private set; }

    public event EventHandler? CacheChanged;

    public LocalCacheManager(
        IMetadataRepository repository,
        ISafeLogger logger,
        string? cacheDirectory = null,
        long maxCacheBytes = 10L * 1024 * 1024 * 1024)
    {
        _repository = repository;
        _logger = logger;
        CacheDirectory = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NuvemDisk", "Cache");
        MaxCacheBytes = Math.Max(256L * 1024 * 1024, maxCacheBytes);
        EnsureDirectories();
    }

    public void Configure(string cacheDirectory, long maxCacheBytes)
    {
        if (!string.IsNullOrWhiteSpace(cacheDirectory))
            CacheDirectory = cacheDirectory;
        MaxCacheBytes = Math.Max(256L * 1024 * 1024, maxCacheBytes);
        EnsureDirectories();
        CacheChanged?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(Path.Combine(CacheDirectory, "chunks"));
        Directory.CreateDirectory(Path.Combine(CacheDirectory, "staging"));
    }

    public static string BuildKey(long nodeId, int chunkIndex) => $"{nodeId}:{chunkIndex}";

    public string GetChunkCachePath(long nodeId, int chunkIndex) =>
        Path.Combine(CacheDirectory, "chunks", $"c_{nodeId}_{chunkIndex}.bin");

    public string GetStagingFilePath(long nodeId) =>
        Path.Combine(CacheDirectory, "staging", $"s_{nodeId}.tmp");

    public async Task<string?> GetCachedChunkPathAsync(long nodeId, int chunkIndex, CancellationToken ct = default)
    {
        var key = BuildKey(nodeId, chunkIndex);
        var keyLock = _keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(ct);
        try
        {
            var path = GetChunkCachePath(nodeId, chunkIndex);
            if (!File.Exists(path))
            {
                _lastTouchUtc.TryRemove(key, out _);
                return null;
            }

            var now = DateTime.UtcNow;
            if (!_lastTouchUtc.TryGetValue(key, out var lastTouch) || now - lastTouch >= TouchThrottleWindow)
            {
                var entry = await _repository.GetCacheEntryAsync(key, ct);
                if (entry != null)
                {
                    entry.LastAccessedUtc = now;
                    await _repository.UpsertCacheEntryAsync(entry, ct);
                }
                _lastTouchUtc[key] = now;
            }
            return path;
        }
        finally
        {
            keyLock.Release();
        }
    }

    public async Task<bool> TryGetChunkAsync(
        long nodeId,
        int chunkIndex,
        byte[] destination,
        int chunkOffset,
        int count,
        CancellationToken ct = default)
    {
        var path = await GetCachedChunkPathAsync(nodeId, chunkIndex, ct);
        if (path == null)
            return false;

        try
        {
            await using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: Math.Min(256 * 1024, Math.Max(4096, count)),
                useAsync: true);
            if (chunkOffset >= fs.Length)
                return true;

            fs.Seek(chunkOffset, SeekOrigin.Begin);
            int totalRead = 0;
            while (totalRead < count)
            {
                int r = await fs.ReadAsync(destination.AsMemory(totalRead, count - totalRead), ct);
                if (r <= 0) break;
                totalRead += r;
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("Cache", $"Erro lendo chunk em cache {nodeId}:{chunkIndex}: {ex.Message}");
            return false;
        }
    }

    public Task StoreChunkAsync(
        long nodeId,
        int chunkIndex,
        string sourceFilePath,
        bool pin = false,
        CancellationToken ct = default) =>
        StoreChunkInternalAsync(nodeId, chunkIndex, sourceFilePath, pin, moveSource: false, ct);

    public Task StoreChunkByMoveAsync(
        long nodeId,
        int chunkIndex,
        string sourceFilePath,
        bool pin = false,
        CancellationToken ct = default) =>
        StoreChunkInternalAsync(nodeId, chunkIndex, sourceFilePath, pin, moveSource: true, ct);

    private async Task StoreChunkInternalAsync(
        long nodeId,
        int chunkIndex,
        string sourceFilePath,
        bool pin,
        bool moveSource,
        CancellationToken ct)
    {
        EnsureDirectories();
        var key = BuildKey(nodeId, chunkIndex);
        var keyLock = _keyLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(ct);
        try
        {
            var destPath = GetChunkCachePath(nodeId, chunkIndex);
            var sameRoot = string.Equals(
                Path.GetPathRoot(Path.GetFullPath(sourceFilePath)),
                Path.GetPathRoot(Path.GetFullPath(destPath)),
                StringComparison.OrdinalIgnoreCase);

            if (moveSource && sameRoot)
            {
                File.Move(sourceFilePath, destPath, overwrite: true);
            }
            else
            {
                var tempPath = destPath + $".{Guid.NewGuid():N}.part";
                await using (var src = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024, true))
                await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, true))
                {
                    await src.CopyToAsync(dst, 256 * 1024, ct);
                }

                File.Move(tempPath, destPath, overwrite: true);
                if (moveSource)
                {
                    try { if (File.Exists(sourceFilePath)) File.Delete(sourceFilePath); } catch { }
                }
            }

            var fi = new FileInfo(destPath);
            var now = DateTime.UtcNow;

            await _repository.UpsertCacheEntryAsync(new CacheEntryInfo
            {
                CacheKey = key,
                NodeId = nodeId,
                ChunkIndex = chunkIndex,
                LocalPath = destPath,
                Size = fi.Length,
                LastAccessedUtc = now,
                CreatedUtc = now,
                IsPinned = pin
            }, ct);
            _lastTouchUtc[key] = now;
        }
        finally
        {
            keyLock.Release();
        }

        await EnforceLimitAsync(ct);
        CacheChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task PinNodeAsync(long nodeId, bool pin, CancellationToken ct = default)
    {
        var entries = await _repository.GetCacheEntriesOrderedByLruAsync(ct);
        foreach (var entry in entries.Where(e => e.NodeId == nodeId))
        {
            entry.IsPinned = pin;
            await _repository.UpsertCacheEntryAsync(entry, ct);
        }
    }

    public async Task InvalidateNodeAsync(long nodeId, CancellationToken ct = default)
    {
        var entries = await _repository.GetCacheEntriesOrderedByLruAsync(ct);
        foreach (var entry in entries.Where(e => e.NodeId == nodeId))
        {
            try
            {
                if (File.Exists(entry.LocalPath))
                    File.Delete(entry.LocalPath);
            }
            catch
            {
                // Ignore if locked briefly
            }
            await _repository.DeleteCacheEntryAsync(entry.CacheKey, ct);
            _lastTouchUtc.TryRemove(entry.CacheKey, out _);
        }

        var staging = GetStagingFilePath(nodeId);
        try { if (File.Exists(staging)) File.Delete(staging); } catch { }
        CacheChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task EnforceLimitAsync(CancellationToken ct = default)
    {
        await _evictionLock.WaitAsync(ct);
        try
        {
            long used = GetCacheUsedBytes();
            if (used <= MaxCacheBytes)
                return;

            var entries = await _repository.GetCacheEntriesOrderedByLruAsync(ct);
            foreach (var entry in entries)
            {
                if (used <= MaxCacheBytes)
                    break;

                if (entry.IsPinned)
                    continue;

                try
                {
                    if (File.Exists(entry.LocalPath))
                    {
                        var len = new FileInfo(entry.LocalPath).Length;
                        File.Delete(entry.LocalPath);
                        used -= len;
                    }
                    await _repository.DeleteCacheEntryAsync(entry.CacheKey, ct);
                }
                catch
                {
                    // Skip locked entry
                }
            }
        }
        finally
        {
            _evictionLock.Release();
        }
    }

    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        await _evictionLock.WaitAsync(ct);
        try
        {
            var chunksDir = Path.Combine(CacheDirectory, "chunks");
            if (Directory.Exists(chunksDir))
            {
                foreach (var file in Directory.EnumerateFiles(chunksDir))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            await _repository.ClearAllCacheEntriesAsync(ct);
            _lastTouchUtc.Clear();
        }
        finally
        {
            _evictionLock.Release();
        }
        CacheChanged?.Invoke(this, EventArgs.Empty);
    }

    public long GetCacheUsedBytes()
    {
        try
        {
            if (!Directory.Exists(CacheDirectory))
                return 0;

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(CacheDirectory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }
}
