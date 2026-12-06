package com.nuvemdisk.mobile.ui

import android.app.Application
import android.content.Context
import android.util.Base64
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.nuvemdisk.mobile.NuvemDiskApp
import com.nuvemdisk.mobile.model.AuthUiState
import com.nuvemdisk.mobile.model.BrowserFilter
import com.nuvemdisk.mobile.model.DownloadTaskState
import com.nuvemdisk.mobile.model.TelegramChannelCandidate
import com.nuvemdisk.mobile.model.VirtualNode
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.security.SecureRandom
import java.util.concurrent.ConcurrentHashMap

data class FolderStats(
    val directItems: Int,
    val recursivePhotos: Int,
    val totalSizeBytes: Long
)

data class BrowserUiState(
    val isLoadingIndex: Boolean = false,
    val indexError: String? = null,
    val lastSyncedText: String? = null,
    val activeChannel: TelegramChannelCandidate? = null,
    val availableChannels: List<TelegramChannelCandidate> = emptyList(),
    val currentFolderId: Long? = null,
    val breadcrumbs: List<VirtualNode> = emptyList(),
    val visibleFolders: List<VirtualNode> = emptyList(),
    val visibleFiles: List<VirtualNode> = emptyList(),
    val folderStats: Map<Long, FolderStats> = emptyMap(),
    val filter: BrowserFilter = BrowserFilter.ALL,
    val searchQuery: String = "",
    val isGridMode: Boolean = true,
    val autoLoadThumbnails: Boolean = true,
    val selectedNodeIds: Set<Long> = emptySet(),
    val cachedThumbPaths: Map<Long, String> = emptyMap(),
    val loadingThumbIds: Set<Long> = emptySet(),
    val activeDownloads: Map<Long, DownloadTaskState> = emptyMap(),
    val statusMessage: String? = null,
    val cacheUsedBytes: Long = 0L,
    val viewerPhotoList: List<VirtualNode> = emptyList(),
    val viewerInitialIndex: Int = 0,
    val isViewerOpen: Boolean = false
)

class MainViewModel(application: Application) : AndroidViewModel(application) {
    private val app = application as NuvemDiskApp
    private val telegram = app.telegramManager
    private val diskCache = app.diskCache
    private val prefs = application.getSharedPreferences("nuvemdisk_prefs", Context.MODE_PRIVATE)

    val authState: StateFlow<AuthUiState> = telegram.authState
    val accountLabel: StateFlow<String?> = telegram.accountLabel

    private val _ui = MutableStateFlow(
        BrowserUiState(
            isGridMode = prefs.getBoolean("grid_mode", true),
            autoLoadThumbnails = prefs.getBoolean("auto_thumbs", true),
            cacheUsedBytes = diskCache.getCacheUsedBytes()
        )
    )
    val ui: StateFlow<BrowserUiState> = _ui.asStateFlow()

    private val _authError = MutableStateFlow<String?>(null)
    val authError: StateFlow<String?> = _authError.asStateFlow()

    private val _isAuthBusy = MutableStateFlow(false)
    val isAuthBusy: StateFlow<Boolean> = _isAuthBusy.asStateFlow()

    private var allNodes: List<VirtualNode> = emptyList()
    private var nodeById: Map<Long, VirtualNode> = emptyMap()
    private var indexLoadedOnce = false
    private val thumbJobs = ConcurrentHashMap<Long, Job>()
    private var lastCacheSizeRefreshMs = 0L

    val savedApiId: String
        get() = prefs.getInt("api_id", 0).let { if (it > 0) it.toString() else "" }

    val savedApiHash: String
        get() = prefs.getString("api_hash", "") ?: ""

    init {
        viewModelScope.launch {
            telegram.authState.collect { state ->
                if (state is AuthUiState.Ready && !indexLoadedOnce) {
                    indexLoadedOnce = true
                    loadChannelAndSnapshot()
                } else if (state is AuthUiState.NeedCredentials || state is AuthUiState.NeedPhoneNumber) {
                    indexLoadedOnce = false
                }
            }
        }

        val apiId = prefs.getInt("api_id", 0)
        val apiHash = prefs.getString("api_hash", "") ?: ""
        viewModelScope.launch {
            telegram.start(apiId, apiHash, getOrCreateDbKey())
        }
    }

    fun connectWithCredentials(apiIdText: String, apiHashText: String) {
        val apiId = apiIdText.trim().toIntOrNull()
        val apiHash = apiHashText.trim()
        if (apiId == null || apiId <= 0 || apiHash.length < 10) {
            _authError.value = "Informe um API ID numérico válido e um API Hash de my.telegram.org."
            return
        }
        _authError.value = null
        prefs.edit()
            .putInt("api_id", apiId)
            .putString("api_hash", apiHash)
            .apply()

        viewModelScope.launch {
            _isAuthBusy.value = true
            try {
                telegram.start(apiId, apiHash, getOrCreateDbKey())
            } finally {
                _isAuthBusy.value = false
            }
        }
    }

    fun submitPhone(phone: String) {
        viewModelScope.launch {
            _isAuthBusy.value = true
            _authError.value = null
            val res = telegram.submitPhoneNumber(phone)
            if (res.isFailure) {
                _authError.value = res.exceptionOrNull()?.message ?: "Erro ao enviar telefone."
            }
            _isAuthBusy.value = false
        }
    }

    fun submitCode(code: String) {
        viewModelScope.launch {
            _isAuthBusy.value = true
            _authError.value = null
            val res = telegram.submitAuthCode(code)
            if (res.isFailure) {
                _authError.value = res.exceptionOrNull()?.message ?: "Código inválido."
            }
            _isAuthBusy.value = false
        }
    }

    fun submitPassword(password: String) {
        viewModelScope.launch {
            _isAuthBusy.value = true
            _authError.value = null
            val res = telegram.submitPassword(password)
            if (res.isFailure) {
                _authError.value = res.exceptionOrNull()?.message ?: "Senha 2FA incorreta."
            }
            _isAuthBusy.value = false
        }
    }

    fun logOut() {
        cancelAllThumbnailJobs()
        viewModelScope.launch {
            _isAuthBusy.value = true
            indexLoadedOnce = false
            allNodes = emptyList()
            nodeById = emptyMap()
            telegram.logOut(wipeSession = true)
            _ui.update {
                BrowserUiState(
                    isGridMode = it.isGridMode,
                    autoLoadThumbnails = it.autoLoadThumbnails,
                    cacheUsedBytes = diskCache.getCacheUsedBytes()
                )
            }
            _isAuthBusy.value = false
        }
    }

    fun loadChannelAndSnapshot(forceChannelId: Long? = null) {
        viewModelScope.launch {
            _ui.update { it.copy(isLoadingIndex = true, indexError = null) }

            val channelsRes = telegram.listPrivateChannels()
            val channels = channelsRes.getOrDefault(emptyList())

            val preferredId = forceChannelId ?: prefs.getLong("channel_id", 0L).takeIf { it != 0L }
            val preferredTitle = prefs.getString("channel_title", "NuvemDisk Storage")

            val targetRes = if (forceChannelId != null) {
                val found = channels.firstOrNull { it.chatId == forceChannelId }
                if (found != null) Result.success(found)
                else telegram.findStorageChannel(forceChannelId, preferredTitle)
            } else {
                telegram.findStorageChannel(preferredId, preferredTitle)
            }

            if (targetRes.isFailure) {
                _ui.update {
                    it.copy(
                        isLoadingIndex = false,
                        availableChannels = channels,
                        indexError = targetRes.exceptionOrNull()?.message ?: "Canal NuvemDisk não encontrado."
                    )
                }
                return@launch
            }

            val channel = targetRes.getOrThrow()
            prefs.edit()
                .putLong("channel_id", channel.chatId)
                .putString("channel_title", channel.title)
                .apply()

            val snapRes = telegram.loadLatestSnapshot(channel.chatId)
            if (snapRes.isFailure) {
                _ui.update {
                    it.copy(
                        isLoadingIndex = false,
                        activeChannel = channel,
                        availableChannels = channels,
                        indexError = snapRes.exceptionOrNull()?.message ?: "Falha ao baixar índice do canal."
                    )
                }
                return@launch
            }

            val snapshot = snapRes.getOrThrow()
            allNodes = snapshot.nodes
            nodeById = snapshot.nodes.associateBy { it.id }

            val stats = computeFolderStats(allNodes)
            val cachedMap = mutableMapOf<Long, String>()
            for (n in allNodes) {
                if (!n.isDirectory && n.isPhoto && diskCache.hasValidCachedFile(n)) {
                    cachedMap[n.id] = diskCache.getAssembledFile(n).absolutePath
                }
            }

            _ui.update {
                it.copy(
                    isLoadingIndex = false,
                    indexError = null,
                    lastSyncedText = snapshot.exportedUtc,
                    activeChannel = channel,
                    availableChannels = channels,
                    folderStats = stats,
                    cachedThumbPaths = cachedMap,
                    statusMessage = "Índice atualizado (${snapshot.nodes.size} itens)"
                )
            }
            refreshCacheSizeAsync(force = true)
            recomputeVisibleNodes()
        }
    }

    fun selectChannel(channel: TelegramChannelCandidate) {
        cancelAllThumbnailJobs()
        _ui.update { it.copy(currentFolderId = null, selectedNodeIds = emptySet()) }
        loadChannelAndSnapshot(forceChannelId = channel.chatId)
    }

    fun navigateToFolder(folderId: Long?) {
        cancelAllThumbnailJobs()
        _ui.update {
            it.copy(
                currentFolderId = folderId,
                selectedNodeIds = emptySet(),
                searchQuery = ""
            )
        }
        recomputeVisibleNodes()
    }

    fun navigateUp(): Boolean {
        val currentId = _ui.value.currentFolderId ?: return false
        val parentId = nodeById[currentId]?.parentId
        navigateToFolder(parentId)
        return true
    }

    fun setFilter(filter: BrowserFilter) {
        cancelAllThumbnailJobs()
        _ui.update { it.copy(filter = filter) }
        recomputeVisibleNodes()
    }

    fun setSearchQuery(query: String) {
        cancelAllThumbnailJobs()
        _ui.update { it.copy(searchQuery = query) }
        recomputeVisibleNodes()
    }

    fun toggleGridMode() {
        val next = !_ui.value.isGridMode
        prefs.edit().putBoolean("grid_mode", next).apply()
        _ui.update { it.copy(isGridMode = next) }
    }

    fun toggleAutoThumbnails() {
        val next = !_ui.value.autoLoadThumbnails
        prefs.edit().putBoolean("auto_thumbs", next).apply()
        _ui.update { it.copy(autoLoadThumbnails = next) }
    }

    fun toggleSelectNode(nodeId: Long) {
        _ui.update { state ->
            val updated = if (nodeId in state.selectedNodeIds) {
                state.selectedNodeIds - nodeId
            } else {
                state.selectedNodeIds + nodeId
            }
            state.copy(selectedNodeIds = updated)
        }
    }

    fun clearSelection() {
        _ui.update { it.copy(selectedNodeIds = emptySet()) }
    }

    fun selectAllVisible() {
        _ui.update { state ->
            val allVisible = (state.visibleFolders + state.visibleFiles).map { it.id }.toSet()
            state.copy(selectedNodeIds = allVisible)
        }
    }

    fun requestPhotoThumbnail(
        node: VirtualNode,
        forceLoad: Boolean = false,
        highPriority: Boolean = false
    ) {
        if (!node.isPhoto) return
        if (_ui.value.cachedThumbPaths.containsKey(node.id)) return
        if (!highPriority && _ui.value.loadingThumbIds.contains(node.id)) return
        if (!forceLoad && (!_ui.value.autoLoadThumbnails || node.size > 25L * 1024 * 1024)) return

        if (highPriority) {
            thumbJobs.remove(node.id)?.cancel()
        }

        _ui.update { it.copy(loadingThumbIds = it.loadingThumbIds + node.id) }
        lateinit var job: Job
        job = viewModelScope.launch(start = CoroutineStart.LAZY) {
            try {
                val res = telegram.downloadNodeToCache(node, isThumbnailPreview = !highPriority)
                _ui.update { state ->
                    val newMap = if (res.isSuccess) {
                        state.cachedThumbPaths + (node.id to res.getOrThrow().absolutePath)
                    } else {
                        state.cachedThumbPaths
                    }
                    state.copy(cachedThumbPaths = newMap)
                }
                if (res.isSuccess) {
                    refreshCacheSizeAsync(force = false)
                }
            } finally {
                if (thumbJobs.remove(node.id, job)) {
                    _ui.update { it.copy(loadingThumbIds = it.loadingThumbIds - node.id) }
                }
            }
        }
        thumbJobs[node.id] = job
        job.start()
    }

    fun requestViewerPhoto(node: VirtualNode, highPriority: Boolean) {
        requestPhotoThumbnail(node, forceLoad = true, highPriority = highPriority)
    }

    private fun cancelAllThumbnailJobs() {
        val jobs = thumbJobs.values.toList()
        thumbJobs.clear()
        jobs.forEach { it.cancel() }
        _ui.update { it.copy(loadingThumbIds = emptySet()) }
    }

    private fun refreshCacheSizeAsync(force: Boolean) {
        val now = System.currentTimeMillis()
        if (!force && now - lastCacheSizeRefreshMs < 4000L) return
        lastCacheSizeRefreshMs = now
        viewModelScope.launch(Dispatchers.IO) {
            val bytes = diskCache.getCacheUsedBytes()
            _ui.update { it.copy(cacheUsedBytes = bytes) }
        }
    }

    fun openPhotoViewer(photoNode: VirtualNode) {
        val photos = _ui.value.visibleFiles.filter { it.isPhoto }
        val idx = photos.indexOfFirst { it.id == photoNode.id }.coerceAtLeast(0)
        _ui.update {
            it.copy(
                viewerPhotoList = if (photos.isEmpty()) listOf(photoNode) else photos,
                viewerInitialIndex = idx,
                isViewerOpen = true
            )
        }
        requestPhotoThumbnail(photoNode, forceLoad = true, highPriority = true)
    }

    fun closePhotoViewer() {
        _ui.update { it.copy(isViewerOpen = false) }
    }

    fun downloadAndSaveNode(node: VirtualNode) {
        viewModelScope.launch {
            downloadSingleInternal(node)
        }
    }

    fun downloadAndOpenFile(node: VirtualNode) {
        viewModelScope.launch {
            val file = ensureNodeCachedWithProgress(node) ?: return@launch
            runCatching {
                diskCache.openFileExternally(node, file)
            }.onFailure { err ->
                _ui.update { it.copy(statusMessage = "Salvo em cache. Sem app para abrir ${node.name}: ${err.message}") }
            }
        }
    }

    fun shareNode(node: VirtualNode) {
        viewModelScope.launch {
            val file = ensureNodeCachedWithProgress(node) ?: return@launch
            runCatching {
                diskCache.shareFile(node, file)
            }.onFailure { err ->
                _ui.update { it.copy(statusMessage = "Erro ao compartilhar: ${err.message}") }
            }
        }
    }

    fun downloadSelectedItems() {
        val selected = _ui.value.selectedNodeIds
        if (selected.isEmpty()) return

        val filesToDownload = collectFilesRecursively(selected)
        _ui.update { it.copy(selectedNodeIds = emptySet()) }

        if (filesToDownload.isEmpty()) {
            _ui.update { it.copy(statusMessage = "Nenhum arquivo encontrado nas pastas selecionadas.") }
            return
        }

        viewModelScope.launch {
            var successCount = 0
            for (fileNode in filesToDownload) {
                if (downloadSingleInternal(fileNode)) {
                    successCount++
                }
            }
            _ui.update {
                it.copy(statusMessage = "$successCount de ${filesToDownload.size} arquivo(s) salvo(s) na Galeria/Downloads.")
            }
        }
    }

    private suspend fun downloadSingleInternal(node: VirtualNode): Boolean {
        val cached = ensureNodeCachedWithProgress(node) ?: return false
        return try {
            val savedPath = withContext(Dispatchers.IO) {
                diskCache.saveToDevice(node, cached)
            }
            _ui.update { state ->
                val doneTask = DownloadTaskState(
                    nodeId = node.id,
                    fileName = node.name,
                    bytesTransferred = node.size,
                    totalBytes = node.size,
                    completed = true,
                    savedLocation = savedPath
                )
                state.copy(
                    activeDownloads = state.activeDownloads + (node.id to doneTask),
                    statusMessage = "Salvo: $savedPath"
                )
            }
            true
        } catch (t: Throwable) {
            _ui.update { state ->
                val failTask = DownloadTaskState(
                    nodeId = node.id,
                    fileName = node.name,
                    bytesTransferred = 0L,
                    totalBytes = node.size,
                    error = t.message
                )
                state.copy(
                    activeDownloads = state.activeDownloads + (node.id to failTask),
                    statusMessage = "Erro ao salvar ${node.name}: ${t.message}"
                )
            }
            false
        }
    }

    private suspend fun ensureNodeCachedWithProgress(node: VirtualNode): File? {
        _ui.update { state ->
            state.copy(
                activeDownloads = state.activeDownloads + (
                    node.id to DownloadTaskState(
                        nodeId = node.id,
                        fileName = node.name,
                        bytesTransferred = 0L,
                        totalBytes = node.size
                    )
                    )
            )
        }

        val res = telegram.downloadNodeToCache(node, isThumbnailPreview = false) { transferred, total ->
            _ui.update { state ->
                val cur = state.activeDownloads[node.id] ?: return@update state
                state.copy(
                    activeDownloads = state.activeDownloads + (
                        node.id to cur.copy(
                            bytesTransferred = transferred,
                            totalBytes = total.coerceAtLeast(1L)
                        )
                        )
                )
            }
        }

        return if (res.isSuccess) {
            val file = res.getOrThrow()
            _ui.update { state ->
                val updatedThumbs = if (node.isPhoto) {
                    state.cachedThumbPaths + (node.id to file.absolutePath)
                } else {
                    state.cachedThumbPaths
                }
                state.copy(
                    cachedThumbPaths = updatedThumbs
                )
            }
            refreshCacheSizeAsync(force = true)
            file
        } else {
            val msg = res.exceptionOrNull()?.message ?: "Falha no download"
            _ui.update { state ->
                state.copy(
                    activeDownloads = state.activeDownloads + (
                        node.id to DownloadTaskState(
                            nodeId = node.id,
                            fileName = node.name,
                            bytesTransferred = 0L,
                            totalBytes = node.size,
                            error = msg
                        )
                        ),
                    statusMessage = "Erro em ${node.name}: $msg"
                )
            }
            null
        }
    }

    fun clearLocalCache() {
        viewModelScope.launch(Dispatchers.IO) {
            diskCache.clearCache()
            _ui.update {
                it.copy(
                    cachedThumbPaths = emptyMap(),
                    cacheUsedBytes = 0L,
                    statusMessage = "Cache local do celular limpo."
                )
            }
        }
    }

    fun dismissStatusMessage() {
        _ui.update { it.copy(statusMessage = null) }
    }

    fun dismissDownloadBanner(nodeId: Long) {
        _ui.update { it.copy(activeDownloads = it.activeDownloads - nodeId) }
    }

    private fun recomputeVisibleNodes() {
        val state = _ui.value
        val query = state.searchQuery.trim()
        val filter = state.filter

        val breadcrumbs = mutableListOf<VirtualNode>()
        var cursorId = state.currentFolderId
        var guard = 0
        while (cursorId != null && guard < 64) {
            val folder = nodeById[cursorId] ?: break
            breadcrumbs.add(0, folder)
            cursorId = folder.parentId
            guard++
        }

        val candidates = if (query.isNotEmpty()) {
            allNodes.filter { it.name.contains(query, ignoreCase = true) }
        } else {
            allNodes.filter { it.parentId == state.currentFolderId }
        }

        val folders = candidates
            .filter { it.isDirectory }
            .filter { folder ->
                if (filter == BrowserFilter.PHOTOS && query.isEmpty()) {
                    // Keep all folders or folders with photos? Keep folders with photos + empty folders?
                    // Showing folders that contain photos (or all folders) is cleanest; let's keep all folders so user can still browse!
                    true
                } else {
                    true
                }
            }
            .sortedBy { it.name.lowercase() }

        val files = candidates
            .filter { !it.isDirectory }
            .filter { file ->
                when (filter) {
                    BrowserFilter.ALL -> true
                    BrowserFilter.PHOTOS -> file.isPhoto
                    BrowserFilter.VIDEOS -> file.isVideo
                    BrowserFilter.DOCUMENTS -> !file.isPhoto && !file.isVideo
                }
            }
            .sortedBy { it.name.lowercase() }

        _ui.update {
            it.copy(
                breadcrumbs = breadcrumbs,
                visibleFolders = folders,
                visibleFiles = files
            )
        }
    }

    private fun collectFilesRecursively(selectedIds: Set<Long>): List<VirtualNode> {
        val childrenMap = allNodes.groupBy { it.parentId }
        val result = linkedMapOf<Long, VirtualNode>()

        fun visit(node: VirtualNode) {
            if (!node.isDirectory) {
                result[node.id] = node
            } else {
                childrenMap[node.id]?.forEach { visit(it) }
            }
        }

        for (id in selectedIds) {
            nodeById[id]?.let { visit(it) }
        }
        return result.values.toList()
    }

    private fun computeFolderStats(nodes: List<VirtualNode>): Map<Long, FolderStats> {
        val childrenMap = nodes.groupBy { it.parentId }
        val memo = HashMap<Long, FolderStats>()

        fun dfs(folderId: Long): FolderStats {
            memo[folderId]?.let { return it }
            val children = childrenMap[folderId].orEmpty()
            var photos = 0
            var bytes = 0L
            for (c in children) {
                if (c.isDirectory) {
                    val sub = dfs(c.id)
                    photos += sub.recursivePhotos
                    bytes += sub.totalSizeBytes
                } else {
                    if (c.isPhoto) photos++
                    bytes += c.size
                }
            }
            val stats = FolderStats(
                directItems = children.size,
                recursivePhotos = photos,
                totalSizeBytes = bytes
            )
            memo[folderId] = stats
            return stats
        }

        for (n in nodes) {
            if (n.isDirectory) dfs(n.id)
        }
        return memo
    }

    private fun getOrCreateDbKey(): ByteArray {
        val existing = prefs.getString("tdlib_db_key", null)
        if (!existing.isNullOrBlank()) {
            return Base64.decode(existing, Base64.NO_WRAP)
        }
        val key = ByteArray(32).also { SecureRandom().nextBytes(it) }
        prefs.edit().putString("tdlib_db_key", Base64.encodeToString(key, Base64.NO_WRAP)).apply()
        return key
    }
}
