package com.scheduler.app.data

import android.content.Context
import com.scheduler.app.ffi.AndroidScheduleEngine
import com.scheduler.app.util.AppPrefs
import java.io.File

object ScheduleRepositoryHolder {
    @Volatile
    private var instance: AndroidScheduleEngine? = null

    fun getOrOpen(context: Context): AndroidScheduleEngine {
        val existing = instance
        if (existing != null) return existing
        return synchronized(this) {
            instance ?: run {
                val appCtx = context.applicationContext
                val dbFile = File(appCtx.filesDir, "scheduler.db")
                val deviceId = AppPrefs.getOrCreateDeviceId(appCtx)
                AndroidScheduleEngine.open(dbFile.absolutePath, deviceId).also {
                    instance = it
                }
            }
        }
    }
}
