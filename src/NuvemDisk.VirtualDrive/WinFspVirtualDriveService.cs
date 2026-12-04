using System.Runtime.InteropServices;
using Fsp;
using Microsoft.Win32;
using NuvemDisk.Core.Interfaces;

namespace NuvemDisk.VirtualDrive;

public sealed class WinFspVirtualDriveService : IVirtualDriveService
{
    private readonly IMetadataRepository _repository;
    private readonly IStorageEngine _storage;
    private readonly ICacheManager _cache;
    private readonly ISafeLogger _logger;
    private readonly SemaphoreSlim _mountLock = new(1, 1);

    private FileSystemHost? _host;
    private NuvemDiskFileSystem? _fs;
    private bool _disposed;

    public bool IsMounted { get; private set; }
    public char MountedDriveLetter { get; private set; }
    public string? LastMountError { get; private set; }

    public event EventHandler<bool>? MountStateChanged;

    public WinFspVirtualDriveService(
        IMetadataRepository repository,
        IStorageEngine storage,
        ICacheManager cache,
        ISafeLogger logger)
    {
        _repository = repository;
        _storage = storage;
        _cache = cache;
        _logger = logger;
    }

    public bool IsWinFspInstalled(out string? versionInfo)
    {
        versionInfo = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\WinFsp")
                ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WinFsp");

            if (key?.GetValue("InstallDir") is string installDir && !string.IsNullOrEmpty(installDir))
            {
                var dllPath = Path.Combine(installDir, "bin", "winfsp-x64.dll");
                if (File.Exists(dllPath))
                {
                    versionInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(dllPath).FileVersion ?? "Instalado";
                    return true;
                }
            }

            var defaultDll = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "WinFsp", "bin", "winfsp-x64.dll");

            if (File.Exists(defaultDll))
            {
                versionInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(defaultDll).FileVersion ?? "Instalado";
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("VirtualDrive", $"Erro verificando instalação do WinFsp: {ex.Message}");
        }

        return false;
    }

    public async Task MountAsync(
        char driveLetter,
        string volumeLabel,
        long virtualCapacityBytes,
        CancellationToken ct = default)
    {
        await _mountLock.WaitAsync(ct);
        try
        {
            if (IsMounted)
                await UnmountInternalAsync();

            LastMountError = null;
            driveLetter = char.ToUpperInvariant(driveLetter);

            if (!IsWinFspInstalled(out _))
            {
                LastMountError = "WinFsp não está instalado no sistema. Instale o WinFsp para montar a unidade virtual.";
                throw new InvalidOperationException(LastMountError);
            }

            var mountPoint = $"{driveLetter}:";
            if (Directory.Exists(mountPoint + "\\"))
            {
                LastMountError = $"A letra de unidade {mountPoint} já está em uso no Windows.";
                throw new IOException(LastMountError);
            }

            // Ensure WinFsp native DLL directory is resolvable
            EnsureWinFspDllSearchPath();

            _fs = new NuvemDiskFileSystem(
                _repository,
                _storage,
                _cache,
                _logger,
                volumeLabel,
                virtualCapacityBytes);

            _host = new FileSystemHost(_fs)
            {
                FileSystemName = "NuvemDisk",
                FileInfoTimeout = 1000
            };

            int status = _host.Mount(mountPoint, null, true, 0);
            if (status < 0)
            {
                LastMountError = $"Falha ao montar unidade {mountPoint} via WinFsp (NTSTATUS: 0x{status:X8}).";
                _host.Dispose();
                _host = null;
                _fs = null;
                throw new IOException(LastMountError);
            }

            MountedDriveLetter = driveLetter;
            IsMounted = true;
            _logger.Info("VirtualDrive", $"Unidade '{volumeLabel} ({mountPoint})' montada com capacidade virtual de {virtualCapacityBytes} bytes.");
            MountStateChanged?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            LastMountError = ex.Message;
            _logger.Error("VirtualDrive", "Falha ao montar unidade virtual", ex);
            throw;
        }
        finally
        {
            _mountLock.Release();
        }
    }

    public async Task UnmountAsync()
    {
        await _mountLock.WaitAsync();
        try
        {
            await UnmountInternalAsync();
        }
        finally
        {
            _mountLock.Release();
        }
    }

    public void UpdateVirtualCapacity(long virtualCapacityBytes)
    {
        _fs?.UpdateVirtualCapacity(virtualCapacityBytes);
    }

    private Task UnmountInternalAsync()
    {
        if (_host != null)
        {
            try
            {
                _host.Unmount();
                _host.Dispose();
            }
            catch (Exception ex)
            {
                _logger.Warn("VirtualDrive", $"Aviso ao desmontar unidade: {ex.Message}");
            }
            _host = null;
            _fs = null;
        }

        if (IsMounted)
        {
            IsMounted = false;
            MountStateChanged?.Invoke(this, false);
        }

        return Task.CompletedTask;
    }

    private static void EnsureWinFspDllSearchPath()
    {
        var binPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "WinFsp", "bin");
        if (Directory.Exists(binPath))
        {
            var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            if (!current.Contains(binPath, StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable("PATH", $"{binPath};{current}");
            SetDllDirectory(binPath);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnmountInternalAsync().GetAwaiter().GetResult();
        _mountLock.Dispose();
    }
}
