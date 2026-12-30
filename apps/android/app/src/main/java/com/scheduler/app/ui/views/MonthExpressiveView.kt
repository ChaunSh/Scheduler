package com.scheduler.app.ui.views

import androidx.compose.animation.AnimatedContent
import androidx.compose.material3.HorizontalDivider
import androidx.compose.ui.platform.LocalConfiguration
import java.time.format.DateTimeFormatter
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.remember
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.heading
import androidx.compose.material3.Icon
import com.scheduler.app.ui.components.ScheduleIcons
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiEvaluatedDay
import com.scheduler.app.ffi.FfiTimelineItem
import com.scheduler.app.ui.components.DayBannerStrip
import java.time.DayOfWeek
import java.time.LocalDate
import java.time.YearMonth
import java.time.temporal.TemporalAdjusters

/** Keep weekday headings and the week toggle visible even when the grid needs to scroll. */
@Composable
fun MonthExpressiveView(
    visibleMonth: YearMonth,
    selectedDate: LocalDate,
    expanded: Boolean,
    daysMap: Map<String, FfiEvaluatedDay>,
    onSelectDate: (LocalDate) -> Unit,
    onToggleExpanded: (Boolean) -> Unit,
    onAllDayClick: (com.scheduler.app.ffi.FfiAllDayItem) -> Unit,
    onItemClick: (FfiTimelineItem) -> Unit,
    onDeadlineToggle: (String, Boolean) -> Unit,
    modifier: Modifier = Modifier,
) {
    val today = currentMinute().toLocalDate()
    val weekdayLabels = listOf(
        stringResource(R.string.weekday_mon),
        stringResource(R.string.weekday_tue),
        stringResource(R.string.weekday_wed),
        stringResource(R.string.weekday_thu),
        stringResource(R.string.weekday_fri),
        stringResource(R.string.weekday_sat),
        stringResource(R.string.weekday_sun),
    )

    val monthFirst = visibleMonth.atDay(1)
    val gridStart = monthFirst.with(TemporalAdjusters.previousOrSame(DayOfWeek.MONDAY))
    val selectedWeekStart = selectedDate.with(TemporalAdjusters.previousOrSame(DayOfWeek.MONDAY))

    val toggleLabel = stringResource(if (expanded) R.string.month_collapse else R.string.month_expand)
    val calendar: @Composable (Modifier) -> Unit = { panel ->
        Surface(
            modifier = panel.fillMaxWidth(),
            color = MaterialTheme.colorScheme.surface,
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(top = 6.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                // Weekday header row
                Row(modifier = Modifier.fillMaxWidth()) {
                    weekdayLabels.forEach { lbl ->
                        Text(
                            text = if (lbl.startsWith("周")) lbl.removePrefix("周") else lbl,
                            modifier = Modifier.weight(1f),
                            textAlign = TextAlign.Center,
                            style = MaterialTheme.typography.labelMedium,
                            fontWeight = FontWeight.Medium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                        )
                    }
                }

                AnimatedContent(
                    targetState = expanded,
                    modifier = Modifier.weight(1f, fill = false),
                    label = "month_week_transition",
                ) { isExpanded ->
                    val first = if (isExpanded) gridStart else selectedWeekStart
                    val rows = if (isExpanded) (monthFirst.dayOfWeek.value - 1 + visibleMonth.lengthOfMonth() + 6) / 7 else 1
                    val selectedRow = remember { BringIntoViewRequester() }
                    LaunchedEffect(selectedDate, isExpanded) { selectedRow.bringIntoView() }
                    Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        repeat(rows) { row ->
                            val week = first.plusWeeks(row.toLong())
                            Row(
                                modifier = Modifier.fillMaxWidth().then(
                                    if (week == selectedWeekStart) Modifier.bringIntoViewRequester(selectedRow) else Modifier,
                                ),
                                horizontalArrangement = Arrangement.spacedBy(2.dp),
                            ) {
                                repeat(7) { col ->
                                    val date = week.plusDays(col.toLong())
                                    MonthDayCell(
                                        date = date,
                                        inCurrentMonth = !isExpanded || YearMonth.from(date) == visibleMonth,
                                        isToday = date == today,
                                        isSelected = date == selectedDate,
                                        dayDto = daysMap[date.toString()],
                                        onClick = { onSelectDate(date) },
                                        modifier = Modifier.weight(1f),
                                    )
                                }
                            }
                        }
                    }
                }

                // The same action works by drag, tap, keyboard or accessibility service.
                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .pointerInput(expanded) {
                            val threshold = 24.dp.toPx()
                            var totalDrag = 0f
                            detectVerticalDragGestures(
                                onDragStart = { totalDrag = 0f },
                                onVerticalDrag = { _, delta -> totalDrag += delta },
                                onDragEnd = {
                                    if (totalDrag < -threshold && expanded) onToggleExpanded(false)
                                    else if (totalDrag > threshold && !expanded) onToggleExpanded(true)
                                },
                            )
                        }
                        .clickable(role = Role.Button) { onToggleExpanded(!expanded) }
                        .heightIn(min = 48.dp),
                    contentAlignment = Alignment.Center,
                ) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(toggleLabel, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        Icon(ScheduleIcons.ChevronRight, null, modifier = Modifier.size(20.dp)
                            .rotate(if (expanded) -90f else 90f), tint = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
            }
        }
    }
    val stream: @Composable (Modifier) -> Unit = { panel ->
        Column(panel, verticalArrangement = Arrangement.spacedBy(8.dp)) {
            HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
            val day = daysMap[selectedDate.toString()]
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(start = 4.dp, end = 4.dp, top = 6.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.SpaceBetween,
            ) {
                Text(
                    text = selectedDate.format(DateTimeFormatter.ofPattern(
                        stringResource(R.string.day_format), LocalConfiguration.current.locales[0])),
                    modifier = Modifier.weight(1f).semantics { heading() },
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.SemiBold,
                )
                val week = day?.teachingWeek
                if (week != null) Text(
                    stringResource(R.string.badge_teaching_week, week.toInt()),
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }

            val streamState = key(selectedDate) { rememberLazyListState() }
            LazyColumn(
                state = streamState,
                modifier = Modifier
                    .fillMaxWidth()
                    .weight(1f),
                contentPadding = PaddingValues(bottom = 16.dp),
            ) {
                if (day == null) return@LazyColumn
                if (day.agendaItemCount == 0) {
                    item {
                        Box(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(vertical = 32.dp),
                            contentAlignment = Alignment.Center,
                        ) {
                            Text(
                                text = stringResource(R.string.empty_day),
                                style = MaterialTheme.typography.bodyMedium,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }
                } else {
                    items(day.banners, key = { "b-${it.sourceId}-${it.kind}" }) { banner ->
                        DayBannerStrip(banner)
                    }
                    items(day.allDayItems, key = { "ad-${it.kind}-${it.entityId}-${it.originalDateIso}" }) { ad ->
                        AllDayRow(ad, onAllDayClick)
                    }
                    agendaEntries(day, today, onItemClick, onDeadlineToggle)
                }
            }
        }
    }
    BoxWithConstraints(modifier.fillMaxSize().padding(horizontal = 12.dp)) {
        if (maxWidth >= 700.dp || (maxWidth >= 520.dp && maxWidth > maxHeight)) {
            Row(horizontalArrangement = Arrangement.spacedBy(16.dp)) {
                calendar(Modifier.weight(1f))
                stream(Modifier.weight(1f))
            }
        } else {
            val limit = maxHeight * 0.68f
            Column {
                calendar(Modifier.heightIn(max = limit))
                stream(Modifier.weight(1f))
            }
        }
    }
}

@Composable
private fun MonthDayCell(
    date: LocalDate,
    inCurrentMonth: Boolean,
    isToday: Boolean,
    isSelected: Boolean,
    dayDto: FfiEvaluatedDay?,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val density = LocalDensity.current
    val colors = MaterialTheme.colorScheme
    val textColor = when {
        isSelected -> colors.onPrimary
        isToday -> colors.primary
        inCurrentMonth -> colors.onSurface
        else -> colors.onSurfaceVariant.copy(alpha = .66f)
    }
    val extra = dayDto?.banners?.firstOrNull()?.let {
        if (it.kind == "DAY_SUBSTITUTION") stringResource(R.string.badge_sub_short, "").trimEnd('·', ' ')
        else stringResource(R.string.badge_holiday_short)
    }
    val dotCount = dayDto?.let { (it.eventCount + it.pendingCount).coerceIn(0, 3) } ?: 0
    val description = listOfNotNull(
        date.toString(),
        if (isToday) stringResource(R.string.action_today) else null,
        dayDto?.let { stringResource(R.string.home_count, it.eventCount, it.pendingCount) },
        dayDto?.banners?.joinToString { it.label }?.takeIf { it.isNotBlank() },
    ).joinToString(", ")
    val diameter = maxOf(34.dp, with(density) { 23.sp.toDp() } + 5.dp)
    Box(
        modifier = modifier.height(maxOf(48.dp, diameter + 12.dp))
            .clip(MaterialTheme.shapes.small)
            .clickable(onClick = onClick, role = Role.Button)
            .clearAndSetSemantics { contentDescription = description; selected = isSelected },
        contentAlignment = Alignment.Center,
    ) {
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            Box(
                Modifier.size(diameter).background(
                    when {
                        isSelected -> colors.primary
                        isToday -> colors.primaryContainer
                        else -> Color.Transparent
                    }, CircleShape),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    date.dayOfMonth.toString(), maxLines = 1, style = MaterialTheme.typography.bodyMedium,
                    fontSize = 15.sp, fontWeight = if (isSelected || isToday) FontWeight.Bold else FontWeight.Medium,
                    color = textColor,
                )
            }
            Box(Modifier.height(12.dp), contentAlignment = Alignment.Center) {
                if (extra != null) {
                    Text(extra, fontSize = 9.sp, lineHeight = 11.sp, maxLines = 1,
                        color = if (isSelected) colors.primary else colors.onSurfaceVariant)
                } else Row(horizontalArrangement = Arrangement.spacedBy(3.dp)) {
                    repeat(dotCount) {
                        Box(Modifier.size(3.5.dp).background(
                            if (isSelected || dayDto?.hasExam == true) colors.primary else colors.outline, CircleShape))
                    }
                }
            }
        }
    }
}
