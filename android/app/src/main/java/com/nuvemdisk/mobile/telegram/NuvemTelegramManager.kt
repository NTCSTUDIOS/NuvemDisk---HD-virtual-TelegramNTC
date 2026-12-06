package com.nuvemdisk.mobile.telegram

import android.content.Context
import android.os.Build
import com.nuvemdisk.mobile.model.AuthUiState
import com.nuvemdisk.mobile.model.FileChunkInfo
import com.nuvemdisk.mobile.model.MetadataSnapshot
import com.nuvemdisk.mobile.model.TelegramChannelCandidate
import com.nuvemdisk.mobile.model.VirtualNode
import com.nuvemdisk.mobile.storage.LocalDiskCache
import dev.g000sha256.tdl.TdlClient
import dev.g000sha256.tdl.TdlResult
import dev.g000sha256.tdl.dto.AuthorizationState
import dev.g000sha256.tdl.dto.AuthorizationStateClosed
import dev.g000sha256.tdl.dto.AuthorizationStateClosing
import dev.g000sha256.tdl.dto.AuthorizationStateLoggingOut
import dev.g000sha256.tdl.dto.AuthorizationStateReady
import dev.g000sha256.tdl.dto.AuthorizationStateWaitCode
import dev.g000sha256.tdl.dto.AuthorizationStateWaitEmailAddress
import dev.g000sha256.tdl.dto.AuthorizationStateWaitEmailCode
import dev.g000sha256.tdl.dto.AuthorizationStateWaitOtherDeviceConfirmation
import dev.g000sha256.tdl.dto.AuthorizationStateWaitPassword
import dev.g000sha256.tdl.dto.AuthorizationStateWaitPhoneNumber
import dev.g000sha256.tdl.dto.AuthorizationStateWaitPremiumPurchase
import dev.g000sha256.tdl.dto.AuthorizationStateWaitRegistration
import dev.g000sha256.tdl.dto.AuthorizationStateWaitTdlibParameters
import dev.g000sha256.tdl.dto.ChatListMain
import dev.g000sha256.tdl.dto.ChatTypeSupergroup
import dev.g000sha256.tdl.dto.File as TdFile
import dev.g000sha256.tdl.dto.FileTypeDocument
import dev.g000sha256.tdl.dto.MessageDocument
import dev.g000sha256.tdl.dto.SearchMessagesFilterDocument
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLongArray
import kotlin.coroutines.coroutineContext

class NuvemTelegramManager(
    private val context: Context,
    private val diskCache: LocalDiskCache
) {
    companion object {
        private const val SNAPSHOT_TAG = "#NUVEMDISK_INDEX_V1"
        private const val DEFAULT_CHANNEL_TITLE = "NuvemDisk Storage"
        private val FLOOD_WAIT_REGEX = Regex("retry after (\\d+)", RegexOption.IGNORE_CASE)
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val json = Json {
        ignoreUnknownKeys = true
        isLenient = true
    }

    private val lifecycleMutex = Mutex()
    private val previewSemaphore = Semaphore(6)
    private val activeNodeDownloads = ConcurrentHashMap<Long, CompletableDeferred<File>>()
    private val activeFileWaiters = ConcurrentHashMap<Int, DownloadWaiter>()
    private val resolvedChunkFiles = ConcurrentHashMap<Pair<Long, Long>, TdFile>()

    private data class DownloadWaiter(
        val deferred: CompletableDeferred<TdFile>,
        val onProgress: ((Long, Long) -> Unit)?
    )

    private var client: TdlClient? = null
    private var collectorJobs: List<Job> = emptyList()
    private var currentApiId: Int = 0
    private var currentApiHash: String = ""
    private var tdlibParamsSent = false

    private val _authState = MutableStateFlow<AuthUiState>(AuthUiState.Idle)
    val authState: StateFlow<AuthUiState> = _authState.asStateFlow()

    private val _accountLabel = MutableStateFlow<String?>(null)
    val accountLabel: StateFlow<String?> = _accountLabel.asStateFlow()

    private val sessionDir = File(context.filesDir, "tdlib_session").apply { mkdirs() }

    suspend fun start(
        apiId: Int,
        apiHash: String,
        dbKey: ByteArray
    ) = lifecycleMutex.withLock {
        if (apiId <= 0 || apiHash.isBlank()) {
            _authState.value = AuthUiState.NeedCredentials
            return@withLock
        }

        if (client != null && currentApiId == apiId && currentApiHash == apiHash &&
            _authState.value != AuthUiState.Idle && _authState.value !is AuthUiState.Error
        ) {
            return@withLock
        }

        disposeInternal()
        currentApiId = apiId
        currentApiHash = apiHash
        tdlibParamsSent = false
        _authState.value = AuthUiState.Initializing

        val tdClient = TdlClient.create()
        client = tdClient

        val authJob = scope.launch(start = CoroutineStart.UNDISPATCHED) {
            tdClient.authorizationStateUpdates.collect { update ->
                handleAuthorizationState(tdClient, update.authorizationState, apiId, apiHash, dbKey)
            }
        }
        val fileJob = scope.launch(start = CoroutineStart.UNDISPATCHED) {
            tdClient.fileUpdates.collect { update ->
                handleFileUpdate(update.file)
            }
        }
        collectorJobs = listOf(authJob, fileJob)

        tdClient.setLogVerbosityLevel(1)

        when (val res = tdClient.getAuthorizationState()) {
            is TdlResult.Success -> {
                handleAuthorizationState(tdClient, res.result, apiId, apiHash, dbKey)
            }
            is TdlResult.Failure -> {
                _authState.value = AuthUiState.Error("TDLib erro ${res.code}: ${res.message}")
            }
        }
    }

    private suspend fun handleAuthorizationState(
        tdClient: TdlClient,
        state: AuthorizationState,
        apiId: Int,
        apiHash: String,
        dbKey: ByteArray
    ) {
        when (state) {
            is AuthorizationStateWaitTdlibParameters -> {
                if (tdlibParamsSent) return
                tdlibParamsSent = true
                val dbDir = File(sessionDir, "db").apply { mkdirs() }.absolutePath
                val filesDir = File(sessionDir, "files").apply { mkdirs() }.absolutePath
                val res = tdClient.setTdlibParameters(
                    useTestDc = false,
                    databaseDirectory = dbDir,
                    filesDirectory = filesDir,
                    databaseEncryptionKey = dbKey,
                    useFileDatabase = true,
                    useChatInfoDatabase = true,
                    useMessageDatabase = true,
                    useSecretChats = false,
                    apiId = apiId,
                    apiHash = apiHash,
                    systemLanguageCode = "pt-BR",
                    deviceModel = "${Build.MANUFACTURER} ${Build.MODEL}".trim(),
                    systemVersion = "Android ${Build.VERSION.RELEASE}",
                    applicationVersion = "1.1.0"
                )
                if (res is TdlResult.Failure) {
                    tdlibParamsSent = false
                    _authState.value = AuthUiState.Error("Falha ao configurar TDLib: ${res.message}")
                }
            }

            is AuthorizationStateWaitPhoneNumber -> {
                _authState.value = AuthUiState.NeedPhoneNumber
            }

            is AuthorizationStateWaitOtherDeviceConfirmation -> {
                _authState.value = AuthUiState.NeedPhoneNumber
            }

            is AuthorizationStateWaitCode -> {
                _authState.value = AuthUiState.NeedCode(
                    hint = "Digite o código enviado para o seu Telegram"
                )
            }

            is AuthorizationStateWaitPassword -> {
                val hintText = state.passwordHint.takeIf { it.isNotBlank() }
                    ?.let { "Dica: $it" }
                    ?: "Sua conta possui verificação em duas etapas"
                _authState.value = AuthUiState.NeedPassword(hint = hintText)
            }

            is AuthorizationStateWaitRegistration -> {
                _authState.value = AuthUiState.Error("Conta Telegram ainda não registrada.")
            }

            is AuthorizationStateWaitEmailAddress,
            is AuthorizationStateWaitEmailCode,
            is AuthorizationStateWaitPremiumPurchase -> {
                _authState.value = AuthUiState.Error("Etapa adicional de login necessária no app oficial do Telegram.")
            }

            is AuthorizationStateReady -> {
                val meRes = tdClient.getMe()
                if (meRes is TdlResult.Success) {
                    val me = meRes.result
                    val fullName = listOf(me.firstName, me.lastName)
                        .filter { it.isNotBlank() }
                        .joinToString(" ")
                    val uname = me.usernames?.activeUsernames?.firstOrNull()?.let { " (@$it)" } ?: ""
                    _accountLabel.value = "$fullName$uname".trim().ifBlank { "Conta conectada" }
                }
                _authState.value = AuthUiState.Ready
            }

            is AuthorizationStateLoggingOut,
            is AuthorizationStateClosing -> {
                _authState.value = AuthUiState.Initializing
            }

            is AuthorizationStateClosed -> {
                if (_authState.value !is AuthUiState.NeedCredentials) {
                    _authState.value = AuthUiState.Idle
                }
            }
        }
    }

    private fun handleFileUpdate(file: TdFile) {
        val waiter = activeFileWaiters[file.id] ?: return
        waiter.onProgress?.invoke(file.local.downloadedSize, file.expectedSize.coerceAtLeast(file.size))
        val localFile = File(file.local.path)
        if (file.local.isDownloadingCompleted && file.local.path.isNotBlank() && localFile.exists()) {
            waiter.deferred.complete(file)
        }
    }

    suspend fun submitPhoneNumber(phone: String): Result<Unit> {
        val c = client ?: return Result.failure(IllegalStateException("Cliente TDLib não inicializado"))
        val clean = phone.trim()
        if (clean.isBlank()) return Result.failure(IllegalArgumentException("Informe o número com DDI (ex: +5511999999999)"))
        return when (val res = c.setAuthenticationPhoneNumber(clean)) {
            is TdlResult.Success -> Result.success(Unit)
            is TdlResult.Failure -> Result.failure(IllegalStateException(res.message))
        }
    }

    suspend fun submitAuthCode(code: String): Result<Unit> {
        val c = client ?: return Result.failure(IllegalStateException("Cliente TDLib não inicializado"))
        val clean = code.trim()
        if (clean.isBlank()) return Result.failure(IllegalArgumentException("Informe o código"))
        return when (val res = c.checkAuthenticationCode(clean)) {
            is TdlResult.Success -> Result.success(Unit)
            is TdlResult.Failure -> Result.failure(IllegalStateException(res.message))
        }
    }

    suspend fun submitPassword(password: String): Result<Unit> {
        val c = client ?: return Result.failure(IllegalStateException("Cliente TDLib não inicializado"))
        return when (val res = c.checkAuthenticationPassword(password)) {
            is TdlResult.Success -> Result.success(Unit)
            is TdlResult.Failure -> Result.failure(IllegalStateException(res.message))
        }
    }

    suspend fun listPrivateChannels(): Result<List<TelegramChannelCandidate>> = withContext(Dispatchers.IO) {
        val c = client ?: return@withContext Result.failure(IllegalStateException("Não conectado"))
        val chatsRes = withFloodRetry { c.getChats(ChatListMain(), 200) }
        if (chatsRes is TdlResult.Failure) {
            return@withContext Result.failure(IllegalStateException(chatsRes.message))
        }
        val chatIds = (chatsRes as TdlResult.Success).result.chatIds
        val channels = mutableListOf<TelegramChannelCandidate>()
        for (chatId in chatIds) {
            val chatRes = c.getChat(chatId)
            val chat = (chatRes as? TdlResult.Success)?.result ?: continue
            val sgType = chat.type as? ChatTypeSupergroup ?: continue
            if (!sgType.isChannel) continue
            val sgRes = c.getSupergroup(sgType.supergroupId)
            val sg = (sgRes as? TdlResult.Success)?.result ?: continue
            val isPublic = sg.usernames?.activeUsernames?.isNotEmpty() == true
            if (!isPublic) {
                channels.add(TelegramChannelCandidate(chat.id, chat.title))
            }
        }
        Result.success(channels)
    }

    suspend fun findStorageChannel(
        preferredChatId: Long?,
        preferredTitle: String?
    ): Result<TelegramChannelCandidate> = withContext(Dispatchers.IO) {
        val c = client ?: return@withContext Result.failure(IllegalStateException("Não conectado"))

        if (preferredChatId != null && preferredChatId != 0L) {
            val chatRes = c.getChat(preferredChatId)
            if (chatRes is TdlResult.Success) {
                val chat = chatRes.result
                val sgType = chat.type as? ChatTypeSupergroup
                if (sgType != null && sgType.isChannel) {
                    return@withContext Result.success(TelegramChannelCandidate(chat.id, chat.title))
                }
            }
        }

        val channelsRes = listPrivateChannels()
        if (channelsRes.isFailure) {
            return@withContext Result.failure(channelsRes.exceptionOrNull()!!)
        }
        val channels = channelsRes.getOrThrow()
        val targetTitle = preferredTitle?.takeIf { it.isNotBlank() } ?: DEFAULT_CHANNEL_TITLE

        val exactMatch = channels.firstOrNull { it.title.equals(targetTitle, ignoreCase = true) }
            ?: channels.firstOrNull { it.title.equals(DEFAULT_CHANNEL_TITLE, ignoreCase = true) }
            ?: channels.firstOrNull { it.title.contains("NuvemDisk", ignoreCase = true) }

        if (exactMatch != null) {
            return@withContext Result.success(exactMatch)
        }

        // Fallback: probe recent messages of private channels for #NUVEMDISK_INDEX_V1
        for (candidate in channels) {
            val snapMsg = findLatestSnapshotMessage(c, candidate.chatId)
            if (snapMsg != null) {
                return@withContext Result.success(candidate)
            }
        }

        Result.failure(IllegalStateException("Canal privado '$targetTitle' não encontrado nesta conta Telegram."))
    }

    suspend fun loadLatestSnapshot(chatId: Long): Result<MetadataSnapshot> = withContext(Dispatchers.IO) {
        val c = client ?: return@withContext Result.failure(IllegalStateException("Não conectado"))
        try {
            val snapMsg = findLatestSnapshotMessage(c, chatId)
                ?: return@withContext Result.failure(
                    IllegalStateException("Nenhum índice '#NUVEMDISK_INDEX_V1' encontrado no canal. Envie ou sincronize um arquivo pelo NuvemDisk do PC primeiro.")
                )

            val doc = (snapMsg.content as? MessageDocument)?.document
                ?: return@withContext Result.failure(IllegalStateException("Mensagem de índice não contém documento."))

            val downloadedPath = downloadTdFile(c, doc.document, priority = 32, onProgress = null)
            val jsonText = File(downloadedPath).readText(Charsets.UTF_8)
            val snapshot = json.decodeFromString<MetadataSnapshot>(jsonText)
            Result.success(snapshot)
        } catch (t: Throwable) {
            Result.failure(t)
        }
    }

    private suspend fun findLatestSnapshotMessage(
        c: TdlClient,
        chatId: Long
    ): dev.g000sha256.tdl.dto.Message? {
        runCatching { c.openChat(chatId) }
        try {
            val candidates = mutableListOf<dev.g000sha256.tdl.dto.Message>()

            // Always fetch latest history from server first (search index can lag behind new uploads)
            val historyRes = withFloodRetry {
                c.getChatHistory(
                    chatId = chatId,
                    fromMessageId = 0L,
                    offset = 0,
                    limit = 100,
                    onlyLocal = false
                )
            }
            if (historyRes is TdlResult.Success) {
                historyRes.result.messages.filterNotNull().forEach { msg ->
                    val content = msg.content
                    if (content is MessageDocument && content.caption.text.contains(SNAPSHOT_TAG)) {
                        candidates.add(msg)
                    }
                }
            }

            // Also query server search in case >100 chunks were uploaded after the last snapshot
            val searchRes = withFloodRetry {
                c.searchChatMessages(
                    chatId = chatId,
                    topicId = null,
                    query = SNAPSHOT_TAG,
                    senderId = null,
                    fromMessageId = 0L,
                    offset = 0,
                    limit = 15,
                    filter = SearchMessagesFilterDocument()
                )
            }
            if (searchRes is TdlResult.Success) {
                searchRes.result.messages.forEach { msg ->
                    val content = msg.content
                    if (content is MessageDocument && content.caption.text.contains(SNAPSHOT_TAG)) {
                        candidates.add(msg)
                    }
                }
            }

            return candidates.maxByOrNull { it.id }
        } finally {
            runCatching { c.closeChat(chatId) }
        }
    }

    suspend fun downloadNodeToCache(
        node: VirtualNode,
        isThumbnailPreview: Boolean = false,
        onProgress: ((Long, Long) -> Unit)? = null
    ): Result<File> = withContext(Dispatchers.IO) {
        if (node.isDirectory) {
            return@withContext Result.failure(IllegalArgumentException("Pasta não pode ser baixada como arquivo único."))
        }
        val cached = diskCache.getAssembledFile(node)
        if (diskCache.hasValidCachedFile(node)) {
            onProgress?.invoke(node.size, node.size)
            return@withContext Result.success(cached)
        }

        val existing = activeNodeDownloads[node.id]
        if (existing != null) {
            return@withContext runCatching { existing.await() }
        }

        val deferred = CompletableDeferred<File>()
        val prev = activeNodeDownloads.putIfAbsent(node.id, deferred)
        if (prev != null) {
            return@withContext runCatching { prev.await() }
        }

        try {
            val resultFile = if (isThumbnailPreview) {
                previewSemaphore.withPermit {
                    performNodeDownload(node, priority = 16, onProgress = onProgress)
                }
            } else {
                performNodeDownload(node, priority = 30, onProgress = onProgress)
            }
            deferred.complete(resultFile)
            Result.success(resultFile)
        } catch (t: Throwable) {
            deferred.completeExceptionally(t)
            Result.failure(t)
        } finally {
            activeNodeDownloads.remove(node.id, deferred)
        }
    }

    private suspend fun performNodeDownload(
        node: VirtualNode,
        priority: Int,
        onProgress: ((Long, Long) -> Unit)?
    ): File {
        // Double check cache after acquiring semaphore
        val destFile = diskCache.getAssembledFile(node)
        if (diskCache.hasValidCachedFile(node)) {
            onProgress?.invoke(node.size, node.size)
            return destFile
        }

        val c = client ?: throw IllegalStateException("Não conectado ao Telegram.")
        val chunks = node.chunks.sortedBy { it.chunkIndex }
        if (chunks.isEmpty()) {
            throw IllegalStateException("Arquivo '${node.name}' sem fragmentos registrados.")
        }

        val totalBytes = node.size.takeIf { it > 0L } ?: chunks.sumOf { it.size }
        val tempAssembly = diskCache.getTempAssemblyFile(node.id)
        if (tempAssembly.exists()) tempAssembly.delete()

        try {
            coroutineContext.ensureActive()

            if (chunks.size == 1) {
                val chunk = chunks.first()
                val tdFile = resolveChunkTdFile(c, chunk)
                val localPath = try {
                    downloadTdFile(c, tdFile, priority = priority) { chunkDownloaded, _ ->
                        onProgress?.invoke(chunkDownloaded.coerceAtMost(totalBytes), totalBytes)
                    }
                } catch (t: Throwable) {
                    resolvedChunkFiles.remove(chunk.telegramChatId to chunk.telegramMessageId)
                    throw t
                }
                coroutineContext.ensureActive()
                FileOutputStream(tempAssembly).use { out ->
                    FileInputStream(File(localPath)).use { input ->
                        input.copyTo(out, 512 * 1024)
                    }
                }
            } else {
                val chunkProgress = AtomicLongArray(chunks.size)
                val chunkDownloadSemaphore = Semaphore(3)
                val localPaths = coroutineScope {
                    chunks.mapIndexed { idx, chunk ->
                        async {
                            chunkDownloadSemaphore.withPermit {
                                coroutineContext.ensureActive()
                                val tdFile = resolveChunkTdFile(c, chunk)
                                val path = try {
                                    downloadTdFile(c, tdFile, priority = priority) { chunkDownloaded, _ ->
                                        chunkProgress.set(idx, chunkDownloaded)
                                        var sum = 0L
                                        for (k in 0 until chunks.size) {
                                            sum += chunkProgress.get(k)
                                        }
                                        onProgress?.invoke(sum.coerceAtMost(totalBytes), totalBytes)
                                    }
                                } catch (t: Throwable) {
                                    resolvedChunkFiles.remove(chunk.telegramChatId to chunk.telegramMessageId)
                                    throw t
                                }
                                chunkProgress.set(idx, chunk.size.takeIf { it > 0 } ?: File(path).length())
                                path
                            }
                        }
                    }.awaitAll()
                }

                coroutineContext.ensureActive()
                FileOutputStream(tempAssembly).use { out ->
                    for (localPath in localPaths) {
                        coroutineContext.ensureActive()
                        FileInputStream(File(localPath)).use { input ->
                            input.copyTo(out, 512 * 1024)
                        }
                    }
                }
            }

            destFile.parentFile?.mkdirs()
            if (destFile.exists()) destFile.delete()
            if (!tempAssembly.renameTo(destFile)) {
                tempAssembly.copyTo(destFile, overwrite = true)
                tempAssembly.delete()
            }
            onProgress?.invoke(totalBytes, totalBytes)
            return destFile
        } catch (t: Throwable) {
            if (tempAssembly.exists()) tempAssembly.delete()
            throw t
        }
    }

    private suspend fun resolveChunkTdFile(c: TdlClient, chunk: FileChunkInfo): TdFile {
        if (chunk.telegramChatId != 0L && chunk.telegramMessageId != 0L) {
            val cacheKey = chunk.telegramChatId to chunk.telegramMessageId
            resolvedChunkFiles[cacheKey]?.let { return it }

            val msgRes = withFloodRetry {
                c.getMessage(chatId = chunk.telegramChatId, messageId = chunk.telegramMessageId)
            }
            if (msgRes is TdlResult.Success) {
                val doc = (msgRes.result.content as? MessageDocument)?.document?.document
                if (doc != null) {
                    resolvedChunkFiles[cacheKey] = doc
                    return doc
                }
            }
        }

        val remoteId = chunk.telegramRemoteId
        if (!remoteId.isNullOrBlank()) {
            val remoteRes = withFloodRetry {
                c.getRemoteFile(remoteFileId = remoteId, fileType = FileTypeDocument())
            }
            if (remoteRes is TdlResult.Success) {
                return remoteRes.result
            }
        }

        throw IllegalStateException("Fragmento #${chunk.chunkIndex} não encontrado no Telegram.")
    }

    private suspend fun downloadTdFile(
        c: TdlClient,
        tdFile: TdFile,
        priority: Int,
        onProgress: ((Long, Long) -> Unit)?
    ): String {
        coroutineContext.ensureActive()
        val currentLocal = File(tdFile.local.path)
        if (tdFile.local.isDownloadingCompleted && tdFile.local.path.isNotBlank() && currentLocal.exists()) {
            return tdFile.local.path
        }

        val deferred = CompletableDeferred<TdFile>()
        activeFileWaiters[tdFile.id] = DownloadWaiter(deferred, onProgress)
        try {
            val startRes = withFloodRetry {
                c.downloadFile(
                    fileId = tdFile.id,
                    priority = priority,
                    offset = 0L,
                    limit = 0L,
                    synchronous = false
                )
            }
            if (startRes is TdlResult.Failure) {
                throw IllegalStateException("Erro ao baixar do Telegram (${startRes.code}): ${startRes.message}")
            }
            val initial = (startRes as TdlResult.Success).result
            val initialFile = File(initial.local.path)
            if (initial.local.isDownloadingCompleted && initial.local.path.isNotBlank() && initialFile.exists()) {
                return initial.local.path
            }

            val completed = deferred.await()
            return completed.local.path
        } finally {
            activeFileWaiters.remove(tdFile.id)
        }
    }

    private suspend fun <T> withFloodRetry(block: suspend () -> TdlResult<T>): TdlResult<T> {
        var last: TdlResult<T>? = null
        repeat(4) { attempt ->
            val res = block()
            if (res is TdlResult.Success) return res
            last = res
            val fail = res as TdlResult.Failure
            val waitSec = FLOOD_WAIT_REGEX.find(fail.message)?.groupValues?.getOrNull(1)?.toIntOrNull()
            if (waitSec != null && attempt < 3) {
                delay((waitSec.coerceIn(1, 120) + 1) * 1000L)
            } else {
                return res
            }
        }
        return last!!
    }

    suspend fun logOut(wipeSession: Boolean = true) = lifecycleMutex.withLock {
        val c = client
        if (c != null) {
            runCatching { c.logOut() }
        }
        disposeInternal()
        if (wipeSession) {
            sessionDir.deleteRecursively()
            sessionDir.mkdirs()
        }
        _accountLabel.value = null
        currentApiId = 0
        currentApiHash = ""
        _authState.value = AuthUiState.NeedCredentials
    }

    private suspend fun disposeInternal() {
        collectorJobs.forEach { it.cancel() }
        collectorJobs = emptyList()
        resolvedChunkFiles.clear()
        val old = client
        client = null
        if (old != null) {
            runCatching { old.close() }
        }
    }
}
