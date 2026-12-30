package com.scheduler.app.ui

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import com.scheduler.app.R
import com.scheduler.app.data.LanDiscovery
import com.scheduler.app.ffi.FfiAdjustment
import com.scheduler.app.ffi.FfiAllDayItem
import com.scheduler.app.ffi.FfiException
import com.scheduler.app.ffi.FfiSyncOutcome
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.isActive
import kotlinx.coroutines.delay
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import com.scheduler.app.data.ScheduleRepositoryHolder
import com.scheduler.app.ffi.AndroidScheduleEngine
import com.scheduler.app.ffi.FfiCourseSummary
import com.scheduler.app.ffi.FfiDiscoveredPeer
import com.scheduler.app.ffi.FfiEvaluatedDay
import com.scheduler.app.ffi.FfiExamUpsertRequest
import com.scheduler.app.ffi.FfiInstanceOverrideRequest
import com.scheduler.app.ffi.FfiL2UpsertRequest
import com.scheduler.app.ffi.FfiSemester
import com.scheduler.app.ffi.FfiSyncStatus
import com.scheduler.app.ffi.FfiTimelineItem
import com.scheduler.app.notifications.ReminderAlarmScheduler
import com.scheduler.app.util.AppPrefs
import com.scheduler.app.ui.sheets.parseFormDate
import com.scheduler.app.widget.TodayScheduleWidgetUpdater
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.time.DayOfWeek
import java.time.LocalDate
import java.time.YearMonth
import java.time.temporal.TemporalAdjusters

sealed class ActiveSheet {
    data object None : ActiveSheet()
    data object Adjustments : ActiveSheet()
    data class EditPersonal(val initial: FfiL2UpsertRequest, val occurrence: String? = null) : ActiveSheet()
    data class EditActivity(val initial: FfiL2UpsertRequest, val occurrence: String? = null) : ActiveSheet()
    data class EditExam(val initial: FfiExamUpsertRequest) : ActiveSheet()
    data class OverrideClass(val preselectedSlotId: String?, val dateIso: String, val form: FfiInstanceOverrideRequest? = null) : ActiveSheet()
    data object ManageSemesters : ActiveSheet()
    data object SyncPairing : ActiveSheet()
    data object Settings : ActiveSheet()
}

class SchedulerStateController(
    private val context: Context,
    private val scope: CoroutineScope,
) {
    private val engine: AndroidScheduleEngine by lazy { ScheduleRepositoryHolder.getOrOpen(context) }
    private var loadJob: Job? = null
    private var editJob: Job? = null
    private var pendingSync: Job? = null
    private var inForeground = false
    var adjustments by mutableStateOf<List<FfiAdjustment>>(emptyList())
    var autoSync by mutableStateOf(AppPrefs.autoSync(context))
    var syncMessage by mutableStateOf<String?>(null)
    var hasScanned by mutableStateOf(false)
    var saving by mutableStateOf(false)
    var loading by mutableStateOf(true)
    var saveError by mutableStateOf<Int?>(null)
    var loadFailed by mutableStateOf(false)

    var selectedTab by mutableIntStateOf(2) // Default to Month view
    var selectedDate by mutableStateOf(LocalDate.now())
    var visibleMonth by mutableStateOf(YearMonth.now())
    var showGhosts by mutableStateOf(AppPrefs.getShowGhosts(context))
    var activeStartHour by mutableIntStateOf(AppPrefs.getActiveStartHour(context))
    var activeEndHour by mutableIntStateOf(AppPrefs.getActiveEndHour(context))

    var evaluatedDays by mutableStateOf<List<FfiEvaluatedDay>>(emptyList())
    var semesters by mutableStateOf<List<FfiSemester>>(emptyList())
    var courses by mutableStateOf<List<FfiCourseSummary>>(emptyList())
    var syncStatus by mutableStateOf<FfiSyncStatus?>(null)
    var discoveredPeers by mutableStateOf<List<FfiDiscoveredPeer>>(emptyList())
    var isSyncing by mutableStateOf(false)
    var isScanningLan by mutableStateOf(false)

    var activeSheet by mutableStateOf<ActiveSheet>(ActiveSheet.None)
    var snackbarMessage by mutableStateOf<String?>(null)

    fun refreshAll() {
        loadJob?.cancel()
        loading = true
        val window = windowFor(selectedDate, visibleMonth)
        val ghosts = showGhosts
        loadJob = scope.launch {
            try {
                val result = withContext(Dispatchers.IO) {
                    Snapshot(
                        engine.evaluateRange(window.first.toString(), window.second.toString(), ghosts),
                        engine.listSemesters(), engine.listCourses(null), engine.getSyncStatus(),
                        engine.listAdjustments(),
                    )
                }
                evaluatedDays = result.days
                semesters = result.terms
                courses = result.courses
                syncStatus = result.status
                adjustments = result.adjustments
                loadFailed = false
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                loadFailed = true
                snackbarMessage = context.getString(R.string.load_error)
            } finally {
                // A cancelled request can finish after its successor began.
                if (isActive) loading = false
            }
        }
    }

    // A jump across years should not evaluate every intervening day.
    private data class Snapshot(
        val days: List<FfiEvaluatedDay>, val terms: List<FfiSemester>, val courses: List<FfiCourseSummary>,
        val status: FfiSyncStatus, val adjustments: List<FfiAdjustment>,
    )

    fun onBackground() {
        inForeground = false
        pendingSync?.cancel()
    }

    fun onForeground() {
        inForeground = true
        refreshAll()
        scheduleSync()
    }

    fun setSyncPreference(enabled: Boolean) {
        autoSync = enabled
        AppPrefs.setAutoSync(context, enabled)
        scheduleSync()
    }

    private fun scheduleSync() {
        pendingSync?.cancel()
        if (!autoSync) return
        pendingSync = scope.launch {
            delay(900)
            loadJob?.join()
            autoSyncIfReady()
        }
    }

    fun autoSyncIfReady() {
        if (!inForeground || !autoSync || isSyncing || saving || syncStatus?.isPaired != true ||
            syncStatus?.lastError == "unauthorized" || activeSheet !in listOf(ActiveSheet.None, ActiveSheet.SyncPairing)) return
        val network = context.getSystemService(ConnectivityManager::class.java) ?: return
        val caps = network.getNetworkCapabilities(network.activeNetwork) ?: return
        if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) syncNow(silent = true)
    }

    fun selectDate(date: LocalDate) {
        selectedDate = date
        val ym = YearMonth.from(date)
        if (ym != visibleMonth) {
            visibleMonth = ym
            refreshAll()
        } else if (dayFor(date.plusDays(30)) == null) refreshAll()
    }

    fun stepPeriod(direction: Int) {
        when (selectedTab) {
            0 -> selectDate(selectedDate.plusDays(direction.toLong()))
            1 -> selectDate(selectedDate.plusWeeks(direction.toLong()))
            2 -> {
                visibleMonth = visibleMonth.plusMonths(direction.toLong())
                val clampedDay = selectedDate.dayOfMonth.coerceAtMost(visibleMonth.lengthOfMonth())
                selectedDate = visibleMonth.atDay(clampedDay)
                refreshAll()
            }
            else -> selectDate(selectedDate.plusDays((direction * 7).toLong()))
        }
    }

    fun goToday() {
        selectedDate = LocalDate.now()
        visibleMonth = YearMonth.now()
        refreshAll()
    }

    fun toggleShowGhosts(value: Boolean) {
        showGhosts = value
        AppPrefs.setShowGhosts(context, value)
        refreshAll()
    }

    fun updateActiveHours(start: Int, end: Int) {
        AppPrefs.setActiveHours(context, start, end)
        activeStartHour = AppPrefs.getActiveStartHour(context)
        activeEndHour = AppPrefs.getActiveEndHour(context)
    }

    fun openNewPersonal() {
        activeSheet = ActiveSheet.EditPersonal(
            FfiL2UpsertRequest(
                id = null,
                semesterId = null,
                title = "",
                location = null,
                notes = null,
                colorHex = "#475569",
                startDateIso = selectedDate.toString(),
                isAllDay = false,
                startTime = "10:00",
                endTime = "11:00",
                recurrenceKind = "NONE",
                interval = 1u,
                weekdays = listOf(dayOfWeekToken(selectedDate.dayOfWeek)),
                dayOfMonth = selectedDate.dayOfMonth.toUInt(),
                ordinal = 1,
                endKind = "NEVER",
                untilDateIso = null,
                count = 10u,
                skipOnHoliday = false,
                allowCrossSemester = false,
                remindersMinutes = listOf(15),
            ),
        )
    }

    fun openNewActivity() {
        activeSheet = ActiveSheet.EditActivity(
            FfiL2UpsertRequest(
                id = null,
                semesterId = null,
                title = "",
                location = null,
                notes = null,
                colorHex = "#0F766E",
                startDateIso = selectedDate.toString(),
                isAllDay = false,
                startTime = "16:00",
                endTime = "17:30",
                recurrenceKind = "NONE",
                interval = 1u,
                weekdays = listOf(dayOfWeekToken(selectedDate.dayOfWeek)),
                dayOfMonth = selectedDate.dayOfMonth.toUInt(),
                ordinal = 1,
                endKind = "NEVER",
                untilDateIso = null,
                count = 10u,
                skipOnHoliday = false,
                allowCrossSemester = false,
                remindersMinutes = listOf(30),
            ),
        )
    }

    fun openNewExam() {
        activeSheet = ActiveSheet.EditExam(
            FfiExamUpsertRequest(
                id = null,
                courseId = null,
                title = "",
                examKind = "Midterm",
                examDateIso = selectedDate.toString(),
                startTime = "09:00",
                endTime = "11:00",
                location = null,
                seat = null,
                notes = null,
                remindersMinutes = listOf(10080, 1440, 120),
            ),
        )
    }

    fun openEditForTimelineItem(item: FfiTimelineItem) {
        if (item.kind == "COURSE") {
            editJob?.cancel()
            showCourseOverride(item)
        } else openEditor(item.kind, item.entityId, item.originalDateIso)
    }

    private fun showCourseOverride(item: FfiTimelineItem) {
        val form = adjustments.lastOrNull {
            it.instance?.slotId == item.slotId && it.originalDateIso == item.originalDateIso
        }?.instance
        activeSheet = ActiveSheet.OverrideClass(item.slotId, item.originalDateIso, form)
    }

    fun openAllDay(item: FfiAllDayItem) = openEditor(item.kind, item.entityId, item.originalDateIso)

    private fun openEditor(kind: String, id: String, date: String?, widgetDay: LocalDate? = null) {
        editJob?.cancel()
        editJob = scope.launch {
            val before = activeSheet
            try {
                val form = withContext(Dispatchers.IO) {
                    when (kind) {
                        "PERSONAL_EVENT" -> engine.getPersonalEventForm(id)?.let { ActiveSheet.EditPersonal(it, date) }
                        "ACTIVITY" -> engine.getActivityForm(id)?.let { ActiveSheet.EditActivity(it, date) }
                        "EXAM" -> engine.getExamForm(id)?.let { ActiveSheet.EditExam(it) }
                        else -> null
                    }
                }
                if (widgetDay == null) {
                    if (form != null && before == activeSheet) activeSheet = form
                } else {
                    val item = widgetTarget(widgetDay, kind, id, null) ?: return@launch
                    activeSheet = when (form) {
                        is ActiveSheet.EditActivity -> form.copy(occurrence = item.originalDateIso)
                        is ActiveSheet.EditPersonal -> form.copy(occurrence = item.originalDateIso)
                        is ActiveSheet.EditExam -> form
                        else -> return@launch
                    }
                }
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { snackbarMessage = context.getString(R.string.load_error) }
        }
    }

    fun savePersonalEvent(req: FfiL2UpsertRequest, savedMsg: String) = runMutation(savedMsg) {
        engine.upsertPersonalEventForm(req)
    }

    fun saveActivity(req: FfiL2UpsertRequest, savedMsg: String) = runMutation(savedMsg) {
        engine.upsertActivityForm(req)
    }

    fun saveExam(req: FfiExamUpsertRequest, savedMsg: String) = runMutation(savedMsg) {
        engine.upsertExamForm(req)
    }

    fun saveInstanceOverride(req: FfiInstanceOverrideRequest, savedMsg: String) = runMutation(savedMsg) {
        engine.upsertInstanceOverrideForm(req)
    }

    fun saveSemester(id: String?, name: String, startIso: String, endIso: String, savedMsg: String) =
        runMutation(savedMsg, close = false) { engine.upsertSemester(id, name, startIso, endIso) }

    fun skipOccurrence(ownerKind: String, ownerId: String, occurrenceDateIso: String, savedMsg: String) =
        runMutation(savedMsg) {
            engine.skipRecurrenceOccurrence(ownerKind, ownerId, occurrenceDateIso)
        }

    fun deleteEntity(entityKind: String, entityId: String, deletedMsg: String) =
        runMutation(deletedMsg) {
            engine.deleteEntity(entityKind, entityId)
        }

    fun toggleCanvasDeadline(deadlineId: String, completed: Boolean) =
        runMutation(null, close = false) { engine.setCanvasDeadlineCompleted(deadlineId, completed) }

    fun scanLan() {
        if (isScanningLan || isSyncing) return
        isScanningLan = true
        hasScanned = false
        discoveredPeers = emptyList()
        scope.launch {
            try { discoveredPeers = LanDiscovery.find(context) }
            catch (e: CancellationException) { throw e }
            catch (_: Exception) { syncMessage = context.getString(R.string.scan_error) }
            finally { isScanningLan = false; hasScanned = true }
        }
    }

    fun pairWithWindows(endpoint: String, code: String, name: String, pin: String?, candidates: List<String>) =
        networkAction(false) {
            syncStatus = withContext(Dispatchers.IO) {
                val host = if (pin != null && candidates.size > 1) engine.locatePairingHost(candidates, pin) else endpoint
                engine.pairVerified(host, code, name, pin)
            }
            finishSync(withContext(Dispatchers.IO) { engine.syncNow() }, false)
        }

    fun unpairWindows() = networkAction(false) {
        withContext(Dispatchers.IO) { engine.unpairWindows() }
        syncStatus = withContext(Dispatchers.IO) { engine.getSyncStatus() }
        discoveredPeers = emptyList()
        hasScanned = false
    }

    fun syncNow(silent: Boolean = false, address: String? = null) = networkAction(silent) {
        val status = syncStatus ?: return@networkAction
        val result = try {
            withContext(Dispatchers.IO) { engine.syncAt(address) }
        } catch (error: FfiException.Network) {
            if (address != null || error.msg !in setOf("timeout", "unreachable", "certificate")) throw error
            val peers = try { LanDiscovery.find(context) }
            catch (e: CancellationException) { throw e }
            catch (_: Exception) { throw error }
            val candidates = recoveryAddresses(peers,
                status.serverDeviceId, status.certFingerprintPrefix, status.endpoint)
            var recovered: FfiSyncOutcome? = null
            for (candidate in candidates) {
                try {
                    recovered = withContext(Dispatchers.IO) { engine.syncAt(candidate) }
                    break
                } catch (_: FfiException.Network) { continue }
            }
            recovered ?: throw error
        }
        finishSync(result, silent)
    }

    private fun networkAction(silent: Boolean, action: suspend () -> Unit) {
        if (isSyncing || isScanningLan) return
        isSyncing = true
        if (!silent) syncMessage = null
        scope.launch {
            try {
                action()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                val reason = when (e) {
                    is FfiException.Unauthorized -> if (syncStatus?.isPaired == true) R.string.sync_revoked else R.string.sync_bad_code
                    is FfiException.InvalidInput -> R.string.sync_invalid
                    is FfiException.Network -> syncFailureText(e.msg)
                    is FfiException.Validation -> syncFailureText(e.msg)
                    is FfiException.Database, is FfiException.Core -> R.string.sync_apply_error
                    else -> R.string.sync_unreachable
                }
                syncMessage = context.getString(reason)
                if (!silent && activeSheet != ActiveSheet.SyncPairing) snackbarMessage = syncMessage
            } finally {
                isSyncing = false
                refreshAll()
            }
        }
    }

    private suspend fun finishSync(result: FfiSyncOutcome, silent: Boolean) {
        if (result.receivedChanges > 0u) updateSurfaces()
        syncMessage = if (silent) null else context.getString(R.string.sync_finished,
            (result.appliedOps + result.autoMergedOps).toInt(), result.receivedChanges.toInt())
        if (!silent && activeSheet != ActiveSheet.SyncPairing) snackbarMessage = syncMessage
    }

    private suspend fun updateSurfaces() {
        withContext(Dispatchers.IO) {
            runCatching { ReminderAlarmScheduler.rescheduleAll(context) }
            runCatching { TodayScheduleWidgetUpdater.requestUpdate(context) }
        }
    }

    private fun runMutation(successMessage: String?, close: Boolean = true, block: () -> Unit) {
        if (saving) return
        saving = true
        saveError = null
        val source = activeSheet
        scope.launch {
            try {
                withContext(Dispatchers.IO) { block() }
                if (close && activeSheet == source) activeSheet = ActiveSheet.None
                snackbarMessage = successMessage
                refreshAll()
                updateSurfaces()
                scheduleSync()
            } catch (e: CancellationException) { throw e }
            catch (e: Exception) {
                saveError = when (e) {
                    is FfiException.InvalidInput, is FfiException.Validation -> R.string.form_invalid
                    else -> R.string.load_error
                }
            }
            finally { saving = false }
        }
    }

    fun handleDeepLink(dateIso: String?, kind: String?, entityId: String?, slotId: String?) {
        editJob?.cancel()
        val target = dateIso?.let(::parseFormDate)
        if (target != null) {
            selectedDate = target
            visibleMonth = YearMonth.from(target)
        }
        when (kind) {
            "CANVAS_DDL" -> selectedTab = 3
            "COURSE", "EXAM", "ACTIVITY", "PERSONAL_EVENT" -> selectedTab = 0
            else -> if (target != null) selectedTab = 0
        }
        refreshAll()
        if (target == null || activeSheet != ActiveSheet.None) return
        when (kind) {
            "COURSE" -> if (!slotId.isNullOrBlank()) {
                editJob = scope.launch {
                    val item = widgetTarget(target, kind, entityId, slotId) ?: return@launch
                    showCourseOverride(item)
                }
            }
            "EXAM", "ACTIVITY", "PERSONAL_EVENT" -> if (!entityId.isNullOrBlank()) {
                openEditor(kind, entityId, date = null, widgetDay = target)
            }
        }
    }

    // Resolve against the existing refresh. Never assume the tapped date is the original occurrence.
    private suspend fun widgetTarget(day: LocalDate, kind: String, id: String?, slot: String?): FfiTimelineItem? {
        while (true) {
            val current = loadJob ?: break
            current.join()
            if (current === loadJob) break
        }
        if (selectedDate != day || selectedTab != 0 || activeSheet != ActiveSheet.None || loadFailed) return null
        val item = dayFor(day)?.widgetOccurrence(kind, id, slot)
        if (item == null) snackbarMessage = context.getString(R.string.widget_check_day)
        return item
    }

    fun dayFor(date: LocalDate): FfiEvaluatedDay? =
        evaluatedDays.firstOrNull { it.dateIso == date.toString() }

    private fun dayOfWeekToken(dow: DayOfWeek): String = when (dow) {
        DayOfWeek.MONDAY -> "MON"
        DayOfWeek.TUESDAY -> "TUE"
        DayOfWeek.WEDNESDAY -> "WED"
        DayOfWeek.THURSDAY -> "THU"
        DayOfWeek.FRIDAY -> "FRI"
        DayOfWeek.SATURDAY -> "SAT"
        DayOfWeek.SUNDAY -> "SUN"
    }


}
internal fun FfiEvaluatedDay.widgetOccurrence(kind: String, id: String?, slot: String?): FfiTimelineItem? =
    timelineItems.singleOrNull {
        !it.isGhost && it.kind == kind && it.entityId == id && (kind != "COURSE" || slot != null && it.slotId == slot)
    }

internal fun windowFor(selected: LocalDate, month: YearMonth): Pair<LocalDate, LocalDate> {
    val first = month.atDay(1).with(TemporalAdjusters.previousOrSame(DayOfWeek.MONDAY))
    return first to maxOf(first.plusDays(41), selected.plusDays(30))
}

internal fun syncFailureText(reason: String) = when (reason) {
    "unauthorized" -> R.string.sync_revoked
    "different_authority" -> R.string.sync_wrong_pc
    "apply" -> R.string.sync_apply_error
    "service" -> R.string.sync_service_error
    "certificate" -> R.string.sync_pin_error
    "limited" -> R.string.sync_limited
    "timeout" -> R.string.sync_timeout
    else -> R.string.sync_unreachable
}

internal fun recoveryAddresses(
    peers: List<FfiDiscoveredPeer>, serverId: String?, fingerprint: String?, previous: String?,
): List<String> {
    if (serverId.isNullOrBlank() || fingerprint.isNullOrBlank()) return emptyList()
    return peers.filter {
        it.serverDeviceId == serverId && it.certFingerprintPrefix.equals(fingerprint, ignoreCase = true)
    }.flatMap { peer -> peer.addresses.map { "$it:${peer.port}" } }
        .filter { "https://$it" != previous }.distinct().take(3)
}
