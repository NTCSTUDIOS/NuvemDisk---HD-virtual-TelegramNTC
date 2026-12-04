package com.nuvemdisk.mobile

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.lifecycle.viewmodel.compose.viewModel
import com.nuvemdisk.mobile.model.AuthUiState
import com.nuvemdisk.mobile.ui.MainViewModel
import com.nuvemdisk.mobile.ui.screens.BrowserScreen
import com.nuvemdisk.mobile.ui.screens.LoginScreen
import com.nuvemdisk.mobile.ui.screens.PhotoViewerScreen
import com.nuvemdisk.mobile.ui.theme.NuvemDiskTheme

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            NuvemDiskTheme {
                val vm: MainViewModel = viewModel()
                val authState by vm.authState.collectAsState()
                val accountLabel by vm.accountLabel.collectAsState()
                val authError by vm.authError.collectAsState()
                val isAuthBusy by vm.isAuthBusy.collectAsState()
                val ui by vm.ui.collectAsState()

                if (authState !is AuthUiState.Ready) {
                    LoginScreen(
                        authState = authState,
                        initialApiId = vm.savedApiId,
                        initialApiHash = vm.savedApiHash,
                        authError = authError,
                        isBusy = isAuthBusy,
                        onConnectCredentials = vm::connectWithCredentials,
                        onSubmitPhone = vm::submitPhone,
                        onSubmitCode = vm::submitCode,
                        onSubmitPassword = vm::submitPassword,
                        onResetSession = vm::logOut
                    )
                } else if (ui.isViewerOpen) {
                    BackHandler { vm.closePhotoViewer() }
                    PhotoViewerScreen(
                        photos = ui.viewerPhotoList,
                        initialIndex = ui.viewerInitialIndex,
                        cachedPaths = ui.cachedThumbPaths,
                        activeDownloads = ui.activeDownloads,
                        onRequestPhoto = { vm.requestPhotoThumbnail(it, forceLoad = true) },
                        onSaveToGallery = vm::downloadAndSaveNode,
                        onShare = vm::shareNode,
                        onClose = vm::closePhotoViewer
                    )
                } else {
                    BackHandler(
                        enabled = ui.selectedNodeIds.isNotEmpty() || ui.searchQuery.isNotEmpty() || ui.currentFolderId != null
                    ) {
                        when {
                            ui.selectedNodeIds.isNotEmpty() -> vm.clearSelection()
                            ui.searchQuery.isNotEmpty() -> vm.setSearchQuery("")
                            else -> vm.navigateUp()
                        }
                    }

                    BrowserScreen(
                        state = ui,
                        accountLabel = accountLabel,
                        onRefresh = { vm.loadChannelAndSnapshot() },
                        onNavigateFolder = vm::navigateToFolder,
                        onNavigateUp = { vm.navigateUp() },
                        onSetFilter = vm::setFilter,
                        onSetSearch = vm::setSearchQuery,
                        onToggleGridMode = vm::toggleGridMode,
                        onToggleAutoThumbs = vm::toggleAutoThumbnails,
                        onToggleSelect = vm::toggleSelectNode,
                        onSelectAll = vm::selectAllVisible,
                        onClearSelection = vm::clearSelection,
                        onDownloadSelected = vm::downloadSelectedItems,
                        onRequestThumb = { vm.requestPhotoThumbnail(it) },
                        onOpenPhoto = vm::openPhotoViewer,
                        onOpenFile = vm::downloadAndOpenFile,
                        onDownloadNode = vm::downloadAndSaveNode,
                        onSelectChannel = vm::selectChannel,
                        onClearCache = vm::clearLocalCache,
                        onLogOut = vm::logOut,
                        onDismissStatus = vm::dismissStatusMessage,
                        onDismissDownload = vm::dismissDownloadBanner
                    )
                }
            }
        }
    }
}
