package com.scheduler.app.ui.sheets

import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.widget.Toast
import androidx.lifecycle.compose.LifecycleResumeEffect
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.size
import androidx.compose.material3.RangeSlider
import androidx.compose.runtime.*
import kotlin.math.roundToInt
import android.os.Build
import android.provider.Settings
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.ui.semantics.Role
import com.scheduler.app.ui.components.ScheduleIcons
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.rememberBottomSheetState
import androidx.compose.material3.SheetValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.notifications.ReminderAlarmScheduler
import com.scheduler.app.util.AppPrefs

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsBottomSheet(
    showGhosts: Boolean,
    startHour: Int,
    endHour: Int,
    onHoursChanged: (Int, Int) -> Unit,
    onSync: () -> Unit,
    onDismiss: () -> Unit,
    onToggleShowGhosts: (Boolean) -> Unit,
    onChangeLanguage: (String) -> Unit,
    onManageSemesters: () -> Unit,
) {
    val ctx = LocalContext.current
    val currentLang = AppPrefs.getLanguageMode(ctx)
    var reminders by remember(ctx) { mutableStateOf(reminderStatus(ctx)) }
    LifecycleResumeEffect(ctx) {
        reminders = reminderStatus(ctx)
        onPauseOrDispose { }
    }

    ModalBottomSheet(onDismissRequest = onDismiss, containerColor = MaterialTheme.colorScheme.surface,
        sheetState = rememberBottomSheetState(initialValue = SheetValue.Hidden, enabledValues = setOf(SheetValue.Hidden, SheetValue.Expanded))) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 20.dp)
                .padding(bottom = 28.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp),
        ) {
            Text(stringResource(R.string.settings_title), style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)

            SettingsLink(R.string.sync_title, onOpen = onSync)
            SettingsLink(R.string.settings_manage_semesters, onOpen = onManageSemesters)
            HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)

            val languages = listOf("system", "zh-CN", "en-US")
            val names = listOf(R.string.settings_lang_system, R.string.settings_lang_zh, R.string.settings_lang_en)
                .map { stringResource(it) }
            val language = languages.indexOf(currentLang).coerceAtLeast(0)
            ChoiceField(R.string.settings_language, names[language], names, language) { selected ->
                if (selected != language) onChangeLanguage(languages[selected])
            }
            SwitchRow(R.string.settings_show_ghosts, showGhosts, onToggleShowGhosts)

            val hours = remember(startHour, endHour) {
                androidx.compose.material3.RangeSliderState(startHour.toFloat(), endHour.toFloat(), 23, 0f..24f)
            }
            Column {
                Text(stringResource(R.string.settings_hours, hours.startValue.roundToInt(), hours.endValue.roundToInt()),
                    style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(top = 8.dp))
                RangeSlider(state = hours,
                    onValueChange = { range ->
                        if (range.endInclusive - range.start >= 1.99f) {
                            hours.startValue = range.start
                            hours.endValue = range.endInclusive
                        }
                    },
                    onValueChangeFinished = { onHoursChanged(hours.startValue.roundToInt(), hours.endValue.roundToInt()) })
            }

            HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
            PermissionSetting(R.string.settings_reminders, reminders.app && reminders.channel) {
                val intent = if (reminders.app && !reminders.channel) {
                    Intent(Settings.ACTION_CHANNEL_NOTIFICATION_SETTINGS)
                        .putExtra(Settings.EXTRA_CHANNEL_ID, ReminderAlarmScheduler.CHANNEL_ID)
                } else {
                    Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                }
                openSystemSetting(ctx, intent.putExtra(Settings.EXTRA_APP_PACKAGE, ctx.packageName))
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                PermissionSetting(R.string.settings_exact_alarms, reminders.exact) {
                    openSystemSetting(ctx, Intent(Settings.ACTION_REQUEST_SCHEDULE_EXACT_ALARM,
                        Uri.fromParts("package", ctx.packageName, null)))
                }
            }
        }
    }
}

private data class ReminderStatus(val app: Boolean, val channel: Boolean, val exact: Boolean)

private fun reminderStatus(context: Context): ReminderStatus {
    val manager = context.getSystemService(NotificationManager::class.java)
    val channel = manager?.getNotificationChannel(ReminderAlarmScheduler.CHANNEL_ID)
    return ReminderStatus(
        app = manager?.areNotificationsEnabled() == true,
        channel = channel?.importance != NotificationManager.IMPORTANCE_NONE,
        exact = ReminderAlarmScheduler.canScheduleExact(context),
    )
}

private fun openSystemSetting(context: Context, intent: Intent) {
    runCatching { context.startActivity(intent) }.recoverCatching {
        context.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
            Uri.fromParts("package", context.packageName, null)))
    }.onFailure {
        Toast.makeText(context, R.string.settings_open_failed, Toast.LENGTH_LONG).show()
    }
}

@Composable
private fun PermissionSetting(label: Int, granted: Boolean, onOpen: () -> Unit) {
    SettingsLink(label, stringResource(if (granted) R.string.settings_exact_alarms_granted
        else R.string.settings_exact_alarms_open), onOpen)
}

@Composable
private fun SettingsLink(label: Int, status: String? = null, onOpen: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    Row(
        modifier = Modifier.fillMaxWidth().clickable(role = Role.Button, onClick = onOpen)
            .heightIn(min = 48.dp).padding(vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Text(stringResource(label), modifier = Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
        if (status != null) Text(status, color = colors.onSurfaceVariant, modifier = Modifier.widthIn(max = 144.dp),
            style = MaterialTheme.typography.labelLarge, textAlign = androidx.compose.ui.text.style.TextAlign.End)
        Icon(ScheduleIcons.ChevronRight, null, Modifier.size(18.dp), tint = colors.onSurfaceVariant)
    }
}
