package com.scheduler.app.ui.views

import com.scheduler.app.ffi.FfiCanvasDeadline
import com.scheduler.app.ffi.FfiEvaluatedDay
import com.scheduler.app.ffi.FfiTimelineItem
import java.time.DateTimeException
import java.time.Instant
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter

/** Searches the current occurrence window. No native query or mutation is needed. */
internal fun filterAgenda(
    days: List<FfiEvaluatedDay>,
    anchor: LocalDate,
    excluded: Collection<String>,
    query: String,
): List<FfiEvaluatedDay> {
    val dates = anchor.toString()..anchor.plusDays(30).toString()
    val terms = query.split(Regex("[\\s\\p{Z}]+")).filter { it.isNotEmpty() }
    return days.mapNotNull { day ->
        if (day.dateIso !in dates) return@mapNotNull null
        fun matches(title: String, location: String? = null, code: String? = null, subtitle: String? = null) =
            terms.all { term ->
                day.dateIso.contains(term) || title.contains(term, true) ||
                    location?.contains(term, true) == true || code?.contains(term, true) == true ||
                    subtitle?.contains(term, true) == true
            }

        day.copy(
            banners = if ("BANNER" in excluded) emptyList() else day.banners.filter { matches(it.label) },
            allDayItems = day.allDayItems.filter { it.kind !in excluded && matches(it.title, it.location) },
            timelineItems = day.timelineItems.filter {
                it.kind !in excluded && matches(it.title, it.location, it.courseCode, it.subtitle)
            },
            deadlines = if ("CANVAS_DDL" in excluded) emptyList() else day.deadlines.filter {
                matches(it.title, code = it.courseTag)
            },
        ).takeIf { it.agendaItemCount > 0 }
    }
}

internal val FfiEvaluatedDay.eventCount: Int
    get() = timelineItems.count { !it.isGhost } + allDayItems.size

internal val FfiEvaluatedDay.pendingCount: Int
    get() = deadlines.count { !it.isCompleted }

internal val FfiEvaluatedDay.agendaItemCount: Int
    get() = timelineItems.size + allDayItems.size + deadlines.size + banners.size

internal fun upcomingExams(days: List<FfiEvaluatedDay>, now: LocalDateTime): List<FfiTimelineItem> {
    val today = now.toLocalDate().toString()
    val minutes = (now.hour * 60 + now.minute).toUInt()
    return days.asSequence().flatMap { it.timelineItems }.filter {
        it.kind == "EXAM" && !it.isGhost &&
            (it.dateIso > today || it.dateIso == today && it.endMinutes > minutes)
    }.sortedWith(compareBy({ it.dateIso }, { it.startMinutes }))
        .distinctBy { it.entityId to it.originalDateIso }.toList()
}

private fun FfiCanvasDeadline.dueInstant(): Instant? = try {
    OffsetDateTime.parse(dueAtUtcRfc3339).toInstant()
} catch (_: DateTimeException) {
    null
}

internal sealed interface AgendaEntry {
    data class Event(val item: FfiTimelineItem) : AgendaEntry
    data class Deadline(val task: FfiCanvasDeadline) : AgendaEntry
}

/** Only interleave entries within their display day. Earlier and later due dates stay explicit. */
internal fun FfiEvaluatedDay.orderedAgenda(zone: ZoneId): List<AgendaEntry> {
    val rows = ArrayList<Pair<Int, AgendaEntry>>(timelineItems.size + deadlines.size)
    timelineItems.forEach { rows.add(it.startMinutes.toInt() to AgendaEntry.Event(it)) }
    deadlines.forEach { task ->
        val local = task.dueInstant()?.atZone(zone)
        val key = when {
            task.isAllDay -> -2
            local == null -> Int.MAX_VALUE
            local.toLocalDate().toString() < dateIso -> -1
            local.toLocalDate().toString() > dateIso -> 1440
            else -> local.hour * 60 + local.minute
        }
        rows.add(key to AgendaEntry.Deadline(task))
    }
    return rows.sortedBy { it.first }.map { it.second }
}

internal fun pendingDeadlines(days: List<FfiEvaluatedDay>): List<FfiCanvasDeadline> =
    days.flatMap { it.deadlines }.filterNot { it.isCompleted }
        .map { it to (it.dueInstant() ?: Instant.MAX) }
        .sortedBy { it.second }.map { it.first }

internal fun FfiCanvasDeadline.dueDate(zone: ZoneId): LocalDate? {
    if (!isAllDay) dueInstant()?.let { return it.atZone(zone).toLocalDate() }
    return try {
        LocalDate.parse(dueLocalDateIso)
    } catch (_: DateTimeException) {
        null
    }
}

private val dateTime = DateTimeFormatter.ofPattern("uuuu-MM-dd HH:mm", java.util.Locale.ROOT)

// The day a task is displayed can differ from its deadline. Only timed tasks represent instants.
internal fun FfiCanvasDeadline.dueLabel(zone: ZoneId): String {
    if (isAllDay) return dueLocalDateIso
    return dueInstant()?.atZone(zone)?.format(dateTime) ?: dueLocalDateIso
}
