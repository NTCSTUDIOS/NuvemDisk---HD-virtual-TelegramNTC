using NuvemDisk.Core.Models;
using NuvemDisk.Database;
using Xunit;

namespace NuvemDisk.Tests;

public sealed class DatabaseAndRecoveryTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "NuvemDiskTests_Db_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DirectoryCrud_MoveRename_AndSnapshotRecovery_ShouldWorkEndToEnd()
    {
        var dbPath = Path.Combine(_tempRoot, "meta1.db");
        using var repo = new SqliteMetadataRepository(dbPath);
        await repo.InitializeAsync();
        var root = await repo.EnsureRootAsync();

        var folderA = await repo.CreateNodeAsync(new VirtualNode
        {
            ParentId = root.Id,
            Name = "Documentos",
            IsDirectory = true,
            Attributes = (uint)FileAttributes.Directory
        });

        var subFolder = await repo.CreateNodeAsync(new VirtualNode
        {
            ParentId = folderA.Id,
            Name = "Projetos",
            IsDirectory = true,
            Attributes = (uint)FileAttributes.Directory
        });

        var file = await repo.CreateNodeAsync(new VirtualNode
        {
            ParentId = subFolder.Id,
            Name = "Relatorio.pdf",
            IsDirectory = false,
            Size = 4096,
            Attributes = (uint)FileAttributes.Archive,
            SyncState = NodeSyncState.Synced
        });

        // Case-insensitive resolution
        var resolved = await repo.ResolvePathAsync("/documentos/projetos/relatorio.pdf");
        Assert.NotNull(resolved);
        Assert.Equal(file.Id, resolved.Id);

        // Rename parent folder and verify descendant full path updated
        await repo.MoveOrRenameAsync(folderA.Id, root.Id, "Arquivos");
        var movedFile = await repo.ResolvePathAsync("/Arquivos/Projetos/Relatorio.pdf");
        Assert.NotNull(movedFile);
        Assert.Equal("/Arquivos/Projetos/Relatorio.pdf", movedFile.FullPath);

        // Non-empty directory delete without recursive should throw
        await Assert.ThrowsAsync<IOException>(() => repo.DeleteNodeAsync(folderA.Id, recursive: false));

        // Usage stats check
        var stats = await repo.GetUsageStatsAsync();
        Assert.Equal(4096, stats.TotalBytes);
        Assert.Equal(1, stats.FileCount);
        Assert.Equal(2, stats.FolderCount);

        // Snapshot export and recovery into brand new DB
        var snapshotJson = await repo.ExportSnapshotJsonAsync();
        var dbPath2 = Path.Combine(_tempRoot, "meta2.db");
        using var recoveredRepo = new SqliteMetadataRepository(dbPath2);
        await recoveredRepo.InitializeAsync();
        await recoveredRepo.ImportSnapshotJsonAsync(snapshotJson);

        var recoveredFile = await recoveredRepo.ResolvePathAsync("/Arquivos/Projetos/Relatorio.pdf");
        Assert.NotNull(recoveredFile);
        Assert.Equal(4096, recoveredFile.Size);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }
}
