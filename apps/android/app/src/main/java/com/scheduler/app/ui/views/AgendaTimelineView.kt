package com.scheduler.app.ui.views

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Checkbox
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.semantics.toggleableState
import androidx.compose.ui.state.ToggleableState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.TextButton
import androidx.compose.material3.TextField
import androidx.compose.material3.TextFieldDefaults
import androidx.compose.runtime.key
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.input.ImeAction
import com.scheduler.app.ui.components.ScheduleIcons
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.HorizontalDivider
import androidx.compose.ui.Alignment
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.semantics.Role
import java.time.format.DateTimeFormatter
import com.scheduler.app.ui.components.ScheduleRow
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiEvaluatedDay
import com.scheduler.app.ffi.FfiTimelineItem
import com.scheduler.app.ui.components.CanvasDeadlineRow
import com.scheduler.app.ui.components.DayBannerStrip
import com.scheduler.app.ui.components.TimelineEventCard
import java.time.LocalDate
import java.time.temporal.ChronoUnit

@Composable
fun AgendaTimelineView(
    anchor: LocalDate,
    days: List<FfiEvaluatedDay>,
    onAllDayClick: (com.scheduler.app.ffi.FfiAllDayItem) -> Unit,
    onItemClick: (FfiTimelineItem) -> Unit,
    onDeadlineToggle: (String, Boolean) -> Unit,
    modifier: Modifier = Modifier,
) {
    val now = currentMinute()
    val today = now.toLocalDate()
    var query by rememberSaveable { mutableStateOf("") }
    var excluded by rememberSaveable { mutableStateOf(emptyList<String>()) }
    val filtered = query.isNotBlank() || excluded.isNotEmpty()
    val horizonDays = remember(days, anchor, excluded, query) { filterAgenda(days, anchor, excluded, query) }
    val exams = remember(horizonDays, now, query) {
        if (query.isBlank()) upcomingExams(horizonDays, now.toLocalDateTime()) else emptyList()
    }
    val pendingDdls = remember(horizonDays, query) {
        if (query.isBlank()) pendingDeadlines(horizonDays) else emptyList()
    }
    val dateFormatter = DateTimeFormatter.ofPattern(
        stringResource(R.string.day_format), LocalConfiguration.current.locales[0])
    val yearFormatter = DateTimeFormatter.ofPattern(
        stringResource(R.string.day_format_year), LocalConfiguration.current.locales[0])
    var expandedSummary by rememberSaveable { mutableStateOf(false) }
    val focus = LocalFocusManager.current
    val listState = key(anchor, query, excluded) { rememberLazyListState() }
    val colors = MaterialTheme.colorScheme

    fun toggle(kind: String) {
        excluded = if (kind in excluded) excluded - kind else excluded + kind
    }

    BoxWithConstraints(modifier.fillMaxSize().padding(horizontal = 12.dp)) {
        val narrow = maxWidth < 340.dp * LocalDensity.current.fontScale
        val showTypes = maxWidth >= 680.dp * LocalDensity.current.fontScale && maxHeight >= 360.dp
        Column(Modifier.fillMaxSize()) {
            TextField(
                value = query,
                onValueChange = { query = it.take(160) },
                modifier = Modifier.fillMaxWidth(),
                singleLine = true,
                placeholder = {
                    Text(stringResource(if (narrow) R.string.agenda_search_short else R.string.agenda_search),
                        maxLines = 1, overflow = TextOverflow.Ellipsis)
                },
                leadingIcon = { Icon(ScheduleIcons.Search, null) },
                trailingIcon = {
                    if (query.isNotEmpty()) IconButton(onClick = { query = "" }) {
                        Icon(ScheduleIcons.Close, stringResource(R.string.clear_search))
                    }
                },
                shape = MaterialTheme.shapes.medium,
                colors = TextFieldDefaults.colors(
                    focusedContainerColor = colors.surfaceContainer,
                    unfocusedContainerColor = colors.surfaceContainer,
                    focusedIndicatorColor = Color.Transparent,
                    unfocusedIndicatorColor = Color.Transparent,
                ),
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
                keyboardActions = KeyboardActions(onSearch = { focus.clearFocus() }),
            )

            FlowRow(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                if (showTypes) {
                    for ((kind, label) in agendaTypes) {
                        FilterChip(
                            selected = kind !in excluded,
                            onClick = { toggle(kind) },
                            label = { Text(stringResource(label)) },
                        )
                    }
                } else {
                    Box {
                        var expanded by remember { mutableStateOf(false) }
                        FilterChip(
                            selected = excluded.isNotEmpty(),
                            onClick = { focus.clearFocus(); expanded = true },
                            leadingIcon = { Icon(ScheduleIcons.Filter, null) },
                            label = {
                                Text(if (excluded.isEmpty()) stringResource(R.string.agenda_all_types)
                                    else stringResource(R.string.agenda_filter_count, agendaTypes.size - excluded.size, agendaTypes.size))
                            },
                        )
                        DropdownMenu(expanded = expanded, onDismissRequest = { expanded = false }) {
                            for ((kind, label) in agendaTypes) {
                                val checked = kind !in excluded
                                DropdownMenuItem(
                                    text = { Text(stringResource(label)) },
                                    leadingIcon = { Checkbox(checked, onCheckedChange = null) },
                                    onClick = { toggle(kind) },
                                    modifier = Modifier.semantics { toggleableState = ToggleableState(checked) },
                                )
                            }
                            TextButton(onClick = { expanded = false }, modifier = Modifier.fillMaxWidth()) {
                                Text(stringResource(R.string.action_close))
                            }
                        }
                    }
                }
                if (filtered) {
                    TextButton(onClick = { query = ""; excluded = emptyList(); focus.clearFocus() }) {
                        Text(stringResource(R.string.reset_filters))
                    }
                }
            }

            LazyColumn(
                state = listState,
                modifier = Modifier.fillMaxSize(),
                contentPadding = PaddingValues(bottom = 16.dp),
            ) {
                if (filtered) item(key = "results") {
                    Text(
                        stringResource(R.string.agenda_matches, horizonDays.sumOf { it.agendaItemCount }),
                        modifier = Modifier.padding(horizontal = 4.dp).semantics { liveRegion = LiveRegionMode.Polite },
                        style = MaterialTheme.typography.labelMedium, color = colors.onSurfaceVariant,
                    )
                }
                if (exams.isNotEmpty() || pendingDdls.isNotEmpty()) {
                    item(key = "highlights") {
                        Row(
                            Modifier.fillMaxWidth().heightIn(min = 48.dp)
                                .clickable(role = Role.Button) { expandedSummary = !expandedSummary }
                                .padding(horizontal = 4.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(
                                stringResource(R.string.agenda_highlights, exams.size, pendingDdls.size),
                                Modifier.weight(1f), color = colors.onSurfaceVariant, style = MaterialTheme.typography.labelLarge,
                            )
                            Icon(ScheduleIcons.ChevronRight, null,
                                Modifier.rotate(if (expandedSummary) -90f else 90f), tint = colors.onSurfaceVariant)
                        }
                        if (expandedSummary) {
                            exams.take(4).forEach { exam ->
                                val date = runCatching { LocalDate.parse(exam.dateIso) }.getOrNull()
                                val diff = date?.let { ChronoUnit.DAYS.between(today, it).toInt() }
                                val countdown = when {
                                    diff == null -> null
                                    diff == 0 -> stringResource(R.string.badge_countdown_today)
                                    else -> stringResource(R.string.badge_countdown_days, diff)
                                }
                                ScheduleRow(
                                    start = exam.startTime, end = exam.dateIso.takeLast(5).replace('-', '/'),
                                    title = exam.title, detail = listOfNotNull(stringResource(R.string.entity_exam),
                                        countdown, exam.location).joinToString("  ·  "),
                                    accent = colors.primary, onClick = { onItemClick(exam) },
                                )
                            }
                            pendingDdls.take(5).forEach { ddl ->
                                CanvasDeadlineRow(ddl, onToggleComplete = { onDeadlineToggle(ddl.id, it) })
                            }
                        }
                    }
                }

                // Date-grouped timeline list
                if (horizonDays.isEmpty()) item(key = "empty") {
                    Text(stringResource(if (filtered) R.string.no_agenda else R.string.agenda_empty),
                        Modifier.padding(16.dp), color = colors.onSurfaceVariant)
                }
                horizonDays.forEach { day ->
                    item(key = "hdr-${day.dateIso}") {
                        HorizontalDivider(Modifier.padding(top = 6.dp), color = colors.outlineVariant)
                        val date = runCatching { LocalDate.parse(day.dateIso) }.getOrNull()
                        val title = date?.format(if (date.year == anchor.year) dateFormatter else yearFormatter) ?: day.dateIso
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(top = 16.dp, bottom = 6.dp, start = 4.dp, end = 4.dp),
                            horizontalArrangement = Arrangement.SpaceBetween,
                        ) {
                            Text(
                                text = if (date == today) stringResource(R.string.timeline_today, title) else title,
                                modifier = Modifier.weight(1f).semantics { heading() },
                                style = MaterialTheme.typography.titleMedium,
                                fontWeight = FontWeight.SemiBold,
                            )
                            day.teachingWeek?.let { wk ->
                                Text(
                                    text = stringResource(R.string.badge_teaching_week, wk.toInt()),
                                    style = MaterialTheme.typography.labelMedium,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                        }
                    }
                    items(day.banners, key = { "ab-${day.dateIso}-${it.kind}-${it.sourceId}" }) { banner ->
                        DayBannerStrip(banner)
                    }
                    items(day.allDayItems, key = { "all-${day.dateIso}-${it.kind}-${it.entityId}-${it.originalDateIso}" }) {
                        AllDayRow(it, onAllDayClick)
                    }
                    agendaEntries(day, today, onItemClick, onDeadlineToggle)
                }
            }
        }
    }
}

private val agendaTypes = listOf(
    "COURSE" to R.string.entity_course, "EXAM" to R.string.entity_exam,
    "ACTIVITY" to R.string.entity_activity, "PERSONAL_EVENT" to R.string.entity_personal,
    "CANVAS_DDL" to R.string.entity_canvas_ddl, "BANNER" to R.string.agenda_banners,
)

internal fun androidx.compose.foundation.lazy.LazyListScope.agendaEntries(
    day: FfiEvaluatedDay,
    today: LocalDate,
    onItemClick: (FfiTimelineItem) -> Unit,
    onDeadlineToggle: (String, Boolean) -> Unit,
) {
    items(day.orderedAgenda(java.time.ZoneId.systemDefault()), key = { entry ->
        when (entry) {
            is AgendaEntry.Deadline -> "ddl-${day.dateIso}-${entry.task.id}"
            is AgendaEntry.Event -> with(entry.item) {
                "item-${day.dateIso}-$kind-$entityId-${slotId ?: ""}-$originalDateIso-$startTime-$isGhost"
            }
        }
    }) { entry ->
        when (entry) {
            is AgendaEntry.Deadline -> CanvasDeadlineRow(entry.task, onToggleComplete = { onDeadlineToggle(entry.task.id, it) })
            is AgendaEntry.Event -> TimelineEventCard(entry.item, today = today, onClick = { onItemClick(entry.item) })
        }
    }
}
