using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using NuvemDisk.Cache;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Services;
using NuvemDisk.Database;
using NuvemDisk.Security;
using NuvemDisk.Storage;
using NuvemDisk.Telegram;
using NuvemDisk.VirtualDrive;
using Wpf.Ui.Appearance;

namespace NuvemDisk.App.Services;

public sealed class AppController : IAsyncDisposable
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryName = "NuvemDisk";

    public ISafeLogger Logger { get; }
    public ISecurityService Security { get; }
    public SettingsService SettingsService { get; }
    public IMetadataRepository Repository { get; }
    public ICacheManager Cache { get; }
    public ITelegramClientService Telegram { get; }
    public IStorageEngine Storage { get; }
    public ITransferManager Transfers { get; }
    public IVirtualDriveService VirtualDrive { get; }

    private readonly CancellationTokenSource _appCts = new();
    private Task? _reconnectLoopTask;
    private bool _userDisconnected;

    public event EventHandler<string>? ToastRequested;

    public AppController()
    {
        Logger = new SafeLogger();
        Security = new SecurityService();
        SettingsService = new SettingsService();
        var s = SettingsService.Current;

        Repository = new SqliteMetadataRepository();
        Cache = new LocalCacheManager(Repository, Logger, s.CacheDirectory, s.MaxCacheBytes);
        Telegram = new TdLibTelegramService(Security, Logger);
        Storage = new ChunkedStorageEngine(Repository, Telegram, Cache, Security, SettingsService, Logger);
        Transfers = new TransferManager(Storage, Repository, Logger, s.MaxConcurrentTransfers);
        VirtualDrive = new WinFspVirtualDriveService(Repository, Storage, Cache, Logger);

        Telegram.ConnectionStateChanged += OnTelegramStateChanged;
        SettingsService.SettingsChanged += OnSettingsChanged;
    }

    public async Task InitializeAsync()
    {
        Logger.Info("App", "Inicializando NuvemDisk...");
        await Repository.InitializeAsync(_appCts.Token);
        await Transfers.LoadPersistedAsync(_appCts.Token);

        ApplyTheme(SettingsService.Current.Theme);

        // Auto-connect if Telegram API credentials are already saved securely via DPAPI
        var creds = Security.LoadTelegramCredentials();
        if (creds is { IsValid: true })
        {
            _userDisconnected = false;
            try
            {
                await Telegram.InitializeAndConnectAsync(creds, _appCts.Token);
            }
            catch (Exception ex)
            {
                Logger.Warn("App", $"Falha ao reconectar automaticamente na inicialização: {ex.Message}");
            }
        }

        _reconnectLoopTask = Task.Run(() => ReconnectMonitorLoopAsync(_appCts.Token));
    }

    public async Task ConnectTelegramAsync(int apiId, string apiHash)
    {
        var creds = new TelegramCredentials { ApiId = apiId, ApiHash = apiHash.Trim() };
        if (!creds.IsValid)
            throw new ArgumentException("API ID ou API Hash inválido. Verifique os dados de my.telegram.org.");

        _userDisconnected = false;
        Security.SaveTelegramCredentials(creds);
        await Telegram.InitializeAndConnectAsync(creds, _appCts.Token);
    }

    public async Task DisconnectTelegramAsync(bool wipeSession = false)
    {
        _userDisconnected = true;
        await UnmountDriveAsync();
        await Telegram.LogOutAsync(wipeLocalSession: wipeSession, _appCts.Token);
        if (wipeSession)
            Security.ClearTelegramCredentials();
        NotifyUser("Conta Telegram desconectada com segurança.");
    }

    public async Task MountDriveAsync()
    {
        var s = SettingsService.Current;
        await VirtualDrive.MountAsync(s.DriveLetter, s.VolumeLabel, s.VirtualCapacityBytes, _appCts.Token);
        NotifyUser($"Unidade {s.VolumeLabel} ({s.DriveLetter}:) montada no Windows.");
    }

    public async Task UnmountDriveAsync()
    {
        if (VirtualDrive.IsMounted)
        {
            await VirtualDrive.UnmountAsync();
            NotifyUser("Unidade virtual desmontada.");
        }
    }

    public void OpenInExplorer()
    {
        var letter = VirtualDrive.IsMounted
            ? VirtualDrive.MountedDriveLetter
            : SettingsService.Current.DriveLetter;
        var path = $"{letter}:\\";
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"A unidade {path} não está montada no momento.");

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = path,
            UseShellExecute = true
        });
    }

    public async Task<VolumeStatistics> GetVolumeStatisticsAsync()
    {
        var s = SettingsService.Current;
        var (usedBytes, fileCount, folderCount) = await Repository.GetUsageStatsAsync();
        return new VolumeStatistics
        {
            VirtualCapacityBytes = s.VirtualCapacityBytes,
            UsedBytes = usedBytes,
            TotalFiles = fileCount,
            TotalFolders = folderCount,
            CacheUsedBytes = Cache.GetCacheUsedBytes(),
            CacheLimitBytes = s.MaxCacheBytes
        };
    }

    public void ApplySettings(AppSettings updated)
    {
        var prev = SettingsService.Current;
        SettingsService.Save(updated);
        SetStartupWithWindows(updated.StartWithWindows);

        if (prev.VirtualCapacityBytes != updated.VirtualCapacityBytes)
            VirtualDrive.UpdateVirtualCapacity(updated.VirtualCapacityBytes);
    }

    public static void ApplyTheme(AppThemeMode mode)
    {
        var appTheme = mode switch
        {
            AppThemeMode.Light => ApplicationTheme.Light,
            AppThemeMode.Dark => ApplicationTheme.Dark,
            _ => IsWindowsDarkMode() ? ApplicationTheme.Dark : ApplicationTheme.Light
        };
        ApplicationThemeManager.Apply(appTheme);
    }

    private static bool IsWindowsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 0;
        }
        catch { }
        return true;
    }

    public void SetStartupWithWindows(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            if (key == null) return;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                    key.SetValue(AppRegistryName, $"\"{exePath}\" --minimized");
            }
            else
            {
                key.DeleteValue(AppRegistryName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("App", $"Não foi possível atualizar inicialização com Windows: {ex.Message}");
        }
    }

    private async void OnTelegramStateChanged(object? sender, TelegramConnectionState state)
    {
        if (state != TelegramConnectionState.Connected)
            return;

        try
        {
            var s = SettingsService.Current;
            var channelId = await Telegram.EnsurePrivateStorageChannelAsync(
                s.StorageChannelTitle ?? "NuvemDisk Storage",
                s.StorageChannelId,
                _appCts.Token);

            if (s.StorageChannelId != channelId)
            {
                s.StorageChannelId = channelId;
                SettingsService.Save(s);
            }

            // If local DB has only root, check if a backup snapshot exists in Telegram channel
            var stats = await Repository.GetUsageStatsAsync(_appCts.Token);
            if (stats.FileCount == 0 && stats.FolderCount == 0)
            {
                await Storage.RestoreMetadataSnapshotFromTelegramAsync(_appCts.Token);
            }

            if (s.AutoMountOnConnect && !VirtualDrive.IsMounted)
            {
                await MountDriveAsync();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("App", $"Aviso pós-conexão Telegram: {ex.Message}");
        }
    }

    private void OnSettingsChanged(object? sender, AppSettings s)
    {
        Cache.Configure(s.CacheDirectory, s.MaxCacheBytes);
        Transfers.SetMaxConcurrency(s.MaxConcurrentTransfers);
        VirtualDrive.UpdateVirtualCapacity(s.VirtualCapacityBytes);
        ApplyTheme(s.Theme);
    }

    private async Task ReconnectMonitorLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (_userDisconnected || !SettingsService.Current.AutoReconnect)
                continue;

            if (Telegram.State is TelegramConnectionState.Disconnected or TelegramConnectionState.Error)
            {
                var creds = Security.LoadTelegramCredentials();
                if (creds is { IsValid: true })
                {
                    try
                    {
                        Logger.Info("App", "Tentando reconexão automática ao Telegram...");
                        await Telegram.InitializeAndConnectAsync(creds, ct);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("App", $"Reconexão falhou: {ex.Message}");
                    }
                }
            }
        }
    }

    private void NotifyUser(string message)
    {
        if (SettingsService.Current.EnableNotifications)
            ToastRequested?.Invoke(this, message);
    }

    public async ValueTask DisposeAsync()
    {
        _appCts.Cancel();
        if (_reconnectLoopTask != null)
        {
            try { await _reconnectLoopTask; } catch { }
        }

        await UnmountDriveAsync();
        VirtualDrive.Dispose();
        (Transfers as IDisposable)?.Dispose();
        await Telegram.DisposeAsync();
        Repository.Dispose();
        _appCts.Dispose();
    }
}
