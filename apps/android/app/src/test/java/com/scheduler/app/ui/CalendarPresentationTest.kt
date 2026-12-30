package com.scheduler.app.ui

import com.scheduler.app.ui.CalendarSample.course
import com.scheduler.app.ui.CalendarSample.date
import com.scheduler.app.ui.CalendarSample.day
import com.scheduler.app.ui.CalendarSample.task
import com.scheduler.app.ui.views.*
import com.scheduler.app.widget.GlanceWidgetSnapshotBuilder
import java.time.ZoneId
import org.junit.Assert.*
import org.junit.Test

class CalendarPresentationTest {
    @Test fun deadlinesInterleaveWithEventsInTheDisplayedDayOnly() {
        val late = course.copy(entityId = "late", startTime = "16:35", startMinutes = 995u)
        val lunch = task.copy(id = "midday", dueAtUtcRfc3339 = "2026-12-31T05:00:00Z")
        val tomorrow = task.copy(id = "tomorrow", dueAtUtcRfc3339 = "2026-12-31T16:45:00Z")
        val allDay = task.copy(id = "all", isAllDay = true)
        val source = day.copy(timelineItems = listOf(late, course), deadlines = listOf(tomorrow, lunch, allDay))
        val result = source.orderedAgenda(ZoneId.of("Asia/Hong_Kong"))
        assertEquals(listOf(AgendaEntry.Deadline(allDay), AgendaEntry.Event(course), AgendaEntry.Deadline(lunch),
            AgendaEntry.Event(late), AgendaEntry.Deadline(tomorrow)), result)
        assertSame(tomorrow, source.deadlines.first())
        assertSame(late, source.timelineItems.first())
    }

    @Test fun agendaMatchesAcrossFieldsWithinThirtyOneDays() {
        val days = listOf(day.copy(dateIso = date.minusDays(1).toString()), day,
            day.copy(dateIso = date.plusDays(30).toString()), day.copy(dateIso = date.plusDays(31).toString()))
        fun search(query: String, vararg excluded: String) = filterAgenda(days, date, excluded.toList(), query)
        assertEquals(2, search("").size)
        assertSame(course, search("  comp　201  tutorial lt  12-31 ").single().timelineItems.single())
        assertTrue(search("LT", "COURSE").isEmpty())
        assertEquals(2, search("开放").sumOf { it.agendaItemCount })
        assertTrue(search("开放", "BANNER").isEmpty())
        assertEquals(2, search("hall").sumOf { it.agendaItemCount })
        assertSame(task, search("lab comp 2026").single().deadlines.single())
        assertTrue(search("Lab", "CANVAS_DDL").isEmpty())
        assertEquals(4, day.agendaItemCount)
    }

    @Test fun summarySkipsEndedAndGhostExamsAndDeduplicatesMidnight() {
        val exam = course.copy(kind = "EXAM", entityId = "exam")
        val overnight = exam.copy(entityId = "night", startMinutes = 1400u, endMinutes = 1440u)
        val next = overnight.copy(dateIso = date.plusDays(1).toString(), startMinutes = 0u, endMinutes = 80u)
        val days = listOf(day.copy(timelineItems = listOf(exam, overnight, overnight.copy(isGhost = true, entityId = "ghost"))),
            day.copy(dateIso = next.dateIso, timelineItems = listOf(next)))
        assertEquals(listOf(exam, overnight), upcomingExams(days, date.atTime(9, 59)))
        assertEquals(listOf(overnight), upcomingExams(days, date.atTime(10, 0)))
        assertEquals(listOf(next), upcomingExams(days, date.plusDays(1).atTime(0, 5)))
        assertTrue(upcomingExams(days, date.plusDays(1).atTime(1, 20)).isEmpty())
    }

    @Test fun timedDeadlinesUseLocalInstantButAllDayDatesStayFixed() {
        val hk = ZoneId.of("Asia/Hong_Kong")
        assertEquals("2027-01-01 01:30", task.dueLabel(hk))
        assertEquals("2026-12-31 09:30", task.dueLabel(ZoneId.of("America/Los_Angeles")))
        assertEquals("2026-12-31", task.copy(isAllDay = true).dueLabel(hk))
        assertEquals("2026-12-31", task.copy(dueAtUtcRfc3339 = "invalid").dueLabel(hk))
        val earlier = task.copy(id = "b", dueAtUtcRfc3339 = "2027-01-01T01:00:00+08:00")
        assertEquals(listOf(earlier, task), pendingDeadlines(listOf(
            day.copy(deadlines = listOf(task, task.copy(id = "c", isCompleted = true), earlier)))))
    }

    @Test fun shortCardsGhostsAndLateItemsDoNotCoverEachOther() {
        val items = listOf(course.copy(endMinutes = 545u), course.copy(startMinutes = 545u),
            course.copy(isGhost = true), course.copy(startMinutes = 1410u, endMinutes = 1439u),
            course.copy(startMinutes = 1439u, endMinutes = 1440u))
        for (minimum in listOf(28f, 40f, 48f)) {
            val cards = layoutTimeline(items, 8, 24, 64f, minimum)
            assertEquals(items.size, cards.size)
            cards.forEachIndexed { i, card ->
                assertTrue(card.height >= minimum && card.top + card.height <= 16 * 64f)
                for (other in cards.take(i)) {
                    if (other.top + other.height > card.top) {
                        assertEquals(card.lanes, other.lanes)
                        assertNotEquals(card.lane, other.lane)
                    }
                }
            }
            assertEquals(3, cards.first().lanes)
            assertEquals(2, cards.last().lanes)
        }
        assertEquals(0u, items[1].laneIndex)
    }

    @Test fun widgetKeepsMidnightSlicesAndIgnoresDuplicateExams() {
        val late = course.copy(startTime = "23:00", endTime = "24:00", startMinutes = 1380u, endMinutes = 1440u)
        val exam = late.copy(kind = "EXAM", entityId = "exam")
        val next = exam.copy(dateIso = date.plusDays(1).toString(), startTime = "00:00", endTime = "01:00",
            startMinutes = 0u, endMinutes = 60u)
        val days = listOf(day.copy(timelineItems = listOf(course, late, exam)), day.copy(dateIso = next.dateIso,
            timelineItems = listOf(next), deadlines = emptyList()))
        val snapshot = GlanceWidgetSnapshotBuilder.build(date.atTime(23, 59, 55), days)
        assertEquals(1, snapshot.primaryClass?.minutesDelta)
        assertTrue(snapshot.primaryClass?.isOngoing == true)
        assertEquals(exam.dateIso, snapshot.upcomingExams.single().dateIso)
        assertEquals(next.dateIso, GlanceWidgetSnapshotBuilder.build(date.plusDays(1).atStartOfDay(), days)
            .upcomingExams.single().dateIso)
        assertEquals(date.plusDays(1), task.dueDate(ZoneId.of("Asia/Hong_Kong")))
        assertEquals(date, task.copy(isAllDay = true).dueDate(ZoneId.of("Asia/Hong_Kong")))
    }

    @Test fun widgetLaunchMustIdentifyOneLiveOccurrence() {
        val moved = course.copy(originalDateIso = date.minusDays(2).toString(), isMovedIn = true)
        val ghost = course.copy(isGhost = true)
        val result = day.copy(timelineItems = listOf(ghost, moved))
        assertSame(moved, result.widgetOccurrence("COURSE", course.entityId, course.slotId))
        assertNull(result.widgetOccurrence("COURSE", course.entityId, "obsolete"))
        assertNull(result.copy(timelineItems = listOf(ghost)).widgetOccurrence("COURSE", course.entityId, course.slotId))
        assertNull(result.copy(timelineItems = listOf(course, moved)).widgetOccurrence("COURSE", course.entityId, course.slotId))
        val activity = moved.copy(kind = "ACTIVITY", slotId = null)
        assertEquals(moved.originalDateIso, day.copy(timelineItems = listOf(activity))
            .widgetOccurrence("ACTIVITY", activity.entityId, null)?.originalDateIso)
    }

    @Test fun simultaneousFullLengthEventsRemainSeparateEvenWithIdenticalNativeLanes() {
        val cards = layoutTimeline(listOf(course, course.copy(startMinutes = 590u, endMinutes = 700u)),
            8, 20, 64f, 28f)
        assertTrue(cards.all { it.lanes == 2 })
        assertEquals(2, cards.map { it.lane }.distinct().size)
    }

    @Test fun selectedDateStaysInViewWithVariableWidthColumns() {
        val lanes = listOf(1, 2, 1, 3, 1, 1, 1)
        for (viewport in listOf(160, 240, 343, 360, 480, 711, 1400)) for (index in lanes.indices) {
            val (widths, offset) = timelineColumns(lanes, index, viewport, 84, 102)
            val before = widths.take(index).sum()
            assertTrue(offset in 0..before)
            assertTrue(offset + viewport >= before + minOf(viewport, widths[index]))
            val edges = widths.runningFold(0, Int::plus)
            assertTrue(offset in edges)
            if (widths[index] <= viewport) assertTrue(offset + viewport in edges)
            assertTrue(widths.indices.all { widths[it] >= lanes[it] * 84 })
        }
    }

    @Test fun phoneFitsTwoNeighboursAroundOverlappingClassesAndWiderScreensFitTheWholeWeek() {
        val lanes = listOf(1, 1, 1, 2, 1, 1, 1)
        val (widths, offset) = timelineColumns(lanes, 3, 343, 84, 102)
        assertEquals(widths.take(2).sum(), offset)
        assertEquals(343, widths.subList(2, 5).sum())
        assertEquals(1024, timelineColumns(lanes, 0, 1024, 84, 102).widths.sum())
        assertEquals(TimelineColumns(listOf(312), 0), timelineColumns(listOf(1), 0, 312, 84, 102))
    }
}
