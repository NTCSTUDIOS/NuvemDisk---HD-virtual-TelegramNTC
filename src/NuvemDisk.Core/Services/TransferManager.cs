using System.Collections.Concurrent;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Utilities;

namespace NuvemDisk.Core.Services;

public sealed class TransferManager : ITransferManager, IDisposable
{
    private readonly IStorageEngine _storageEngine;
    private readonly IMetadataRepository _repository;
    private readonly ISafeLogger _logger;
    private readonly ConcurrentDictionary<string, TransferItem> _items = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeCts = new();
    private readonly ConcurrentDictionary<string, bool> _pauseRequested = new();
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);

    private int _maxConcurrent = 3;
    private int _runningCount;
    private bool _disposed;

    public event EventHandler<TransferItem>? TransferAdded;
    public event EventHandler<TransferItem>? TransferUpdated;
    public event EventHandler? TransfersReloaded;

    public TransferManager(
        IStorageEngine storageEngine,
        IMetadataRepository repository,
        ISafeLogger logger,
        int maxConcurrent = 3)
    {
        _storageEngine = storageEngine;
        _repository = repository;
        _logger = logger;
        _maxConcurrent = Math.Clamp(maxConcurrent, 1, 8);
        _storageEngine.TransferUpdated += OnStorageTransferUpdated;
    }

    public IReadOnlyList<TransferItem> Transfers =>
        _items.Values.OrderByDescending(t => t.CreatedUtc).ToList();

    public double TotalBytesPerSecond =>
        _items.Values.Where(t => t.Status == TransferStatus.Running).Sum(t => t.BytesPerSecond);

    public int ActiveUploadsCount =>
        _items.Values.Count(t => t.Direction == TransferDirection.Upload &&
            (t.Status == TransferStatus.Running || t.Status == TransferStatus.Queued));

    public int ActiveDownloadsCount =>
        _items.Values.Count(t => t.Direction == TransferDirection.Download &&
            (t.Status == TransferStatus.Running || t.Status == TransferStatus.Queued));

    public void SetMaxConcurrency(int maxConcurrent)
    {
        _maxConcurrent = Math.Clamp(maxConcurrent, 1, 8);
        _ = TryDispatchAsync();
    }

    public async Task LoadPersistedAsync(CancellationToken ct = default)
    {
        var persisted = await _repository.GetTransfersAsync(ct);
        _items.Clear();
        foreach (var item in persisted)
        {
            if (item.Status is TransferStatus.Running or TransferStatus.Queued)
            {
                item.Status = TransferStatus.Paused;
                item.BytesPerSecond = 0;
                item.EstimatedRemaining = null;
                await _repository.UpsertTransferAsync(item, ct);
            }
            _items[item.Id] = item;
        }
        TransfersReloaded?.Invoke(this, EventArgs.Empty);
    }

    public TransferItem EnqueueUpload(long parentId, string remotePath, string localFilePath, long fileSize)
    {
        var fileName = Path.GetFileName(localFilePath);
        var item = new TransferItem
        {
            NodeId = parentId, // temporarily holds parentId until node is created/updated
            Direction = TransferDirection.Upload,
            FileName = fileName,
            RemotePath = PathHelper.NormalizeVirtualPath(remotePath),
            LocalSourcePath = localFilePath,
            TotalBytes = fileSize,
            Status = TransferStatus.Queued
        };

        _items[item.Id] = item;
        _queue.Enqueue(item.Id);
        _ = _repository.UpsertTransferAsync(item);
        TransferAdded?.Invoke(this, item);
        _ = TryDispatchAsync();
        return item;
    }

    public TransferItem EnqueueDownload(VirtualNode node, string destinationPath)
    {
        var item = new TransferItem
        {
            NodeId = node.Id,
            Direction = TransferDirection.Download,
            FileName = node.Name,
            RemotePath = node.FullPath,
            LocalSourcePath = destinationPath,
            TotalBytes = node.Size,
            TotalChunks = node.Chunks.Count,
            Status = TransferStatus.Queued
        };

        _items[item.Id] = item;
        _queue.Enqueue(item.Id);
        _ = _repository.UpsertTransferAsync(item);
        TransferAdded?.Invoke(this, item);
        _ = TryDispatchAsync();
        return item;
    }

    public void PauseTransfer(string transferId)
    {
        if (!_items.TryGetValue(transferId, out var item))
            return;

        if (item.Status == TransferStatus.Queued)
        {
            item.Status = TransferStatus.Paused;
            item.BytesPerSecond = 0;
            item.EstimatedRemaining = null;
            item.UpdatedUtc = DateTime.UtcNow;
            NotifyAndPersist(item);
            return;
        }

        if (item.Status == TransferStatus.Running)
        {
            _pauseRequested[transferId] = true;
            if (_activeCts.TryGetValue(transferId, out var cts))
                cts.Cancel();
        }
    }

    public void ResumeTransfer(string transferId)
    {
        if (!_items.TryGetValue(transferId, out var item))
            return;

        if (item.Status is TransferStatus.Paused or TransferStatus.Failed)
        {
            _pauseRequested.TryRemove(transferId, out _);
            item.Status = TransferStatus.Queued;
            item.ErrorMessage = null;
            item.UpdatedUtc = DateTime.UtcNow;
            NotifyAndPersist(item);
            _queue.Enqueue(item.Id);
            _ = TryDispatchAsync();
        }
    }

    public void CancelTransfer(string transferId)
    {
        if (!_items.TryGetValue(transferId, out var item))
            return;

        _pauseRequested.TryRemove(transferId, out _);
        if (_activeCts.TryGetValue(transferId, out var cts))
            cts.Cancel();

        item.Status = TransferStatus.Cancelled;
        item.BytesPerSecond = 0;
        item.EstimatedRemaining = null;
        item.UpdatedUtc = DateTime.UtcNow;
        NotifyAndPersist(item);
    }

    public void RetryTransfer(string transferId)
    {
        if (!_items.TryGetValue(transferId, out var item))
            return;

        if (item.Status is TransferStatus.Failed or TransferStatus.Cancelled)
        {
            _pauseRequested.TryRemove(transferId, out _);
            item.Status = TransferStatus.Queued;
            item.ErrorMessage = null;
            item.BytesPerSecond = 0;
            item.EstimatedRemaining = null;
            item.UpdatedUtc = DateTime.UtcNow;
            NotifyAndPersist(item);
            _queue.Enqueue(item.Id);
            _ = TryDispatchAsync();
        }
    }

    public async Task ClearCompletedAsync()
    {
        foreach (var kv in _items)
        {
            if (kv.Value.Status is TransferStatus.Completed or TransferStatus.Cancelled)
                _items.TryRemove(kv.Key, out _);
        }

        await _repository.DeleteCompletedTransfersAsync();
        TransfersReloaded?.Invoke(this, EventArgs.Empty);
    }

    private async Task TryDispatchAsync()
    {
        if (_disposed) return;

        await _dispatchLock.WaitAsync();
        try
        {
            while (Volatile.Read(ref _runningCount) < _maxConcurrent && _queue.TryDequeue(out var transferId))
            {
                if (!_items.TryGetValue(transferId, out var item))
                    continue;

                if (item.Status != TransferStatus.Queued)
                    continue;

                Interlocked.Increment(ref _runningCount);
                _ = ExecuteTransferAsync(item);
            }
        }
        finally
        {
            _dispatchLock.Release();
        }
    }

    private async Task ExecuteTransferAsync(TransferItem item)
    {
        var cts = new CancellationTokenSource();
        _activeCts[item.Id] = cts;

        try
        {
            item.Status = TransferStatus.Running;
            item.UpdatedUtc = DateTime.UtcNow;
            NotifyAndPersist(item);

            if (item.Direction == TransferDirection.Upload)
            {
                if (string.IsNullOrEmpty(item.LocalSourcePath) || !File.Exists(item.LocalSourcePath))
                    throw new FileNotFoundException("Arquivo de origem não encontrado.", item.LocalSourcePath);

                var (parentPath, _) = PathHelper.SplitPath(item.RemotePath);
                var parent = await _repository.ResolvePathAsync(parentPath, cts.Token)
                    ?? await _repository.EnsureRootAsync(cts.Token);

                var node = await _storageEngine.UploadFileAsync(
                    parent.Id,
                    item.FileName,
                    item.LocalSourcePath,
                    item,
                    cts.Token);
                item.NodeId = node.Id;
            }
            else
            {
                if (string.IsNullOrEmpty(item.LocalSourcePath))
                    throw new InvalidOperationException("Caminho de destino não especificado.");

                var node = await _repository.GetByIdAsync(item.NodeId, cts.Token)
                    ?? await _repository.ResolvePathAsync(item.RemotePath, cts.Token)
                    ?? throw new FileNotFoundException($"Arquivo remoto não encontrado: {item.RemotePath}");

                await _storageEngine.DownloadFileAsync(node, item.LocalSourcePath, item, cts.Token);
            }

            item.Status = TransferStatus.Completed;
            item.TransferredBytes = item.TotalBytes;
            item.BytesPerSecond = 0;
            item.EstimatedRemaining = TimeSpan.Zero;
            item.UpdatedUtc = DateTime.UtcNow;
            NotifyAndPersist(item);
        }
        catch (OperationCanceledException)
        {
            if (_pauseRequested.TryRemove(item.Id, out _))
                item.Status = TransferStatus.Paused;
            else if (item.Status != TransferStatus.Cancelled)
                item.Status = TransferStatus.Cancelled;

            item.BytesPerSecond = 0;
            item.EstimatedRemaining = null;
            item.UpdatedUtc = DateTime.UtcNow;
            NotifyAndPersist(item);
        }
        catch (Exception ex)
        {
            _logger.Error("TransferManager", $"Falha na transferência de '{item.FileName}'", ex);
            item.Status = TransferStatus.Failed;
            item.ErrorMessage = ex.Message;
            item.BytesPerSecond = 0;
            item.EstimatedRemaining = null;
            item.UpdatedUtc = DateTime.UtcNow;
            NotifyAndPersist(item);
        }
        finally
        {
            _activeCts.TryRemove(item.Id, out _);
            cts.Dispose();
            Interlocked.Decrement(ref _runningCount);
            _ = TryDispatchAsync();
        }
    }

    private void OnStorageTransferUpdated(object? sender, TransferItem updated)
    {
        if (_items.ContainsKey(updated.Id))
        {
            _items[updated.Id] = updated;
            TransferUpdated?.Invoke(this, updated);
        }
    }

    private void NotifyAndPersist(TransferItem item)
    {
        _ = _repository.UpsertTransferAsync(item);
        TransferUpdated?.Invoke(this, item);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _storageEngine.TransferUpdated -= OnStorageTransferUpdated;
        foreach (var cts in _activeCts.Values)
            cts.Cancel();
        _dispatchLock.Dispose();
    }
}
