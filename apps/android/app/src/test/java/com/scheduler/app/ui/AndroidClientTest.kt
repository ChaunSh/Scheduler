package com.scheduler.app.ui

import com.google.zxing.BarcodeFormat
import com.google.zxing.qrcode.QRCodeReader
import com.google.zxing.qrcode.QRCodeWriter
import com.scheduler.app.ffi.FfiDiscoveredPeer
import com.scheduler.app.ui.sheets.cleanCode
import com.scheduler.app.ui.sheets.parseReminders
import com.scheduler.app.ui.sheets.readQrFrame
import java.time.DayOfWeek
import java.time.YearMonth
import java.time.temporal.ChronoUnit
import org.junit.Assert.*
import org.junit.Test

class AndroidClientTest {
    @Test fun pairedDataFailureDoesNotSuggestReconnecting() {
        assertEquals(com.scheduler.app.R.string.sync_apply_error, syncFailureText("apply"))
        assertEquals(com.scheduler.app.R.string.sync_pin_error, syncFailureText("certificate"))
        assertEquals(com.scheduler.app.R.string.sync_revoked, syncFailureText("unauthorized"))
        assertNotEquals(syncFailureText("apply"), syncFailureText("unreachable"))
        assertNotEquals(syncFailureText("service"), syncFailureText("timeout"))
    }

    @Test fun generatedBindingsRoundTripThroughNativeEngine() {
        val library = System.getenv("SCHEDULER_TEST_FFI")
        org.junit.Assume.assumeTrue(!library.isNullOrBlank())
        System.setProperty("uniffi.component.android_ffi.libraryOverride", library)
        val ticket = com.scheduler.app.ffi.parsePairingTicket(
            """{"code":"012345","fp":"${"ab".repeat(32)}","endpoints":["10.1.1.3:5500"]}""")
        assertEquals("012345", ticket.code)
        com.scheduler.app.ffi.AndroidScheduleEngine.openInMemory("test-phone").use { engine ->
            val term = engine.upsertSemester(null, "测试学期", "2026-09-01", "2026-12-01")
            assertEquals(term, engine.listSemesters().single())
            assertEquals(1u, engine.getSyncStatus().pendingOpsCount)
            assertEquals(7, engine.evaluateRange("2026-09-01", "2026-09-07", false).size)
            assertTrue(engine.listAdjustments().isEmpty())
        }
    }

    @Test fun displayShareHasIndependentTicketAndStops() {
        val library = System.getenv("SCHEDULER_TEST_FFI")
        org.junit.Assume.assumeTrue(!library.isNullOrBlank())
        System.setProperty("uniffi.component.android_ffi.libraryOverride", library)
        com.scheduler.app.ffi.AndroidScheduleEngine.openInMemory("test-share").use { phone ->
            assertNull(phone.displayShareStatus().endpoint)
            phone.startDisplayShare("127.0.0.1")
            val share = phone.displayShareStatus()
            assertTrue(share.remainingSecs in 1u..300u)
            assertEquals(64, share.fingerprint?.length)
            val raw = com.scheduler.app.ui.sheets.displayTicket(share)!!
            assertTrue(raw.contains("display"))
            assertFalse(phone.getSyncStatus().isPaired)
            phone.stopDisplayShare()
            assertNull(phone.displayShareStatus().code)
        }
    }

    @Test fun windowCoversMonthGridAndAgendaEvenAtYearBoundaries() {
        for (year in 2024..2031) for (month in 1..12) {
            val ym = YearMonth.of(year, month)
            for (selected in listOf(ym.atDay(1), ym.atEndOfMonth())) {
                val (first, last) = windowFor(selected, ym)
                assertEquals(DayOfWeek.MONDAY, first.dayOfWeek)
                assertTrue(first <= ym.atDay(1))
                assertTrue(last >= selected.plusDays(30))
                assertTrue(ChronoUnit.DAYS.between(first, last) in 41L..66L)
            }
        }
    }

    @Test fun codeRetainsLeadingZeroAndFitsSixDigits() {
        assertEquals("012345", cleanCode(" 01-2345 6"))
        assertEquals("", cleanCode("abc"))
    }

    @Test fun decodesQrWithPaddedRowsAndRotation() {
        val ticket = """{"code":"012345","fp":"${"ab".repeat(32)}","endpoints":["192.168.1.2:4555"]}"""
        val size = 384
        val stride = size + 16
        val bits = QRCodeWriter().encode(ticket, BarcodeFormat.QR_CODE, size, size)
        val frame = ByteArray(stride * (size - 1) + size) { 0xff.toByte() }
        for (x in 0 until size) for (y in 0 until size) {
            if (bits[x, y]) frame[x * stride + (size - 1 - y)] = 0
        }
        assertEquals(ticket, readQrFrame(QRCodeReader(), frame, stride, size, size))
    }

    @Test fun recoveryIgnoresWrongHostOldEndpointAndMismatchedCertificate() {
        val peer = FfiDiscoveredPeer("PC", "local",
            listOf("10.1.1.3", "10.1.1.4", "10.1.1.3"), 5500u, "computer", "0123456789ABCDEF")
        val peers = listOf(peer.copy(serverDeviceId = "other", port = 5501u),
            peer.copy(certFingerprintPrefix = "bad", port = 5502u), peer)
        assertEquals(listOf("10.1.1.3:5500"),
            recoveryAddresses(peers, "computer", "0123456789abcdef", "https://10.1.1.4:5500"))
        assertTrue(recoveryAddresses(peers, null, null, null).isEmpty())
    }

    @Test fun emptyRemindersStayDisabledAndZeroMeansOnTime() {
        assertEquals(emptyList<Int>(), parseReminders(" "))
        assertEquals(listOf(0, 20, 10), parseReminders("0，20 ; 10,20"))
    }

    @Test fun malformedReminderIsNotSilentlyDropped() {
        for (invalid in listOf("1,2x", "-1", ",", "999999999999")) assertNull(parseReminders(invalid))
    }
}
