using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Utilities;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace NuvemDisk.VirtualDrive;

public sealed class NuvemDiskFileSystem : FileSystemBase
{
    private const ushort SectorSize = 4096;
    private const ushort SectorsPerAllocationUnit = 1;
    private const string DefaultSddl = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;WD)";

    private readonly IMetadataRepository _repository;
    private readonly IStorageEngine _storage;
    private readonly ICacheManager _cache;
    private readonly ISafeLogger _logger;
    private readonly byte[] _defaultSecurityDescriptor;
    private readonly ConcurrentDictionary<long, OpenNodeState> _openNodes = new();
    private readonly ConcurrentDictionary<string, VirtualNode?> _pathCache = new(StringComparer.OrdinalIgnoreCase);

    private FileSystemHost? _host;
    private string _volumeLabel;
    private long _virtualCapacityBytes;
    private long _cachedUsedBytes;
    private DateTime _lastStatsRefreshUtc = DateTime.MinValue;
    private int _pendingAsyncOps;

    private sealed class OpenNodeState
    {
        public required VirtualNode Node { get; set; }
        public int OpenCount;
        public string? StagingPath { get; set; }
        public FileStream? WriteStream { get; set; }
        public bool IsDirty { get; set; }
        public bool IsUploading { get; set; }
        public readonly object StreamLock = new();
    }

    private sealed class OpenHandleDesc
    {
        public OpenNodeState State { get; }
        public bool CanWrite { get; }
        public OpenHandleDesc(OpenNodeState state, bool canWrite)
        {
            State = state;
            CanWrite = canWrite;
        }
    }

    public NuvemDiskFileSystem(
        IMetadataRepository repository,
        IStorageEngine storage,
        ICacheManager cache,
        ISafeLogger logger,
        string volumeLabel,
        long virtualCapacityBytes)
    {
        _repository = repository;
        _storage = storage;
        _cache = cache;
        _logger = logger;
        _volumeLabel = string.IsNullOrWhiteSpace(volumeLabel) ? "NuvemDisk" : volumeLabel;
        _virtualCapacityBytes = Math.Max(1024L * 1024 * 1024, virtualCapacityBytes);

        var sd = new RawSecurityDescriptor(DefaultSddl);
        _defaultSecurityDescriptor = new byte[sd.BinaryLength];
        sd.GetBinaryForm(_defaultSecurityDescriptor, 0);

        _storage.StorageChanged += (_, _) => InvalidateAllCaches();
    }

    public void UpdateVirtualCapacity(long virtualCapacityBytes)
    {
        Interlocked.Exchange(ref _virtualCapacityBytes, Math.Max(1024L * 1024 * 1024, virtualCapacityBytes));
    }

    public void InvalidateAllCaches()
    {
        _pathCache.Clear();
        _lastStatsRefreshUtc = DateTime.MinValue;
    }

    public override int Init(object host0)
    {
        _host = (FileSystemHost)host0;
        _host.SectorSize = SectorSize;
        _host.SectorsPerAllocationUnit = SectorsPerAllocationUnit;
        _host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        _host.VolumeSerialNumber = 0x4E564453; // "NVDS"
        _host.CaseSensitiveSearch = false;
        _host.CasePreservedNames = true;
        _host.UnicodeOnDisk = true;
        _host.PersistentAcls = false;
        _host.PostCleanupWhenModifiedOnly = true;
        _host.PassQueryDirectoryFileName = true;
        _host.RejectIrpPriorToTransact0 = true;
        _host.MaxComponentLength = 255;
        return STATUS_SUCCESS;
    }

    public override int Mounted(object host)
    {
        _pendingAsyncOps = 0;
        _logger.Info("VirtualDrive", $"Unidade WinFsp montada com rótulo '{_volumeLabel}'.");
        return STATUS_SUCCESS;
    }

    public override void Unmounted(object host)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref _pendingAsyncOps) > 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(50);
        _logger.Info("VirtualDrive", "Unidade WinFsp desmontada.");
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        long total = Interlocked.Read(ref _virtualCapacityBytes);
        long used = GetUsedBytesCached();
        long free = Math.Max(0, total - used);

        volumeInfo.TotalSize = (ulong)total;
        volumeInfo.FreeSize = (ulong)free;
        volumeInfo.SetVolumeLabel(_volumeLabel);
        return STATUS_SUCCESS;
    }

    public override int SetVolumeLabel(string volumeLabel, out VolumeInfo volumeInfo)
    {
        if (!string.IsNullOrWhiteSpace(volumeLabel))
            _volumeLabel = volumeLabel;
        return GetVolumeInfo(out volumeInfo);
    }

    public override int GetSecurityByName(
        string fileName,
        out uint fileAttributes,
        ref byte[] securityDescriptor)
    {
        fileAttributes = 0;
        if (IsNamedStream(fileName))
            return STATUS_OBJECT_NAME_NOT_FOUND;

        var node = ResolveWinPath(fileName);
        if (node == null)
        {
            var parentPath = GetParentWinPath(fileName);
            if (!string.IsNullOrEmpty(parentPath) && ResolveWinPath(parentPath) == null)
                return STATUS_OBJECT_PATH_NOT_FOUND;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        fileAttributes = NormalizeAttributes(node);
        if (securityDescriptor != null)
            securityDescriptor = _defaultSecurityDescriptor;
        return STATUS_SUCCESS;
    }

    public override int Create(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        uint fileAttributes,
        byte[] securityDescriptor,
        ulong allocationSize,
        out object fileNode0,
        out object fileDesc0,
        out FileInfo fileInfo,
        out string normalizedName)
    {
        fileNode0 = null!;
        fileDesc0 = null!;
        fileInfo = default;
        normalizedName = fileName;

        if (IsNamedStream(fileName))
            return STATUS_INVALID_PARAMETER;

        if (ResolveWinPath(fileName) != null)
            return STATUS_OBJECT_NAME_COLLISION;

        var (parentWin, name) = SplitWinPath(fileName);
        if (string.IsNullOrWhiteSpace(name))
            return STATUS_OBJECT_NAME_INVALID;

        var parentNode = ResolveWinPath(parentWin);
        if (parentNode == null)
            return STATUS_OBJECT_PATH_NOT_FOUND;
        if (!parentNode.IsDirectory)
            return STATUS_NOT_A_DIRECTORY;

        bool isDir = (createOptions & FILE_DIRECTORY_FILE) != 0;
        var now = DateTime.UtcNow;
        uint attrs = isDir
            ? (fileAttributes | (uint)FileAttributes.Directory)
            : ((fileAttributes & ~(uint)FileAttributes.Directory) | (uint)FileAttributes.Archive);

        var node = _repository.CreateNodeAsync(new VirtualNode
        {
            ParentId = parentNode.Id,
            Name = name,
            IsDirectory = isDir,
            Size = 0,
            Attributes = attrs,
            CreatedUtc = now,
            ModifiedUtc = now,
            AccessedUtc = now,
            SyncState = isDir ? NodeSyncState.Synced : NodeSyncState.Pending
        }).GetAwaiter().GetResult();

        InvalidateCacheForPath(fileName);

        var state = _openNodes.GetOrAdd(node.Id, _ => new OpenNodeState { Node = node });
        state.Node = node;
        Interlocked.Increment(ref state.OpenCount);

        if (!isDir)
        {
            EnsureStagingForWrite(state, overwrite: true);
            state.IsDirty = true;
        }

        fileNode0 = state;
        fileDesc0 = new OpenHandleDesc(state, canWrite: true);
        fileInfo = ToFspFileInfo(node);
        normalizedName = ToWinPath(node.FullPath);
        return STATUS_SUCCESS;
    }

    public override int Open(
        string fileName,
        uint createOptions,
        uint grantedAccess,
        out object fileNode0,
        out object fileDesc0,
        out FileInfo fileInfo,
        out string normalizedName)
    {
        fileNode0 = null!;
        fileDesc0 = null!;
        fileInfo = default;
        normalizedName = fileName;

        if (IsNamedStream(fileName))
            return STATUS_OBJECT_NAME_NOT_FOUND;

        var node = ResolveWinPath(fileName);
        if (node == null)
        {
            var parentPath = GetParentWinPath(fileName);
            if (!string.IsNullOrEmpty(parentPath) && ResolveWinPath(parentPath) == null)
                return STATUS_OBJECT_PATH_NOT_FOUND;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        if ((createOptions & FILE_DIRECTORY_FILE) != 0 && !node.IsDirectory)
            return STATUS_NOT_A_DIRECTORY;
        if ((createOptions & FILE_NON_DIRECTORY_FILE) != 0 && node.IsDirectory)
            return STATUS_FILE_IS_A_DIRECTORY;

        var state = _openNodes.GetOrAdd(node.Id, _ => new OpenNodeState { Node = node });
        state.Node = node;
        Interlocked.Increment(ref state.OpenCount);

        bool wantsWrite = (grantedAccess & 0x40000116u) != 0; // GENERIC_WRITE | FILE_WRITE_DATA | FILE_APPEND_DATA
        fileNode0 = state;
        fileDesc0 = new OpenHandleDesc(state, wantsWrite);
        fileInfo = ToFspFileInfo(state.Node);
        normalizedName = ToWinPath(state.Node.FullPath);
        return STATUS_SUCCESS;
    }

    public override int Overwrite(
        object fileNode0,
        object fileDesc0,
        uint fileAttributes,
        bool replaceFileAttributes,
        ulong allocationSize,
        out FileInfo fileInfo)
    {
        var state = (OpenNodeState)fileNode0;
        var node = state.Node;

        node.Attributes = replaceFileAttributes
            ? (fileAttributes | (uint)FileAttributes.Archive)
            : (node.Attributes | fileAttributes | (uint)FileAttributes.Archive);
        node.Size = 0;
        node.ModifiedUtc = DateTime.UtcNow;
        node.AccessedUtc = DateTime.UtcNow;
        node.SyncState = NodeSyncState.Pending;

        EnsureStagingForWrite(state, overwrite: true);
        state.IsDirty = true;
        _repository.UpdateNodeAsync(node).GetAwaiter().GetResult();
        InvalidateCacheForPath(ToWinPath(node.FullPath));

        fileInfo = ToFspFileInfo(node);
        return STATUS_SUCCESS;
    }

    public override void Cleanup(
        object fileNode0,
        object fileDesc0,
        string fileName,
        uint flags)
    {
        var state = (OpenNodeState)fileNode0;
        var node = state.Node;

        if ((flags & CleanupSetArchiveBit) != 0 && !node.IsDirectory)
            node.Attributes |= (uint)FileAttributes.Archive;

        if ((flags & (CleanupSetLastAccessTime | CleanupSetLastWriteTime | CleanupSetChangeTime)) != 0)
        {
            var now = DateTime.UtcNow;
            if ((flags & CleanupSetLastAccessTime) != 0) node.AccessedUtc = now;
            if ((flags & CleanupSetLastWriteTime) != 0) node.ModifiedUtc = now;
        }

        if ((flags & CleanupDelete) != 0)
        {
            try
            {
                bool hasChildren = node.IsDirectory && _repository.ListChildrenAsync(node.Id).GetAwaiter().GetResult().Count > 0;
                if (!hasChildren)
                {
                    CloseWriteStream(state);
                    _repository.DeleteNodeAsync(node.Id, recursive: false).GetAwaiter().GetResult();
                    InvalidateCacheForPath(ToWinPath(node.FullPath));
                    _ = Task.Run(() => _storage.DeleteRemoteFileAsync(node, CancellationToken.None));
                }
            }
            catch (Exception ex)
            {
                _logger.Error("VirtualDrive", $"Erro ao excluir '{node.FullPath}' via WinFsp", ex);
            }
            return;
        }

        if (state.IsDirty && !node.IsDirectory)
        {
            CloseWriteStream(state);
            if (!string.IsNullOrEmpty(state.StagingPath) && File.Exists(state.StagingPath))
            {
                var fi = new System.IO.FileInfo(state.StagingPath);
                node.Size = fi.Length;
                node.ModifiedUtc = DateTime.UtcNow;
                _repository.UpdateNodeAsync(node).GetAwaiter().GetResult();
                InvalidateCacheForPath(ToWinPath(node.FullPath));

                if (!state.IsUploading)
                {
                    state.IsUploading = true;
                    state.IsDirty = false;
                    var stagingToUpload = state.StagingPath;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _storage.CommitVirtualFileAsync(node, stagingToUpload, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            _logger.Error("VirtualDrive", $"Erro no upload em segundo plano de '{node.FullPath}'", ex);
                        }
                        finally
                        {
                            state.IsUploading = false;
                            if (Volatile.Read(ref state.OpenCount) <= 0)
                            {
                                try { if (File.Exists(stagingToUpload)) File.Delete(stagingToUpload); } catch { }
                            }
                        }
                    });
                }
            }
        }
    }

    public override void Close(object fileNode0, object fileDesc0)
    {
        var state = (OpenNodeState)fileNode0;
        if (Interlocked.Decrement(ref state.OpenCount) <= 0)
        {
            CloseWriteStream(state);
            if (!state.IsUploading)
            {
                _openNodes.TryRemove(state.Node.Id, out _);
                if (!string.IsNullOrEmpty(state.StagingPath) && File.Exists(state.StagingPath))
                {
                    try { File.Delete(state.StagingPath); } catch { }
                }
            }
        }
    }

    public override int Read(
        object fileNode0,
        object fileDesc0,
        IntPtr buffer,
        ulong offset,
        uint length,
        out uint bytesTransferred)
    {
        var state = (OpenNodeState)fileNode0;
        var node = state.Node;

        if (offset >= (ulong)node.Size)
        {
            bytesTransferred = 0;
            return STATUS_END_OF_FILE;
        }

        // Fast local path if currently written/staged locally
        if (!string.IsNullOrEmpty(state.StagingPath) && File.Exists(state.StagingPath))
        {
            lock (state.StreamLock)
            {
                state.WriteStream?.Flush();
                using var fs = new FileStream(state.StagingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if ((long)offset >= fs.Length)
                {
                    bytesTransferred = 0;
                    return STATUS_END_OF_FILE;
                }
                fs.Seek((long)offset, SeekOrigin.Begin);
                int toRead = (int)Math.Min(length, (ulong)(fs.Length - (long)offset));
                var localBuf = new byte[toRead];
                int read = fs.Read(localBuf, 0, toRead);
                Marshal.Copy(localBuf, 0, buffer, read);
                bytesTransferred = (uint)read;
                return STATUS_SUCCESS;
            }
        }

        if (_host != null)
        {
            var hint = _host.GetOperationRequestHint();
            try
            {
                Interlocked.Increment(ref _pendingAsyncOps);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var temp = new byte[length];
                        int read = await _storage.ReadFileRangeAsync(node, (long)offset, temp, 0, (int)length, CancellationToken.None);
                        if (read > 0)
                            Marshal.Copy(temp, 0, buffer, read);
                        _host.SendReadResponse(hint, read == 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS, (uint)read);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error("VirtualDrive", $"Erro de leitura assíncrona em '{node.FullPath}'", ex);
                        _host.SendReadResponse(hint, STATUS_DEVICE_DATA_ERROR, 0);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _pendingAsyncOps);
                    }
                });

                bytesTransferred = 0;
                return STATUS_PENDING;
            }
            catch
            {
                Interlocked.Decrement(ref _pendingAsyncOps);
            }
        }

        var syncBuf = new byte[length];
        int syncRead = _storage.ReadFileRangeAsync(node, (long)offset, syncBuf, 0, (int)length).GetAwaiter().GetResult();
        if (syncRead > 0)
            Marshal.Copy(syncBuf, 0, buffer, syncRead);
        bytesTransferred = (uint)syncRead;
        return syncRead == 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
    }

    public override int Write(
        object fileNode0,
        object fileDesc0,
        IntPtr buffer,
        ulong offset,
        uint length,
        bool writeToEndOfFile,
        bool constrainedIo,
        out uint bytesTransferred,
        out FileInfo fileInfo)
    {
        var state = (OpenNodeState)fileNode0;
        var node = state.Node;
        bytesTransferred = 0;

        if (node.IsDirectory)
        {
            fileInfo = default;
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        lock (state.StreamLock)
        {
            EnsureStagingForWrite(state, overwrite: false);
            var stream = state.WriteStream!;

            if (constrainedIo)
            {
                if ((long)offset >= stream.Length)
                {
                    fileInfo = ToFspFileInfo(node);
                    return STATUS_SUCCESS;
                }
                length = (uint)Math.Min(length, (ulong)(stream.Length - (long)offset));
            }
            else if (writeToEndOfFile)
            {
                offset = (ulong)stream.Length;
            }

            stream.Seek((long)offset, SeekOrigin.Begin);
            var temp = new byte[length];
            Marshal.Copy(buffer, temp, 0, (int)length);
            stream.Write(temp, 0, (int)length);

            node.Size = stream.Length;
            node.ModifiedUtc = DateTime.UtcNow;
            state.IsDirty = true;
            bytesTransferred = length;
            fileInfo = ToFspFileInfo(node);
            return STATUS_SUCCESS;
        }
    }

    public override int Flush(object fileNode0, object fileDesc0, out FileInfo fileInfo)
    {
        if (fileNode0 is OpenNodeState state)
        {
            lock (state.StreamLock)
            {
                state.WriteStream?.Flush();
            }
            fileInfo = ToFspFileInfo(state.Node);
            return STATUS_SUCCESS;
        }
        fileInfo = default;
        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object fileNode0, object fileDesc0, out FileInfo fileInfo)
    {
        var state = (OpenNodeState)fileNode0;
        fileInfo = ToFspFileInfo(state.Node);
        return STATUS_SUCCESS;
    }

    public override int SetBasicInfo(
        object fileNode0,
        object fileDesc0,
        uint fileAttributes,
        ulong creationTime,
        ulong lastAccessTime,
        ulong lastWriteTime,
        ulong changeTime,
        out FileInfo fileInfo)
    {
        var state = (OpenNodeState)fileNode0;
        var node = state.Node;

        if (fileAttributes != unchecked((uint)(-1)) && fileAttributes != 0)
            node.Attributes = node.IsDirectory
                ? (fileAttributes | (uint)FileAttributes.Directory)
                : (fileAttributes & ~(uint)FileAttributes.Directory);

        if (creationTime != 0) node.CreatedUtc = DateTime.FromFileTimeUtc((long)creationTime);
        if (lastAccessTime != 0) node.AccessedUtc = DateTime.FromFileTimeUtc((long)lastAccessTime);
        if (lastWriteTime != 0) node.ModifiedUtc = DateTime.FromFileTimeUtc((long)lastWriteTime);

        _repository.UpdateNodeAsync(node).GetAwaiter().GetResult();
        InvalidateCacheForPath(ToWinPath(node.FullPath));
        fileInfo = ToFspFileInfo(node);
        return STATUS_SUCCESS;
    }

    public override int SetFileSize(
        object fileNode0,
        object fileDesc0,
        ulong newSize,
        bool setAllocationSize,
        out FileInfo fileInfo)
    {
        var state = (OpenNodeState)fileNode0;
        var node = state.Node;

        if (!setAllocationSize)
        {
            lock (state.StreamLock)
            {
                EnsureStagingForWrite(state, overwrite: false);
                state.WriteStream!.SetLength((long)newSize);
                node.Size = (long)newSize;
                node.ModifiedUtc = DateTime.UtcNow;
                state.IsDirty = true;
            }
        }

        fileInfo = ToFspFileInfo(node);
        return STATUS_SUCCESS;
    }

    public override int CanDelete(object fileNode0, object fileDesc0, string fileName)
    {
        var state = (OpenNodeState)fileNode0;
        if (state.Node.IsDirectory)
        {
            var children = _repository.ListChildrenAsync(state.Node.Id).GetAwaiter().GetResult();
            if (children.Count > 0)
                return STATUS_DIRECTORY_NOT_EMPTY;
        }
        return STATUS_SUCCESS;
    }

    public override int Rename(
        object fileNode0,
        object fileDesc0,
        string fileName,
        string newFileName,
        bool replaceIfExists)
    {
        var state = (OpenNodeState)fileNode0;
        var node = state.Node;

        var (newParentWin, newName) = SplitWinPath(newFileName);
        if (string.IsNullOrWhiteSpace(newName))
            return STATUS_OBJECT_NAME_INVALID;

        var newParent = ResolveWinPath(newParentWin);
        if (newParent == null || !newParent.IsDirectory)
            return STATUS_OBJECT_PATH_NOT_FOUND;

        var collision = ResolveWinPath(newFileName);
        if (collision != null && collision.Id != node.Id)
        {
            if (!replaceIfExists)
                return STATUS_OBJECT_NAME_COLLISION;
            if (collision.IsDirectory)
                return STATUS_ACCESS_DENIED;
            _ = Task.Run(() => _storage.DeleteRemoteFileAsync(collision, CancellationToken.None));
        }

        _repository.MoveOrRenameAsync(node.Id, newParent.Id, newName, replaceIfExists).GetAwaiter().GetResult();
        var updated = _repository.GetByIdAsync(node.Id).GetAwaiter().GetResult();
        if (updated != null)
            state.Node = updated;

        InvalidateAllCaches();
        _ = Task.Run(() => _storage.SyncMetadataSnapshotToTelegramAsync(CancellationToken.None));
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object fileNode0, object fileDesc0, ref byte[] securityDescriptor)
    {
        securityDescriptor = _defaultSecurityDescriptor;
        return STATUS_SUCCESS;
    }

    public override int SetSecurity(
        object fileNode0,
        object fileDesc0,
        AccessControlSections sections,
        byte[] securityDescriptor) => STATUS_SUCCESS;

    public override bool ReadDirectoryEntry(
        object fileNode0,
        object fileDesc0,
        string pattern,
        string marker,
        ref object context,
        out string fileName,
        out FileInfo fileInfo)
    {
        var state = (OpenNodeState)fileNode0;
        if (context is not IEnumerator<(string Name, FileInfo Info)> enumerator)
        {
            var entries = new List<(string Name, FileInfo Info)>();
            if (state.Node.ParentId.HasValue)
            {
                if (marker == null)
                    entries.Add((".", ToFspFileInfo(state.Node)));
                if (marker == null || marker == ".")
                {
                    var parent = _repository.GetByIdAsync(state.Node.ParentId.Value).GetAwaiter().GetResult() ?? state.Node;
                    entries.Add(("..", ToFspFileInfo(parent)));
                }
            }

            var children = _repository.ListChildrenAsync(state.Node.Id).GetAwaiter().GetResult();
            bool pastMarker = marker == null || marker == "." || marker == "..";
            foreach (var child in children)
            {
                if (!pastMarker)
                {
                    if (string.Equals(child.Name, marker, StringComparison.OrdinalIgnoreCase))
                        pastMarker = true;
                    continue;
                }
                entries.Add((child.Name, ToFspFileInfo(child)));
            }

            enumerator = entries.GetEnumerator();
            context = enumerator;
        }

        if (enumerator.MoveNext())
        {
            fileName = enumerator.Current.Name;
            fileInfo = enumerator.Current.Info;
            return true;
        }

        fileName = null!;
        fileInfo = default;
        return false;
    }

    public override int GetDirInfoByName(
        object parentNode0,
        object fileDesc0,
        string fileName,
        out string normalizedName,
        out FileInfo fileInfo)
    {
        var parentState = (OpenNodeState)parentNode0;
        var childVirtualPath = PathHelper.CombineVirtualPath(parentState.Node.FullPath, Path.GetFileName(fileName));
        var child = ResolveVirtualPath(childVirtualPath);
        if (child == null)
        {
            normalizedName = null!;
            fileInfo = default;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        normalizedName = child.Name;
        fileInfo = ToFspFileInfo(child);
        return STATUS_SUCCESS;
    }

    private void EnsureStagingForWrite(OpenNodeState state, bool overwrite)
    {
        if (state.WriteStream != null)
        {
            if (overwrite)
                state.WriteStream.SetLength(0);
            return;
        }

        var stagingPath = _cache.GetStagingFilePath(state.Node.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(stagingPath)!);

        if (!overwrite && state.Node.Size > 0 && !File.Exists(stagingPath))
        {
            // Materialize existing file into staging before partial/append write
            _storage.DownloadFileAsync(state.Node, stagingPath).GetAwaiter().GetResult();
        }

        state.StagingPath = stagingPath;
        state.WriteStream = new FileStream(
            stagingPath,
            overwrite ? FileMode.Create : FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);
    }

    private static void CloseWriteStream(OpenNodeState state)
    {
        lock (state.StreamLock)
        {
            if (state.WriteStream != null)
            {
                state.WriteStream.Flush();
                state.WriteStream.Dispose();
                state.WriteStream = null;
            }
        }
    }

    private long GetUsedBytesCached()
    {
        if (DateTime.UtcNow - _lastStatsRefreshUtc < TimeSpan.FromSeconds(2))
            return Interlocked.Read(ref _cachedUsedBytes);

        try
        {
            var stats = _repository.GetUsageStatsAsync().GetAwaiter().GetResult();
            Interlocked.Exchange(ref _cachedUsedBytes, stats.TotalBytes);
            _lastStatsRefreshUtc = DateTime.UtcNow;
            return stats.TotalBytes;
        }
        catch
        {
            return Interlocked.Read(ref _cachedUsedBytes);
        }
    }

    private VirtualNode? ResolveWinPath(string winPath)
    {
        var virtualPath = PathHelper.NormalizeVirtualPath(winPath);
        return ResolveVirtualPath(virtualPath);
    }

    private VirtualNode? ResolveVirtualPath(string virtualPath)
    {
        var norm = PathHelper.NormalizeVirtualPath(virtualPath);
        if (_pathCache.TryGetValue(norm, out var cached))
            return cached;

        var node = _repository.ResolvePathAsync(norm).GetAwaiter().GetResult();
        if (node != null)
            _pathCache[norm] = node;
        return node;
    }

    private void InvalidateCacheForPath(string winPath)
    {
        var norm = PathHelper.NormalizeVirtualPath(winPath);
        _pathCache.TryRemove(norm, out _);
        _lastStatsRefreshUtc = DateTime.MinValue;
    }

    private static uint NormalizeAttributes(VirtualNode node)
    {
        if (node.IsDirectory)
            return node.Attributes == 0 ? (uint)FileAttributes.Directory : (node.Attributes | (uint)FileAttributes.Directory);
        return node.Attributes == 0 ? (uint)FileAttributes.Archive : (node.Attributes & ~(uint)FileAttributes.Directory);
    }

    private static FileInfo ToFspFileInfo(VirtualNode node)
    {
        ulong size = node.IsDirectory ? 0UL : (ulong)Math.Max(0, node.Size);
        const ulong allocUnit = SectorSize * SectorsPerAllocationUnit;
        ulong allocSize = size == 0 ? 0UL : ((size + allocUnit - 1) / allocUnit * allocUnit);

        return new FileInfo
        {
            FileAttributes = NormalizeAttributes(node),
            ReparseTag = 0,
            FileSize = size,
            AllocationSize = allocSize,
            CreationTime = (ulong)node.CreatedUtc.ToFileTimeUtc(),
            LastAccessTime = (ulong)node.AccessedUtc.ToFileTimeUtc(),
            LastWriteTime = (ulong)node.ModifiedUtc.ToFileTimeUtc(),
            ChangeTime = (ulong)node.ModifiedUtc.ToFileTimeUtc(),
            IndexNumber = (ulong)node.Id,
            HardLinks = 0
        };
    }

    private static bool IsNamedStream(string fileName) => fileName.Contains(':');

    private static string ToWinPath(string virtualPath) =>
        virtualPath == "/" ? "\\" : virtualPath.Replace('/', '\\');

    private static string GetParentWinPath(string winPath)
    {
        var idx = winPath.LastIndexOf('\\');
        if (idx <= 0) return "\\";
        return winPath[..idx];
    }

    private static (string Parent, string Name) SplitWinPath(string winPath)
    {
        var trimmed = winPath.TrimEnd('\\');
        if (string.IsNullOrEmpty(trimmed))
            return ("\\", string.Empty);

        var idx = trimmed.LastIndexOf('\\');
        if (idx <= 0)
            return ("\\", trimmed.TrimStart('\\'));
        return (trimmed[..idx], trimmed[(idx + 1)..]);
    }
}
