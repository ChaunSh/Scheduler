package com.scheduler.app.ui.components

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiSyncStatus
import java.time.Duration
import java.time.Instant
import com.scheduler.app.ui.views.currentMinute

@Composable
fun SyncStatusPill(
    status: FfiSyncStatus?,
    isSyncing: Boolean,
    onPillClick: () -> Unit,
    modifier: Modifier = Modifier,
    compact: Boolean = false,
) {
    val colors = MaterialTheme.colorScheme
    val waiting = status?.pendingOpsCount?.toInt() ?: 0
    val conflicts = status?.pendingConflicts?.toInt() ?: 0
    val label = when {
        isSyncing -> stringResource(R.string.sync_syncing)
        status?.isPaired != true -> stringResource(R.string.sync_start)
        status.lastError != null && status.lastError !in setOf("unreachable", "timeout") -> stringResource(R.string.sync_retry)
        conflicts > 0 -> stringResource(R.string.sync_conflict_short, conflicts)
        waiting > 0 -> stringResource(R.string.sync_pending_short, waiting)
        status.lastError != null -> stringResource(R.string.sync_disconnected)
        else -> formatSyncedAgo(status.lastSyncedAtRfc3339)
    }
    Surface(
        onClick = onPillClick,
        shape = CircleShape,
        color = androidx.compose.ui.graphics.Color.Transparent,
        contentColor = when {
            conflicts > 0 || status?.lastError != null -> colors.error
            isSyncing || waiting > 0 -> colors.primary
            else -> colors.onSurfaceVariant
        },
        modifier = modifier.heightIn(min = 48.dp),
    ) {
        Row(Modifier.padding(horizontal = if (compact) 13.dp else 8.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
            if (isSyncing) CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
            else {
                val description = stringResource(R.string.sync_title)
                BadgedBox(badge = {
                    if (compact && (conflicts > 0 || waiting > 0 || status?.lastError != null)) Badge()
                }) {
                    Icon(ScheduleIcons.Sync, contentDescription = if (compact) "$description · $label" else description,
                        modifier = Modifier.size(if (compact) 22.dp else 18.dp))
                }
            }
            if (!compact) Text(label, style = MaterialTheme.typography.labelMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }
}

@Composable
private fun formatSyncedAgo(rfc3339: String?): String {
    val last = remember(rfc3339) { runCatching { Instant.parse(rfc3339) }.getOrNull() }
        ?: return stringResource(R.string.sync_never)
    val mins = Duration.between(last, currentMinute().toInstant()).toMinutes().coerceAtLeast(0)
    return when {
        mins < 1 -> stringResource(R.string.sync_synced_just_now)
        mins < 60 -> stringResource(R.string.sync_synced_mins, mins.toInt())
        else -> stringResource(R.string.sync_synced_hours, (mins / 60).toInt())
    }
}
