using System.Text.Json;
using Microsoft.Data.Sqlite;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Utilities;

namespace NuvemDisk.Database;

public sealed class SqliteMetadataRepository : IMetadataRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _dbLock = new(1, 1);
    private bool _disposed;

    public string DatabasePath { get; }

    public SqliteMetadataRepository(string? databasePath = null)
    {
        DatabasePath = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NuvemDisk", "Metadata", "nuvemdisk.db");

        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS nodes (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    parent_id INTEGER NULL REFERENCES nodes(id) ON DELETE CASCADE,
                    name TEXT NOT NULL,
                    name_lower TEXT NOT NULL,
                    is_directory INTEGER NOT NULL,
                    size INTEGER NOT NULL DEFAULT 0,
                    attributes INTEGER NOT NULL DEFAULT 128,
                    created_utc INTEGER NOT NULL,
                    modified_utc INTEGER NOT NULL,
                    accessed_utc INTEGER NOT NULL,
                    sha256 TEXT NULL,
                    telegram_chat_id INTEGER NOT NULL DEFAULT 0,
                    manifest_message_id INTEGER NOT NULL DEFAULT 0,
                    sync_state INTEGER NOT NULL DEFAULT 0,
                    version INTEGER NOT NULL DEFAULT 1,
                    full_path TEXT NOT NULL
                );

                CREATE UNIQUE INDEX IF NOT EXISTS ix_nodes_parent_name
                    ON nodes(COALESCE(parent_id, -1), name_lower);
                CREATE INDEX IF NOT EXISTS ix_nodes_full_path_lower
                    ON nodes(lower(full_path));
                CREATE INDEX IF NOT EXISTS ix_nodes_modified
                    ON nodes(modified_utc DESC);

                CREATE TABLE IF NOT EXISTS chunks (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    node_id INTEGER NOT NULL REFERENCES nodes(id) ON DELETE CASCADE,
                    chunk_index INTEGER NOT NULL,
                    offset INTEGER NOT NULL,
                    size INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    telegram_chat_id INTEGER NOT NULL DEFAULT 0,
                    telegram_message_id INTEGER NOT NULL DEFAULT 0,
                    telegram_file_id INTEGER NOT NULL DEFAULT 0,
                    telegram_remote_id TEXT NULL,
                    status INTEGER NOT NULL DEFAULT 0,
                    retry_count INTEGER NOT NULL DEFAULT 0,
                    UNIQUE(node_id, chunk_index)
                );

                CREATE TABLE IF NOT EXISTS cache_entries (
                    cache_key TEXT PRIMARY KEY,
                    node_id INTEGER NOT NULL,
                    chunk_index INTEGER NOT NULL,
                    local_path TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    last_accessed_utc INTEGER NOT NULL,
                    created_utc INTEGER NOT NULL,
                    is_pinned INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS transfers (
                    id TEXT PRIMARY KEY,
                    node_id INTEGER NOT NULL,
                    direction INTEGER NOT NULL,
                    file_name TEXT NOT NULL,
                    remote_path TEXT NOT NULL,
                    local_source_path TEXT NULL,
                    total_bytes INTEGER NOT NULL,
                    transferred_bytes INTEGER NOT NULL,
                    status INTEGER NOT NULL,
                    error_message TEXT NULL,
                    completed_chunks INTEGER NOT NULL DEFAULT 0,
                    total_chunks INTEGER NOT NULL DEFAULT 0,
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS app_state (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct);

            await EnsureRootInternalAsync(conn, ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<VirtualNode> EnsureRootAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            return await EnsureRootInternalAsync(conn, ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private static async Task<VirtualNode> EnsureRootInternalAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var select = conn.CreateCommand();
        select.CommandText = "SELECT * FROM nodes WHERE parent_id IS NULL AND name_lower = '' LIMIT 1;";
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                return ReadNode(reader);
        }

        var now = DateTime.UtcNow.ToFileTimeUtc();
        await using var insert = conn.CreateCommand();
        insert.CommandText = """
            INSERT INTO nodes (parent_id, name, name_lower, is_directory, size, attributes, created_utc, modified_utc, accessed_utc, sync_state, version, full_path)
            VALUES (NULL, '', '', 1, 0, 16, $now, $now, $now, 2, 1, '/');
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$now", now);
        var id = Convert.ToInt64(await insert.ExecuteScalarAsync(ct));

        return new VirtualNode
        {
            Id = id,
            ParentId = null,
            Name = string.Empty,
            IsDirectory = true,
            Attributes = (uint)FileAttributes.Directory,
            CreatedUtc = DateTime.FromFileTimeUtc(now),
            ModifiedUtc = DateTime.FromFileTimeUtc(now),
            AccessedUtc = DateTime.FromFileTimeUtc(now),
            SyncState = NodeSyncState.Synced,
            FullPath = "/"
        };
    }

    public async Task<VirtualNode?> GetByIdAsync(long id, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM nodes WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return null;

            var node = ReadNode(reader);
            await reader.CloseAsync();
            if (!node.IsDirectory)
                node.Chunks = (await GetChunksInternalAsync(conn, node.Id, ct)).ToList();
            return node;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<VirtualNode?> ResolvePathAsync(string virtualPath, CancellationToken ct = default)
    {
        var norm = PathHelper.NormalizeVirtualPath(virtualPath);
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            if (norm == "/")
                return await EnsureRootInternalAsync(conn, ct);

            var segments = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var root = await EnsureRootInternalAsync(conn, ct);
            long currentId = root.Id;
            VirtualNode? current = root;

            foreach (var seg in segments)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT * FROM nodes
                    WHERE parent_id = $pid AND name_lower = $nameLower
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$pid", currentId);
                cmd.Parameters.AddWithValue("$nameLower", seg.ToLowerInvariant());
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                    return null;

                current = ReadNode(reader);
                currentId = current.Id;
            }

            if (current != null && !current.IsDirectory)
                current.Chunks = (await GetChunksInternalAsync(conn, current.Id, ct)).ToList();

            return current;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<IReadOnlyList<VirtualNode>> ListChildrenAsync(long parentId, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT * FROM nodes
                WHERE parent_id = $pid
                ORDER BY is_directory DESC, name_lower ASC;
                """;
            cmd.Parameters.AddWithValue("$pid", parentId);

            var result = new List<VirtualNode>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                result.Add(ReadNode(reader));
            return result;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<VirtualNode> CreateNodeAsync(VirtualNode node, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            var parentId = node.ParentId ?? (await EnsureRootInternalAsync(conn, ct)).Id;

            var parentPath = "/";
            await using (var pCmd = conn.CreateCommand())
            {
                pCmd.CommandText = "SELECT full_path FROM nodes WHERE id = $pid LIMIT 1;";
                pCmd.Parameters.AddWithValue("$pid", parentId);
                var scalar = await pCmd.ExecuteScalarAsync(ct);
                if (scalar is string s && !string.IsNullOrEmpty(s))
                    parentPath = s;
            }

            node.ParentId = parentId;
            node.FullPath = PathHelper.CombineVirtualPath(parentPath, node.Name);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO nodes (
                    parent_id, name, name_lower, is_directory, size, attributes,
                    created_utc, modified_utc, accessed_utc, sha256,
                    telegram_chat_id, manifest_message_id, sync_state, version, full_path
                )
                VALUES (
                    $pid, $name, $nameLower, $isDir, $size, $attrs,
                    $created, $modified, $accessed, $sha256,
                    $chatId, $manifestMsgId, $syncState, $version, $fullPath
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$pid", parentId);
            cmd.Parameters.AddWithValue("$name", node.Name);
            cmd.Parameters.AddWithValue("$nameLower", node.Name.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$isDir", node.IsDirectory ? 1 : 0);
            cmd.Parameters.AddWithValue("$size", node.Size);
            cmd.Parameters.AddWithValue("$attrs", (long)node.Attributes);
            cmd.Parameters.AddWithValue("$created", node.CreatedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$modified", node.ModifiedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$accessed", node.AccessedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$sha256", (object?)node.Sha256 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$chatId", node.TelegramChatId);
            cmd.Parameters.AddWithValue("$manifestMsgId", node.ManifestMessageId);
            cmd.Parameters.AddWithValue("$syncState", (int)node.SyncState);
            cmd.Parameters.AddWithValue("$version", node.Version);
            cmd.Parameters.AddWithValue("$fullPath", node.FullPath);

            node.Id = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            return node;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task UpdateNodeAsync(VirtualNode node, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE nodes SET
                    size = $size,
                    attributes = $attrs,
                    created_utc = $created,
                    modified_utc = $modified,
                    accessed_utc = $accessed,
                    sha256 = $sha256,
                    telegram_chat_id = $chatId,
                    manifest_message_id = $manifestMsgId,
                    sync_state = $syncState,
                    version = $version
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", node.Id);
            cmd.Parameters.AddWithValue("$size", node.Size);
            cmd.Parameters.AddWithValue("$attrs", (long)node.Attributes);
            cmd.Parameters.AddWithValue("$created", node.CreatedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$modified", node.ModifiedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$accessed", node.AccessedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$sha256", (object?)node.Sha256 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$chatId", node.TelegramChatId);
            cmd.Parameters.AddWithValue("$manifestMsgId", node.ManifestMessageId);
            cmd.Parameters.AddWithValue("$syncState", (int)node.SyncState);
            cmd.Parameters.AddWithValue("$version", node.Version);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task MoveOrRenameAsync(
        long nodeId,
        long newParentId,
        string newName,
        bool overwrite = false,
        CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            string newParentPath = "/";
            await using (var pCmd = conn.CreateCommand())
            {
                pCmd.Transaction = tx;
                pCmd.CommandText = "SELECT full_path FROM nodes WHERE id = $pid LIMIT 1;";
                pCmd.Parameters.AddWithValue("$pid", newParentId);
                var scalar = await pCmd.ExecuteScalarAsync(ct);
                if (scalar is string s)
                    newParentPath = s;
            }

            // Check collision
            await using (var cCmd = conn.CreateCommand())
            {
                cCmd.Transaction = tx;
                cCmd.CommandText = "SELECT id, is_directory FROM nodes WHERE parent_id = $pid AND name_lower = $nl AND id != $self LIMIT 1;";
                cCmd.Parameters.AddWithValue("$pid", newParentId);
                cCmd.Parameters.AddWithValue("$nl", newName.ToLowerInvariant());
                cCmd.Parameters.AddWithValue("$self", nodeId);
                await using var r = await cCmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    var existingId = r.GetInt64(0);
                    var existingIsDir = r.GetInt32(1) == 1;
                    await r.CloseAsync();

                    if (!overwrite || existingIsDir)
                        throw new IOException($"Já existe um item com o nome '{newName}'.");

                    await using var delCmd = conn.CreateCommand();
                    delCmd.Transaction = tx;
                    delCmd.CommandText = "DELETE FROM nodes WHERE id = $eid;";
                    delCmd.Parameters.AddWithValue("$eid", existingId);
                    await delCmd.ExecuteNonQueryAsync(ct);
                }
            }

            var newFullPath = PathHelper.CombineVirtualPath(newParentPath, newName);
            await using (var uCmd = conn.CreateCommand())
            {
                uCmd.Transaction = tx;
                uCmd.CommandText = """
                    UPDATE nodes SET
                        parent_id = $pid,
                        name = $name,
                        name_lower = $nl,
                        full_path = $fp,
                        modified_utc = $now
                    WHERE id = $id;
                    """;
                uCmd.Parameters.AddWithValue("$pid", newParentId);
                uCmd.Parameters.AddWithValue("$name", newName);
                uCmd.Parameters.AddWithValue("$nl", newName.ToLowerInvariant());
                uCmd.Parameters.AddWithValue("$fp", newFullPath);
                uCmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToFileTimeUtc());
                uCmd.Parameters.AddWithValue("$id", nodeId);
                await uCmd.ExecuteNonQueryAsync(ct);
            }

            await UpdateDescendantPathsAsync(conn, tx, nodeId, newFullPath, ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private static async Task UpdateDescendantPathsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long parentId,
        string parentFullPath,
        CancellationToken ct)
    {
        var children = new List<(long Id, string Name, bool IsDir)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id, name, is_directory FROM nodes WHERE parent_id = $pid;";
            cmd.Parameters.AddWithValue("$pid", parentId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                children.Add((r.GetInt64(0), r.GetString(1), r.GetInt32(2) == 1));
        }

        foreach (var child in children)
        {
            var childPath = PathHelper.CombineVirtualPath(parentFullPath, child.Name);
            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE nodes SET full_path = $fp WHERE id = $id;";
            upd.Parameters.AddWithValue("$fp", childPath);
            upd.Parameters.AddWithValue("$id", child.Id);
            await upd.ExecuteNonQueryAsync(ct);

            if (child.IsDir)
                await UpdateDescendantPathsAsync(conn, tx, child.Id, childPath, ct);
        }
    }

    public async Task DeleteNodeAsync(long nodeId, bool recursive, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            if (!recursive)
            {
                await using var check = conn.CreateCommand();
                check.CommandText = "SELECT COUNT(1) FROM nodes WHERE parent_id = $id;";
                check.Parameters.AddWithValue("$id", nodeId);
                var count = Convert.ToInt64(await check.ExecuteScalarAsync(ct));
                if (count > 0)
                    throw new IOException("O diretório não está vazio.");
            }

            await using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM nodes WHERE id = $id AND parent_id IS NOT NULL;";
            del.Parameters.AddWithValue("$id", nodeId);
            await del.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task SaveChunksAsync(long nodeId, IReadOnlyList<FileChunkInfo> chunks, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM chunks WHERE node_id = $nid;";
                del.Parameters.AddWithValue("$nid", nodeId);
                await del.ExecuteNonQueryAsync(ct);
            }

            foreach (var c in chunks)
            {
                c.NodeId = nodeId;
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO chunks (
                        node_id, chunk_index, offset, size, sha256,
                        telegram_chat_id, telegram_message_id, telegram_file_id,
                        telegram_remote_id, status, retry_count
                    )
                    VALUES (
                        $nid, $idx, $offset, $size, $sha256,
                        $chatId, $msgId, $fileId, $remoteId, $status, $retries
                    );
                    SELECT last_insert_rowid();
                    """;
                ins.Parameters.AddWithValue("$nid", nodeId);
                ins.Parameters.AddWithValue("$idx", c.ChunkIndex);
                ins.Parameters.AddWithValue("$offset", c.Offset);
                ins.Parameters.AddWithValue("$size", c.Size);
                ins.Parameters.AddWithValue("$sha256", c.Sha256);
                ins.Parameters.AddWithValue("$chatId", c.TelegramChatId);
                ins.Parameters.AddWithValue("$msgId", c.TelegramMessageId);
                ins.Parameters.AddWithValue("$fileId", c.TelegramFileId);
                ins.Parameters.AddWithValue("$remoteId", (object?)c.TelegramRemoteId ?? DBNull.Value);
                ins.Parameters.AddWithValue("$status", (int)c.Status);
                ins.Parameters.AddWithValue("$retries", c.RetryCount);
                c.Id = Convert.ToInt64(await ins.ExecuteScalarAsync(ct));
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task UpdateChunkAsync(FileChunkInfo chunk, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE chunks SET
                    sha256 = $sha256,
                    telegram_chat_id = $chatId,
                    telegram_message_id = $msgId,
                    telegram_file_id = $fileId,
                    telegram_remote_id = $remoteId,
                    status = $status,
                    retry_count = $retries
                WHERE node_id = $nid AND chunk_index = $idx;
                """;
            cmd.Parameters.AddWithValue("$sha256", chunk.Sha256);
            cmd.Parameters.AddWithValue("$chatId", chunk.TelegramChatId);
            cmd.Parameters.AddWithValue("$msgId", chunk.TelegramMessageId);
            cmd.Parameters.AddWithValue("$fileId", chunk.TelegramFileId);
            cmd.Parameters.AddWithValue("$remoteId", (object?)chunk.TelegramRemoteId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", (int)chunk.Status);
            cmd.Parameters.AddWithValue("$retries", chunk.RetryCount);
            cmd.Parameters.AddWithValue("$nid", chunk.NodeId);
            cmd.Parameters.AddWithValue("$idx", chunk.ChunkIndex);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<IReadOnlyList<FileChunkInfo>> GetChunksAsync(long nodeId, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            return await GetChunksInternalAsync(conn, nodeId, ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private static async Task<IReadOnlyList<FileChunkInfo>> GetChunksInternalAsync(
        SqliteConnection conn,
        long nodeId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM chunks WHERE node_id = $nid ORDER BY chunk_index ASC;";
        cmd.Parameters.AddWithValue("$nid", nodeId);
        var list = new List<FileChunkInfo>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(ReadChunk(r));
        return list;
    }

    public async Task<IReadOnlyList<VirtualNode>> GetRecentFilesAsync(int limit = 20, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT * FROM nodes
                WHERE is_directory = 0
                ORDER BY modified_utc DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$lim", limit);
            var list = new List<VirtualNode>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(ReadNode(r));
            return list;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<(long TotalBytes, long FileCount, long FolderCount)> GetUsageStatsAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    COALESCE(SUM(CASE WHEN is_directory = 0 THEN size ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_directory = 0 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN is_directory = 1 AND parent_id IS NOT NULL THEN 1 ELSE 0 END), 0)
                FROM nodes;
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
            return (0, 0, 0);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<string?> GetStateAsync(string key, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM app_state WHERE key = $k LIMIT 1;";
            cmd.Parameters.AddWithValue("$k", key);
            var result = await cmd.ExecuteScalarAsync(ct);
            return result as string;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task SetStateAsync(string key, string value, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_state (key, value) VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task UpsertCacheEntryAsync(CacheEntryInfo entry, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO cache_entries (cache_key, node_id, chunk_index, local_path, size, last_accessed_utc, created_utc, is_pinned)
                VALUES ($ck, $nid, $idx, $lp, $sz, $la, $cr, $pin)
                ON CONFLICT(cache_key) DO UPDATE SET
                    local_path = excluded.local_path,
                    size = excluded.size,
                    last_accessed_utc = excluded.last_accessed_utc,
                    is_pinned = excluded.is_pinned;
                """;
            cmd.Parameters.AddWithValue("$ck", entry.CacheKey);
            cmd.Parameters.AddWithValue("$nid", entry.NodeId);
            cmd.Parameters.AddWithValue("$idx", entry.ChunkIndex);
            cmd.Parameters.AddWithValue("$lp", entry.LocalPath);
            cmd.Parameters.AddWithValue("$sz", entry.Size);
            cmd.Parameters.AddWithValue("$la", entry.LastAccessedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$cr", entry.CreatedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$pin", entry.IsPinned ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<CacheEntryInfo?> GetCacheEntryAsync(string cacheKey, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM cache_entries WHERE cache_key = $ck LIMIT 1;";
            cmd.Parameters.AddWithValue("$ck", cacheKey);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? ReadCacheEntry(r) : null;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<IReadOnlyList<CacheEntryInfo>> GetCacheEntriesOrderedByLruAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM cache_entries ORDER BY is_pinned ASC, last_accessed_utc ASC;";
            var list = new List<CacheEntryInfo>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(ReadCacheEntry(r));
            return list;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task DeleteCacheEntryAsync(string cacheKey, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM cache_entries WHERE cache_key = $ck;";
            cmd.Parameters.AddWithValue("$ck", cacheKey);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task ClearAllCacheEntriesAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM cache_entries;";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task UpsertTransferAsync(TransferItem item, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO transfers (
                    id, node_id, direction, file_name, remote_path, local_source_path,
                    total_bytes, transferred_bytes, status, error_message,
                    completed_chunks, total_chunks, created_utc, updated_utc
                )
                VALUES (
                    $id, $nid, $dir, $fn, $rp, $lp,
                    $tot, $tr, $st, $err, $cc, $tc, $cr, $up
                )
                ON CONFLICT(id) DO UPDATE SET
                    node_id = excluded.node_id,
                    transferred_bytes = excluded.transferred_bytes,
                    status = excluded.status,
                    error_message = excluded.error_message,
                    completed_chunks = excluded.completed_chunks,
                    total_chunks = excluded.total_chunks,
                    updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$nid", item.NodeId);
            cmd.Parameters.AddWithValue("$dir", (int)item.Direction);
            cmd.Parameters.AddWithValue("$fn", item.FileName);
            cmd.Parameters.AddWithValue("$rp", item.RemotePath);
            cmd.Parameters.AddWithValue("$lp", (object?)item.LocalSourcePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tot", item.TotalBytes);
            cmd.Parameters.AddWithValue("$tr", item.TransferredBytes);
            cmd.Parameters.AddWithValue("$st", (int)item.Status);
            cmd.Parameters.AddWithValue("$err", (object?)item.ErrorMessage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cc", item.CompletedChunks);
            cmd.Parameters.AddWithValue("$tc", item.TotalChunks);
            cmd.Parameters.AddWithValue("$cr", item.CreatedUtc.ToFileTimeUtc());
            cmd.Parameters.AddWithValue("$up", item.UpdatedUtc.ToFileTimeUtc());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<IReadOnlyList<TransferItem>> GetTransfersAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM transfers ORDER BY created_utc DESC;";
            var list = new List<TransferItem>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new TransferItem
                {
                    Id = r.GetString(r.GetOrdinal("id")),
                    NodeId = r.GetInt64(r.GetOrdinal("node_id")),
                    Direction = (TransferDirection)r.GetInt32(r.GetOrdinal("direction")),
                    FileName = r.GetString(r.GetOrdinal("file_name")),
                    RemotePath = r.GetString(r.GetOrdinal("remote_path")),
                    LocalSourcePath = r.IsDBNull(r.GetOrdinal("local_source_path")) ? null : r.GetString(r.GetOrdinal("local_source_path")),
                    TotalBytes = r.GetInt64(r.GetOrdinal("total_bytes")),
                    TransferredBytes = r.GetInt64(r.GetOrdinal("transferred_bytes")),
                    Status = (TransferStatus)r.GetInt32(r.GetOrdinal("status")),
                    ErrorMessage = r.IsDBNull(r.GetOrdinal("error_message")) ? null : r.GetString(r.GetOrdinal("error_message")),
                    CompletedChunks = r.GetInt32(r.GetOrdinal("completed_chunks")),
                    TotalChunks = r.GetInt32(r.GetOrdinal("total_chunks")),
                    CreatedUtc = DateTime.FromFileTimeUtc(r.GetInt64(r.GetOrdinal("created_utc"))),
                    UpdatedUtc = DateTime.FromFileTimeUtc(r.GetInt64(r.GetOrdinal("updated_utc")))
                });
            }
            return list;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task DeleteCompletedTransfersAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM transfers WHERE status IN (3, 5);";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private sealed class MetadataSnapshot
    {
        public int FormatVersion { get; set; } = 1;
        public DateTime ExportedUtc { get; set; } = DateTime.UtcNow;
        public List<VirtualNode> Nodes { get; set; } = new();
    }

    public async Task<string> ExportSnapshotJsonAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            var nodes = new List<VirtualNode>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM nodes ORDER BY id ASC;";
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                    nodes.Add(ReadNode(r));
            }

            foreach (var node in nodes.Where(n => !n.IsDirectory))
                node.Chunks = (await GetChunksInternalAsync(conn, node.Id, ct)).ToList();

            var snapshot = new MetadataSnapshot { Nodes = nodes };
            return JsonSerializer.Serialize(snapshot);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task ImportSnapshotJsonAsync(string json, CancellationToken ct = default)
    {
        var snapshot = JsonSerializer.Deserialize<MetadataSnapshot>(json);
        if (snapshot == null || snapshot.Nodes.Count == 0)
            return;

        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenConnectionAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            await using (var clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM chunks; DELETE FROM nodes;";
                await clear.ExecuteNonQueryAsync(ct);
            }

            // Insert preserving original IDs
            foreach (var n in snapshot.Nodes.OrderBy(x => x.ParentId.HasValue ? 1 : 0).ThenBy(x => x.Id))
            {
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO nodes (
                        id, parent_id, name, name_lower, is_directory, size, attributes,
                        created_utc, modified_utc, accessed_utc, sha256,
                        telegram_chat_id, manifest_message_id, sync_state, version, full_path
                    )
                    VALUES (
                        $id, $pid, $name, $nl, $isDir, $size, $attrs,
                        $cr, $mod, $acc, $sha, $chatId, $mId, $sync, $ver, $fp
                    );
                    """;
                ins.Parameters.AddWithValue("$id", n.Id);
                ins.Parameters.AddWithValue("$pid", (object?)n.ParentId ?? DBNull.Value);
                ins.Parameters.AddWithValue("$name", n.Name);
                ins.Parameters.AddWithValue("$nl", n.Name.ToLowerInvariant());
                ins.Parameters.AddWithValue("$isDir", n.IsDirectory ? 1 : 0);
                ins.Parameters.AddWithValue("$size", n.Size);
                ins.Parameters.AddWithValue("$attrs", (long)n.Attributes);
                ins.Parameters.AddWithValue("$cr", n.CreatedUtc.ToFileTimeUtc());
                ins.Parameters.AddWithValue("$mod", n.ModifiedUtc.ToFileTimeUtc());
                ins.Parameters.AddWithValue("$acc", n.AccessedUtc.ToFileTimeUtc());
                ins.Parameters.AddWithValue("$sha", (object?)n.Sha256 ?? DBNull.Value);
                ins.Parameters.AddWithValue("$chatId", n.TelegramChatId);
                ins.Parameters.AddWithValue("$mId", n.ManifestMessageId);
                ins.Parameters.AddWithValue("$sync", (int)n.SyncState);
                ins.Parameters.AddWithValue("$ver", n.Version);
                ins.Parameters.AddWithValue("$fp", n.FullPath);
                await ins.ExecuteNonQueryAsync(ct);

                foreach (var c in n.Chunks)
                {
                    await using var cins = conn.CreateCommand();
                    cins.Transaction = tx;
                    cins.CommandText = """
                        INSERT INTO chunks (
                            node_id, chunk_index, offset, size, sha256,
                            telegram_chat_id, telegram_message_id, telegram_file_id,
                            telegram_remote_id, status, retry_count
                        )
                        VALUES ($nid, $idx, $off, $sz, $sha, $cid, $mid, $fid, $rid, $st, $rc);
                        """;
                    cins.Parameters.AddWithValue("$nid", n.Id);
                    cins.Parameters.AddWithValue("$idx", c.ChunkIndex);
                    cins.Parameters.AddWithValue("$off", c.Offset);
                    cins.Parameters.AddWithValue("$sz", c.Size);
                    cins.Parameters.AddWithValue("$sha", c.Sha256);
                    cins.Parameters.AddWithValue("$cid", c.TelegramChatId);
                    cins.Parameters.AddWithValue("$mid", c.TelegramMessageId);
                    cins.Parameters.AddWithValue("$fid", c.TelegramFileId);
                    cins.Parameters.AddWithValue("$rid", (object?)c.TelegramRemoteId ?? DBNull.Value);
                    cins.Parameters.AddWithValue("$st", (int)c.Status);
                    cins.Parameters.AddWithValue("$rc", c.RetryCount);
                    await cins.ExecuteNonQueryAsync(ct);
                }
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private static VirtualNode ReadNode(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        ParentId = r.IsDBNull(r.GetOrdinal("parent_id")) ? null : r.GetInt64(r.GetOrdinal("parent_id")),
        Name = r.GetString(r.GetOrdinal("name")),
        IsDirectory = r.GetInt32(r.GetOrdinal("is_directory")) == 1,
        Size = r.GetInt64(r.GetOrdinal("size")),
        Attributes = (uint)r.GetInt64(r.GetOrdinal("attributes")),
        CreatedUtc = DateTime.FromFileTimeUtc(r.GetInt64(r.GetOrdinal("created_utc"))),
        ModifiedUtc = DateTime.FromFileTimeUtc(r.GetInt64(r.GetOrdinal("modified_utc"))),
        AccessedUtc = DateTime.FromFileTimeUtc(r.GetInt64(r.GetOrdinal("accessed_utc"))),
        Sha256 = r.IsDBNull(r.GetOrdinal("sha256")) ? null : r.GetString(r.GetOrdinal("sha256")),
        TelegramChatId = r.GetInt64(r.GetOrdinal("telegram_chat_id")),
        ManifestMessageId = r.GetInt64(r.GetOrdinal("manifest_message_id")),
        SyncState = (NodeSyncState)r.GetInt32(r.GetOrdinal("sync_state")),
        Version = r.GetInt64(r.GetOrdinal("version")),
        FullPath = r.GetString(r.GetOrdinal("full_path"))
    };

    private static FileChunkInfo ReadChunk(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        NodeId = r.GetInt64(r.GetOrdinal("node_id")),
        ChunkIndex = r.GetInt32(r.GetOrdinal("chunk_index")),
        Offset = r.GetInt64(r.GetOrdinal("offset")),
        Size = r.GetInt64(r.GetOrdinal("size")),
        Sha256 = r.GetString(r.GetOrdinal("sha256")),
        TelegramChatId = r.GetInt64(r.GetOrdinal("telegram_chat_id")),
        TelegramMessageId = r.GetInt64(r.GetOrdinal("telegram_message_id")),
        TelegramFileId = r.GetInt32(r.GetOrdinal("telegram_file_id")),
        TelegramRemoteId = r.IsDBNull(r.GetOrdinal("telegram_remote_id")) ? null : r.GetString(r.GetOrdinal("telegram_remote_id")),
        Status = (ChunkStatus)r.GetInt32(r.GetOrdinal("status")),
        RetryCount = r.GetInt32(r.GetOrdinal("retry_count"))
    };

    private static CacheEntryInfo ReadCacheEntry(SqliteDataReader r) => new()
    {
        CacheKey = r.GetString(r.GetOrdinal("cache_key")),
        NodeId = r.GetInt64(r.GetOrdinal("node_id")),
        ChunkIndex = r.GetInt32(r.GetOrdinal("chunk_index")),
        LocalPath = r.GetString(r.GetOrdinal("local_path")),
        Size = r.GetInt64(r.GetOrdinal("size")),
        LastAccessedUtc = DateTime.FromFileTimeUtc(r.GetInt64(r.GetOrdinal("last_accessed_utc"))),
        CreatedUtc = DateTime.FromFileTimeUtc(r.GetInt64(r.GetOrdinal("created_utc"))),
        IsPinned = r.GetInt32(r.GetOrdinal("is_pinned")) == 1
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dbLock.Dispose();
    }
}
