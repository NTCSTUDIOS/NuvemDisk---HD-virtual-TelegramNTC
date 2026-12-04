package com.nuvemdisk.mobile.storage

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.media.MediaScannerConnection
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import androidx.core.content.FileProvider
import com.nuvemdisk.mobile.model.VirtualNode
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.security.MessageDigest

class LocalDiskCache(private val context: Context) {

    private val cacheRoot = File(context.cacheDir, "nuvemdisk_files").apply { mkdirs() }
    private val tempRoot = File(context.cacheDir, "nuvemdisk_tmp").apply { mkdirs() }

    fun getAssembledFile(node: VirtualNode): File {
        val ext = node.extension.takeIf { it.isNotEmpty() }?.let { ".$it" } ?: ".bin"
        return File(cacheRoot, "node_${node.id}_v${node.version}$ext")
    }

    fun hasValidCachedFile(node: VirtualNode): Boolean {
        val f = getAssembledFile(node)
        return f.exists() && f.isFile && (node.size <= 0L || f.length() == node.size)
    }

    fun getTempChunkFile(nodeId: Long, chunkIndex: Int): File =
        File(tempRoot, "chunk_${nodeId}_${chunkIndex}.part")

    fun getTempAssemblyFile(nodeId: Long): File =
        File(tempRoot, "assemble_${nodeId}.tmp")

    fun getCacheUsedBytes(): Long {
        return walkSize(cacheRoot) + walkSize(tempRoot)
    }

    fun clearCache() {
        cacheRoot.listFiles()?.forEach { it.deleteRecursively() }
        tempRoot.listFiles()?.forEach { it.deleteRecursively() }
        cacheRoot.mkdirs()
        tempRoot.mkdirs()
    }

    fun saveToDevice(node: VirtualNode, sourceFile: File): String {
        val mime = guessMimeType(node.name)
        val folderSubpath = extractParentSubpath(node.fullPath)

        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            saveViaMediaStoreQ(node, sourceFile, mime, folderSubpath)
        } else {
            saveLegacyPublicDir(node, sourceFile, mime, folderSubpath)
        }
    }

    fun shareFile(node: VirtualNode, file: File) {
        val authority = "${context.packageName}.fileprovider"
        val uri: Uri = FileProvider.getUriForFile(context, authority, file)
        val mime = guessMimeType(node.name)
        val intent = Intent(Intent.ACTION_SEND).apply {
            type = mime
            putExtra(Intent.EXTRA_STREAM, uri)
            putExtra(Intent.EXTRA_SUBJECT, node.name)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        val chooser = Intent.createChooser(intent, "Compartilhar ${node.name}").apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(chooser)
    }

    fun openFileExternally(node: VirtualNode, file: File) {
        val authority = "${context.packageName}.fileprovider"
        val uri: Uri = FileProvider.getUriForFile(context, authority, file)
        val mime = guessMimeType(node.name)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, mime)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(intent)
    }

    private fun saveViaMediaStoreQ(
        node: VirtualNode,
        sourceFile: File,
        mime: String,
        folderSubpath: String
    ): String {
        val resolver = context.contentResolver
        val (collection, baseDir) = when {
            node.isPhoto -> MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY) to Environment.DIRECTORY_PICTURES
            node.isVideo -> MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY) to Environment.DIRECTORY_MOVIES
            else -> MediaStore.Downloads.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY) to Environment.DIRECTORY_DOWNLOADS
        }

        val relativePath = if (folderSubpath.isEmpty()) {
            "$baseDir/NuvemDisk"
        } else {
            "$baseDir/NuvemDisk/$folderSubpath"
        }

        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, node.name)
            put(MediaStore.MediaColumns.MIME_TYPE, mime)
            put(MediaStore.MediaColumns.RELATIVE_PATH, relativePath)
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }

        val itemUri = resolver.insert(collection, values)
            ?: error("Não foi possível criar arquivo no armazenamento do dispositivo.")

        try {
            resolver.openOutputStream(itemUri)?.use { out ->
                FileInputStream(sourceFile).use { input ->
                    input.copyTo(out, 256 * 1024)
                }
            } ?: error("Não foi possível abrir stream de saída para salvar o arquivo.")

            values.clear()
            values.put(MediaStore.MediaColumns.IS_PENDING, 0)
            resolver.update(itemUri, values, null, null)
            return "$relativePath/${node.name}"
        } catch (t: Throwable) {
            runCatching { resolver.delete(itemUri, null, null) }
            throw t
        }
    }

    @Suppress("DEPRECATION")
    private fun saveLegacyPublicDir(
        node: VirtualNode,
        sourceFile: File,
        mime: String,
        folderSubpath: String
    ): String {
        val baseType = when {
            node.isPhoto -> Environment.DIRECTORY_PICTURES
            node.isVideo -> Environment.DIRECTORY_MOVIES
            else -> Environment.DIRECTORY_DOWNLOADS
        }
        val root = Environment.getExternalStoragePublicDirectory(baseType)
        val targetDir = if (folderSubpath.isEmpty()) {
            File(root, "NuvemDisk")
        } else {
            File(root, "NuvemDisk/$folderSubpath")
        }
        targetDir.mkdirs()

        val destFile = resolveUniqueFile(targetDir, node.name)
        FileInputStream(sourceFile).use { input ->
            FileOutputStream(destFile).use { out ->
                input.copyTo(out, 256 * 1024)
            }
        }
        MediaScannerConnection.scanFile(context, arrayOf(destFile.absolutePath), arrayOf(mime), null)
        return destFile.absolutePath
    }

    private fun resolveUniqueFile(dir: File, name: String): File {
        var candidate = File(dir, name)
        if (!candidate.exists()) return candidate
        val dot = name.lastIndexOf('.')
        val base = if (dot > 0) name.substring(0, dot) else name
        val ext = if (dot > 0) name.substring(dot) else ""
        var counter = 1
        while (candidate.exists()) {
            candidate = File(dir, "${base}_($counter)$ext")
            counter++
        }
        return candidate
    }

    private fun extractParentSubpath(fullPath: String): String {
        val clean = fullPath.replace('\\', '/').trim('/')
        val slash = clean.lastIndexOf('/')
        if (slash <= 0) return ""
        return clean.substring(0, slash)
            .split('/')
            .filter { it.isNotBlank() && it != "." && it != ".." }
            .joinToString("/")
    }

    private fun guessMimeType(name: String): String {
        val ext = name.substringAfterLast('.', "").lowercase()
        if (ext.isEmpty()) return "application/octet-stream"
        return MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext)
            ?: when (ext) {
                "jpg", "jpeg" -> "image/jpeg"
                "png" -> "image/png"
                "webp" -> "image/webp"
                "gif" -> "image/gif"
                "heic" -> "image/heic"
                "mp4" -> "video/mp4"
                "mkv" -> "video/x-matroska"
                "pdf" -> "application/pdf"
                else -> "application/octet-stream"
            }
    }

    private fun walkSize(dir: File): Long {
        if (!dir.exists()) return 0L
        return dir.walkTopDown().filter { it.isFile }.sumOf { it.length() }
    }

    companion object {
        fun computeSha256Hex(file: File): String {
            val digest = MessageDigest.getInstance("SHA-256")
            val buf = ByteArray(256 * 1024)
            FileInputStream(file).use { input ->
                while (true) {
                    val r = input.read(buf)
                    if (r <= 0) break
                    digest.update(buf, 0, r)
                }
            }
            return digest.digest().joinToString("") { "%02x".format(it) }
        }
    }
}
