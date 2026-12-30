package com.scheduler.app.ui.components

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Checkbox
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiBanner
import com.scheduler.app.ffi.FfiCanvasDeadline
import com.scheduler.app.ffi.FfiTimelineItem
import com.scheduler.app.ui.theme.SemanticColors
import com.scheduler.app.ui.views.dueLabel
import java.time.LocalDate
import java.time.ZoneId
import java.time.temporal.ChronoUnit

@Composable
fun weekdayShortLabel(token: String?): String = when (token?.uppercase()) {
    "MON" -> stringResource(R.string.weekday_mon)
    "TUE" -> stringResource(R.string.weekday_tue)
    "WED" -> stringResource(R.string.weekday_wed)
    "THU" -> stringResource(R.string.weekday_thu)
    "FRI" -> stringResource(R.string.weekday_fri)
    "SAT" -> stringResource(R.string.weekday_sat)
    "SUN" -> stringResource(R.string.weekday_sun)
    else -> token ?: ""
}

/** A common reading order for the date list, agenda and all-day area of the timeline. */
@Composable
internal fun ScheduleRow(
    start: String,
    title: String,
    modifier: Modifier = Modifier,
    end: String? = null,
    detail: String? = null,
    accent: Color? = null,
    inactive: Boolean = false,
    onClick: (() -> Unit)? = null,
    actionLabel: String? = null,
    trailing: (@Composable () -> Unit)? = null,
) {
    val colors = MaterialTheme.colorScheme
    val type = MaterialTheme.typography
    val scale = LocalDensity.current.fontScale
    val ink = if (inactive) colors.onSurfaceVariant else colors.onSurface
    val timeStyle = type.labelLarge.copy(
        fontSize = 14.sp, fontWeight = FontWeight.Medium, fontFeatureSettings = "tnum", letterSpacing = 0.sp,
    )
    Row(modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
        Row(
            modifier = Modifier.weight(1f).heightIn(min = 48.dp)
                .then(if (onClick != null) Modifier.clickable(role = Role.Button, onClickLabel = actionLabel, onClick = onClick)
                    else Modifier.semantics(mergeDescendants = true) {})
                .padding(horizontal = 4.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(Modifier.width(56.dp * scale.coerceIn(1f, 1.7f))) {
                Text(start, style = timeStyle, color = ink, maxLines = 1, overflow = TextOverflow.Ellipsis)
                if (!end.isNullOrBlank()) Text(
                    end, style = type.bodySmall.copy(fontFeatureSettings = "tnum", letterSpacing = 0.sp),
                    color = colors.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis,
                )
            }
            Box(Modifier.width(2.dp).height(if (detail.isNullOrBlank()) 19.dp else 32.dp)
                .background(if (inactive) colors.outlineVariant else accent ?: colors.outlineVariant, CircleShape))
            Column(
                Modifier.weight(1f).padding(start = 12.dp),
                verticalArrangement = Arrangement.spacedBy(3.dp),
            ) {
                Text(title, color = ink, style = type.titleSmall.copy(fontSize = 15.sp, letterSpacing = 0.sp),
                    fontWeight = FontWeight.SemiBold, maxLines = 2, overflow = TextOverflow.Ellipsis,
                    textDecoration = if (inactive) TextDecoration.LineThrough else TextDecoration.None)
                if (!detail.isNullOrBlank()) Text(
                    detail, style = type.bodySmall.copy(fontSize = 13.sp, lineHeight = 18.sp),
                    color = colors.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis,
                )
            }
        }
        trailing?.invoke()
    }
}

@Composable
fun DayBannerStrip(banner: FfiBanner, modifier: Modifier = Modifier) {
    val label = if (banner.kind == "DAY_SUBSTITUTION") {
        stringResource(R.string.badge_sub_banner, weekdayShortLabel(banner.targetWeekday))
    } else stringResource(R.string.badge_holiday_banner, banner.label)
    ScheduleRow(stringResource(R.string.agenda_banner_label), label, modifier)
}

@Composable
fun TimelineEventCard(item: FfiTimelineItem, onClick: () -> Unit, modifier: Modifier = Modifier, today: LocalDate = LocalDate.now()) {
    val colors = MaterialTheme.colorScheme
    val isCourse = item.kind == "COURSE"
    val status = when {
        item.isGhost -> when (item.ghostKind) {
            "MOVED_OUT" -> stringResource(R.string.badge_moved_to, item.ghostDetail?.substringBefore("|").orEmpty())
            "HOLIDAY_CANCELLED" -> stringResource(R.string.badge_holiday_short)
            "SUBSTITUTED_OUT" -> stringResource(R.string.badge_moved)
            else -> stringResource(R.string.badge_cancelled)
        }
        item.isMovedIn -> stringResource(R.string.badge_moved)
        item.kind == "EXAM" -> {
            val delta = runCatching { ChronoUnit.DAYS.between(today, LocalDate.parse(item.dateIso)).toInt() }.getOrNull()
            val countdown = when {
                delta == null -> null
                delta == 0 -> stringResource(R.string.badge_countdown_today)
                delta > 0 -> stringResource(R.string.badge_countdown_days, delta)
                else -> stringResource(R.string.badge_countdown_past, -delta)
            }
            listOfNotNull(stringResource(R.string.entity_exam), countdown).joinToString(" · ")
        }
        item.kind == "ACTIVITY" -> stringResource(R.string.entity_activity)
        item.kind == "PERSONAL_EVENT" -> stringResource(R.string.entity_personal)
        else -> null
    }
    val courseInfo = if (isCourse) listOfNotNull(item.courseCode, item.subtitle)
        .filterNot { item.title.contains(it, ignoreCase = true) } else emptyList()
    val week = item.teachingWeek?.takeIf { isCourse }?.let { stringResource(R.string.badge_teaching_week, it.toInt()) }
    val detail = (listOfNotNull(status, item.location) + courseInfo + listOfNotNull(week))
        .filter(String::isNotBlank).distinct().joinToString("  ·  ")
    val accent = when {
        isCourse -> lerp(SemanticColors.parseHex(item.colorHex, colors.primary), colors.outline, .28f)
        item.kind == "EXAM" -> colors.primary
        else -> colors.outlineVariant
    }
    ScheduleRow(item.startTime, item.title, modifier, end = item.endTime, detail = detail,
        accent = accent, inactive = item.isGhost, onClick = onClick)
}

@Composable
fun CanvasDeadlineRow(
    deadline: FfiCanvasDeadline,
    onToggleComplete: (Boolean) -> Unit,
    modifier: Modifier = Modifier,
) {
    val colors = MaterialTheme.colorScheme
    val label = deadline.dueLabel(ZoneId.systemDefault())
    val due = stringResource(if (deadline.isAllDay) R.string.deadline_all_day else R.string.deadline_due, label)
    val action = stringResource(
        if (deadline.isCompleted) R.string.deadline_reopen else R.string.deadline_toggle, deadline.title,
    )
    var details by rememberSaveable(deadline.id) { mutableStateOf(false) }
    val time = label.substringAfter(' ', "")
    val day = label.substringBefore(' ').takeLast(5).replace('-', '/')
    val tag = deadline.courseTag?.takeIf { it.isNotBlank() }
    ScheduleRow(
        start = time.ifBlank { day },
        title = deadline.title,
        end = if (time.isNotBlank()) day else if (deadline.isAllDay) stringResource(R.string.badge_all_day) else null,
        detail = listOfNotNull(stringResource(R.string.entity_canvas_ddl), tag).joinToString("  ·  "),
        modifier = modifier, inactive = deadline.isCompleted,
        actionLabel = stringResource(R.string.deadline_details),
        onClick = { details = true },
        trailing = {
            Checkbox(checked = deadline.isCompleted, onCheckedChange = onToggleComplete,
                modifier = Modifier.semantics { contentDescription = action })
        },
    )
    if (details) {
        AlertDialog(
            onDismissRequest = { details = false },
            title = { Text(stringResource(R.string.entity_canvas_ddl)) },
            text = {
                SelectionContainer {
                    Column(
                        Modifier.verticalScroll(rememberScrollState()),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Text(deadline.title, style = MaterialTheme.typography.titleMediumEmphasized)
                        deadline.courseTag?.takeIf { it.isNotBlank() }?.let { Text(it) }
                        Text(due, color = colors.tertiary, style = MaterialTheme.typography.labelLarge)
                        deadline.description?.takeIf { it.isNotBlank() }?.let { Text(it) }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { details = false }) { Text(stringResource(R.string.action_close)) }
            },
        )
    }
}
