package com.scheduler.app.util

import android.content.Context
import android.content.res.Configuration
import java.util.Locale

object LocaleHelper {
    fun wrapContext(base: Context): Context {
        val mode = AppPrefs.getLanguageMode(base)
        if (mode == "system") return base
        val locale = when (mode) {
            "zh-CN" -> Locale.SIMPLIFIED_CHINESE
            "en-US" -> Locale.US
            else -> Locale.getDefault()
        }
        Locale.setDefault(locale)
        val config = Configuration(base.resources.configuration)
        config.setLocale(locale)
        return base.createConfigurationContext(config)
    }
}
