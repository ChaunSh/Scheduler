package com.scheduler.app.ui.views

import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.produceState
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import java.time.ZonedDateTime
import kotlinx.coroutines.delay

/** Refresh date markers and countdowns after midnight, a time zone change, or returning to the app. */
@Composable
internal fun currentMinute(): ZonedDateTime {
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val time by produceState(ZonedDateTime.now(), lifecycle) {
        lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
            while (true) {
                value = ZonedDateTime.now()
                delay(60_000L - System.currentTimeMillis() % 60_000L)
            }
        }
    }
    return time
}
