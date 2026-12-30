package com.scheduler.app.ui

import com.scheduler.app.ffi.FfiAllDayItem
import com.scheduler.app.ffi.FfiBanner
import com.scheduler.app.ffi.FfiCanvasDeadline
import com.scheduler.app.ffi.FfiEvaluatedDay
import com.scheduler.app.ffi.FfiTimelineItem
import java.time.LocalDate

internal object CalendarSample {
    val date = LocalDate.of(2026, 12, 31)
    val course = FfiTimelineItem(
        kind = "COURSE", entityId = "course", slotId = "slot", courseId = "course", courseCode = "COMP 201",
        semesterId = null, teachingWeek = null, title = "Algorithms", subtitle = "Tutorial",
        dateIso = date.toString(), originalDateIso = date.toString(), startTime = "09:00", endTime = "10:00",
        startMinutes = 540u, endMinutes = 600u, location = "LT 3", notes = null, colorHex = null,
        isGhost = false, ghostKind = null, ghostDetail = null, isMovedIn = false, movedFromDateIso = null,
        substitutedFromWeekday = null, isModified = false, laneIndex = 0u, totalLanes = 1u,
    )
    val task = FfiCanvasDeadline(
        "task", "uid", "Lab 1", "COMP 201", "2026-12-31T17:30:00Z", date.toString(),
        false, null, null, false, emptyList(),
    )
    val day = FfiEvaluatedDay(
        date.toString(), null, 60u, true, false, true, true,
        listOf(FfiBanner("HOLIDAY", "学院开放日", "holiday", null, null)),
        listOf(FfiAllDayItem("ACTIVITY", "activity", null, null, "迎新", "Hall", null, null,
            date.toString(), date.toString(), false)),
        listOf(course), listOf(task),
    )
}
