package com.scheduler.app

import android.Manifest
import android.app.DatePickerDialog
import androidx.compose.foundation.clickable
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.unit.sp
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.ui.text.style.TextOverflow
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.repeatOnLifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.compose.ui.platform.LocalContext
import androidx.compose.runtime.saveable.rememberSaveable
import com.scheduler.app.ui.sheets.AdjustmentsSheet
import java.time.LocalDate
import java.time.DayOfWeek
import java.time.temporal.TemporalAdjusters
import kotlinx.coroutines.delay
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.retain.retain
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.scheduler.app.notifications.ReminderAlarmScheduler
import com.scheduler.app.ui.ActiveSheet
import com.scheduler.app.ui.SchedulerStateController
import com.scheduler.app.ui.components.ExpressiveExpandableFab
import com.scheduler.app.ui.components.ScheduleIcons
import com.scheduler.app.ui.components.SyncStatusPill
import com.scheduler.app.ui.sheets.ExamEditorBottomSheet
import com.scheduler.app.ui.sheets.InstanceOverrideBottomSheet
import com.scheduler.app.ui.sheets.L2EditorBottomSheet
import com.scheduler.app.ui.sheets.ManageSemestersBottomSheet
import com.scheduler.app.ui.sheets.SettingsBottomSheet
import com.scheduler.app.ui.sheets.SyncPairingBottomSheet
import com.scheduler.app.ui.theme.SchedulerTheme
import com.scheduler.app.ui.views.eventCount
import com.scheduler.app.ui.views.pendingCount
import com.scheduler.app.ui.views.AgendaTimelineView
import com.scheduler.app.ui.views.DayWeekTimelineView
import com.scheduler.app.ui.views.MonthExpressiveView
import com.scheduler.app.util.AppPrefs
import com.scheduler.app.util.LocaleHelper
import com.scheduler.app.widget.TodayScheduleWidgetUpdater
import java.time.format.DateTimeFormatter

data class WidgetDeepLink(
    val dateIso: String?,
    val kind: String?,
    val entityId: String?,
    val slotId: String?,
    val seq: Long,
)

class MainActivity : ComponentActivity() {
    companion object {
        const val EXTRA_WIDGET_DATE_ISO = "com.scheduler.app.EXTRA_WIDGET_DATE_ISO"
        const val EXTRA_WIDGET_ENTITY_KIND = "com.scheduler.app.EXTRA_WIDGET_ENTITY_KIND"
        const val EXTRA_WIDGET_ENTITY_ID = "com.scheduler.app.EXTRA_WIDGET_ENTITY_ID"
        const val EXTRA_WIDGET_SLOT_ID = "com.scheduler.app.EXTRA_WIDGET_SLOT_ID"
    }

    private var deepLinkSeq = 0L
    private var pendingDeepLink by mutableStateOf<WidgetDeepLink?>(null)

    private val notifPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission(),
    ) { /* Permissions are checked dynamically before posting notifications. */ }

    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(LocaleHelper.wrapContext(newBase))
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        ReminderAlarmScheduler.ensureChannel(this)
        ReminderAlarmScheduler.enqueuePeriodicRefresh(this)
        if (savedInstanceState == null) ReminderAlarmScheduler.refreshInBackground(this)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val granted = ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
            if (!granted) notifPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
        if (savedInstanceState == null) captureDeepLink(intent)

        setContent {
            SchedulerTheme {
                SchedulerAppRoot(
                    context = this,
                    pendingDeepLink = pendingDeepLink,
                    onDeepLinkConsumed = { pendingDeepLink = null },
                    onChangeLanguage = { mode ->
                        AppPrefs.setLanguageMode(this, mode)
                        TodayScheduleWidgetUpdater.requestUpdate(this)
                        recreate()
                    },
                )
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        captureDeepLink(intent)
    }

    private fun captureDeepLink(intent: Intent?) {
        if (intent == null) return
        val dateIso = intent.getStringExtra(EXTRA_WIDGET_DATE_ISO)
        val kind = intent.getStringExtra(EXTRA_WIDGET_ENTITY_KIND)
        val entityId = intent.getStringExtra(EXTRA_WIDGET_ENTITY_ID)
        val slotId = intent.getStringExtra(EXTRA_WIDGET_SLOT_ID)
        if (dateIso != null || kind != null || entityId != null || slotId != null) {
            deepLinkSeq += 1L
            pendingDeepLink = WidgetDeepLink(dateIso, kind, entityId, slotId, deepLinkSeq)
        }
    }
}

@Composable
private fun SchedulerAppRoot(
    context: Context,
    pendingDeepLink: WidgetDeepLink?,
    onDeepLinkConsumed: () -> Unit,
    onChangeLanguage: (String) -> Unit,
) {
    val scope = rememberCoroutineScope()
    // Retain only the editor seed across recreation, never an Activity, connection, or pairing ticket.
    val editor = retain { mutableStateOf<ActiveSheet>(ActiveSheet.None) }
    val controller = remember {
        SchedulerStateController(context, scope).also { it.activeSheet = editor.value }
    }
    val currentSheet = controller.activeSheet
    SideEffect {
        editor.value = when (currentSheet) {
            is ActiveSheet.EditPersonal, is ActiveSheet.EditActivity, is ActiveSheet.EditExam,
            is ActiveSheet.OverrideClass, ActiveSheet.ManageSemesters -> currentSheet
            else -> ActiveSheet.None
        }
    }
    val snackbarHostState = remember { SnackbarHostState() }

    val lifecycle = LocalLifecycleOwner.current.lifecycle
    var selectedIso by rememberSaveable { mutableStateOf(controller.selectedDate.toString()) }
    var lastTab by rememberSaveable { mutableIntStateOf(controller.selectedTab) }
    LaunchedEffect(lifecycle) {
        if (pendingDeepLink == null) {
            controller.selectedTab = lastTab
            controller.selectDate(LocalDate.parse(selectedIso))
        }
        lifecycle.repeatOnLifecycle(Lifecycle.State.RESUMED) {
            controller.onForeground()
            try {
                while (true) {
                    delay(60_000)
                    controller.autoSyncIfReady()
                }
            } finally { controller.onBackground() }
        }
    }
    LaunchedEffect(controller.selectedDate, controller.selectedTab) {
        selectedIso = controller.selectedDate.toString()
        lastTab = controller.selectedTab
    }
    LaunchedEffect(pendingDeepLink?.seq) {
        val link = pendingDeepLink ?: return@LaunchedEffect
        controller.handleDeepLink(link.dateIso, link.kind, link.entityId, link.slotId)
        onDeepLinkConsumed()
    }
    LaunchedEffect(controller.snackbarMessage) {
        val msg = controller.snackbarMessage
        if (!msg.isNullOrBlank()) {
            snackbarHostState.showSnackbar(msg)
            controller.snackbarMessage = null
        }
    }

    val savedMsg = stringResource(R.string.form_saved)
    val deletedMsg = stringResource(R.string.form_deleted)

    CalendarSurface(controller, snackbarHostState)

    controller.saveError?.let { message ->
        AlertDialog(onDismissRequest = { controller.saveError = null },
            title = { Text(stringResource(R.string.form_error_title)) },
            text = { Text(stringResource(message)) },
            confirmButton = { TextButton(onClick = { controller.saveError = null }) {
                Text(stringResource(R.string.form_ack))
            } })
    }

    // Modal Bottom Sheets
    when (val sheet = controller.activeSheet) {
        ActiveSheet.None -> Unit
        is ActiveSheet.EditPersonal -> L2EditorBottomSheet(
            isActivity = false,
            initial = sheet.initial,
            occurrence = sheet.occurrence,
            semesters = controller.semesters,
            onDismiss = { controller.activeSheet = ActiveSheet.None },
            onSaveSemester = { id, name, s, e -> controller.saveSemester(id, name, s, e, savedMsg) },
            onSave = { controller.savePersonalEvent(it, savedMsg) },
            onDelete = { id -> controller.deleteEntity("PERSONAL_EVENT", id, deletedMsg) },
            onSkipOccurrence = { id, date -> controller.skipOccurrence("PERSONAL_EVENT", id, date, savedMsg) },
        )
        is ActiveSheet.EditActivity -> L2EditorBottomSheet(
            isActivity = true,
            initial = sheet.initial,
            occurrence = sheet.occurrence,
            semesters = controller.semesters,
            onDismiss = { controller.activeSheet = ActiveSheet.None },
            onSaveSemester = { id, name, s, e -> controller.saveSemester(id, name, s, e, savedMsg) },
            onSave = { controller.saveActivity(it, savedMsg) },
            onDelete = { id -> controller.deleteEntity("ACTIVITY", id, deletedMsg) },
            onSkipOccurrence = { id, date -> controller.skipOccurrence("ACTIVITY", id, date, savedMsg) },
        )
        is ActiveSheet.EditExam -> ExamEditorBottomSheet(
            initial = sheet.initial,
            courses = controller.courses,
            onDismiss = { controller.activeSheet = ActiveSheet.None },
            onSave = { controller.saveExam(it, savedMsg) },
            onDelete = { id -> controller.deleteEntity("EXAM", id, deletedMsg) },
        )
        is ActiveSheet.OverrideClass -> InstanceOverrideBottomSheet(
            courses = controller.courses,
            preselectedSlotId = sheet.preselectedSlotId,
            existing = sheet.form,
            defaultDateIso = sheet.dateIso,
            onDismiss = { controller.activeSheet = ActiveSheet.None },
            onSave = { controller.saveInstanceOverride(it, savedMsg) },
        )
        ActiveSheet.ManageSemesters -> ManageSemestersBottomSheet(
            semesters = controller.semesters,
            onDismiss = { controller.activeSheet = ActiveSheet.None },
            onSaveSemester = { id, name, s, e -> controller.saveSemester(id, name, s, e, savedMsg) },
        )
        ActiveSheet.SyncPairing -> SyncPairingBottomSheet(controller) { controller.activeSheet = ActiveSheet.None }
        ActiveSheet.Adjustments -> AdjustmentsSheet(controller)
        ActiveSheet.Settings -> SettingsBottomSheet(
            showGhosts = controller.showGhosts,
            startHour = controller.activeStartHour,
            endHour = controller.activeEndHour,
            onHoursChanged = controller::updateActiveHours,
            onSync = { controller.activeSheet = ActiveSheet.SyncPairing },
            onDismiss = { controller.activeSheet = ActiveSheet.None },
            onToggleShowGhosts = { controller.toggleShowGhosts(it) },
            onChangeLanguage = onChangeLanguage,
            onManageSemesters = { controller.activeSheet = ActiveSheet.ManageSemesters },
        )

    }
}

@Composable
internal fun CalendarSurface(controller: SchedulerStateController, snackbarHostState: SnackbarHostState) {
    val tabState = rememberSaveableStateHolder()
    var monthExpanded by rememberSaveable { mutableStateOf(true) }
    val daysMap = remember(controller.evaluatedDays) {
        controller.evaluatedDays.associateBy { it.dateIso }
    }

    val tabs = listOf(
        Triple(0, stringResource(R.string.view_day), ScheduleIcons.Day),
        Triple(1, stringResource(R.string.view_week), ScheduleIcons.Week),
        Triple(2, stringResource(R.string.view_month), ScheduleIcons.Month),
        Triple(3, stringResource(R.string.view_agenda), ScheduleIcons.Agenda),
    )

    BoxWithConstraints(Modifier.fillMaxSize()) {
        val rail = maxWidth >= 600.dp
        val shortWindow = maxHeight < 480.dp
        val typing = controller.selectedTab == 3 && WindowInsets.ime.getBottom(LocalDensity.current) > 0
        var adding by remember(controller.selectedTab, typing, controller.activeSheet) { mutableStateOf(false) }
        val colors = MaterialTheme.colorScheme
        val createButton: @Composable () -> Unit = {
            ExpressiveExpandableFab(
                expanded = adding,
                onExpandedChange = { adding = it },
                onNewPersonal = controller::openNewPersonal,
                onNewActivity = controller::openNewActivity,
                onNewExam = controller::openNewExam,
                onNewClassOverride = {
                    controller.activeSheet = ActiveSheet.OverrideClass(null, controller.selectedDate.toString())
                },
            )
        }
        Row(Modifier.fillMaxSize()) {
            if (rail) NavigationRail(
                containerColor = colors.surfaceContainer,
                modifier = Modifier.fillMaxHeight().testTag("calendar-rail"),
            ) {
                // Keep the rail bounded by the window. Only its contents scroll in short windows.
                Column(
                    modifier = Modifier.fillMaxHeight().verticalScroll(androidx.compose.foundation.rememberScrollState()),
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.SpaceEvenly,
                ) {
                    if (!typing) createButton()
                    tabs.forEach { (idx, label, icon) ->
                        NavigationRailItem(
                            selected = controller.selectedTab == idx,
                            onClick = { controller.selectedTab = idx },
                            icon = { Icon(icon, contentDescription = null) },
                            label = { Text(label, maxLines = 1) },
                        )
                    }
                }
            }
            Scaffold(
                modifier = Modifier.weight(1f).imePadding(),
                containerColor = MaterialTheme.colorScheme.surface,
                snackbarHost = { SnackbarHost(snackbarHostState) },
                bottomBar = {
                    if (!rail && !typing) Column {
                        HorizontalDivider(color = colors.outlineVariant)
                        NavigationBar(containerColor = colors.surface, tonalElevation = 0.dp) {
                            tabs.forEach { (idx, label, icon) ->
                                val active = controller.selectedTab == idx
                                NavigationBarItem(
                                    selected = active,
                                    onClick = { controller.selectedTab = idx },
                                    colors = NavigationBarItemDefaults.colors(
                                        indicatorColor = Color.Transparent,
                                        selectedIconColor = colors.primary, selectedTextColor = colors.primary,
                                        unselectedIconColor = colors.onSurfaceVariant,
                                        unselectedTextColor = colors.onSurfaceVariant,
                                    ),
                                    icon = { Icon(icon, contentDescription = null, modifier = Modifier.size(22.dp)) },
                                    label = {
                                        Text(label, maxLines = 1, fontWeight = if (active) FontWeight.Bold else FontWeight.Medium)
                                    },
                                )
                            }
                            Box(Modifier.padding(start = 4.dp, end = 12.dp)) { createButton() }
                        }
                    }
                },
            ) { innerPadding ->
                Column(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(innerPadding),
                ) {
                    if (!typing) CalendarHeader(controller, shortWindow)
                    Box(Modifier.fillMaxWidth().height(4.dp)) {
                        if (controller.loading || controller.saving) LinearProgressIndicator(Modifier.fillMaxWidth())
                    }
                    if (controller.loadFailed && !controller.loading) {
                        Row(Modifier.fillMaxWidth().padding(horizontal = 16.dp), verticalAlignment = Alignment.CenterVertically) {
                            Text(stringResource(R.string.load_error), Modifier.weight(1f), color = MaterialTheme.colorScheme.error)
                            TextButton(onClick = controller::refreshAll) { Text(stringResource(R.string.load_retry)) }
                        }
                    }

                    // Active view body
                    Box(
                        modifier = Modifier
                            .fillMaxWidth()
                            .weight(1f),
                    ) {
                        tabState.SaveableStateProvider(controller.selectedTab) {
                            when (controller.selectedTab) {
                                0, 1 -> DayWeekTimelineView(
                                    isWeekMode = controller.selectedTab == 1,
                                    anchorDate = controller.selectedDate,
                                    onOpenDate = { controller.selectDate(it); controller.selectedTab = 0 },
                                    activeStartHour = controller.activeStartHour,
                                    activeEndHour = controller.activeEndHour,
                                    daysMap = daysMap,
                                    onItemClick = controller::openEditForTimelineItem,
                                    onAllDayClick = controller::openAllDay,
                                    onDeadlineToggle = { id, done -> controller.toggleCanvasDeadline(id, done) },
                                )
                                2 -> MonthExpressiveView(
                                    visibleMonth = controller.visibleMonth,
                                    selectedDate = controller.selectedDate,
                                    expanded = monthExpanded,
                                    daysMap = daysMap,
                                    onSelectDate = { controller.selectDate(it) },
                                    onToggleExpanded = { monthExpanded = it },
                                    onItemClick = controller::openEditForTimelineItem,
                                    onAllDayClick = controller::openAllDay,
                                    onDeadlineToggle = { id, done -> controller.toggleCanvasDeadline(id, done) },
                                )
                                else -> AgendaTimelineView(
                                    days = controller.evaluatedDays,
                                    anchor = controller.selectedDate,
                                    onItemClick = controller::openEditForTimelineItem,
                                    onAllDayClick = controller::openAllDay,
                                    onDeadlineToggle = { id, done -> controller.toggleCanvasDeadline(id, done) },
                                )
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun CalendarHeader(controller: SchedulerStateController, shortWindow: Boolean) {
    val context = LocalContext.current
    val type = MaterialTheme.typography
    val date = controller.selectedDate
    val locale = androidx.compose.ui.platform.LocalConfiguration.current.locales[0]
    val monday = date.with(TemporalAdjusters.previousOrSame(DayOfWeek.MONDAY))
    val summary = when (controller.selectedTab) {
        3 -> stringResource(R.string.agenda_range)
        1 -> {
            val week = (0L..6L).mapNotNull { controller.dayFor(monday.plusDays(it)) }
            if (week.size == 7) stringResource(R.string.home_count, week.sumOf { it.eventCount },
                week.sumOf { it.pendingCount }) else null
        }
        else -> controller.dayFor(date)?.let { stringResource(R.string.home_count, it.eventCount, it.pendingCount) }
    }

    BoxWithConstraints(Modifier.fillMaxWidth().padding(start = 12.dp, end = 8.dp, top = 4.dp)) {
        val largeType = LocalDensity.current.fontScale > 1.25f
        val singleRow = maxWidth >= 760.dp || (shortWindow && maxWidth >= 480.dp)
        val compact = maxWidth < 360.dp || (singleRow && maxWidth < 700.dp) || largeType
        val showSummary = summary != null && !largeType && maxWidth >= 330.dp
        val compactSync = compact || (controller.selectedTab != 2 && maxWidth < 420.dp)
        val short = DateTimeFormatter.ofPattern(if (compact) "M/d" else stringResource(R.string.date_short), locale)
        val label = when (controller.selectedTab) {
            1 -> "${monday.format(short)} – ${monday.plusDays(6).format(short)}"
            2 -> date.format(DateTimeFormatter.ofPattern(stringResource(R.string.month_format), locale))
            3 -> "${date.format(short)} – ${date.plusDays(30).format(short)}"
            else -> date.format(DateTimeFormatter.ofPattern(stringResource(R.string.day_format), locale))
        }
        val colors = MaterialTheme.colorScheme
        val navigation: @Composable RowScope.() -> Unit = {
            IconButton(onClick = { controller.stepPeriod(-1) }) {
                Icon(ScheduleIcons.ChevronLeft, stringResource(R.string.period_prev), Modifier.size(20.dp))
            }
            TextButton(onClick = controller::goToday, contentPadding = PaddingValues(horizontal = 8.dp)) {
                Text(stringResource(R.string.action_today), maxLines = 1, style = type.labelLarge)
            }
            IconButton(onClick = { controller.stepPeriod(1) }) {
                Icon(ScheduleIcons.ChevronRight, stringResource(R.string.period_next), Modifier.size(20.dp))
            }
        }
        Column {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Row(
                    Modifier.weight(1f).heightIn(min = 48.dp)
                        .clickable(role = Role.Button, onClickLabel = stringResource(R.string.pick_date)) {
                            DatePickerDialog(context, { _, y, m, d -> controller.selectDate(LocalDate.of(y, m + 1, d)) },
                                date.year, date.monthValue - 1, date.dayOfMonth).show()
                        }.padding(horizontal = 4.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    Text(
                        label, Modifier.weight(1f, fill = false),
                        style = if (compact) type.titleMedium else type.titleLarge,
                        fontWeight = FontWeight.SemiBold, letterSpacing = 0.sp,
                        maxLines = 2, overflow = TextOverflow.Ellipsis,
                    )
                    if (!largeType) Icon(ScheduleIcons.ChevronRight, null,
                        Modifier.size(16.dp).rotate(90f), tint = colors.onSurfaceVariant)
                }
                if (singleRow) navigation()
                SyncStatusPill(controller.syncStatus, controller.isSyncing,
                    onPillClick = { controller.activeSheet = ActiveSheet.SyncPairing },
                    modifier = Modifier.widthIn(max = 128.dp),
                    compact = compactSync)
                if (singleRow) IconButton(onClick = { controller.activeSheet = ActiveSheet.Adjustments }) {
                    Icon(ScheduleIcons.Adjustments, stringResource(R.string.changes_title), tint = colors.onSurfaceVariant)
                }
                IconButton(onClick = { controller.activeSheet = ActiveSheet.Settings }) {
                    Icon(ScheduleIcons.Settings, stringResource(R.string.settings_title),
                        Modifier.size(22.dp), tint = colors.onSurfaceVariant)
                }
            }
            if (!singleRow) Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Row(Modifier.weight(1f), verticalAlignment = Alignment.CenterVertically) {
                    if (summary != null && showSummary) {
                        Text(summary, Modifier.weight(1f, fill = false).padding(start = 4.dp), style = type.labelMedium,
                            color = colors.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                    if (showSummary) {
                        IconButton(onClick = { controller.activeSheet = ActiveSheet.Adjustments }) {
                            Icon(ScheduleIcons.Adjustments, stringResource(R.string.changes_title),
                                Modifier.size(19.dp), tint = colors.onSurfaceVariant)
                        }
                    } else {
                        TextButton(
                            onClick = { controller.activeSheet = ActiveSheet.Adjustments },
                            contentPadding = PaddingValues(horizontal = 4.dp),
                        ) {
                            Icon(ScheduleIcons.Adjustments, stringResource(R.string.changes_title),
                                Modifier.size(18.dp), tint = colors.onSurfaceVariant)
                            Text(stringResource(R.string.changes_short), Modifier.padding(start = 6.dp),
                                color = colors.onSurfaceVariant, style = type.labelMedium, maxLines = 1,
                                overflow = TextOverflow.Ellipsis)
                        }
                    }
                }
                navigation()
            }
        }
    }
}
