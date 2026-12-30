package com.scheduler.app.ui

import com.scheduler.app.ui.sheets.FormTimes
import com.scheduler.app.ui.sheets.SubmittedTerm
import com.scheduler.app.ffi.FfiSemester
import com.scheduler.app.ui.sheets.effectiveStartDate
import com.scheduler.app.ui.sheets.parseFormDate
import com.scheduler.app.ui.sheets.parseFormTime
import com.scheduler.app.ui.sheets.validSemesterRange
import java.time.LocalDate
import java.time.LocalTime
import org.junit.Assert.*
import org.junit.Test

class ScheduleInputsTest {
    @Test fun timeShortcutsPreserveSecondsAndRejectOutOfBoundsValues() {
        for ((value, expected) in mapOf(
            " 9 " to "09:00", "930" to "09:30", "1030" to "10:30", "14：20" to "14:20",
            "8.05" to "08:05", "0" to "00:00", "23:59:06" to "23:59:06",
            "９30" to "09:30", "１８．４５" to "18:45",
        )) assertEquals(expected, parseFormTime(value)?.toString())
        for (value in listOf("", "24", "24:00", "2360", "-1:00", "9:90", "9:", "12:00:60", "99x", "9:0:0:0", "+1:00", "٣30"))
            assertNull(value, parseFormTime(value))
    }

    @Test fun midnightAndInvalidTimeRangesAreDistinct() {
        assertFalse(FormTimes("0900", "9").valid)
        assertFalse(FormTimes("0", "").valid)
        assertFalse(FormTimes("1:00", "9:00").overnight)
        val night = FormTimes("23:30", "0030")
        assertTrue(night.valid && night.overnight)
        assertEquals(LocalTime.of(0, 30), night.end)
    }

    @Test fun onlyBlankRepeatingDatesCanInheritFromSemester() {
        val term = "2026-09-01"
        assertNull(effectiveStartDate("", false, term))
        assertNull(effectiveStartDate("", true, null))
        assertNull(effectiveStartDate("2026-02-29", true, term))
        assertEquals(LocalDate.parse(term), effectiveStartDate("  ", true, term))
        assertEquals(LocalDate.of(2028, 2, 29), parseFormDate(" 2028-02-29 "))
        assertNull(parseFormDate("0000-01-01"))
        assertFalse(validSemesterRange(term, "2026-08-31"))
        assertFalse(validSemesterRange(term, "2026-09-31"))
        assertTrue(validSemesterRange(term, term))
        assertTrue(validSemesterRange(term, "2027-01-01"))
    }

    @Test fun lateSnapshotsDoNotSelectOtherSemesters() {
        val original = FfiSemester("old", "Autumn", "2026-09-01", "2026-12-31", "MON", 18u)
        val request = SubmittedTerm(original.name, original.startDateIso, original.endDateIso, setOf(original.id))
        val created = original.copy(id = "added")
        assertNull(request.findCreated(listOf(original)))
        assertNull(request.findCreated(listOf(original, created.copy(name = "Other"))))
        assertNull(request.findCreated(listOf(original, created.copy(startDateIso = "2026-09-02"))))
        assertSame(created, request.findCreated(listOf(original, created)))
        assertNull(request.findCreated(listOf(created, created.copy(id = "newer"))))
    }
}
