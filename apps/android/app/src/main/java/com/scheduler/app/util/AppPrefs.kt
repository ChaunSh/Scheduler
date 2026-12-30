package com.scheduler.app.util

import android.content.Context
import androidx.core.content.edit
import java.util.UUID

object AppPrefs {
    private const val PREFS_NAME = "scheduler_android_prefs"
    private const val KEY_DEVICE_ID = "device_id"
    private const val KEY_LANGUAGE = "language_mode" // system | zh-CN | en-US
    private const val KEY_SHOW_GHOSTS = "show_ghosts"
    private const val KEY_ACTIVE_START = "active_start_hour"
    private const val KEY_ACTIVE_END = "active_end_hour"

    fun autoSync(context: Context): Boolean = prefs(context).getBoolean("sync_on_lan", true)

    fun setAutoSync(context: Context, enabled: Boolean) {
        prefs(context).edit { putBoolean("sync_on_lan", enabled) }
    }

    private fun prefs(context: Context) =
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    fun getOrCreateDeviceId(context: Context): String {
        val p = prefs(context)
        val existing = p.getString(KEY_DEVICE_ID, null)
        if (!existing.isNullOrBlank()) return existing
        val created = "android-${UUID.randomUUID().toString().replace("-", "").take(12)}"
        p.edit { putString(KEY_DEVICE_ID, created) }
        return created
    }

    fun getLanguageMode(context: Context): String =
        prefs(context).getString(KEY_LANGUAGE, "system") ?: "system"

    fun setLanguageMode(context: Context, mode: String) {
        prefs(context).edit { putString(KEY_LANGUAGE, mode) }
    }

    fun getShowGhosts(context: Context): Boolean =
        prefs(context).getBoolean(KEY_SHOW_GHOSTS, true)

    fun setShowGhosts(context: Context, value: Boolean) {
        prefs(context).edit { putBoolean(KEY_SHOW_GHOSTS, value) }
    }

    fun getActiveStartHour(context: Context): Int =
        prefs(context).getInt(KEY_ACTIVE_START, 8).coerceIn(0, 22)

    fun getActiveEndHour(context: Context): Int =
        prefs(context).getInt(KEY_ACTIVE_END, 22).coerceIn(getActiveStartHour(context) + 2, 24)

    fun setActiveHours(context: Context, start: Int, end: Int) {
        val s = start.coerceIn(0, 22)
        val e = end.coerceIn(s + 2, 24)
        prefs(context).edit { putInt(KEY_ACTIVE_START, s).putInt(KEY_ACTIVE_END, e) }
    }
}
