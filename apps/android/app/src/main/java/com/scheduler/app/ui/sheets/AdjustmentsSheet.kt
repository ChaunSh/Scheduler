package com.scheduler.app.ui.sheets

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiAdjustment
import com.scheduler.app.ui.ActiveSheet
import com.scheduler.app.ui.SchedulerStateController

@Composable
private fun changeName(change: FfiAdjustment) = stringResource(when (change.kind) {
    "DAY_SUBSTITUTION" -> R.string.changes_makeup
    "HOLIDAY_CANCEL" -> R.string.changes_cancel
    "HOLIDAY" -> R.string.changes_marker
    "CANCEL" -> R.string.changes_class
    "MODIFY_LOCATION" -> R.string.changes_room
    "RESCHEDULE" -> R.string.changes_move
    "SKIP" -> R.string.changes_skipped
    else -> R.string.changes_edited
})

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AdjustmentsSheet(controller: SchedulerStateController) {
    var confirm by remember { mutableStateOf<FfiAdjustment?>(null) }
    val saved = stringResource(R.string.changes_success)
    val current = controller.selectedDate.toString()
    val rows = remember(controller.adjustments, current) {
        controller.adjustments.sortedByDescending { it.originalDateIso == current || it.targetDateIso == current ||
            (it.kind == "HOLIDAY" && current in it.originalDateIso..(it.targetDateIso ?: it.originalDateIso)) }
    }
    ModalBottomSheet(onDismissRequest = { controller.activeSheet = ActiveSheet.None }) {
        LazyColumn(Modifier.fillMaxWidth(), contentPadding = PaddingValues(start = 16.dp, end = 16.dp, bottom = 32.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)) {
            item { Text(stringResource(R.string.changes_title), style = MaterialTheme.typography.headlineSmallEmphasized) }
            if (rows.isEmpty()) item { Text(stringResource(R.string.changes_empty), color = MaterialTheme.colorScheme.onSurfaceVariant) }
            items(rows, key = { it.entityKind + it.id }) { row ->
                Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerHigh)) {
                    Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp).padding(top = 14.dp)) {
                        Text(changeName(row), style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.primary)
                        if (row.title.isNotBlank()) Text(row.title, style = MaterialTheme.typography.titleMedium)
                        val target = row.targetDateIso?.takeIf { it != row.originalDateIso }
                        Text(row.originalDateIso + (target?.let { " → $it" } ?: ""), style = MaterialTheme.typography.bodyMedium)
                        Row(Modifier.align(Alignment.End)) {
                            row.instance?.let { form ->
                                TextButton(onClick = {
                                    controller.activeSheet = ActiveSheet.OverrideClass(form.slotId, form.originalDateIso, form)
                                }) { Text(stringResource(R.string.action_edit)) }
                            }
                            TextButton(onClick = { confirm = row }) { Text(stringResource(R.string.changes_undo)) }
                        }
                    }
                }
            }
        }
    }
    confirm?.let { row ->
        AlertDialog(onDismissRequest = { confirm = null },
            title = { Text(stringResource(R.string.changes_undo)) },
            text = { Text("${changeName(row)} · ${row.originalDateIso}\n${row.title}\n\n${stringResource(R.string.changes_info)}") },
            confirmButton = {
                TextButton(onClick = { confirm = null; controller.deleteEntity(row.entityKind, row.id, saved) }) {
                    Text(stringResource(R.string.changes_undo))
                }
            }, dismissButton = { TextButton(onClick = { confirm = null }) { Text(stringResource(R.string.action_cancel)) } })
    }
}
