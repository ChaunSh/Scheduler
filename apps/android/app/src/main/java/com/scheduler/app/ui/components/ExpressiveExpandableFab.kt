package com.scheduler.app.ui.components

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Box
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.material3.FilledIconButton
import androidx.compose.foundation.layout.size
import androidx.compose.ui.unit.dp
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import com.scheduler.app.R

@Composable
fun ExpressiveExpandableFab(
    expanded: Boolean,
    onExpandedChange: (Boolean) -> Unit,
    onNewPersonal: () -> Unit,
    onNewActivity: () -> Unit,
    onNewExam: () -> Unit,
    onNewClassOverride: () -> Unit,
    modifier: Modifier = Modifier,
) {
    BackHandler(enabled = expanded) { onExpandedChange(false) }

    fun open(action: () -> Unit) {
        onExpandedChange(false)
        action()
    }

    val items = listOf(
        Triple(R.string.entity_personal, ScheduleIcons.Agenda, onNewPersonal),
        Triple(R.string.entity_activity, ScheduleIcons.Day, onNewActivity),
        Triple(R.string.entity_exam, ScheduleIcons.Time, onNewExam),
        Triple(R.string.entity_override, ScheduleIcons.Adjustments, onNewClassOverride),
    )
    Box(modifier) {
        FilledIconButton(onClick = { onExpandedChange(!expanded) }) {
            Icon(
                if (expanded) ScheduleIcons.Close else ScheduleIcons.Add,
                stringResource(if (expanded) R.string.action_close else R.string.add_schedule),
                modifier = Modifier.size(22.dp),
            )
        }
        DropdownMenu(
            expanded = expanded, onDismissRequest = { onExpandedChange(false) },
            containerColor = MaterialTheme.colorScheme.surfaceContainerLowest,
            shape = MaterialTheme.shapes.large, shadowElevation = 6.dp,
        ) {
            for ((label, icon, action) in items) {
                DropdownMenuItem(
                    text = { Text(stringResource(label)) },
                    leadingIcon = { Icon(icon, null, Modifier.size(20.dp)) },
                    onClick = { open(action) },
                )
            }
        }
    }
}
