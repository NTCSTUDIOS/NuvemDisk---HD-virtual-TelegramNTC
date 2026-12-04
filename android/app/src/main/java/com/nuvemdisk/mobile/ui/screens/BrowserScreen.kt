package com.nuvemdisk.mobile.ui.screens

import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.automirrored.rounded.KeyboardArrowRight
import androidx.compose.material.icons.automirrored.rounded.Logout
import androidx.compose.material.icons.automirrored.rounded.ViewList
import androidx.compose.material.icons.rounded.AudioFile
import androidx.compose.material.icons.rounded.CheckCircle
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.CloudDone
import androidx.compose.material.icons.rounded.DeleteSweep
import androidx.compose.material.icons.rounded.Description
import androidx.compose.material.icons.rounded.Download
import androidx.compose.material.icons.rounded.Folder
import androidx.compose.material.icons.rounded.GridView
import androidx.compose.material.icons.rounded.Home
import androidx.compose.material.icons.rounded.Image
import androidx.compose.material.icons.rounded.Movie
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material.icons.rounded.Search
import androidx.compose.material.icons.rounded.SelectAll
import androidx.compose.material.icons.rounded.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import coil3.compose.AsyncImage
import com.nuvemdisk.mobile.model.BrowserFilter
import com.nuvemdisk.mobile.model.DownloadTaskState
import com.nuvemdisk.mobile.model.TelegramChannelCandidate
import com.nuvemdisk.mobile.model.VirtualNode
import com.nuvemdisk.mobile.model.formatBytes
import com.nuvemdisk.mobile.ui.BrowserUiState
import com.nuvemdisk.mobile.ui.FolderStats
import java.io.File

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun BrowserScreen(
    state: BrowserUiState,
    accountLabel: String?,
    onRefresh: () -> Unit,
    onNavigateFolder: (Long?) -> Unit,
    onNavigateUp: () -> Unit,
    onSetFilter: (BrowserFilter) -> Unit,
    onSetSearch: (String) -> Unit,
    onToggleGridMode: () -> Unit,
    onToggleAutoThumbs: () -> Unit,
    onToggleSelect: (Long) -> Unit,
    onSelectAll: () -> Unit,
    onClearSelection: () -> Unit,
    onDownloadSelected: () -> Unit,
    onRequestThumb: (VirtualNode) -> Unit,
    onOpenPhoto: (VirtualNode) -> Unit,
    onOpenFile: (VirtualNode) -> Unit,
    onDownloadNode: (VirtualNode) -> Unit,
    onSelectChannel: (TelegramChannelCandidate) -> Unit,
    onClearCache: () -> Unit,
    onLogOut: () -> Unit,
    onDismissStatus: () -> Unit,
    onDismissDownload: (Long) -> Unit
) {
    val snackbarHostState = remember { SnackbarHostState() }
    var showSettingsDialog by remember { mutableStateOf(false) }

    LaunchedEffect(state.statusMessage) {
        val msg = state.statusMessage
        if (!msg.isNullOrBlank()) {
            snackbarHostState.showSnackbar(msg)
            onDismissStatus()
        }
    }

    val isSelecting = state.selectedNodeIds.isNotEmpty()

    Scaffold(
        snackbarHost = { SnackbarHost(snackbarHostState) },
        topBar = {
            if (isSelecting) {
                TopAppBar(
                    navigationIcon = {
                        IconButton(onClick = onClearSelection) {
                            Icon(Icons.Rounded.Close, contentDescription = "Cancelar seleção")
                        }
                    },
                    title = {
                        Text("${state.selectedNodeIds.size} selecionado(s)")
                    },
                    actions = {
                        IconButton(onClick = onSelectAll) {
                            Icon(Icons.Rounded.SelectAll, contentDescription = "Selecionar tudo")
                        }
                        Button(
                            onClick = onDownloadSelected,
                            modifier = Modifier.padding(end = 8.dp)
                        ) {
                            Icon(Icons.Rounded.Download, contentDescription = null, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(6.dp))
                            Text("Baixar")
                        }
                    }
                )
            } else {
                TopAppBar(
                    navigationIcon = {
                        if (state.currentFolderId != null) {
                            IconButton(onClick = onNavigateUp) {
                                Icon(Icons.AutoMirrored.Rounded.ArrowBack, contentDescription = "Voltar pasta")
                            }
                        }
                    },
                    title = {
                        Column {
                            Text(
                                text = state.breadcrumbs.lastOrNull()?.name
                                    ?: state.activeChannel?.title
                                    ?: "NuvemDisk",
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                fontWeight = FontWeight.Bold
                            )
                            Text(
                                text = accountLabel ?: "Telegram conectado",
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    },
                    actions = {
                        IconButton(onClick = onToggleGridMode) {
                            Icon(
                                imageVector = if (state.isGridMode) Icons.AutoMirrored.Rounded.ViewList else Icons.Rounded.GridView,
                                contentDescription = "Alternar grade/lista"
                            )
                        }
                        IconButton(onClick = onRefresh, enabled = !state.isLoadingIndex) {
                            Icon(Icons.Rounded.Refresh, contentDescription = "Atualizar índice")
                        }
                        IconButton(onClick = { showSettingsDialog = true }) {
                            Icon(Icons.Rounded.Settings, contentDescription = "Configurações")
                        }
                    }
                )
            }
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
        ) {
            // Search & Filter
            OutlinedTextField(
                value = state.searchQuery,
                onValueChange = onSetSearch,
                placeholder = { Text("Buscar fotos, pastas ou arquivos...") },
                leadingIcon = { Icon(Icons.Rounded.Search, contentDescription = null) },
                trailingIcon = {
                    if (state.searchQuery.isNotEmpty()) {
                        IconButton(onClick = { onSetSearch("") }) {
                            Icon(Icons.Rounded.Close, contentDescription = "Limpar busca")
                        }
                    }
                },
                singleLine = true,
                shape = RoundedCornerShape(14.dp),
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 12.dp, vertical = 6.dp)
            )

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .horizontalScroll(rememberScrollState())
                    .padding(horizontal = 12.dp, vertical = 4.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                BrowserFilter.entries.forEach { f ->
                    FilterChip(
                        selected = state.filter == f,
                        onClick = { onSetFilter(f) },
                        label = { Text(f.label) }
                    )
                }
            }

            // Breadcrumbs
            if (state.searchQuery.isBlank()) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .horizontalScroll(rememberScrollState())
                        .padding(horizontal = 12.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Surface(
                        shape = RoundedCornerShape(8.dp),
                        color = if (state.currentFolderId == null) {
                            MaterialTheme.colorScheme.primaryContainer
                        } else {
                            Color.Transparent
                        },
                        modifier = Modifier.clickable { onNavigateFolder(null) }
                    ) {
                        Row(
                            modifier = Modifier.padding(horizontal = 8.dp, vertical = 4.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Icon(
                                Icons.Rounded.Home,
                                contentDescription = "Início",
                                modifier = Modifier.size(16.dp)
                            )
                            Spacer(Modifier.width(4.dp))
                            Text("Raiz", style = MaterialTheme.typography.labelLarge)
                        }
                    }

                    state.breadcrumbs.forEachIndexed { idx, crumb ->
                        Icon(
                            Icons.AutoMirrored.Rounded.KeyboardArrowRight,
                            contentDescription = null,
                            modifier = Modifier.size(18.dp),
                            tint = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        val isLast = idx == state.breadcrumbs.lastIndex
                        Surface(
                            shape = RoundedCornerShape(8.dp),
                            color = if (isLast) MaterialTheme.colorScheme.primaryContainer else Color.Transparent,
                            modifier = Modifier.clickable { onNavigateFolder(crumb.id) }
                        ) {
                            Text(
                                text = crumb.name,
                                style = MaterialTheme.typography.labelLarge,
                                maxLines = 1,
                                modifier = Modifier.padding(horizontal = 8.dp, vertical = 4.dp)
                            )
                        }
                    }
                }
            }

            // Active download banners
            val runningDownloads = state.activeDownloads.values.filter { !it.completed && it.error == null }
            if (runningDownloads.isNotEmpty()) {
                val first = runningDownloads.first()
                ActiveDownloadBanner(
                    task = first,
                    extraCount = runningDownloads.size - 1,
                    onDismiss = { onDismissDownload(first.nodeId) }
                )
            }

            when {
                state.isLoadingIndex -> {
                    Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                        Column(
                            horizontalAlignment = Alignment.CenterHorizontally,
                            verticalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            CircularProgressIndicator()
                            Text("Sincronizando pastas do Telegram...")
                        }
                    }
                }

                state.indexError != null -> {
                    Box(
                        modifier = Modifier
                            .fillMaxSize()
                            .padding(24.dp),
                        contentAlignment = Alignment.Center
                    ) {
                        Column(
                            horizontalAlignment = Alignment.CenterHorizontally,
                            verticalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            Text(
                                text = state.indexError,
                                style = MaterialTheme.typography.bodyLarge,
                                color = MaterialTheme.colorScheme.error
                            )
                            Button(onClick = onRefresh) {
                                Text("Tentar novamente")
                            }
                            if (state.availableChannels.isNotEmpty()) {
                                OutlinedButton(onClick = { showSettingsDialog = true }) {
                                    Text("Escolher outro canal")
                                }
                            }
                        }
                    }
                }

                state.visibleFolders.isEmpty() && state.visibleFiles.isEmpty() -> {
                    Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                        Text(
                            text = if (state.searchQuery.isNotBlank()) {
                                "Nenhum item encontrado para \"${state.searchQuery}\""
                            } else {
                                "Pasta vazia"
                            },
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                }

                else -> {
                    val columns = if (state.isGridMode) 3 else 1
                    LazyVerticalGrid(
                        columns = GridCells.Fixed(columns),
                        contentPadding = PaddingValues(12.dp),
                        verticalArrangement = Arrangement.spacedBy(10.dp),
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                        modifier = Modifier.fillMaxSize()
                    ) {
                        if (state.visibleFolders.isNotEmpty()) {
                            item(span = { GridItemSpan(columns) }) {
                                Text(
                                    text = "Pastas (${state.visibleFolders.size})",
                                    style = MaterialTheme.typography.labelLarge,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.padding(vertical = 2.dp)
                                )
                            }

                            items(
                                items = state.visibleFolders,
                                key = { "folder_${it.id}" },
                                span = { GridItemSpan(columns) }
                            ) { folder ->
                                FolderCard(
                                    folder = folder,
                                    stats = state.folderStats[folder.id],
                                    showFullPath = state.searchQuery.isNotBlank(),
                                    isSelected = folder.id in state.selectedNodeIds,
                                    isSelectionMode = isSelecting,
                                    onClick = {
                                        if (isSelecting) onToggleSelect(folder.id)
                                        else onNavigateFolder(folder.id)
                                    },
                                    onLongClick = { onToggleSelect(folder.id) }
                                )
                            }
                        }

                        if (state.visibleFiles.isNotEmpty()) {
                            item(span = { GridItemSpan(columns) }) {
                                Text(
                                    text = "Arquivos (${state.visibleFiles.size})",
                                    style = MaterialTheme.typography.labelLarge,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.padding(top = 6.dp, bottom = 2.dp)
                                )
                            }

                            if (state.isGridMode) {
                                items(
                                    items = state.visibleFiles,
                                    key = { "file_grid_${it.id}" }
                                ) { file ->
                                    FileGridTile(
                                        node = file,
                                        cachedPath = state.cachedThumbPaths[file.id],
                                        isLoadingThumb = file.id in state.loadingThumbIds,
                                        isSelected = file.id in state.selectedNodeIds,
                                        autoLoadThumbs = state.autoLoadThumbnails,
                                        onRequestThumb = { onRequestThumb(file) },
                                        onClick = {
                                            if (isSelecting) onToggleSelect(file.id)
                                            else if (file.isPhoto) onOpenPhoto(file)
                                            else onOpenFile(file)
                                        },
                                        onLongClick = { onToggleSelect(file.id) },
                                        onDownload = { onDownloadNode(file) }
                                    )
                                }
                            } else {
                                items(
                                    items = state.visibleFiles,
                                    key = { "file_list_${it.id}" }
                                ) { file ->
                                    FileListTile(
                                        node = file,
                                        cachedPath = state.cachedThumbPaths[file.id],
                                        showFullPath = state.searchQuery.isNotBlank(),
                                        isSelected = file.id in state.selectedNodeIds,
                                        autoLoadThumbs = state.autoLoadThumbnails,
                                        onRequestThumb = { onRequestThumb(file) },
                                        onClick = {
                                            if (isSelecting) onToggleSelect(file.id)
                                            else if (file.isPhoto) onOpenPhoto(file)
                                            else onOpenFile(file)
                                        },
                                        onLongClick = { onToggleSelect(file.id) },
                                        onDownload = { onDownloadNode(file) }
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (showSettingsDialog) {
        SettingsDialog(
            state = state,
            onSelectChannel = {
                showSettingsDialog = false
                onSelectChannel(it)
            },
            onToggleAutoThumbs = onToggleAutoThumbs,
            onClearCache = onClearCache,
            onLogOut = {
                showSettingsDialog = false
                onLogOut()
            },
            onDismiss = { showSettingsDialog = false }
        )
    }
}

@Composable
private fun ActiveDownloadBanner(
    task: DownloadTaskState,
    extraCount: Int,
    onDismiss: () -> Unit
) {
    Card(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 12.dp, vertical = 4.dp),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer)
    ) {
        Column(modifier = Modifier.padding(12.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(
                    text = if (extraCount > 0) {
                        "Baixando ${task.fileName} (+$extraCount na fila)"
                    } else {
                        "Baixando ${task.fileName}"
                    },
                    style = MaterialTheme.typography.labelLarge,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f)
                )
                IconButton(onClick = onDismiss, modifier = Modifier.size(20.dp)) {
                    Icon(Icons.Rounded.Close, contentDescription = "Fechar", modifier = Modifier.size(16.dp))
                }
            }
            Spacer(Modifier.height(6.dp))
            LinearProgressIndicator(
                progress = { task.progress },
                modifier = Modifier.fillMaxWidth()
            )
            Spacer(Modifier.height(4.dp))
            Text(
                text = "${formatBytes(task.bytesTransferred)} / ${formatBytes(task.totalBytes)}",
                style = MaterialTheme.typography.labelSmall
            )
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun FolderCard(
    folder: VirtualNode,
    stats: FolderStats?,
    showFullPath: Boolean,
    isSelected: Boolean,
    isSelectionMode: Boolean,
    onClick: () -> Unit,
    onLongClick: () -> Unit
) {
    val borderMod = if (isSelected) {
        Modifier.border(2.dp, MaterialTheme.colorScheme.primary, RoundedCornerShape(14.dp))
    } else {
        Modifier
    }

    Card(
        shape = RoundedCornerShape(14.dp),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
        modifier = Modifier
            .fillMaxWidth()
            .then(borderMod)
            .clip(RoundedCornerShape(14.dp))
            .combinedClickable(onClick = onClick, onLongClick = onLongClick)
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 14.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Icon(
                imageVector = Icons.Rounded.Folder,
                contentDescription = null,
                tint = MaterialTheme.colorScheme.primary,
                modifier = Modifier.size(34.dp)
            )
            Spacer(Modifier.width(12.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = folder.name,
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                val subtitle = buildString {
                    if (showFullPath) append("${folder.fullPath} • ")
                    if (stats != null) {
                        append("${stats.directItems} item(ns)")
                        if (stats.recursivePhotos > 0) {
                            append(" • ${stats.recursivePhotos} foto(s)")
                        }
                        if (stats.totalSizeBytes > 0) {
                            append(" • ${formatBytes(stats.totalSizeBytes)}")
                        }
                    }
                }
                if (subtitle.isNotEmpty()) {
                    Text(
                        text = subtitle,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }
            if (isSelectionMode && isSelected) {
                Icon(
                    imageVector = Icons.Rounded.CheckCircle,
                    contentDescription = "Selecionado",
                    tint = MaterialTheme.colorScheme.primary
                )
            } else {
                Icon(
                    imageVector = Icons.AutoMirrored.Rounded.KeyboardArrowRight,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun FileGridTile(
    node: VirtualNode,
    cachedPath: String?,
    isLoadingThumb: Boolean,
    isSelected: Boolean,
    autoLoadThumbs: Boolean,
    onRequestThumb: () -> Unit,
    onClick: () -> Unit,
    onLongClick: () -> Unit,
    onDownload: () -> Unit
) {
    LaunchedEffect(node.id, autoLoadThumbs) {
        if (node.isPhoto && cachedPath == null && autoLoadThumbs) {
            onRequestThumb()
        }
    }

    val borderMod = if (isSelected) {
        Modifier.border(3.dp, MaterialTheme.colorScheme.primary, RoundedCornerShape(12.dp))
    } else {
        Modifier
    }

    Box(
        modifier = Modifier
            .aspectRatio(1f)
            .then(borderMod)
            .clip(RoundedCornerShape(12.dp))
            .background(MaterialTheme.colorScheme.surfaceVariant)
            .combinedClickable(onClick = onClick, onLongClick = onLongClick)
    ) {
        if (node.isPhoto && cachedPath != null) {
            AsyncImage(
                model = File(cachedPath),
                contentDescription = node.name,
                contentScale = ContentScale.Crop,
                modifier = Modifier.fillMaxSize()
            )
        } else {
            Column(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(8.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.Center
            ) {
                if (isLoadingThumb) {
                    CircularProgressIndicator(modifier = Modifier.size(24.dp), strokeWidth = 2.dp)
                } else {
                    Icon(
                        imageVector = fileIconFor(node),
                        contentDescription = null,
                        tint = MaterialTheme.colorScheme.primary,
                        modifier = Modifier.size(34.dp)
                    )
                }
                Spacer(Modifier.height(6.dp))
                Text(
                    text = node.name,
                    style = MaterialTheme.typography.labelSmall,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }

        // Bottom gradient label for photos
        if (node.isPhoto && cachedPath != null) {
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .align(Alignment.BottomCenter)
                    .background(
                        Brush.verticalGradient(
                            colors = listOf(Color.Transparent, Color.Black.copy(alpha = 0.7f))
                        )
                    )
                    .padding(horizontal = 6.dp, vertical = 4.dp)
            ) {
                Text(
                    text = node.name,
                    style = MaterialTheme.typography.labelSmall,
                    color = Color.White,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }

        // Quick download or selection badge
        if (isSelected) {
            Icon(
                imageVector = Icons.Rounded.CheckCircle,
                contentDescription = "Selecionado",
                tint = MaterialTheme.colorScheme.primary,
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(6.dp)
                    .background(Color.White, CircleShape)
            )
        } else {
            Box(
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(4.dp)
                    .size(28.dp)
                    .clip(CircleShape)
                    .background(Color.Black.copy(alpha = 0.45f))
                    .clickable { onDownload() },
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    imageVector = Icons.Rounded.Download,
                    contentDescription = "Baixar",
                    tint = Color.White,
                    modifier = Modifier.size(16.dp)
                )
            }
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun FileListTile(
    node: VirtualNode,
    cachedPath: String?,
    showFullPath: Boolean,
    isSelected: Boolean,
    autoLoadThumbs: Boolean,
    onRequestThumb: () -> Unit,
    onClick: () -> Unit,
    onLongClick: () -> Unit,
    onDownload: () -> Unit
) {
    LaunchedEffect(node.id, autoLoadThumbs) {
        if (node.isPhoto && cachedPath == null && autoLoadThumbs) {
            onRequestThumb()
        }
    }

    val borderMod = if (isSelected) {
        Modifier.border(2.dp, MaterialTheme.colorScheme.primary, RoundedCornerShape(12.dp))
    } else {
        Modifier
    }

    Card(
        shape = RoundedCornerShape(12.dp),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
        modifier = Modifier
            .fillMaxWidth()
            .then(borderMod)
            .clip(RoundedCornerShape(12.dp))
            .combinedClickable(onClick = onClick, onLongClick = onLongClick)
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(10.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Box(
                modifier = Modifier
                    .size(52.dp)
                    .clip(RoundedCornerShape(10.dp))
                    .background(MaterialTheme.colorScheme.surface),
                contentAlignment = Alignment.Center
            ) {
                if (node.isPhoto && cachedPath != null) {
                    AsyncImage(
                        model = File(cachedPath),
                        contentDescription = node.name,
                        contentScale = ContentScale.Crop,
                        modifier = Modifier.fillMaxSize()
                    )
                } else {
                    Icon(
                        imageVector = fileIconFor(node),
                        contentDescription = null,
                        tint = MaterialTheme.colorScheme.primary
                    )
                }
            }
            Spacer(Modifier.width(12.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = node.name,
                    style = MaterialTheme.typography.bodyMedium,
                    fontWeight = FontWeight.Medium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = if (showFullPath) "${node.fullPath} • ${formatBytes(node.size)}" else formatBytes(node.size),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
            if (isSelected) {
                Icon(
                    imageVector = Icons.Rounded.CheckCircle,
                    contentDescription = "Selecionado",
                    tint = MaterialTheme.colorScheme.primary
                )
            } else {
                IconButton(onClick = onDownload) {
                    Icon(Icons.Rounded.Download, contentDescription = "Baixar")
                }
            }
        }
    }
}

@Composable
private fun SettingsDialog(
    state: BrowserUiState,
    onSelectChannel: (TelegramChannelCandidate) -> Unit,
    onToggleAutoThumbs: () -> Unit,
    onClearCache: () -> Unit,
    onLogOut: () -> Unit,
    onDismiss: () -> Unit
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Configurações do NuvemDisk") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("Pré-carregar miniaturas", fontWeight = FontWeight.Medium)
                        Text(
                            "Baixa automaticamente fotos até 25 MB ao abrir a pasta",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                    Switch(
                        checked = state.autoLoadThumbnails,
                        onCheckedChange = { onToggleAutoThumbs() }
                    )
                }

                HorizontalDivider()

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("Cache no celular", fontWeight = FontWeight.Medium)
                        Text(
                            formatBytes(state.cacheUsedBytes),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                    TextButton(onClick = onClearCache) {
                        Icon(Icons.Rounded.DeleteSweep, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("Limpar")
                    }
                }

                if (state.availableChannels.isNotEmpty()) {
                    HorizontalDivider()
                    Text("Canal privado de armazenamento", fontWeight = FontWeight.Medium)
                    state.availableChannels.take(5).forEach { ch ->
                        val isActive = state.activeChannel?.chatId == ch.chatId
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .clip(RoundedCornerShape(8.dp))
                                .clickable { onSelectChannel(ch) }
                                .padding(vertical = 6.dp, horizontal = 4.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Icon(
                                imageVector = Icons.Rounded.CloudDone,
                                contentDescription = null,
                                tint = if (isActive) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.size(18.dp)
                            )
                            Spacer(Modifier.width(8.dp))
                            Text(
                                text = ch.title,
                                fontWeight = if (isActive) FontWeight.Bold else FontWeight.Normal,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    }
                }

                HorizontalDivider()

                TextButton(
                    onClick = onLogOut,
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Icon(
                        Icons.AutoMirrored.Rounded.Logout,
                        contentDescription = null,
                        tint = MaterialTheme.colorScheme.error
                    )
                    Spacer(Modifier.width(8.dp))
                    Text("Sair da conta Telegram", color = MaterialTheme.colorScheme.error)
                }
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss) {
                Text("Fechar")
            }
        }
    )
}

private fun fileIconFor(node: VirtualNode) = when {
    node.isPhoto -> Icons.Rounded.Image
    node.isVideo -> Icons.Rounded.Movie
    node.isAudio -> Icons.Rounded.AudioFile
    else -> Icons.Rounded.Description
}
