package com.scheduler.app.ui.views

import androidx.compose.foundation.background
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.lerp
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiEvaluatedDay
import com.scheduler.app.ffi.FfiTimelineItem
import com.scheduler.app.ui.components.CanvasDeadlineRow
import com.scheduler.app.ui.components.DayBannerStrip
import com.scheduler.app.ui.components.weekdayShortLabel
import com.scheduler.app.ui.theme.SemanticColors
import java.time.DayOfWeek
import java.time.LocalDate
import java.time.temporal.TemporalAdjusters

@Composable
fun DayWeekTimelineView(
    isWeekMode: Boolean,
    anchorDate: LocalDate,
    activeStartHour: Int,
    activeEndHour: Int,
    daysMap: Map<String, FfiEvaluatedDay>,
    onOpenDate: (LocalDate) -> Unit,
    onAllDayClick: (com.scheduler.app.ffi.FfiAllDayItem) -> Unit,
    onItemClick: (FfiTimelineItem) -> Unit,
    onDeadlineToggle: (String, Boolean) -> Unit,
    modifier: Modifier = Modifier,
) {
    val dates = if (isWeekMode) {
        val mon = anchorDate.with(TemporalAdjusters.previousOrSame(DayOfWeek.MONDAY))
        (0 until 7).map { mon.plusDays(it.toLong()) }
    } else {
        listOf(anchorDate)
    }

    val visibleDays = dates.map { daysMap[it.toString()] }
    var startHour = activeStartHour.coerceIn(0, 22)
    var endHour = activeEndHour.coerceIn(startHour + 2, 24)
    for (d in visibleDays) {
        for (it in d?.timelineItems.orEmpty()) {
            val sh = (it.startMinutes / 60u).toInt()
            val eh = ((it.endMinutes + 59u) / 60u).toInt().coerceAtMost(24)
            if (sh < startHour) startHour = sh
            if (eh > endHour) endHour = eh
        }
    }

    val density = LocalDensity.current
    val labelHeight = with(density) { MaterialTheme.typography.labelMedium.lineHeight.toDp() }
    val minHeight = maxOf(28.dp, labelHeight + 8.dp)
    val hourHeight = maxOf(64.dp, minHeight * 2)
    val gutter = maxOf(48.dp, with(density) { MaterialTheme.typography.labelSmall.fontSize.toDp() } * 4)
    val totalHeight = hourHeight * (endHour - startHour)
    val now = currentMinute()
    val today = now.toLocalDate()
    val nowMinutes = now.hour * 60 + now.minute
    val vertical = rememberScrollState()
    val horizontal = rememberScrollState()
    val colors = MaterialTheme.colorScheme
    val placements = remember(visibleDays, startHour, endHour, hourHeight, minHeight) {
        visibleDays.map { day ->
            layoutTimeline(day?.timelineItems.orEmpty(), startHour, endHour, hourHeight.value, minHeight.value)
        }
    }

    BoxWithConstraints(modifier.fillMaxSize()) {
        val viewport = (maxWidth - gutter).coerceAtLeast(1.dp)
        val headerLimit = maxHeight * .36f
        val lanes = placements.map { cards -> cards.maxOfOrNull { it.lanes } ?: 1 }
        val columns = remember(lanes, anchorDate, viewport, density) {
            with(density) {
                timelineColumns(lanes, dates.indexOf(anchorDate), viewport.roundToPx(),
                    (84.dp * fontScale).roundToPx(), (102.dp * fontScale).roundToPx())
            }
        }
        val widths = columns.widths.map { with(density) { it.toDp() } }
        LaunchedEffect(anchorDate, columns) { horizontal.scrollTo(columns.offset) }

        Column(Modifier.fillMaxSize()) {
            if (isWeekMode) {
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Box(Modifier.width(gutter), contentAlignment = Alignment.Center) {
                        androidx.compose.material3.Icon(
                            com.scheduler.app.ui.components.ScheduleIcons.Time, null,
                            modifier = Modifier.size(18.dp), tint = colors.onSurfaceVariant,
                        )
                    }
                    // Both scrollable rows have identical column widths and viewport. The time rail stays fixed.
                    Row(Modifier.weight(1f).horizontalScroll(horizontal)) {
                        dates.forEachIndexed { index, date ->
                            val day = visibleDays[index]
                            val chosen = date == anchorDate
                            val isToday = date == today
                            val extra = day?.let { it.allDayItems.size + it.deadlines.size } ?: 0
                            val banner = day?.banners?.firstOrNull()
                            Column(
                                Modifier.width(widths[index]).heightIn(min = 48.dp)
                                    .semantics { selected = chosen }
                                    .clip(MaterialTheme.shapes.medium)
                                    .clickable(role = Role.Button) { onOpenDate(date) }
                                    .padding(horizontal = 2.dp, vertical = 4.dp),
                                horizontalAlignment = Alignment.CenterHorizontally,
                                verticalArrangement = Arrangement.spacedBy(2.dp),
                            ) {
                                Surface(
                                    shape = MaterialTheme.shapes.medium,
                                    color = when {
                                        chosen -> colors.primary
                                        isToday -> colors.primaryContainer
                                        else -> Color.Transparent
                                    },
                                    contentColor = when {
                                        chosen -> colors.onPrimary
                                        isToday -> colors.onPrimaryContainer
                                        else -> colors.onSurface
                                    },
                                ) {
                                    Text(
                                        "${weekdayShortLabel(dayToken(date.dayOfWeek))} ${date.dayOfMonth}",
                                        style = MaterialTheme.typography.labelLargeEmphasized,
                                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 4.dp),
                                    )
                                }
                                if (extra > 0) Text(
                                    stringResource(R.string.additional_count, extra),
                                    style = MaterialTheme.typography.labelSmall, color = colors.primary,
                                )
                                if (banner != null) Text(
                                    if (banner.kind == "DAY_SUBSTITUTION")
                                        stringResource(R.string.badge_sub_short, weekdayShortLabel(banner.targetWeekday))
                                    else stringResource(R.string.badge_holiday_short),
                                    style = MaterialTheme.typography.labelSmall, color = colors.tertiary,
                                    maxLines = 1, overflow = TextOverflow.Ellipsis,
                                )
                            }
                        }
                    }
                }
            } else {
                val day = visibleDays.firstOrNull()
                if (day != null && (day.banners.isNotEmpty() || day.allDayItems.isNotEmpty() || day.deadlines.isNotEmpty())) {
                    androidx.compose.runtime.key(anchorDate) {
                        Column(
                            Modifier.fillMaxWidth().heightIn(max = headerLimit)
                                .verticalScroll(rememberScrollState()).padding(horizontal = 12.dp, vertical = 4.dp),
                            verticalArrangement = Arrangement.spacedBy(4.dp),
                        ) {
                            day.banners.forEach { DayBannerStrip(it) }
                            day.allDayItems.forEach { AllDayRow(it, onAllDayClick) }
                            day.deadlines.forEach { ddl ->
                                CanvasDeadlineRow(ddl, onToggleComplete = { onDeadlineToggle(ddl.id, it) })
                            }
                        }
                    }
                }
            }

            Row(
                Modifier.fillMaxWidth().weight(1f).verticalScroll(vertical)
                    .padding(top = labelHeight / 2, bottom = 16.dp),
            ) {
                Box(Modifier.width(gutter).height(totalHeight + labelHeight)) {
                    for (h in startHour..endHour) {
                        Text(
                            String.format(java.util.Locale.ROOT, "%02d:00", h),
                            style = MaterialTheme.typography.labelSmall,
                            color = colors.onSurfaceVariant, maxLines = 1,
                            modifier = Modifier.align(Alignment.TopCenter)
                                .offset(y = hourHeight * (h - startHour) - labelHeight / 2),
                        )
                    }
                }
                Row(Modifier.weight(1f).horizontalScroll(horizontal)) {
                    dates.forEachIndexed { index, date ->
                        val width = widths[index]
                        Box(Modifier.width(width).height(totalHeight)
                            .background(if (date == today) colors.primary.copy(alpha = .04f) else Color.Transparent)) {
                            Box(Modifier.width(1.dp).fillMaxHeight().background(colors.outlineVariant))
                            for (step in 0..(endHour - startHour) * 2) {
                                val line = if (step % 2 == 0) colors.outlineVariant else colors.outlineVariant.copy(alpha = .4f)
                                Box(Modifier.fillMaxWidth().offset(y = hourHeight * step / 2).height(1.dp).background(line))
                            }
                            for (card in placements[index]) {
                                val laneWidth = (width - 2.dp) / card.lanes
                                TimelineBlockCard(
                                    item = card.item,
                                    showTime = card.height.dp >= labelHeight * 2 + 8.dp,
                                    showEnd = laneWidth >= 84.dp * density.fontScale,
                                    showLocation = card.height.dp >= labelHeight * 3 + 8.dp,
                                    titleLines = when {
                                        card.height.dp >= labelHeight * 5 + 8.dp -> 3
                                        card.height.dp >= labelHeight * 4 + 8.dp -> 2
                                        else -> 1
                                    },
                                    onClick = { onItemClick(card.item) },
                                    modifier = Modifier.offset(x = 2.dp + laneWidth * card.lane, y = card.top.dp)
                                        .width(laneWidth - 2.dp).height(card.height.dp),
                                )
                            }
                            if (date == today && nowMinutes in startHour * 60 until endHour * 60) {
                                val top = hourHeight * ((nowMinutes - startHour * 60) / 60f)
                                Row(Modifier.fillMaxWidth().offset(y = top - 4.dp), verticalAlignment = Alignment.CenterVertically) {
                                    Box(Modifier.size(8.dp).clip(CircleShape).background(colors.error))
                                    Box(Modifier.weight(1f).height(2.dp).background(colors.error))
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun TimelineBlockCard(
    item: FfiTimelineItem,
    showTime: Boolean,
    showEnd: Boolean,
    showLocation: Boolean,
    titleLines: Int,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val colors = MaterialTheme.colorScheme
    val isExam = item.kind == "EXAM"
    val accent = SemanticColors.parseHex(item.colorHex, colors.primary)
    val background = when {
        item.isGhost -> colors.surfaceContainerLow
        isExam -> colors.primaryContainer
        else -> colors.surfaceContainer
    }
    val foreground = if (item.isGhost) colors.onSurfaceVariant else colors.onSurface
    val shape = MaterialTheme.shapes.small
    val label = when {
        item.isGhost && item.ghostKind == "MOVED_OUT" -> stringResource(R.string.badge_moved)
        item.isGhost -> stringResource(R.string.badge_cancelled)
        isExam -> stringResource(R.string.badge_exam)
        item.isMovedIn -> stringResource(R.string.badge_moved)
        else -> null
    }
    val time = "${item.startTime}–${item.endTime}"
    val title = if (isExam && !item.isGhost && item.title.contains(stringResource(R.string.entity_exam), ignoreCase = true))
        item.title else listOfNotNull(label, item.title).joinToString(" · ")
    val description = listOfNotNull(title, time, item.location, item.subtitle).joinToString(", ")
    val stroke = when {
        item.isGhost -> colors.outlineVariant
        isExam -> colors.primary
        else -> lerp(accent, colors.outline, .3f)
    }
    Column(
        modifier.clip(shape).background(background)
            .drawBehind { drawRect(stroke, size = Size(3.dp.toPx(), size.height)) }
            .clickable(role = Role.Button, onClick = onClick)
            .padding(start = 8.dp, end = 4.dp, top = 4.dp, bottom = 2.dp),
        verticalArrangement = Arrangement.Top,
    ) {
        Column(Modifier.clearAndSetSemantics { contentDescription = description }) {
            Text(
                title, style = MaterialTheme.typography.labelMediumEmphasized, color = foreground,
                maxLines = titleLines, overflow = TextOverflow.Ellipsis,
                textDecoration = if (item.isGhost) TextDecoration.LineThrough else TextDecoration.None,
            )
            if (showTime) Text(
                if (showEnd) time else item.startTime, style = MaterialTheme.typography.labelSmall, color = foreground,
                maxLines = 1, overflow = TextOverflow.Ellipsis,
            )
            if (showLocation && !item.location.isNullOrBlank()) Text(
                item.location.orEmpty(), style = MaterialTheme.typography.labelSmall, color = colors.onSurfaceVariant,
                maxLines = 1, overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

private fun dayToken(dow: DayOfWeek): String = when (dow) {
    DayOfWeek.MONDAY -> "MON"
    DayOfWeek.TUESDAY -> "TUE"
    DayOfWeek.WEDNESDAY -> "WED"
    DayOfWeek.THURSDAY -> "THU"
    DayOfWeek.FRIDAY -> "FRI"
    DayOfWeek.SATURDAY -> "SAT"
    DayOfWeek.SUNDAY -> "SUN"
}
