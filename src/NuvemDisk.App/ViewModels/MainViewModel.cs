using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NuvemDisk.App.Services;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Utilities;

namespace NuvemDisk.App.ViewModels;

public sealed partial class TransferRowViewModel : ObservableObject
{
    public string Id { get; }
    public long NodeId { get; }

    [ObservableProperty] private string _fileName = string.Empty;
    [ObservableProperty] private string _directionText = string.Empty;
    [ObservableProperty] private string _sizeText = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _speedText = "0 B/s";
    [ObservableProperty] private string _etaText = "—";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private bool _canRetry;

    public TransferRowViewModel(TransferItem item)
    {
        Id = item.Id;
        NodeId = item.NodeId;
        UpdateFrom(item);
    }

    public void UpdateFrom(TransferItem item)
    {
        FileName = item.FileName;
        DirectionText = item.Direction == TransferDirection.Upload ? "Envio" : "Download";
        SizeText = $"{ByteFormatter.FormatBytes(item.TransferredBytes)} / {ByteFormatter.FormatBytes(item.TotalBytes)}";
        ProgressPercent = item.ProgressPercent;
        SpeedText = item.Status == TransferStatus.Running ? ByteFormatter.FormatSpeed(item.BytesPerSecond) : "—";
        EtaText = item.Status == TransferStatus.Running ? ByteFormatter.FormatEta(item.EstimatedRemaining) : "—";
        ErrorMessage = item.ErrorMessage;
        StatusText = item.Status switch
        {
            TransferStatus.Queued => "Na fila",
            TransferStatus.Running => item.Direction == TransferDirection.Upload ? "Enviando..." : "Baixando...",
            TransferStatus.Paused => "Pausado",
            TransferStatus.Completed => "Concluído",
            TransferStatus.Failed => $"Erro: {item.ErrorMessage}",
            TransferStatus.Cancelled => "Cancelado",
            _ => item.Status.ToString()
        };

        CanPause = item.Status is TransferStatus.Running or TransferStatus.Queued;
        CanResume = item.Status == TransferStatus.Paused;
        CanCancel = item.Status is TransferStatus.Running or TransferStatus.Queued or TransferStatus.Paused;
        CanRetry = item.Status is TransferStatus.Failed or TransferStatus.Cancelled;
    }
}

public sealed partial class RecentFileRowViewModel : ObservableObject
{
    public long NodeId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string ModifiedText { get; init; } = string.Empty;
    public string SyncStatusText { get; init; } = string.Empty;
    public VirtualNode Node { get; init; } = null!;
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppController _controller;
    private readonly DispatcherTimer _refreshTimer;

    public ObservableCollection<TransferRowViewModel> Transfers { get; } = new();
    public ObservableCollection<RecentFileRowViewModel> RecentFiles { get; } = new();
    public ObservableCollection<char> AvailableDriveLetters { get; } = new();
    public ObservableCollection<string> CapacityPresets { get; } = new()
    {
        "1 TB", "10 TB", "100 TB", "500 TB", "1 PB"
    };

    // Connection & Account
    [ObservableProperty] private string _connectionStatusText = "Desconectado";
    [ObservableProperty] private string _connectionBadgeColor = "#888888";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isWaitingForQr;
    [ObservableProperty] private bool _isWaitingForPassword;
    [ObservableProperty] private string _accountNameText = "Nenhuma conta conectada";
    [ObservableProperty] private string _accountDetailText = "Conecte sua conta Telegram via QR Code";
    [ObservableProperty] private string _channelInfoText = "Canal privado: será criado ao conectar";

    // Credentials & QR Login
    [ObservableProperty] private string _apiIdInput = string.Empty;
    [ObservableProperty] private string _apiHashInput = string.Empty;
    [ObservableProperty] private BitmapImage? _qrCodeImage;
    [ObservableProperty] private string _qrStatusMessage = "Informe seu API ID e API Hash (my.telegram.org) e clique em Conectar.";
    [ObservableProperty] private string _loginErrorMessage = string.Empty;

    // Virtual Drive & Stats
    [ObservableProperty] private bool _isDriveMounted;
    [ObservableProperty] private string _driveStatusText = "Unidade T: desmontada";
    [ObservableProperty] private string _mountButtonText = "Montar Unidade";
    [ObservableProperty] private bool _isWinFspInstalled;
    [ObservableProperty] private bool _showWinFspWarning;
    [ObservableProperty] private string _winFspStatusText = "Verificando WinFsp...";
    [ObservableProperty] private string _virtualCapacityText = "1 PB";
    [ObservableProperty] private string _usedSpaceText = "0 B";
    [ObservableProperty] private string _estimatedFreeSpaceText = "1 PB";
    [ObservableProperty] private double _usedSpacePercent;
    [ObservableProperty] private string _capacityDisclaimerText =
        "Capacidade virtual configurável (não representa espaço físico garantido pelo Telegram).";
    [ObservableProperty] private string _fileCountSummaryText = "0 arquivos · 0 pastas";

    // Transfers & Cache
    [ObservableProperty] private int _activeUploadsCount;
    [ObservableProperty] private int _activeDownloadsCount;
    [ObservableProperty] private string _transferSpeedText = "0 B/s";
    [ObservableProperty] private string _cacheUsageText = "0 B / 10 GB";
    [ObservableProperty] private double _cacheUsagePercent;

    // Settings bindings
    [ObservableProperty] private char _selectedDriveLetter = 'T';
    [ObservableProperty] private string _selectedCapacityPreset = "1 PB";
    [ObservableProperty] private string _cacheDirectoryInput = string.Empty;
    [ObservableProperty] private double _maxCacheGbInput = 10;
    [ObservableProperty] private int _maxConcurrentTransfersInput = 3;
    [ObservableProperty] private bool _startWithWindowsInput;
    [ObservableProperty] private bool _autoMountOnConnectInput = true;
    [ObservableProperty] private bool _autoReconnectInput = true;
    [ObservableProperty] private bool _enableNotificationsInput = true;
    [ObservableProperty] private int _selectedThemeIndex; // 0 System, 1 Light, 2 Dark
    [ObservableProperty] private string _statusBannerMessage = string.Empty;

    public MainViewModel(AppController controller)
    {
        _controller = controller;
        LoadAvailableDriveLetters();
        LoadSettingsIntoView();

        var existingCreds = _controller.Security.LoadTelegramCredentials();
        if (existingCreds != null)
        {
            ApiIdInput = existingCreds.ApiId.ToString();
            ApiHashInput = existingCreds.ApiHash;
        }

        _controller.Telegram.ConnectionStateChanged += (_, _) => RunOnUi(RefreshConnectionState);
        _controller.Telegram.AccountUpdated += (_, _) => RunOnUi(RefreshAccountInfo);
        _controller.Telegram.QrCodeUpdated += (_, qr) => RunOnUi(() => UpdateQrImage(qr));
        _controller.Telegram.ErrorOccurred += (_, err) => RunOnUi(() => LoginErrorMessage = err);
        _controller.VirtualDrive.MountStateChanged += (_, _) => RunOnUi(RefreshDriveStatus);
        _controller.Transfers.TransferAdded += (_, item) => RunOnUi(() => UpsertTransferRow(item));
        _controller.Transfers.TransferUpdated += (_, item) => RunOnUi(() => UpsertTransferRow(item));
        _controller.Transfers.TransfersReloaded += (_, _) => RunOnUi(ReloadTransfersList);
        _controller.Storage.StorageChanged += (_, _) => RunOnUi(() => _ = RefreshStatsAndRecentAsync());
        _controller.Cache.CacheChanged += (_, _) => RunOnUi(() => _ = RefreshStatsAndRecentAsync());

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += async (_, _) => await RefreshLiveTickAsync();
        _refreshTimer.Start();

        RefreshWinFspStatus();
        RefreshConnectionState();
        RefreshAccountInfo();
        RefreshDriveStatus();
        ReloadTransfersList();
        _ = RefreshStatsAndRecentAsync();
    }

    private void LoadAvailableDriveLetters()
    {
        AvailableDriveLetters.Clear();
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var currentLetter = _controller.SettingsService.Current.DriveLetter;
        for (char c = 'D'; c <= 'Z'; c++)
        {
            if (!used.Contains(c) || c == currentLetter)
                AvailableDriveLetters.Add(c);
        }
    }

    private void LoadSettingsIntoView()
    {
        var s = _controller.SettingsService.Current;
        SelectedDriveLetter = s.DriveLetter;
        SelectedCapacityPreset = BytesToPreset(s.VirtualCapacityBytes);
        CacheDirectoryInput = s.CacheDirectory;
        MaxCacheGbInput = Math.Round(s.MaxCacheBytes / (1024.0 * 1024 * 1024), 1);
        MaxConcurrentTransfersInput = s.MaxConcurrentTransfers;
        StartWithWindowsInput = s.StartWithWindows;
        AutoMountOnConnectInput = s.AutoMountOnConnect;
        AutoReconnectInput = s.AutoReconnect;
        EnableNotificationsInput = s.EnableNotifications;
        SelectedThemeIndex = (int)s.Theme;
    }

    private async Task RefreshLiveTickAsync()
    {
        ActiveUploadsCount = _controller.Transfers.ActiveUploadsCount;
        ActiveDownloadsCount = _controller.Transfers.ActiveDownloadsCount;
        TransferSpeedText = ByteFormatter.FormatSpeed(_controller.Transfers.TotalBytesPerSecond);
        await RefreshStatsAndRecentAsync();
    }

    public async Task RefreshStatsAndRecentAsync()
    {
        try
        {
            var stats = await _controller.GetVolumeStatisticsAsync();
            VirtualCapacityText = ByteFormatter.FormatBytes(stats.VirtualCapacityBytes);
            UsedSpaceText = ByteFormatter.FormatBytes(stats.UsedBytes);
            EstimatedFreeSpaceText = ByteFormatter.FormatBytes(stats.EstimatedAvailableBytes);
            UsedSpacePercent = stats.VirtualCapacityBytes > 0
                ? Math.Clamp(stats.UsedBytes * 100.0 / stats.VirtualCapacityBytes, 0, 100)
                : 0;
            FileCountSummaryText = $"{stats.TotalFiles} arquivos · {stats.TotalFolders} pastas";

            CacheUsageText = $"{ByteFormatter.FormatBytes(stats.CacheUsedBytes)} / {ByteFormatter.FormatBytes(stats.CacheLimitBytes)}";
            CacheUsagePercent = stats.CacheLimitBytes > 0
                ? Math.Clamp(stats.CacheUsedBytes * 100.0 / stats.CacheLimitBytes, 0, 100)
                : 0;

            var recent = await _controller.Repository.GetRecentFilesAsync(15);
            RecentFiles.Clear();
            foreach (var n in recent)
            {
                RecentFiles.Add(new RecentFileRowViewModel
                {
                    NodeId = n.Id,
                    Name = n.Name,
                    FullPath = n.FullPath,
                    SizeText = ByteFormatter.FormatBytes(n.Size),
                    ModifiedText = n.ModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                    SyncStatusText = n.SyncState switch
                    {
                        NodeSyncState.Synced => "Sincronizado",
                        NodeSyncState.Uploading => "Enviando",
                        NodeSyncState.Error => "Erro",
                        _ => "Pendente"
                    },
                    Node = n
                });
            }
        }
        catch
        {
            // Keep UI responsive
        }
    }

    public void RefreshWinFspStatus()
    {
        IsWinFspInstalled = _controller.VirtualDrive.IsWinFspInstalled(out var ver);
        ShowWinFspWarning = !IsWinFspInstalled;
        WinFspStatusText = IsWinFspInstalled
            ? $"WinFsp ativo (v{ver})"
            : "WinFsp não instalado — necessário para montar T:";
    }

    private void RefreshConnectionState()
    {
        var st = _controller.Telegram.State;
        IsConnected = st == TelegramConnectionState.Connected;
        IsWaitingForQr = st == TelegramConnectionState.WaitingForQrScan;
        IsWaitingForPassword = st == TelegramConnectionState.WaitingForPassword;

        (ConnectionStatusText, ConnectionBadgeColor) = st switch
        {
            TelegramConnectionState.Connected => ("Conectado ao Telegram", "#16C60C"),
            TelegramConnectionState.Connecting => ("Conectando...", "#0078D4"),
            TelegramConnectionState.WaitingForQrScan => ("Aguardando leitura do QR Code", "#FFB900"),
            TelegramConnectionState.WaitingForPassword => ("Aguardando senha 2FA", "#FFB900"),
            TelegramConnectionState.Reconnecting => ("Reconectando...", "#F7630C"),
            TelegramConnectionState.WaitingForNetwork => ("Sem rede — aguardando", "#F7630C"),
            TelegramConnectionState.Error => ("Erro de conexão", "#E81123"),
            _ => ("Desconectado", "#888888")
        };

        if (IsWaitingForQr)
            QrStatusMessage = "Abra o Telegram no celular > Configurações > Dispositivos > Conectar Desktop e escaneie o QR Code.";
        else if (IsWaitingForPassword)
            QrStatusMessage = "Sua conta possui Verificação em Duas Etapas (2FA). Informe a senha abaixo.";
        else if (IsConnected)
            QrStatusMessage = "Sessão autenticada e ativa!";
    }

    private void RefreshAccountInfo()
    {
        var acc = _controller.Telegram.CurrentAccount;
        if (acc == null)
        {
            AccountNameText = "Nenhuma conta conectada";
            AccountDetailText = "Conecte via QR Code na aba Conexão Telegram";
            ChannelInfoText = "Canal privado: não vinculado";
            return;
        }

        AccountNameText = acc.DisplayName;
        var userPart = string.IsNullOrEmpty(acc.Username) ? $"ID {acc.UserId}" : $"@{acc.Username}";
        var tier = acc.IsPremium ? "Telegram Premium" : "Conta Padrão";
        AccountDetailText = $"{userPart} · {acc.MaskedPhone ?? ""} · {tier}";
        ChannelInfoText = acc.StorageChannelId.HasValue
            ? $"Canal privado: {acc.StorageChannelTitle ?? "NuvemDisk Storage"} ({acc.StorageChannelId})"
            : "Canal privado: será vinculado no primeiro envio";
    }

    private void RefreshDriveStatus()
    {
        IsDriveMounted = _controller.VirtualDrive.IsMounted;
        var letter = IsDriveMounted ? _controller.VirtualDrive.MountedDriveLetter : _controller.SettingsService.Current.DriveLetter;
        var label = _controller.SettingsService.Current.VolumeLabel;
        DriveStatusText = IsDriveMounted
            ? $"{label} ({letter}:) — Montada e acessível no Explorador"
            : $"{label} ({letter}:) — Desmontada";
        MountButtonText = IsDriveMounted ? "Desmontar Unidade" : $"Montar {letter}:";
    }

    private void UpdateQrImage(QrCodeChallenge challenge)
    {
        if (challenge.PngBytes.Length == 0) return;
        using var ms = new MemoryStream(challenge.PngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        QrCodeImage = bmp;
    }

    private void ReloadTransfersList()
    {
        Transfers.Clear();
        foreach (var item in _controller.Transfers.Transfers)
            Transfers.Add(new TransferRowViewModel(item));
    }

    private void UpsertTransferRow(TransferItem item)
    {
        var existing = Transfers.FirstOrDefault(t => t.Id == item.Id);
        if (existing != null)
            existing.UpdateFrom(item);
        else
            Transfers.Insert(0, new TransferRowViewModel(item));
    }

    [RelayCommand]
    private async Task ConnectQrAsync()
    {
        LoginErrorMessage = string.Empty;
        if (!int.TryParse(ApiIdInput.Trim(), out int apiId) || apiId <= 0 || string.IsNullOrWhiteSpace(ApiHashInput))
        {
            LoginErrorMessage = "Informe um API ID numérico válido e um API Hash de my.telegram.org.";
            return;
        }

        try
        {
            QrStatusMessage = "Iniciando TDLib e gerando QR Code...";
            await _controller.ConnectTelegramAsync(apiId, ApiHashInput.Trim());
        }
        catch (Exception ex)
        {
            LoginErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task RefreshQrAsync()
    {
        try
        {
            LoginErrorMessage = string.Empty;
            await _controller.Telegram.RequestNewQrCodeAsync();
        }
        catch (Exception ex)
        {
            LoginErrorMessage = ex.Message;
        }
    }

    public async Task SubmitTwoFactorPasswordAsync(string password)
    {
        try
        {
            LoginErrorMessage = string.Empty;
            await _controller.Telegram.SubmitTwoFactorPasswordAsync(password);
        }
        catch (Exception ex)
        {
            LoginErrorMessage = $"Senha 2FA recusada: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleMountDriveAsync()
    {
        try
        {
            StatusBannerMessage = string.Empty;
            if (_controller.VirtualDrive.IsMounted)
                await _controller.UnmountDriveAsync();
            else
                await _controller.MountDriveAsync();
        }
        catch (Exception ex)
        {
            StatusBannerMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenExplorer()
    {
        try
        {
            _controller.OpenInExplorer();
        }
        catch (Exception ex)
        {
            StatusBannerMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        await _controller.DisconnectTelegramAsync(wipeSession: false);
    }

    [RelayCommand]
    private async Task WipeAndDisconnectAsync()
    {
        await _controller.DisconnectTelegramAsync(wipeSession: true);
        QrCodeImage = null;
        StatusBannerMessage = "Sessão e credenciais removidas localmente.";
    }

    [RelayCommand]
    private void PauseTransfer(string id) => _controller.Transfers.PauseTransfer(id);

    [RelayCommand]
    private void ResumeTransfer(string id) => _controller.Transfers.ResumeTransfer(id);

    [RelayCommand]
    private void CancelTransfer(string id) => _controller.Transfers.CancelTransfer(id);

    [RelayCommand]
    private void RetryTransfer(string id) => _controller.Transfers.RetryTransfer(id);

    [RelayCommand]
    private async Task ClearCompletedTransfersAsync() => await _controller.Transfers.ClearCompletedAsync();

    [RelayCommand]
    private void SaveSettings()
    {
        var current = _controller.SettingsService.Current;
        bool driveLetterChanged = current.DriveLetter != SelectedDriveLetter;

        current.DriveLetter = SelectedDriveLetter;
        current.VirtualCapacityBytes = PresetToBytes(SelectedCapacityPreset);
        current.CacheDirectory = CacheDirectoryInput;
        current.MaxCacheBytes = (long)(Math.Max(0.5, MaxCacheGbInput) * 1024 * 1024 * 1024);
        current.MaxConcurrentTransfers = Math.Clamp(MaxConcurrentTransfersInput, 1, 8);
        current.StartWithWindows = StartWithWindowsInput;
        current.AutoMountOnConnect = AutoMountOnConnectInput;
        current.AutoReconnect = AutoReconnectInput;
        current.EnableNotifications = EnableNotificationsInput;
        current.Theme = (AppThemeMode)Math.Clamp(SelectedThemeIndex, 0, 2);

        _controller.ApplySettings(current);
        RefreshDriveStatus();
        _ = RefreshStatsAndRecentAsync();

        if (driveLetterChanged && _controller.VirtualDrive.IsMounted)
        {
            _ = Task.Run(async () =>
            {
                await _controller.UnmountDriveAsync();
                await _controller.MountDriveAsync();
            });
        }

        StatusBannerMessage = "Configurações salvas e aplicadas com sucesso.";
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        await _controller.Cache.ClearCacheAsync();
        await RefreshStatsAndRecentAsync();
        StatusBannerMessage = "Cache local limpo.";
    }

    [RelayCommand]
    private async Task SyncMetadataNowAsync()
    {
        await _controller.Storage.SyncMetadataSnapshotToTelegramAsync();
        StatusBannerMessage = "Backup do índice de metadados enviado para o canal privado Telegram.";
    }

    [RelayCommand]
    private async Task RestoreMetadataNowAsync()
    {
        var ok = await _controller.Storage.RestoreMetadataSnapshotFromTelegramAsync();
        await RefreshStatsAndRecentAsync();
        StatusBannerMessage = ok
            ? "Índice de metadados restaurado do Telegram!"
            : "Nenhum backup de índice encontrado no canal privado.";
    }

    [RelayCommand]
    private async Task VerifyFileIntegrityAsync(RecentFileRowViewModel? row)
    {
        if (row == null) return;
        bool ok = await _controller.Storage.VerifyFileIntegrityAsync(row.NodeId);
        StatusBannerMessage = ok
            ? $"Integridade OK para '{row.Name}' (todas as partes verificadas)."
            : $"Aviso: partes ausentes detectadas em '{row.Name}'.";
    }

    private static string BytesToPreset(long bytes) => bytes switch
    {
        <= 2L * 1024 * 1024 * 1024 * 1024 => "1 TB",
        <= 20L * 1024 * 1024 * 1024 * 1024 => "10 TB",
        <= 200L * 1024 * 1024 * 1024 * 1024 => "100 TB",
        <= 600L * 1024 * 1024 * 1024 * 1024 => "500 TB",
        _ => "1 PB"
    };

    private static long PresetToBytes(string preset) => preset switch
    {
        "1 TB" => 1024L * 1024 * 1024 * 1024,
        "10 TB" => 10L * 1024 * 1024 * 1024 * 1024,
        "100 TB" => 100L * 1024 * 1024 * 1024 * 1024,
        "500 TB" => 500L * 1024 * 1024 * 1024 * 1024,
        _ => AppSettings.OnePetabyteBytes
    };

    private static void RunOnUi(Action action)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp == null || disp.CheckAccess())
            action();
        else
            disp.BeginInvoke(action);
    }
}
