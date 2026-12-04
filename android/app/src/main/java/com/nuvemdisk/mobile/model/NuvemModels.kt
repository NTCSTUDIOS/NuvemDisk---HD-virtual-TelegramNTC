package com.nuvemdisk.mobile.model

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable

@Serializable
data class MetadataSnapshot(
    @SerialName("FormatVersion") val formatVersion: Int = 1,
    @SerialName("ExportedUtc") val exportedUtc: String = "",
    @SerialName("Nodes") val nodes: List<VirtualNode> = emptyList()
)

@Serializable
data class VirtualNode(
    @SerialName("Id") val id: Long,
    @SerialName("ParentId") val parentId: Long? = null,
    @SerialName("Name") val name: String = "",
    @SerialName("IsDirectory") val isDirectory: Boolean = false,
    @SerialName("Size") val size: Long = 0,
    @SerialName("Attributes") val attributes: Long = 0,
    @SerialName("CreatedUtc") val createdUtc: String = "",
    @SerialName("ModifiedUtc") val modifiedUtc: String = "",
    @SerialName("AccessedUtc") val accessedUtc: String = "",
    @SerialName("Sha256") val sha256: String? = null,
    @SerialName("TelegramChatId") val telegramChatId: Long = 0,
    @SerialName("ManifestMessageId") val manifestMessageId: Long = 0,
    @SerialName("SyncState") val syncState: Int = 0,
    @SerialName("Version") val version: Long = 1,
    @SerialName("FullPath") val fullPath: String = "/",
    @SerialName("Chunks") val chunks: List<FileChunkInfo> = emptyList()
) {
    val extension: String
        get() = name.substringAfterLast('.', "").lowercase()

    val isPhoto: Boolean
        get() = !isDirectory && extension in PHOTO_EXTENSIONS

    val isVideo: Boolean
        get() = !isDirectory && extension in VIDEO_EXTENSIONS

    val isAudio: Boolean
        get() = !isDirectory && extension in AUDIO_EXTENSIONS

    val mediaCategory: MediaCategory
        get() = when {
            isDirectory -> MediaCategory.FOLDER
            isPhoto -> MediaCategory.PHOTO
            isVideo -> MediaCategory.VIDEO
            isAudio -> MediaCategory.AUDIO
            else -> MediaCategory.OTHER
        }

    companion object {
        val PHOTO_EXTENSIONS = setOf(
            "jpg", "jpeg", "png", "webp", "gif", "bmp", "heic", "heif", "avif"
        )
        val VIDEO_EXTENSIONS = setOf(
            "mp4", "mkv", "mov", "avi", "webm", "m4v", "3gp"
        )
        val AUDIO_EXTENSIONS = setOf(
            "mp3", "m4a", "aac", "ogg", "opus", "flac", "wav"
        )
    }
}

@Serializable
data class FileChunkInfo(
    @SerialName("Id") val id: Long = 0,
    @SerialName("NodeId") val nodeId: Long = 0,
    @SerialName("ChunkIndex") val chunkIndex: Int = 0,
    @SerialName("Offset") val offset: Long = 0,
    @SerialName("Size") val size: Long = 0,
    @SerialName("Sha256") val sha256: String = "",
    @SerialName("TelegramChatId") val telegramChatId: Long = 0,
    @SerialName("TelegramMessageId") val telegramMessageId: Long = 0,
    @SerialName("TelegramFileId") val telegramFileId: Int = 0,
    @SerialName("TelegramRemoteId") val telegramRemoteId: String? = null,
    @SerialName("Status") val status: Int = 0,
    @SerialName("RetryCount") val retryCount: Int = 0
)

enum class MediaCategory {
    FOLDER,
    PHOTO,
    VIDEO,
    AUDIO,
    OTHER
}

enum class BrowserFilter(val label: String) {
    ALL("Tudo"),
    PHOTOS("Fotos"),
    VIDEOS("Vídeos"),
    DOCUMENTS("Outros")
}

data class TelegramChannelCandidate(
    val chatId: Long,
    val title: String
)

sealed interface AuthUiState {
    data object Idle : AuthUiState
    data object Initializing : AuthUiState
    data object NeedCredentials : AuthUiState
    data object NeedPhoneNumber : AuthUiState
    data class NeedCode(val hint: String = "") : AuthUiState
    data class NeedPassword(val hint: String = "") : AuthUiState
    data object Ready : AuthUiState
    data class Error(val message: String) : AuthUiState
}

data class DownloadTaskState(
    val nodeId: Long,
    val fileName: String,
    val bytesTransferred: Long,
    val totalBytes: Long,
    val completed: Boolean = false,
    val savedLocation: String? = null,
    val error: String? = null
) {
    val progress: Float
        get() = if (totalBytes > 0) (bytesTransferred.toFloat() / totalBytes).coerceIn(0f, 1f) else 0f
}

fun formatBytes(bytes: Long): String {
    if (bytes < 1024L) return "$bytes B"
    val kb = bytes / 1024.0
    if (kb < 1024.0) return "%.1f KB".format(kb)
    val mb = kb / 1024.0
    if (mb < 1024.0) return "%.1f MB".format(mb)
    val gb = mb / 1024.0
    return "%.2f GB".format(gb)
}

fun formatIsoDateShort(iso: String): String {
    if (iso.length < 10) return ""
    val date = iso.substring(0, 10)
    val parts = date.split('-')
    return if (parts.size == 3) "${parts[2]}/${parts[1]}/${parts[0]}" else date
}
