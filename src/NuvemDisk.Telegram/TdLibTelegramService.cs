using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;
using QRCoder;
using TdLib;

namespace NuvemDisk.Telegram;

public sealed partial class TdLibTelegramService : ITelegramClientService
{
    private const string SnapshotTag = "#NUVEMDISK_INDEX_V1";
    private const string VaultMarkerText = "#NUVEMDISK_VAULT_V1 - Canal privado de armazenamento NuvemDisk.";

    private readonly ISecurityService _security;
    private readonly ISafeLogger _logger;
    private readonly string _sessionRoot;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private readonly ConcurrentDictionary<long, TaskCompletionSource<TdApi.Message>> _pendingUploads = new();
    private readonly ConcurrentDictionary<int, UploadTracker> _activeFileUploads = new();
    private readonly ConcurrentDictionary<int, DownloadTracker> _activeFileDownloads = new();
    private readonly ConcurrentDictionary<(long ChatId, long MessageId), TdApi.File> _resolvedFiles = new();

    private TdClient? _client;
    private TelegramCredentials? _credentials;
    private TelegramConnectionState _state = TelegramConnectionState.Disconnected;
    private TelegramAccountInfo? _currentAccount;
    private QrCodeChallenge? _currentQr;
    private bool _tdlibParamsSent;
    private bool _disposed;

    public TelegramConnectionState State => _state;
    public TelegramAccountInfo? CurrentAccount => _currentAccount;
    public QrCodeChallenge? CurrentQrChallenge => _currentQr;
    public string? LastError { get; private set; }

    public event EventHandler<TelegramConnectionState>? ConnectionStateChanged;
    public event EventHandler<QrCodeChallenge>? QrCodeUpdated;
    public event EventHandler<TelegramAccountInfo?>? AccountUpdated;
    public event EventHandler<string>? ErrorOccurred;

    private sealed class UploadTracker
    {
        public IProgress<(long BytesTransferred, long TotalBytes)>? Progress { get; init; }
        public long TotalBytes { get; init; }
    }

    private sealed class DownloadTracker
    {
        public TaskCompletionSource<TdApi.File> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IProgress<(long BytesTransferred, long TotalBytes)>? Progress { get; init; }
        public long ExpectedEndOffset { get; init; }
        public long TotalSize { get; init; }
    }

    public TdLibTelegramService(ISecurityService security, ISafeLogger logger, string? sessionRoot = null)
    {
        _security = security;
        _logger = logger;
        _sessionRoot = sessionRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NuvemDisk", "TelegramSession");
        Directory.CreateDirectory(_sessionRoot);
    }

    public async Task InitializeAndConnectAsync(TelegramCredentials credentials, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (!credentials.IsValid)
            throw new ArgumentException("API ID e API Hash do Telegram inválidos.");

        await _lifecycleLock.WaitAsync(ct);
        try
        {
            await DisposeClientInternalAsync();

            _credentials = credentials;
            _tdlibParamsSent = false;
            LastError = null;
            SetState(TelegramConnectionState.Connecting);

            _client = new TdClient();
            _client.UpdateReceived += OnTdUpdateReceived;

            // Keep TDLib native log verbosity low to prevent leaking sensitive details
            try
            {
                await _client.ExecuteAsync(new TdApi.SetLogVerbosityLevel { NewVerbosityLevel = 1 });
            }
            catch
            {
                // Non-fatal if already set
            }

            // Trigger initial authorization state check
            var authState = await _client.ExecuteAsync(new TdApi.GetAuthorizationState());
            await HandleAuthorizationStateAsync(authState);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            SetState(TelegramConnectionState.Error);
            _logger.Error("Telegram", "Erro ao inicializar TDLib", ex);
            ErrorOccurred?.Invoke(this, ex.Message);
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task SubmitTwoFactorPasswordAsync(string password, CancellationToken ct = default)
    {
        if (_client == null)
            throw new InvalidOperationException("Cliente Telegram não inicializado.");

        await _client.ExecuteAsync(new TdApi.CheckAuthenticationPassword
        {
            Password = password
        });
    }

    public async Task RequestNewQrCodeAsync(CancellationToken ct = default)
    {
        if (_client == null)
            throw new InvalidOperationException("Cliente Telegram não inicializado.");

        await _client.ExecuteAsync(new TdApi.RequestQrCodeAuthentication
        {
            OtherUserIds = Array.Empty<long>()
        });
    }

    public async Task<long> EnsurePrivateStorageChannelAsync(
        string channelTitle,
        long? preferredChannelId = null,
        CancellationToken ct = default)
    {
        var client = EnsureConnectedClient();

        if (preferredChannelId.HasValue && preferredChannelId.Value != 0)
        {
            try
            {
                var chat = await client.ExecuteAsync(new TdApi.GetChat { ChatId = preferredChannelId.Value });
                if (chat != null && await IsPrivateStorageChatAsync(client, chat))
                {
                    UpdateAccountChannel(chat.Id, chat.Title);
                    return chat.Id;
                }
            }
            catch
            {
                _logger.Warn("Telegram", "Canal preferencial não acessível; buscando canal de armazenamento existente.");
            }
        }

        // Search existing chats
        var chats = await client.ExecuteAsync(new TdApi.GetChats
        {
            ChatList = new TdApi.ChatList.ChatListMain(),
            Limit = 200
        });

        if (chats?.ChatIds != null)
        {
            foreach (var chatId in chats.ChatIds)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var chat = await client.ExecuteAsync(new TdApi.GetChat { ChatId = chatId });
                    if (chat != null &&
                        string.Equals(chat.Title, channelTitle, StringComparison.OrdinalIgnoreCase) &&
                        await IsPrivateStorageChatAsync(client, chat))
                    {
                        UpdateAccountChannel(chat.Id, chat.Title);
                        _logger.Info("Telegram", $"Canal privado encontrado: '{chat.Title}' ({chat.Id})");
                        return chat.Id;
                    }
                }
                catch
                {
                    // Continue scanning
                }
            }
        }

        // Create a dedicated private channel
        var created = await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.CreateNewSupergroupChat
        {
            Title = channelTitle,
            IsChannel = true,
            IsForum = false,
            Description = "Canal privado de armazenamento NuvemDisk. Não torne este canal público.",
            MessageAutoDeleteTime = 0
        }), ct);

        if (created == null)
            throw new InvalidOperationException("Não foi possível criar o canal privado de armazenamento no Telegram.");

        await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.SendMessage
        {
            ChatId = created.Id,
            InputMessageContent = new TdApi.InputMessageContent.InputMessageText
            {
                Text = new TdApi.FormattedText { Text = VaultMarkerText }
            }
        }), ct);

        UpdateAccountChannel(created.Id, created.Title);
        _logger.Info("Telegram", $"Canal privado criado com sucesso: '{created.Title}' ({created.Id})");
        return created.Id;
    }

    public async Task<TelegramUploadResult> UploadChunkAsync(
        long chatId,
        string localFilePath,
        string fileName,
        string? caption,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress = null,
        CancellationToken ct = default)
    {
        var client = EnsureConnectedClient();
        var fileInfo = new FileInfo(localFilePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException("Arquivo de fragmento não encontrado.", localFilePath);

        const int maxRetries = 4;
        Exception? lastEx = null;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var pendingMsg = await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.SendMessage
                {
                    ChatId = chatId,
                    Options = new TdApi.MessageSendOptions
                    {
                        DisableNotification = true
                    },
                    InputMessageContent = new TdApi.InputMessageContent.InputMessageDocument
                    {
                        Document = new TdApi.InputFile.InputFileLocal { Path = localFilePath },
                        DisableContentTypeDetection = true,
                        Caption = string.IsNullOrEmpty(caption)
                            ? null
                            : new TdApi.FormattedText { Text = caption }
                    }
                }), ct);

                if (pendingMsg == null)
                    throw new IOException("TDLib retornou mensagem nula ao enviar fragmento.");

                int? tempFileId = ExtractDocumentFileId(pendingMsg);
                if (tempFileId.HasValue && progress != null)
                {
                    _activeFileUploads[tempFileId.Value] = new UploadTracker
                    {
                        Progress = progress,
                        TotalBytes = fileInfo.Length
                    };
                }

                // If already sent synchronously
                if (pendingMsg.SendingState == null)
                {
                    var doc = ExtractDocument(pendingMsg);
                    return new TelegramUploadResult(
                        chatId,
                        pendingMsg.Id,
                        doc?.Document_?.Id ?? 0,
                        doc?.Document_?.Remote?.Id);
                }

                var tcs = new TaskCompletionSource<TdApi.Message>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingUploads[pendingMsg.Id] = tcs;

                using var reg = ct.Register(() =>
                {
                    tcs.TrySetCanceled(ct);
                    if (_pendingUploads.TryRemove(pendingMsg.Id, out _))
                    {
                        _ = client.ExecuteAsync(new TdApi.DeleteMessages
                        {
                            ChatId = chatId,
                            MessageIds = [pendingMsg.Id],
                            Revoke = true
                        });
                    }
                });

                try
                {
                    var finalMsg = await tcs.Task;
                    var doc = ExtractDocument(finalMsg);
                    progress?.Report((fileInfo.Length, fileInfo.Length));
                    return new TelegramUploadResult(
                        chatId,
                        finalMsg.Id,
                        doc?.Document_?.Id ?? 0,
                        doc?.Document_?.Remote?.Id);
                }
                finally
                {
                    _pendingUploads.TryRemove(pendingMsg.Id, out _);
                    if (tempFileId.HasValue)
                        _activeFileUploads.TryRemove(tempFileId.Value, out _);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxRetries)
            {
                lastEx = ex;
                var delay = TryExtractFloodWaitSeconds(ex.Message) ?? (attempt * 3);
                _logger.Warn("Telegram", $"Tentativa {attempt}/{maxRetries} falhou no upload de '{fileName}': {ex.Message}. Aguardando {delay}s.");
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }

        throw lastEx ?? new IOException($"Falha ao enviar fragmento '{fileName}' para o Telegram.");
    }

    public async Task DownloadFileAsync(
        int fileId,
        string? remoteFileId,
        long chatId,
        long messageId,
        string destinationPath,
        long offset = 0,
        long limit = 0,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress = null,
        CancellationToken ct = default)
    {
        var client = EnsureConnectedClient();

        TdApi.File? tdFile = null;
        if (chatId != 0 && messageId != 0)
        {
            _resolvedFiles.TryGetValue((chatId, messageId), out tdFile);
            if (tdFile == null)
            {
                try
                {
                    var msg = await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.GetMessage
                    {
                        ChatId = chatId,
                        MessageId = messageId
                    }), ct);
                    tdFile = ExtractDocument(msg)?.Document_;
                    if (tdFile != null)
                        _resolvedFiles[(chatId, messageId)] = tdFile;
                }
                catch
                {
                    // Fallback below
                }
            }
        }

        if (tdFile == null && !string.IsNullOrEmpty(remoteFileId))
        {
            tdFile = await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.GetRemoteFile
            {
                RemoteFileId = remoteFileId,
                FileType = new TdApi.FileType.FileTypeDocument()
            }), ct);
        }

        int resolvedFileId = tdFile?.Id ?? fileId;
        if (resolvedFileId <= 0)
            throw new FileNotFoundException("ID de arquivo Telegram inválido ou mensagem removida.");

        long totalSize = tdFile?.Size ?? 0;
        long expectedEnd = limit > 0 ? offset + limit : totalSize;

        // Already fully cached by TDLib on disk?
        if (tdFile?.Local is { IsDownloadingCompleted: true, Path: { Length: > 0 } cachedPath } && File.Exists(cachedPath))
        {
            await CopyRangeAsync(cachedPath, destinationPath, offset, limit, ct);
            progress?.Report((limit > 0 ? limit : totalSize, limit > 0 ? limit : totalSize));
            return;
        }

        var tracker = new DownloadTracker
        {
            Progress = progress,
            ExpectedEndOffset = expectedEnd,
            TotalSize = totalSize
        };
        _activeFileDownloads[resolvedFileId] = tracker;

        using var reg = ct.Register(() =>
        {
            tracker.Completion.TrySetCanceled(ct);
            _ = client.ExecuteAsync(new TdApi.CancelDownloadFile
            {
                FileId = resolvedFileId,
                OnlyIfPending = false
            });
        });

        try
        {
            var initial = await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.DownloadFile
            {
                FileId = resolvedFileId,
                Priority = 24,
                Offset = offset,
                Limit = limit,
                Synchronous = false
            }), ct);

            if (initial != null)
            {
                if (chatId != 0 && messageId != 0)
                    _resolvedFiles[(chatId, messageId)] = initial;

                if (IsDownloadSatisfied(initial, offset, limit))
                {
                    await CopyRangeAsync(initial.Local.Path, destinationPath, offset, limit, ct);
                    return;
                }
            }

            var completedFile = await tracker.Completion.Task;
            if (chatId != 0 && messageId != 0)
                _resolvedFiles[(chatId, messageId)] = completedFile;
            await CopyRangeAsync(completedFile.Local.Path, destinationPath, offset, limit, ct);
        }
        catch
        {
            if (chatId != 0 && messageId != 0)
                _resolvedFiles.TryRemove((chatId, messageId), out _);
            throw;
        }
        finally
        {
            _activeFileDownloads.TryRemove(resolvedFileId, out _);
        }
    }

    public async Task DeleteMessagesAsync(long chatId, IReadOnlyList<long> messageIds, CancellationToken ct = default)
    {
        if (chatId == 0 || messageIds.Count == 0)
            return;

        var client = EnsureConnectedClient();
        foreach (var batch in messageIds.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.DeleteMessages
            {
                ChatId = chatId,
                MessageIds = batch,
                Revoke = true
            }), ct);
        }
    }

    public async Task<long?> FindLatestSnapshotMessageIdAsync(long chatId, CancellationToken ct = default)
    {
        var client = EnsureConnectedClient();
        var history = await ExecuteWithFloodRetryAsync(() => client.ExecuteAsync(new TdApi.GetChatHistory
        {
            ChatId = chatId,
            FromMessageId = 0,
            Offset = 0,
            Limit = 50,
            OnlyLocal = false
        }), ct);

        if (history?.Messages_ == null)
            return null;

        foreach (var msg in history.Messages_)
        {
            if (msg.Content is TdApi.MessageContent.MessageDocument doc &&
                doc.Caption?.Text?.Contains(SnapshotTag, StringComparison.Ordinal) == true)
            {
                return msg.Id;
            }
        }

        return null;
    }

    public async Task<string?> DownloadMessageTextOrDocumentAsync(long chatId, long messageId, CancellationToken ct = default)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"nuvemdisk_snap_{Guid.NewGuid():N}.json");
        try
        {
            await DownloadFileAsync(0, null, chatId, messageId, tempFile, 0, 0, null, ct);
            return await File.ReadAllTextAsync(tempFile, ct);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    public async Task<bool> CheckConnectionAsync(CancellationToken ct = default)
    {
        if (_client == null)
            return false;

        try
        {
            var me = await _client.ExecuteAsync(new TdApi.GetMe());
            return me != null && _state == TelegramConnectionState.Connected;
        }
        catch
        {
            return false;
        }
    }

    public async Task LogOutAsync(bool wipeLocalSession = true, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_client != null)
            {
                try
                {
                    await _client.ExecuteAsync(new TdApi.LogOut());
                }
                catch (Exception ex)
                {
                    _logger.Warn("Telegram", $"Aviso durante LogOut TDLib: {ex.Message}");
                }
            }

            await DisposeClientInternalAsync();
            _resolvedFiles.Clear();
            _currentAccount = null;
            _currentQr = null;
            AccountUpdated?.Invoke(this, null);
            SetState(TelegramConnectionState.Disconnected);

            if (wipeLocalSession && Directory.Exists(_sessionRoot))
            {
                try
                {
                    Directory.Delete(_sessionRoot, recursive: true);
                    Directory.CreateDirectory(_sessionRoot);
                }
                catch (Exception ex)
                {
                    _logger.Warn("Telegram", $"Não foi possível limpar pasta de sessão completamente: {ex.Message}");
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void OnTdUpdateReceived(object? sender, TdApi.Update update)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                switch (update)
                {
                    case TdApi.Update.UpdateAuthorizationState auth:
                        await HandleAuthorizationStateAsync(auth.AuthorizationState);
                        break;

                    case TdApi.Update.UpdateConnectionState conn:
                        HandleConnectionState(conn.State);
                        break;

                    case TdApi.Update.UpdateFile fileUpdate:
                        HandleFileUpdate(fileUpdate.File);
                        break;

                    case TdApi.Update.UpdateMessageSendSucceeded sent:
                        if (_pendingUploads.TryRemove(sent.OldMessageId, out var tcs))
                            tcs.TrySetResult(sent.Message);
                        break;

                    case TdApi.Update.UpdateMessageSendFailed failed:
                        if (_pendingUploads.TryRemove(failed.OldMessageId, out var failTcs))
                        {
                            var msg = failed.Error != null
                                ? $"Erro {failed.Error.Code}: {failed.Error.Message}"
                                : "Falha desconhecida ao enviar mensagem.";
                            failTcs.TrySetException(new IOException(msg));
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Telegram", "Erro processando update TDLib", ex);
            }
        });
    }

    private async Task HandleAuthorizationStateAsync(TdApi.AuthorizationState authState)
    {
        switch (authState)
        {
            case TdApi.AuthorizationState.AuthorizationStateWaitTdlibParameters:
                if (_tdlibParamsSent || _client == null || _credentials == null)
                    return;

                _tdlibParamsSent = true;
                var dbDir = Path.Combine(_sessionRoot, "db");
                var filesDir = Path.Combine(_sessionRoot, "files");
                Directory.CreateDirectory(dbDir);
                Directory.CreateDirectory(filesDir);

                await _client.ExecuteAsync(new TdApi.SetTdlibParameters
                {
                    UseTestDc = false,
                    DatabaseDirectory = dbDir,
                    FilesDirectory = filesDir,
                    DatabaseEncryptionKey = _security.GetOrCreateTdlibEncryptionKey(),
                    UseFileDatabase = true,
                    UseChatInfoDatabase = true,
                    UseMessageDatabase = true,
                    UseSecretChats = false,
                    ApiId = _credentials.ApiId,
                    ApiHash = _credentials.ApiHash,
                    SystemLanguageCode = "pt-BR",
                    DeviceModel = "NuvemDisk Desktop",
                    SystemVersion = Environment.OSVersion.VersionString,
                    ApplicationVersion = "1.1.0"
                });
                break;

            case TdApi.AuthorizationState.AuthorizationStateWaitPhoneNumber:
                if (_client != null)
                {
                    _logger.Info("Telegram", "Solicitando autenticação via QR Code...");
                    await _client.ExecuteAsync(new TdApi.RequestQrCodeAuthentication
                    {
                        OtherUserIds = Array.Empty<long>()
                    });
                }
                break;

            case TdApi.AuthorizationState.AuthorizationStateWaitOtherDeviceConfirmation qrState:
                GenerateAndPublishQr(qrState.Link);
                SetState(TelegramConnectionState.WaitingForQrScan);
                break;

            case TdApi.AuthorizationState.AuthorizationStateWaitPassword:
                SetState(TelegramConnectionState.WaitingForPassword);
                break;

            case TdApi.AuthorizationState.AuthorizationStateReady:
                await FetchCurrentUserAsync();
                _currentQr = null;
                SetState(TelegramConnectionState.Connected);
                _logger.Info("Telegram", "Sessão Telegram autenticada e pronta.");
                break;

            case TdApi.AuthorizationState.AuthorizationStateClosed:
                if (!_disposed && _state != TelegramConnectionState.Disconnected)
                    SetState(TelegramConnectionState.Disconnected);
                break;
        }
    }

    private void HandleConnectionState(TdApi.ConnectionState connState)
    {
        if (_state is TelegramConnectionState.WaitingForQrScan or TelegramConnectionState.WaitingForPassword)
            return;

        switch (connState)
        {
            case TdApi.ConnectionState.ConnectionStateReady:
                if (_currentAccount != null)
                    SetState(TelegramConnectionState.Connected);
                break;
            case TdApi.ConnectionState.ConnectionStateConnecting:
            case TdApi.ConnectionState.ConnectionStateConnectingToProxy:
            case TdApi.ConnectionState.ConnectionStateUpdating:
                if (_currentAccount != null)
                    SetState(TelegramConnectionState.Reconnecting);
                break;
            case TdApi.ConnectionState.ConnectionStateWaitingForNetwork:
                if (_currentAccount != null)
                    SetState(TelegramConnectionState.WaitingForNetwork);
                break;
        }
    }

    private void HandleFileUpdate(TdApi.File file)
    {
        if (_activeFileUploads.TryGetValue(file.Id, out var upload))
        {
            long uploaded = file.Remote?.UploadedSize ?? 0;
            long total = upload.TotalBytes > 0 ? upload.TotalBytes : file.Size;
            upload.Progress?.Report((uploaded, total));
        }

        if (_activeFileDownloads.TryGetValue(file.Id, out var download))
        {
            long downloaded = file.Local?.DownloadedSize ?? 0;
            long total = download.TotalSize > 0 ? download.TotalSize : file.Size;
            download.Progress?.Report((downloaded, total));

            if (file.Local?.IsDownloadingCompleted == true ||
                (download.ExpectedEndOffset > 0 &&
                 file.Local != null &&
                 file.Local.DownloadedPrefixSize >= download.ExpectedEndOffset &&
                 File.Exists(file.Local.Path)))
            {
                download.Completion.TrySetResult(file);
            }
        }
    }

    private void GenerateAndPublishQr(string link)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data);
        var bytes = png.GetGraphic(10);

        _currentQr = new QrCodeChallenge
        {
            Link = link,
            PngBytes = bytes,
            ExpiresUtc = DateTime.UtcNow.AddSeconds(30)
        };
        QrCodeUpdated?.Invoke(this, _currentQr);
    }

    private async Task FetchCurrentUserAsync()
    {
        if (_client == null) return;
        var me = await _client.ExecuteAsync(new TdApi.GetMe());
        if (me == null) return;

        var maskedPhone = string.IsNullOrWhiteSpace(me.PhoneNumber)
            ? null
            : me.PhoneNumber.Length > 4
                ? $"***{me.PhoneNumber[^4..]}"
                : "***";

        _currentAccount = new TelegramAccountInfo
        {
            UserId = me.Id,
            FirstName = me.FirstName ?? string.Empty,
            LastName = me.LastName ?? string.Empty,
            Username = me.Usernames?.ActiveUsernames?.FirstOrDefault(),
            MaskedPhone = maskedPhone,
            IsPremium = me.IsPremium,
            StorageChannelId = _currentAccount?.StorageChannelId,
            StorageChannelTitle = _currentAccount?.StorageChannelTitle
        };
        AccountUpdated?.Invoke(this, _currentAccount);
    }

    private void UpdateAccountChannel(long chatId, string title)
    {
        if (_currentAccount == null) return;
        _currentAccount.StorageChannelId = chatId;
        _currentAccount.StorageChannelTitle = title;
        AccountUpdated?.Invoke(this, _currentAccount);
    }

    private static async Task<bool> IsPrivateStorageChatAsync(TdClient client, TdApi.Chat chat)
    {
        if (chat.Type is not TdApi.ChatType.ChatTypeSupergroup sgType)
            return false;

        var sg = await client.ExecuteAsync(new TdApi.GetSupergroup { SupergroupId = sgType.SupergroupId });
        if (sg == null) return false;

        // Ensure it is private (no public username)
        var hasPublicUsername = sg.Usernames?.ActiveUsernames is { Length: > 0 };
        return !hasPublicUsername && sg.IsChannel;
    }

    private static int? ExtractDocumentFileId(TdApi.Message? msg) =>
        ExtractDocument(msg)?.Document_?.Id;

    private static TdApi.Document? ExtractDocument(TdApi.Message? msg) =>
        msg?.Content is TdApi.MessageContent.MessageDocument md ? md.Document : null;

    private static bool IsDownloadSatisfied(TdApi.File file, long offset, long limit)
    {
        if (file.Local == null || string.IsNullOrEmpty(file.Local.Path) || !File.Exists(file.Local.Path))
            return false;
        if (file.Local.IsDownloadingCompleted)
            return true;
        if (limit > 0 && file.Local.DownloadOffset <= offset &&
            file.Local.DownloadOffset + file.Local.DownloadedPrefixSize >= offset + limit)
            return true;
        return false;
    }

    private static async Task CopyRangeAsync(
        string sourcePath,
        string destinationPath,
        long offset,
        long limit,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (offset == 0 && limit <= 0)
        {
            await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, true);
            await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true);
            await src.CopyToAsync(dst, 1024 * 1024, ct);
            return;
        }

        await using var srcStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024, true);
        srcStream.Seek(offset, SeekOrigin.Begin);
        await using var dstStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, true);

        long remaining = limit > 0 ? limit : srcStream.Length - offset;
        var buffer = new byte[Math.Min(256 * 1024, Math.Max(4096, remaining))];
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await srcStream.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read <= 0) break;
            await dstStream.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    private async Task<T> ExecuteWithFloodRetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        for (int i = 0; i < 4; i++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (i < 3)
            {
                var waitSec = TryExtractFloodWaitSeconds(ex.Message);
                if (waitSec == null)
                    throw;

                _logger.Warn("Telegram", $"Limite da API do Telegram atingido (FloodWait). Aguardando {waitSec.Value}s.");
                await Task.Delay(TimeSpan.FromSeconds(waitSec.Value + 1), ct);
            }
        }
        return await action();
    }

    private static int? TryExtractFloodWaitSeconds(string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        var match = FloodWaitRegex().Match(message);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int seconds))
            return Math.Clamp(seconds, 1, 120);
        return null;
    }

    [GeneratedRegex(@"retry after (\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex FloodWaitRegex();

    private TdClient EnsureConnectedClient()
    {
        if (_client == null || _state != TelegramConnectionState.Connected)
            throw new InvalidOperationException("Não conectado ao Telegram.");
        return _client;
    }

    private void SetState(TelegramConnectionState newState)
    {
        if (_state == newState) return;
        _state = newState;
        ConnectionStateChanged?.Invoke(this, newState);
    }

    private async Task DisposeClientInternalAsync()
    {
        if (_client != null)
        {
            _client.UpdateReceived -= OnTdUpdateReceived;
            try { _client.Dispose(); } catch { }
            _client = null;
        }
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisposeClientInternalAsync();
        _lifecycleLock.Dispose();
    }
}
