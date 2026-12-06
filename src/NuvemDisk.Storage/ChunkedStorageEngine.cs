using System.Collections.Concurrent;
using System.Diagnostics;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Services;
using NuvemDisk.Core.Utilities;

namespace NuvemDisk.Storage;

public sealed class ChunkedStorageEngine : IStorageEngine
{
    private readonly IMetadataRepository _repository;
    private readonly ITelegramClientService _telegram;
    private readonly ICacheManager _cache;
    private readonly ISecurityService _security;
    private readonly SettingsService _settings;
    private readonly ISafeLogger _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _chunkFetchLocks = new();
    private readonly ConcurrentDictionary<string, (long Size, long LastWriteTicks)> _verifiedCacheChunks = new();
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);

    public event EventHandler<TransferItem>? TransferUpdated;
    public event EventHandler? StorageChanged;

    public ChunkedStorageEngine(
        IMetadataRepository repository,
        ITelegramClientService telegram,
        ICacheManager cache,
        ISecurityService security,
        SettingsService settings,
        ISafeLogger logger)
    {
        _repository = repository;
        _telegram = telegram;
        _cache = cache;
        _security = security;
        _settings = settings;
        _logger = logger;
    }

    public async Task<VirtualNode> UploadFileAsync(
        long parentId,
        string fileName,
        string localFilePath,
        TransferItem? existingTransfer = null,
        CancellationToken ct = default)
    {
        var fi = new FileInfo(localFilePath);
        if (!fi.Exists)
            throw new FileNotFoundException("Arquivo local não encontrado.", localFilePath);

        var parentNode = await _repository.GetByIdAsync(parentId, ct)
            ?? await _repository.EnsureRootAsync(ct);
        var targetPath = PathHelper.CombineVirtualPath(parentNode.FullPath, fileName);

        var existingNode = await _repository.ResolvePathAsync(targetPath, ct);
        VirtualNode node;
        if (existingNode != null && !existingNode.IsDirectory)
        {
            node = existingNode;
            node.Size = fi.Length;
            node.ModifiedUtc = DateTime.UtcNow;
            node.SyncState = NodeSyncState.Uploading;
            node.Version++;
            await _repository.UpdateNodeAsync(node, ct);
        }
        else
        {
            node = await _repository.CreateNodeAsync(new VirtualNode
            {
                ParentId = parentNode.Id,
                Name = fileName,
                IsDirectory = false,
                Size = fi.Length,
                Attributes = (uint)FileAttributes.Archive,
                CreatedUtc = fi.CreationTimeUtc,
                ModifiedUtc = fi.LastWriteTimeUtc,
                AccessedUtc = DateTime.UtcNow,
                SyncState = NodeSyncState.Uploading
            }, ct);
        }

        await UploadFromFileCoreAsync(node, localFilePath, existingTransfer, ct);
        return node;
    }

    public async Task<VirtualNode> CommitVirtualFileAsync(
        VirtualNode node,
        string localStagingPath,
        CancellationToken ct = default)
    {
        var fi = new FileInfo(localStagingPath);
        if (!fi.Exists)
            throw new FileNotFoundException("Arquivo temporário de escrita não encontrado.", localStagingPath);

        node.Size = fi.Length;
        node.ModifiedUtc = DateTime.UtcNow;
        node.SyncState = NodeSyncState.Uploading;
        node.Version++;
        await _repository.UpdateNodeAsync(node, ct);

        var transfer = new TransferItem
        {
            NodeId = node.Id,
            Direction = TransferDirection.Upload,
            FileName = node.Name,
            RemotePath = node.FullPath,
            LocalSourcePath = localStagingPath,
            TotalBytes = fi.Length,
            Status = TransferStatus.Running
        };
        TransferUpdated?.Invoke(this, transfer);

        try
        {
            await UploadFromFileCoreAsync(node, localStagingPath, transfer, ct);
            transfer.Status = TransferStatus.Completed;
            transfer.TransferredBytes = transfer.TotalBytes;
            transfer.BytesPerSecond = 0;
            transfer.EstimatedRemaining = TimeSpan.Zero;
            TransferUpdated?.Invoke(this, transfer);
            await _repository.UpsertTransferAsync(transfer, ct);
            return node;
        }
        catch (Exception ex)
        {
            transfer.Status = TransferStatus.Failed;
            transfer.ErrorMessage = ex.Message;
            transfer.BytesPerSecond = 0;
            TransferUpdated?.Invoke(this, transfer);
            await _repository.UpsertTransferAsync(transfer, ct);
            throw;
        }
    }

    private async Task UploadFromFileCoreAsync(
        VirtualNode node,
        string localFilePath,
        TransferItem? transfer,
        CancellationToken ct)
    {
        var fileInfo = new FileInfo(localFilePath);
        long totalSize = fileInfo.Length;

        if (totalSize == 0)
        {
            node.Sha256 = _security.ComputeSha256(Array.Empty<byte>(), 0, 0);
            node.SyncState = NodeSyncState.Synced;
            await _repository.SaveChunksAsync(node.Id, Array.Empty<FileChunkInfo>(), ct);
            await _repository.UpdateNodeAsync(node, ct);
            StorageChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var currentSettings = _settings.Current;
        long chunkSize = Math.Clamp(currentSettings.ChunkSizeBytes, 1024L * 1024, AppSettings.MaxSingleTelegramPartBytes);
        long chatId = await _telegram.EnsurePrivateStorageChannelAsync(
            currentSettings.StorageChannelTitle ?? "NuvemDisk Storage",
            currentSettings.StorageChannelId,
            ct);

        if (currentSettings.StorageChannelId != chatId)
        {
            currentSettings.StorageChannelId = chatId;
            _settings.Save(currentSettings);
        }

        node.TelegramChatId = chatId;
        var fullHash = await _security.ComputeFileSha256Async(localFilePath, ct);

        int totalChunks = (int)((totalSize + chunkSize - 1) / chunkSize);
        var existingChunks = (await _repository.GetChunksAsync(node.Id, ct))
            .ToDictionary(c => c.ChunkIndex);

        var chunks = new List<FileChunkInfo>(totalChunks);
        var tempChunkFiles = new List<string>();
        var sw = Stopwatch.StartNew();
        long completedBefore = 0;

        try
        {
            await using var src = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, true);

            for (int i = 0; i < totalChunks; i++)
            {
                ct.ThrowIfCancellationRequested();
                long offset = i * chunkSize;
                long len = Math.Min(chunkSize, totalSize - offset);

                var chunk = new FileChunkInfo
                {
                    NodeId = node.Id,
                    ChunkIndex = i,
                    Offset = offset,
                    Size = len,
                    TelegramChatId = chatId,
                    Status = ChunkStatus.Pending
                };

                // Prepare temp chunk file and hash
                var tempChunkPath = Path.Combine(_cache.CacheDirectory, "staging", $"up_{node.Id}_{i}_{Guid.NewGuid():N}.part");
                Directory.CreateDirectory(Path.GetDirectoryName(tempChunkPath)!);
                tempChunkFiles.Add(tempChunkPath);

                src.Seek(offset, SeekOrigin.Begin);
                await CopyExactToTempAndHashAsync(src, tempChunkPath, len, chunk, ct);

                // Resume optimization: if chunk already uploaded with same sha256, reuse it
                if (existingChunks.TryGetValue(i, out var prev) &&
                    prev.Status == ChunkStatus.Uploaded &&
                    prev.TelegramMessageId != 0 &&
                    string.Equals(prev.Sha256, chunk.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    chunk.TelegramMessageId = prev.TelegramMessageId;
                    chunk.TelegramFileId = prev.TelegramFileId;
                    chunk.TelegramRemoteId = prev.TelegramRemoteId;
                    chunk.Status = ChunkStatus.Uploaded;
                    completedBefore += len;
                    chunks.Add(chunk);
                    continue;
                }

                chunks.Add(chunk);
            }

            await _repository.SaveChunksAsync(node.Id, chunks, ct);

            if (transfer != null)
            {
                transfer.TotalChunks = totalChunks;
                transfer.CompletedChunks = chunks.Count(c => c.Status == ChunkStatus.Uploaded);
                transfer.TransferredBytes = completedBefore;
                TransferUpdated?.Invoke(this, transfer);
            }

            long uploadedBytesBase = completedBefore;
            int chunkIdx = 0;
            foreach (var chunk in chunks)
            {
                var tempPath = tempChunkFiles[chunkIdx++];
                if (chunk.Status == ChunkStatus.Uploaded)
                    continue;

                ct.ThrowIfCancellationRequested();
                chunk.Status = ChunkStatus.Uploading;
                await _repository.UpdateChunkAsync(chunk, ct);

                var partName = totalChunks == 1
                    ? node.Name
                    : $"{node.Name}.part{chunk.ChunkIndex + 1:D4}of{totalChunks:D4}";
                var caption = $"#NUVEMDISK_CHUNK node={node.Id} part={chunk.ChunkIndex + 1}/{totalChunks} sha256={chunk.Sha256[..12]}";

                var progress = new Progress<(long BytesTransferred, long TotalBytes)>(p =>
                {
                    if (transfer == null) return;
                    long totalDone = uploadedBytesBase + Math.Min(chunk.Size, p.BytesTransferred);
                    double elapsedSec = Math.Max(0.25, sw.Elapsed.TotalSeconds);
                    double bps = (totalDone - completedBefore) / elapsedSec;
                    transfer.TransferredBytes = totalDone;
                    transfer.BytesPerSecond = bps;
                    transfer.EstimatedRemaining = bps > 1024
                        ? TimeSpan.FromSeconds((totalSize - totalDone) / bps)
                        : null;
                    transfer.UpdatedUtc = DateTime.UtcNow;
                    TransferUpdated?.Invoke(this, transfer);
                });

                try
                {
                    var uploadRes = await _telegram.UploadChunkAsync(chatId, tempPath, partName, caption, progress, ct);
                    chunk.TelegramChatId = uploadRes.ChatId;
                    chunk.TelegramMessageId = uploadRes.MessageId;
                    chunk.TelegramFileId = uploadRes.FileId;
                    chunk.TelegramRemoteId = uploadRes.RemoteId;
                    chunk.Status = ChunkStatus.Uploaded;
                    await _repository.UpdateChunkAsync(chunk, ct);

                    // Populate local cache immediately with uploaded chunk if space permits
                    await _cache.StoreChunkByMoveAsync(node.Id, chunk.ChunkIndex, tempPath, pin: false, ct);
                    RecordVerifiedChunk(node.Id, chunk, _cache.GetChunkCachePath(node.Id, chunk.ChunkIndex));

                    uploadedBytesBase += chunk.Size;
                    if (transfer != null)
                    {
                        transfer.CompletedChunks++;
                        transfer.TransferredBytes = uploadedBytesBase;
                        TransferUpdated?.Invoke(this, transfer);
                    }
                }
                catch
                {
                    chunk.Status = ChunkStatus.Failed;
                    chunk.RetryCount++;
                    await _repository.UpdateChunkAsync(chunk, ct);
                    throw;
                }
            }

            node.Sha256 = fullHash;
            node.SyncState = NodeSyncState.Synced;
            node.Chunks = chunks;
            await _repository.UpdateNodeAsync(node, ct);
            StorageChanged?.Invoke(this, EventArgs.Empty);

            _logger.Info("Storage", $"Arquivo '{node.FullPath}' enviado ({totalChunks} parte(s), {ByteFormatter.FormatBytes(totalSize)}).");
            _ = Task.Run(() => SyncMetadataSnapshotToTelegramAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            node.SyncState = NodeSyncState.Error;
            await _repository.UpdateNodeAsync(node, CancellationToken.None);
            _logger.Error("Storage", $"Erro ao enviar '{node.FullPath}'", ex);
            throw;
        }
        finally
        {
            foreach (var f in tempChunkFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
    }

    public async Task<int> ReadFileRangeAsync(
        VirtualNode node,
        long offset,
        byte[] buffer,
        int bufferOffset,
        int count,
        CancellationToken ct = default)
    {
        if (offset >= node.Size || count <= 0)
            return 0;

        int maxToRead = (int)Math.Min(count, node.Size - offset);
        var chunks = node.Chunks.Count > 0
            ? node.Chunks
            : (await _repository.GetChunksAsync(node.Id, ct)).ToList();

        if (chunks.Count == 0)
            return 0;

        int totalCopied = 0;
        long currentOffset = offset;

        while (totalCopied < maxToRead)
        {
            ct.ThrowIfCancellationRequested();

            var chunk = chunks.FirstOrDefault(c => currentOffset >= c.Offset && currentOffset < c.Offset + c.Size);
            if (chunk == null)
                break;

            int offsetInChunk = (int)(currentOffset - chunk.Offset);
            int toCopyFromChunk = (int)Math.Min(maxToRead - totalCopied, chunk.Size - offsetInChunk);

            var chunkPath = await EnsureChunkCachedAsync(node, chunk, null, ct);

            await using var fs = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, true);
            fs.Seek(offsetInChunk, SeekOrigin.Begin);
            int copied = 0;
            while (copied < toCopyFromChunk)
            {
                int r = await fs.ReadAsync(buffer.AsMemory(bufferOffset + totalCopied + copied, toCopyFromChunk - copied), ct);
                if (r <= 0) break;
                copied += r;
            }

            if (copied == 0) break;
            totalCopied += copied;
            currentOffset += copied;
        }

        return totalCopied;
    }

    public async Task DownloadFileAsync(
        VirtualNode node,
        string destinationPath,
        TransferItem? existingTransfer = null,
        CancellationToken ct = default)
    {
        var chunks = (await _repository.GetChunksAsync(node.Id, ct))
            .OrderBy(c => c.ChunkIndex)
            .ToList();

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (node.Size == 0 || chunks.Count == 0)
        {
            await File.WriteAllBytesAsync(destinationPath, Array.Empty<byte>(), ct);
            return;
        }

        var tempOut = destinationPath + $".{Guid.NewGuid():N}.downloading";
        var sw = Stopwatch.StartNew();
        long totalDownloaded = 0;

        try
        {
            await using (var dst = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                if (existingTransfer != null)
                {
                    existingTransfer.TotalChunks = chunks.Count;
                    existingTransfer.CompletedChunks = 0;
                }

                if (chunks.Count > 1)
                {
                    var chunkProgress = new long[chunks.Count];
                    using var dlSemaphore = new SemaphoreSlim(3, 3);
                    var dlTasks = chunks.Select(async (chunk, idx) =>
                    {
                        await dlSemaphore.WaitAsync(ct);
                        try
                        {
                            var progress = new Progress<(long BytesTransferred, long TotalBytes)>(p =>
                            {
                                if (existingTransfer == null) return;
                                Interlocked.Exchange(ref chunkProgress[idx], Math.Min(chunk.Size, p.BytesTransferred));
                                long current = 0;
                                for (int k = 0; k < chunkProgress.Length; k++)
                                    current += Interlocked.Read(ref chunkProgress[k]);
                                double elapsed = Math.Max(0.25, sw.Elapsed.TotalSeconds);
                                double bps = current / elapsed;
                                existingTransfer.TransferredBytes = current;
                                existingTransfer.BytesPerSecond = bps;
                                existingTransfer.EstimatedRemaining = bps > 1024
                                    ? TimeSpan.FromSeconds((node.Size - current) / bps)
                                    : null;
                                existingTransfer.UpdatedUtc = DateTime.UtcNow;
                                TransferUpdated?.Invoke(this, existingTransfer);
                            });

                            var path = await EnsureChunkCachedAsync(node, chunk, progress, ct);
                            Interlocked.Exchange(ref chunkProgress[idx], chunk.Size);
                            return path;
                        }
                        finally
                        {
                            dlSemaphore.Release();
                        }
                    }).ToArray();

                    var chunkPaths = await Task.WhenAll(dlTasks);
                    for (int i = 0; i < chunks.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        await using var src = new FileStream(chunkPaths[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, true);
                        await src.CopyToAsync(dst, 1024 * 1024, ct);

                        totalDownloaded += chunks[i].Size;
                        if (existingTransfer != null)
                        {
                            existingTransfer.CompletedChunks++;
                            existingTransfer.TransferredBytes = totalDownloaded;
                            TransferUpdated?.Invoke(this, existingTransfer);
                        }
                    }
                }
                else
                {
                    foreach (var chunk in chunks)
                    {
                        ct.ThrowIfCancellationRequested();
                        long baseBytes = totalDownloaded;

                        var progress = new Progress<(long BytesTransferred, long TotalBytes)>(p =>
                        {
                            if (existingTransfer == null) return;
                            long current = baseBytes + Math.Min(chunk.Size, p.BytesTransferred);
                            double elapsed = Math.Max(0.25, sw.Elapsed.TotalSeconds);
                            double bps = current / elapsed;
                            existingTransfer.TransferredBytes = current;
                            existingTransfer.BytesPerSecond = bps;
                            existingTransfer.EstimatedRemaining = bps > 1024
                                ? TimeSpan.FromSeconds((node.Size - current) / bps)
                                : null;
                            existingTransfer.UpdatedUtc = DateTime.UtcNow;
                            TransferUpdated?.Invoke(this, existingTransfer);
                        });

                        var chunkPath = await EnsureChunkCachedAsync(node, chunk, progress, ct);
                        await using var src = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, true);
                        await src.CopyToAsync(dst, 1024 * 1024, ct);

                        totalDownloaded += chunk.Size;
                        if (existingTransfer != null)
                        {
                            existingTransfer.CompletedChunks++;
                            existingTransfer.TransferredBytes = totalDownloaded;
                            TransferUpdated?.Invoke(this, existingTransfer);
                        }
                    }
                }
            }

            // Full file SHA-256 integrity verification
            if (!string.IsNullOrEmpty(node.Sha256))
            {
                var actualSha = await _security.ComputeFileSha256Async(tempOut, ct);
                if (!string.Equals(actualSha, node.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Falha na verificação de integridade SHA-256 do arquivo '{node.Name}'.");
            }

            File.Move(tempOut, destinationPath, overwrite: true);
            _logger.Info("Storage", $"Arquivo '{node.FullPath}' reconstruído e verificado com sucesso.");
        }
        finally
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
        }
    }

    private async Task<string> EnsureChunkCachedAsync(
        VirtualNode node,
        FileChunkInfo chunk,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress,
        CancellationToken ct)
    {
        var key = $"{node.Id}:{chunk.ChunkIndex}";
        var chunkLock = _chunkFetchLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await chunkLock.WaitAsync(ct);
        try
        {
            var cachedPath = await _cache.GetCachedChunkPathAsync(node.Id, chunk.ChunkIndex, ct);
            if (cachedPath != null)
            {
                var fi = new FileInfo(cachedPath);
                if (fi.Exists && (chunk.Size <= 0 || fi.Length == chunk.Size))
                {
                    var verifyKey = BuildVerifyKey(node.Id, chunk);
                    if (_verifiedCacheChunks.TryGetValue(verifyKey, out var stamp) &&
                        stamp.Size == fi.Length &&
                        stamp.LastWriteTicks == fi.LastWriteTimeUtc.Ticks)
                    {
                        return cachedPath;
                    }

                    var sha = await _security.ComputeFileSha256Async(cachedPath, ct);
                    if (string.IsNullOrEmpty(chunk.Sha256) ||
                        string.Equals(sha, chunk.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        _verifiedCacheChunks[verifyKey] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
                        return cachedPath;
                    }

                    _verifiedCacheChunks.TryRemove(verifyKey, out _);
                }

                _logger.Warn("Storage", $"Chunk em cache corrompido para '{node.Name}' parte {chunk.ChunkIndex}; baixando novamente.");
            }

            if (chunk.Status != ChunkStatus.Uploaded || chunk.TelegramMessageId == 0)
                throw new IOException($"Fragmento {chunk.ChunkIndex} de '{node.Name}' está ausente no Telegram.");

            var tempPath = Path.Combine(_cache.CacheDirectory, "staging", $"dl_{node.Id}_{chunk.ChunkIndex}_{Guid.NewGuid():N}.part");
            Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);

            try
            {
                await _telegram.DownloadFileAsync(
                    chunk.TelegramFileId,
                    chunk.TelegramRemoteId,
                    chunk.TelegramChatId,
                    chunk.TelegramMessageId,
                    tempPath,
                    offset: 0,
                    limit: 0,
                    progress: progress,
                    ct: ct);

                var downloadedSha = await _security.ComputeFileSha256Async(tempPath, ct);
                if (!string.IsNullOrEmpty(chunk.Sha256) &&
                    !string.Equals(downloadedSha, chunk.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"Hash SHA-256 inválido no fragmento {chunk.ChunkIndex} de '{node.Name}'.");
                }

                await _cache.StoreChunkByMoveAsync(node.Id, chunk.ChunkIndex, tempPath, pin: false, ct);
                var storedPath = _cache.GetChunkCachePath(node.Id, chunk.ChunkIndex);
                RecordVerifiedChunk(node.Id, chunk, storedPath);
                return storedPath;
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        finally
        {
            chunkLock.Release();
        }
    }

    public async Task<bool> VerifyFileIntegrityAsync(long nodeId, CancellationToken ct = default)
    {
        var node = await _repository.GetByIdAsync(nodeId, ct);
        if (node == null || node.IsDirectory) return false;
        if (node.Size == 0) return true;

        var chunks = await _repository.GetChunksAsync(nodeId, ct);
        if (chunks.Count == 0) return false;

        long covered = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            if (c.ChunkIndex != i || c.Offset != covered || c.Status != ChunkStatus.Uploaded || c.TelegramMessageId == 0)
                return false;
            covered += c.Size;
        }
        return covered == node.Size;
    }

    public async Task<bool> RepairMissingChunksAsync(long nodeId, CancellationToken ct = default)
    {
        var node = await _repository.GetByIdAsync(nodeId, ct);
        if (node == null || node.IsDirectory) return false;

        var chunks = await _repository.GetChunksAsync(nodeId, ct);
        var stagingPath = _cache.GetStagingFilePath(nodeId);
        bool repaired = false;

        foreach (var chunk in chunks.Where(c => c.Status != ChunkStatus.Uploaded || c.TelegramMessageId == 0))
        {
            var cached = await _cache.GetCachedChunkPathAsync(nodeId, chunk.ChunkIndex, ct);
            string? sourcePart = cached;
            string? tempPart = null;

            if (sourcePart == null && File.Exists(stagingPath))
            {
                tempPart = Path.Combine(_cache.CacheDirectory, "staging", $"rep_{nodeId}_{chunk.ChunkIndex}.part");
                await using var fs = new FileStream(stagingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024, true);
                if (fs.Length >= chunk.Offset + chunk.Size)
                {
                    fs.Seek(chunk.Offset, SeekOrigin.Begin);
                    await CopyExactToTempAndHashAsync(fs, tempPart, chunk.Size, chunk, ct);
                    sourcePart = tempPart;
                }
            }

            if (sourcePart == null)
                return false;

            try
            {
                var chatId = node.TelegramChatId != 0
                    ? node.TelegramChatId
                    : await _telegram.EnsurePrivateStorageChannelAsync(
                        _settings.Current.StorageChannelTitle ?? "NuvemDisk Storage",
                        _settings.Current.StorageChannelId,
                        ct);

                var res = await _telegram.UploadChunkAsync(
                    chatId,
                    sourcePart,
                    $"{node.Name}.part{chunk.ChunkIndex + 1:D4}",
                    $"#NUVEMDISK_REPAIR node={node.Id} part={chunk.ChunkIndex + 1}",
                    null,
                    ct);

                chunk.TelegramChatId = res.ChatId;
                chunk.TelegramMessageId = res.MessageId;
                chunk.TelegramFileId = res.FileId;
                chunk.TelegramRemoteId = res.RemoteId;
                chunk.Status = ChunkStatus.Uploaded;
                await _repository.UpdateChunkAsync(chunk, ct);
                repaired = true;
            }
            finally
            {
                if (tempPart != null)
                    try { if (File.Exists(tempPart)) File.Delete(tempPart); } catch { }
            }
        }

        if (repaired && await VerifyFileIntegrityAsync(nodeId, ct))
        {
            node.SyncState = NodeSyncState.Synced;
            await _repository.UpdateNodeAsync(node, ct);
            StorageChanged?.Invoke(this, EventArgs.Empty);
        }

        return await VerifyFileIntegrityAsync(nodeId, ct);
    }

    public async Task DeleteRemoteFileAsync(VirtualNode node, CancellationToken ct = default)
    {
        if (node.IsDirectory)
        {
            var children = await _repository.ListChildrenAsync(node.Id, ct);
            foreach (var child in children)
                await DeleteRemoteFileAsync(child, ct);
            return;
        }

        var chunks = await _repository.GetChunksAsync(node.Id, ct);
        var byChat = chunks
            .Where(c => c.TelegramChatId != 0 && c.TelegramMessageId != 0)
            .GroupBy(c => c.TelegramChatId);

        foreach (var group in byChat)
        {
            try
            {
                await _telegram.DeleteMessagesAsync(group.Key, group.Select(g => g.TelegramMessageId).ToList(), ct);
            }
            catch (Exception ex)
            {
                _logger.Warn("Storage", $"Aviso ao excluir mensagens remotas de '{node.Name}': {ex.Message}");
            }
        }

        await _cache.InvalidateNodeAsync(node.Id, ct);
        InvalidateVerifiedNode(node.Id);
        StorageChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string BuildVerifyKey(long nodeId, FileChunkInfo chunk) =>
        $"{nodeId}:{chunk.ChunkIndex}:{chunk.Sha256}";

    private void RecordVerifiedChunk(long nodeId, FileChunkInfo chunk, string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
            {
                _verifiedCacheChunks[BuildVerifyKey(nodeId, chunk)] = (fi.Length, fi.LastWriteTimeUtc.Ticks);
            }
        }
        catch
        {
        }
    }

    private void InvalidateVerifiedNode(long nodeId)
    {
        var prefix = $"{nodeId}:";
        foreach (var k in _verifiedCacheChunks.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.Ordinal))
                _verifiedCacheChunks.TryRemove(k, out _);
        }
    }

    public async Task SyncMetadataSnapshotToTelegramAsync(CancellationToken ct = default)
    {
        if (_telegram.State != TelegramConnectionState.Connected)
            return;

        if (!await _snapshotLock.WaitAsync(0, ct))
            return;

        string? tempPath = null;
        try
        {
            var currentSettings = _settings.Current;
            var chatId = await _telegram.EnsurePrivateStorageChannelAsync(
                currentSettings.StorageChannelTitle ?? "NuvemDisk Storage",
                currentSettings.StorageChannelId,
                ct);

            var json = await _repository.ExportSnapshotJsonAsync(ct);
            tempPath = Path.Combine(Path.GetTempPath(), $"nuvemdisk_index_{DateTime.UtcNow:yyyyMMddHHmmss}.json");
            await File.WriteAllTextAsync(tempPath, json, ct);

            await _telegram.UploadChunkAsync(
                chatId,
                tempPath,
                "nuvemdisk_index.json",
                $"#NUVEMDISK_INDEX_V1 {DateTime.UtcNow:O}",
                null,
                ct);
        }
        catch (Exception ex)
        {
            _logger.Warn("Storage", $"Não foi possível sincronizar índice de metadados: {ex.Message}");
        }
        finally
        {
            if (tempPath != null)
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            _snapshotLock.Release();
        }
    }

    public async Task<bool> RestoreMetadataSnapshotFromTelegramAsync(CancellationToken ct = default)
    {
        var currentSettings = _settings.Current;
        var chatId = await _telegram.EnsurePrivateStorageChannelAsync(
            currentSettings.StorageChannelTitle ?? "NuvemDisk Storage",
            currentSettings.StorageChannelId,
            ct);

        var msgId = await _telegram.FindLatestSnapshotMessageIdAsync(chatId, ct);
        if (!msgId.HasValue)
            return false;

        var json = await _telegram.DownloadMessageTextOrDocumentAsync(chatId, msgId.Value, ct);
        if (string.IsNullOrWhiteSpace(json))
            return false;

        await _repository.ImportSnapshotJsonAsync(json, ct);
        StorageChanged?.Invoke(this, EventArgs.Empty);
        _logger.Info("Storage", "Índice de metadados restaurado do canal privado Telegram.");
        return true;
    }

    private static async Task CopyExactToTempAndHashAsync(
        Stream src,
        string destPath,
        long exactBytes,
        FileChunkInfo chunk,
        CancellationToken ct)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var buffer = new byte[Math.Min(1024 * 1024, (int)Math.Max(4096, exactBytes))];
        long remaining = exactBytes;

        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true);
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await src.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read <= 0)
                throw new EndOfStreamException("Fim inesperado do arquivo durante divisão em partes.");

            sha.TransformBlock(buffer, 0, read, null, 0);
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        chunk.Sha256 = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }
}
