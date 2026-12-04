package com.nuvemdisk.mobile

import android.app.Application
import com.nuvemdisk.mobile.storage.LocalDiskCache
import com.nuvemdisk.mobile.telegram.NuvemTelegramManager

class NuvemDiskApp : Application() {
    lateinit var diskCache: LocalDiskCache
        private set
    lateinit var telegramManager: NuvemTelegramManager
        private set

    override fun onCreate() {
        super.onCreate()
        diskCache = LocalDiskCache(this)
        telegramManager = NuvemTelegramManager(this, diskCache)
    }
}
