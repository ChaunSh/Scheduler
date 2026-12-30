package com.scheduler.app.widget

import android.content.Context
import android.content.Intent
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.DpSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.glance.GlanceId
import androidx.glance.GlanceModifier
import androidx.glance.GlanceTheme
import androidx.glance.LocalSize
import androidx.glance.action.ActionParameters
import androidx.glance.action.actionParametersOf
import androidx.glance.action.clickable
import androidx.glance.appwidget.GlanceAppWidget
import androidx.glance.appwidget.GlanceAppWidgetReceiver
import androidx.glance.appwidget.SizeMode
import androidx.glance.appwidget.action.ActionCallback
import androidx.glance.appwidget.action.actionRunCallback
import androidx.glance.appwidget.action.actionStartActivity
import androidx.glance.appwidget.cornerRadius
import androidx.glance.appwidget.provideContent
import androidx.glance.appwidget.updateAll
import androidx.glance.background
import androidx.glance.layout.Alignment
import androidx.glance.layout.Box
import androidx.glance.layout.Column
import androidx.glance.layout.Row
import androidx.glance.layout.Spacer
import androidx.glance.layout.fillMaxSize
import androidx.glance.layout.fillMaxWidth
import androidx.glance.layout.height
import androidx.glance.layout.padding
import androidx.glance.layout.width
import androidx.glance.text.FontWeight
import androidx.glance.text.Text
import androidx.glance.text.TextDecoration
import androidx.glance.text.TextStyle
import androidx.glance.color.ColorProvider as DayNightColor
import androidx.glance.unit.ColorProvider
import com.scheduler.app.MainActivity
import com.scheduler.app.R
import com.scheduler.app.data.ScheduleRepositoryHolder
import com.scheduler.app.ffi.FfiBanner
import com.scheduler.app.ffi.FfiCanvasDeadline
import com.scheduler.app.ffi.FfiEvaluatedDay
import com.scheduler.app.ui.views.dueDate
import com.scheduler.app.ui.views.upcomingExams
import com.scheduler.app.ui.views.pendingDeadlines
import com.scheduler.app.notifications.ReminderAlarmScheduler
import com.scheduler.app.util.LocaleHelper
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.temporal.ChronoUnit

private val SMALL_4X2 = DpSize(250.dp, 110.dp)
private val LARGE_4X4 = DpSize(250.dp, 220.dp)

private val KEY_DDL_ID = ActionParameters.Key<String>("ddl_id")
private val KEY_DDL_COMPLETED = ActionParameters.Key<Boolean>("ddl_completed")

data class GlanceClassItem(
    val entityId: String,
    val slotId: String?,
    val kind: String,
    val dateIso: String,
    val title: String,
    val startTime: String,
    val endTime: String,
    val location: String?,
    val isMovedIn: Boolean,
    val isOngoing: Boolean,
    val minutesDelta: Int,
)

data class GlanceExamItem(
    val entityId: String,
    val dateIso: String,
    val title: String,
    val startTime: String,
    val location: String?,
    val daysUntil: Int,
)

data class GlanceWidgetSnapshot(
    val today: LocalDate,
    val teachingWeek: Int?,
    val todayBanners: List<FfiBanner>,
    val primaryClass: GlanceClassItem?,
    val extraClassesToday: List<GlanceClassItem>,
    val upcomingExams: List<GlanceExamItem>,
    val pendingDdls: List<FfiCanvasDeadline>,
)

object GlanceWidgetSnapshotBuilder {
    fun build(now: LocalDateTime, days: List<FfiEvaluatedDay>): GlanceWidgetSnapshot {
        val today = now.toLocalDate()
        val minute = now.hour * 60 + now.minute
        val todayDto = days.firstOrNull { it.dateIso == today.toString() }

        val remainingClasses = mutableListOf<GlanceClassItem>()
        if (todayDto != null) {
            for (item in todayDto.timelineItems) {
                if (item.isGhost) continue
                if (item.kind != "COURSE" && item.kind != "EXAM" && item.kind != "ACTIVITY" && item.kind != "PERSONAL_EVENT") continue
                // Midnight at the end of a slice is 1440, which cannot be parsed as a LocalTime.
                val start = item.startMinutes.toInt()
                val end = item.endMinutes.toInt()
                if (end <= minute) continue
                val isOngoing = start <= minute
                val delta = (if (isOngoing) end else start) - minute
                remainingClasses.add(
                    GlanceClassItem(
                        entityId = item.entityId,
                        slotId = item.slotId,
                        kind = item.kind,
                        dateIso = item.dateIso,
                        title = item.title,
                        startTime = item.startTime,
                        endTime = item.endTime,
                        location = item.location,
                        isMovedIn = item.isMovedIn,
                        isOngoing = isOngoing,
                        minutesDelta = delta,
                    ),
                )
            }
        }
        remainingClasses.sortWith(compareByDescending<GlanceClassItem> { it.isOngoing }.thenBy { it.startTime })

        val visibleDays = days.filter { it.dateIso >= today.toString() }
        val exams = upcomingExams(visibleDays, now).mapNotNull { item ->
            val examDate = runCatching { LocalDate.parse(item.dateIso) }.getOrNull() ?: return@mapNotNull null
            GlanceExamItem(
                entityId = item.entityId,
                dateIso = item.dateIso,
                title = item.title,
                startTime = item.startTime,
                location = item.location,
                daysUntil = ChronoUnit.DAYS.between(today, examDate).toInt(),
            )
        }
        return GlanceWidgetSnapshot(
            today = today,
            teachingWeek = todayDto?.teachingWeek?.toInt(),
            todayBanners = todayDto?.banners ?: emptyList(),
            primaryClass = remainingClasses.firstOrNull(),
            extraClassesToday = if (remainingClasses.size > 1) remainingClasses.drop(1) else emptyList(),
            upcomingExams = exams,
            pendingDdls = pendingDeadlines(visibleDays),
        )
    }
}

object TodayScheduleWidgetUpdater {
    fun requestUpdate(context: Context) {
        val appCtx = context.applicationContext
        CoroutineScope(Dispatchers.IO).launch {
            try {
                TodayScheduleWidget().updateAll(appCtx)
            } catch (_: Exception) {
                // Ignore transient launcher/widget host errors.
            }
        }
    }
}

class TodayScheduleWidget : GlanceAppWidget() {
    override val sizeMode: SizeMode = SizeMode.Responsive(setOf(SMALL_4X2, LARGE_4X4))

    override suspend fun provideGlance(context: Context, id: GlanceId) {
        val localizedCtx = LocaleHelper.wrapContext(context)
        val snapshot = withContext(Dispatchers.IO) {
            try {
                val engine = ScheduleRepositoryHolder.getOrOpen(context.applicationContext)
                val now = LocalDateTime.now()
                val today = now.toLocalDate()
                val days = engine.evaluateRange(today.toString(), today.plusDays(14).toString(), false)
                GlanceWidgetSnapshotBuilder.build(now, days)
            } catch (_: Exception) {
                GlanceWidgetSnapshot(
                    today = LocalDate.now(),
                    teachingWeek = null,
                    todayBanners = emptyList(),
                    primaryClass = null,
                    extraClassesToday = emptyList(),
                    upcomingExams = emptyList(),
                    pendingDdls = emptyList(),
                )
            }
        }

        provideContent {
            GlanceTheme {
                WidgetRootContent(localizedCtx, snapshot)
            }
        }
    }
}

class RefreshScheduleWidgetAction : ActionCallback {
    override suspend fun onAction(
        context: Context,
        glanceId: GlanceId,
        parameters: ActionParameters,
    ) {
        withContext(Dispatchers.IO) {
            try {
                ReminderAlarmScheduler.rescheduleAll(context.applicationContext)
            } catch (_: Exception) {
                // Best effort alarm refresh alongside widget refresh.
            }
        }
        TodayScheduleWidget().updateAll(context)
    }
}

class ToggleWidgetDdlAction : ActionCallback {
    override suspend fun onAction(
        context: Context,
        glanceId: GlanceId,
        parameters: ActionParameters,
    ) {
        val ddlId = parameters[KEY_DDL_ID] ?: return
        val nextDone = parameters[KEY_DDL_COMPLETED] ?: true
        withContext(Dispatchers.IO) {
            try {
                val engine = ScheduleRepositoryHolder.getOrOpen(context.applicationContext)
                engine.setCanvasDeadlineCompleted(ddlId, nextDone)
                ReminderAlarmScheduler.rescheduleAll(context.applicationContext)
            } catch (_: Exception) {
                // Keep UI resilient on transient DB issues.
            }
        }
        TodayScheduleWidget().updateAll(context)
    }
}

class TodayScheduleGlanceReceiver : GlanceAppWidgetReceiver() {
    override val glanceAppWidget: GlanceAppWidget = TodayScheduleWidget()
}

private fun buildOpenMainIntent(
    context: Context,
    uniqueKey: String,
    dateIso: String? = null,
    kind: String? = null,
    entityId: String? = null,
    slotId: String? = null,
): Intent = Intent(context, MainActivity::class.java).apply {
    action = "com.scheduler.app.OPEN_WIDGET_ITEM_$uniqueKey"
    flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP
    if (dateIso != null) putExtra(MainActivity.EXTRA_WIDGET_DATE_ISO, dateIso)
    if (kind != null) putExtra(MainActivity.EXTRA_WIDGET_ENTITY_KIND, kind)
    if (entityId != null) putExtra(MainActivity.EXTRA_WIDGET_ENTITY_ID, entityId)
    if (slotId != null) putExtra(MainActivity.EXTRA_WIDGET_SLOT_ID, slotId)
}

private fun weekdayShort(ctx: Context, dayOfWeekValue: Int): String = when (dayOfWeekValue) {
    1 -> ctx.getString(R.string.weekday_mon)
    2 -> ctx.getString(R.string.weekday_tue)
    3 -> ctx.getString(R.string.weekday_wed)
    4 -> ctx.getString(R.string.weekday_thu)
    5 -> ctx.getString(R.string.weekday_fri)
    6 -> ctx.getString(R.string.weekday_sat)
    else -> ctx.getString(R.string.weekday_sun)
}

private fun weekdayShortFromToken(ctx: Context, token: String?): String = when (token?.uppercase()) {
    "MON" -> ctx.getString(R.string.weekday_mon)
    "TUE" -> ctx.getString(R.string.weekday_tue)
    "WED" -> ctx.getString(R.string.weekday_wed)
    "THU" -> ctx.getString(R.string.weekday_thu)
    "FRI" -> ctx.getString(R.string.weekday_fri)
    "SAT" -> ctx.getString(R.string.weekday_sat)
    "SUN" -> ctx.getString(R.string.weekday_sun)
    else -> token ?: ""
}

private fun formatTimingBadge(ctx: Context, cls: GlanceClassItem): String = when {
    cls.isOngoing -> ctx.getString(R.string.widget_ongoing, cls.endTime.take(5))
    cls.minutesDelta >= 60 -> ctx.getString(R.string.widget_starts_in_hr_min, cls.minutesDelta / 60, cls.minutesDelta % 60)
    else -> ctx.getString(R.string.widget_starts_in_min, cls.minutesDelta)
}

private object WidgetColors {
    val surface = DayNightColor(Color(0xFFFFFFFF), Color(0xFF151A23))
    val title = DayNightColor(Color(0xFF182333), Color(0xFFE8EDF5))
    val secondary = DayNightColor(Color(0xFF536479), Color(0xFFB2BFD1))
    val accent = DayNightColor(Color(0xFF235BB7), Color(0xFFA2C4FF))
    val row = DayNightColor(Color(0xFFF3F5F8), Color(0xFF202734))
    val selected = DayNightColor(Color(0xFFE9F0FF), Color(0xFF243B5D))
    val tag = ColorProvider(Color(0xFF365984))
}

@Composable
private fun WidgetRootContent(ctx: Context, snap: GlanceWidgetSnapshot) {
    val size = LocalSize.current
    val isExpanded = size.height >= 200.dp

    val surfaceBg = WidgetColors.surface
    val textPrimary = WidgetColors.title
    val textSecondary = WidgetColors.secondary
    val accentBlue = WidgetColors.accent
    val cardBg = WidgetColors.row
    val refreshBg = WidgetColors.row

    val dateLabel = "${snap.today.format(DateTimeFormatter.ofPattern("MM/dd"))} · ${weekdayShort(ctx, snap.today.dayOfWeek.value)}"
    val headerIntent = buildOpenMainIntent(ctx, "header_${snap.today}", dateIso = snap.today.toString())

    Column(
        modifier = GlanceModifier
            .fillMaxSize()
            .background(surfaceBg)
            .cornerRadius(20.dp)
            .padding(12.dp),
    ) {
        // Header Row: Date + Weekday + Wk badge + Quick Refresh Button
        Row(
            modifier = GlanceModifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Row(
                modifier = GlanceModifier
                    .defaultWeight()
                    .clickable(actionStartActivity(headerIntent)),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = dateLabel,
                    style = TextStyle(color = textPrimary, fontSize = 13.sp, fontWeight = FontWeight.Bold),
                    maxLines = 1,
                )
                if (snap.teachingWeek != null) {
                    Spacer(modifier = GlanceModifier.width(6.dp))
                    Box(
                        modifier = GlanceModifier
                            .background(WidgetColors.selected)
                            .cornerRadius(6.dp)
                            .padding(horizontal = 6.dp, vertical = 2.dp),
                    ) {
                        Text(
                            text = ctx.getString(R.string.badge_teaching_week, snap.teachingWeek),
                            style = TextStyle(color = accentBlue, fontSize = 10.sp, fontWeight = FontWeight.Medium),
                            maxLines = 1,
                        )
                    }
                }
            }
            Spacer(modifier = GlanceModifier.width(6.dp))
            Box(
                modifier = GlanceModifier
                    .background(refreshBg)
                    .cornerRadius(8.dp)
                    .clickable(actionRunCallback<RefreshScheduleWidgetAction>())
                    .padding(horizontal = 8.dp, vertical = 3.dp),
            ) {
                Text(
                    text = "↻ ${ctx.getString(R.string.widget_refresh)}",
                    style = TextStyle(color = textPrimary, fontSize = 10.sp, fontWeight = FontWeight.Medium),
                    maxLines = 1,
                )
            }
        }

        // L3 Holiday / Substitution Banner (if active today)
        val banner = snap.todayBanners.firstOrNull()
        if (banner != null) {
            Spacer(modifier = GlanceModifier.height(6.dp))
            val isSub = banner.kind == "DAY_SUBSTITUTION"
            val bannerBg = WidgetColors.row
            val bannerFg = WidgetColors.secondary
            val bannerText = if (isSub) {
                ctx.getString(R.string.badge_sub_banner, weekdayShortFromToken(ctx, banner.targetWeekday))
            } else {
                ctx.getString(R.string.badge_holiday_banner, banner.label)
            }
            Box(
                modifier = GlanceModifier
                    .fillMaxWidth()
                    .background(bannerBg)
                    .cornerRadius(7.dp)
                    .padding(horizontal = 8.dp, vertical = 3.dp),
            ) {
                Text(
                    text = bannerText,
                    style = TextStyle(color = bannerFg, fontSize = 10.5.sp, fontWeight = FontWeight.Medium),
                    maxLines = 1,
                )
            }
        }

        Spacer(modifier = GlanceModifier.height(6.dp))

        // Primary Class Card (or nearest exam / empty message)
        val primary = snap.primaryClass
        if (primary != null) {
            WidgetClassCard(ctx, primary, cardBg, textPrimary, textSecondary, accentBlue)
        } else if (snap.upcomingExams.isNotEmpty()) {
            WidgetExamRow(ctx, snap.upcomingExams.first())
        } else {
            Box(
                modifier = GlanceModifier
                    .fillMaxWidth()
                    .background(cardBg)
                    .cornerRadius(10.dp)
                    .clickable(actionStartActivity(headerIntent))
                    .padding(horizontal = 10.dp, vertical = 8.dp),
            ) {
                Text(
                    text = ctx.getString(R.string.widget_no_more_classes),
                    style = TextStyle(color = textSecondary, fontSize = 11.5.sp),
                    maxLines = 1,
                )
            }
        }

        if (isExpanded) {
            // Expanded 4x4: Additional remaining classes today + upcoming exams + up to 4 pending DDLs
            val extras = snap.extraClassesToday.take(2)
            for (extra in extras) {
                Spacer(modifier = GlanceModifier.height(5.dp))
                WidgetClassCard(ctx, extra, cardBg, textPrimary, textSecondary, accentBlue)
            }

            if (primary != null && snap.upcomingExams.isNotEmpty()) {
                Spacer(modifier = GlanceModifier.height(5.dp))
                WidgetExamRow(ctx, snap.upcomingExams.first())
            }

            Spacer(modifier = GlanceModifier.height(8.dp))
            Text(
                text = ctx.getString(R.string.widget_pending_ddls_header),
                style = TextStyle(color = textSecondary, fontSize = 10.sp, fontWeight = FontWeight.Bold),
                maxLines = 1,
            )
            Spacer(modifier = GlanceModifier.height(4.dp))
            if (snap.pendingDdls.isEmpty()) {
                Text(
                    text = ctx.getString(R.string.widget_no_pending_ddls),
                    style = TextStyle(color = textSecondary, fontSize = 11.sp),
                    maxLines = 1,
                )
            } else {
                val maxDdls = (4 - extras.size).coerceAtLeast(2)
                for (ddl in snap.pendingDdls.take(maxDdls)) {
                    WidgetDdlRow(ctx, ddl, snap.today)
                    Spacer(modifier = GlanceModifier.height(4.dp))
                }
            }
        } else {
            // Compact 4x2: show top pending Canvas DDL with interactive check button
            val topDdl = snap.pendingDdls.firstOrNull()
            if (topDdl != null) {
                Spacer(modifier = GlanceModifier.height(6.dp))
                WidgetDdlRow(ctx, topDdl, snap.today)
            }
        }
    }
}

@Composable
private fun WidgetClassCard(
    ctx: Context,
    cls: GlanceClassItem,
    cardBg: ColorProvider,
    textPrimary: ColorProvider,
    textSecondary: ColorProvider,
    accentBlue: ColorProvider,
) {
    val activeBg = if (cls.isOngoing) WidgetColors.selected else cardBg
    val timingFg = if (cls.isOngoing) WidgetColors.accent else textSecondary
    val clickIntent = buildOpenMainIntent(
        context = ctx,
        uniqueKey = "cls_${cls.entityId}_${cls.dateIso}_${cls.startTime}",
        dateIso = cls.dateIso,
        kind = cls.kind,
        entityId = cls.entityId,
        slotId = cls.slotId,
    )

    Column(
        modifier = GlanceModifier
            .fillMaxWidth()
            .background(activeBg)
            .cornerRadius(10.dp)
            .clickable(actionStartActivity(clickIntent))
            .padding(horizontal = 10.dp, vertical = 6.dp),
    ) {
        Row(
            modifier = GlanceModifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = cls.title,
                style = TextStyle(color = textPrimary, fontSize = 12.sp, fontWeight = FontWeight.Bold),
                maxLines = 1,
                modifier = GlanceModifier.defaultWeight(),
            )
            if (cls.isMovedIn) {
                Spacer(modifier = GlanceModifier.width(4.dp))
                Box(
                    modifier = GlanceModifier
                        .background(WidgetColors.tag)
                        .cornerRadius(4.dp)
                        .padding(horizontal = 5.dp, vertical = 1.dp),
                ) {
                    Text(
                        text = ctx.getString(R.string.badge_moved),
                        style = TextStyle(color = ColorProvider(Color.White), fontSize = 9.sp, fontWeight = FontWeight.Bold),
                        maxLines = 1,
                    )
                }
            }
            Spacer(modifier = GlanceModifier.width(6.dp))
            Text(
                text = formatTimingBadge(ctx, cls),
                style = TextStyle(color = timingFg, fontSize = 10.sp, fontWeight = FontWeight.Medium),
                maxLines = 1,
            )
        }
        Spacer(modifier = GlanceModifier.height(1.dp))
        val detail = buildString {
            append("${cls.startTime.take(5)}–${cls.endTime.take(5)}")
            if (!cls.location.isNullOrBlank()) append(" · ${cls.location}")
        }
        Text(
            text = detail,
            style = TextStyle(color = if (cls.isOngoing) accentBlue else textSecondary, fontSize = 10.5.sp),
            maxLines = 1,
        )
    }
}

@Composable
private fun WidgetExamRow(ctx: Context, exam: GlanceExamItem) {
    val clickIntent = buildOpenMainIntent(
        context = ctx,
        uniqueKey = "exam_${exam.entityId}",
        dateIso = exam.dateIso,
        kind = "EXAM",
        entityId = exam.entityId,
    )
    val cd = if (exam.daysUntil == 0) {
        ctx.getString(R.string.badge_countdown_today)
    } else {
        ctx.getString(R.string.badge_countdown_days, exam.daysUntil)
    }
    Row(
        modifier = GlanceModifier
            .fillMaxWidth()
            .background(WidgetColors.row)
            .cornerRadius(9.dp)
            .clickable(actionStartActivity(clickIntent))
            .padding(horizontal = 8.dp, vertical = 5.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(
            modifier = GlanceModifier
                .background(WidgetColors.tag)
                .cornerRadius(4.dp)
                .padding(horizontal = 5.dp, vertical = 1.dp),
        ) {
            Text(
                text = ctx.getString(R.string.badge_exam),
                style = TextStyle(color = ColorProvider(Color.White), fontSize = 9.sp, fontWeight = FontWeight.Bold),
                maxLines = 1,
            )
        }
        Spacer(modifier = GlanceModifier.width(6.dp))
        Text(
            text = exam.title,
            style = TextStyle(color = WidgetColors.title, fontSize = 11.sp, fontWeight = FontWeight.Medium),
            maxLines = 1,
            modifier = GlanceModifier.defaultWeight(),
        )
        Spacer(modifier = GlanceModifier.width(6.dp))
        Text(
            text = "$cd · ${exam.dateIso.drop(5)}",
            style = TextStyle(color = WidgetColors.accent, fontSize = 10.sp, fontWeight = FontWeight.Bold),
            maxLines = 1,
        )
    }
}

@Composable
private fun WidgetDdlRow(ctx: Context, ddl: FfiCanvasDeadline, today: LocalDate) {
    val dueDate = ddl.dueDate(ZoneId.systemDefault()) ?: today
    val delta = ChronoUnit.DAYS.between(today, dueDate).toInt()
    val cd = when {
        delta == 0 -> ctx.getString(R.string.badge_countdown_today)
        delta > 0 -> ctx.getString(R.string.badge_countdown_days, delta)
        else -> ctx.getString(R.string.badge_countdown_past, -delta)
    }
    val clickIntent = buildOpenMainIntent(
        context = ctx,
        uniqueKey = "ddl_${ddl.id}",
        dateIso = ddl.dueLocalDateIso,
        kind = "CANVAS_DDL",
        entityId = ddl.id,
    )
    val toggleParams = actionParametersOf(
        KEY_DDL_ID to ddl.id,
        KEY_DDL_COMPLETED to !ddl.isCompleted,
    )

    Row(
        modifier = GlanceModifier
            .fillMaxWidth()
            .background(WidgetColors.row)
            .cornerRadius(9.dp)
            .padding(horizontal = 8.dp, vertical = 4.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(
            modifier = GlanceModifier
                .background(WidgetColors.tag)
                .cornerRadius(5.dp)
                .clickable(actionRunCallback<ToggleWidgetDdlAction>(toggleParams))
                .padding(horizontal = 6.dp, vertical = 2.dp),
        ) {
            Text(
                text = if (ddl.isCompleted) "✓" else "○",
                style = TextStyle(color = ColorProvider(Color.White), fontSize = 10.sp, fontWeight = FontWeight.Bold),
                maxLines = 1,
            )
        }
        Spacer(modifier = GlanceModifier.width(6.dp))
        Text(
            text = ddl.title,
            style = TextStyle(
                color = if (ddl.isCompleted) WidgetColors.secondary else WidgetColors.title,
                fontSize = 11.sp,
                fontWeight = FontWeight.Medium,
                textDecoration = if (ddl.isCompleted) TextDecoration.LineThrough else TextDecoration.None,
            ),
            maxLines = 1,
            modifier = GlanceModifier
                .defaultWeight()
                .clickable(actionStartActivity(clickIntent)),
        )
        Spacer(modifier = GlanceModifier.width(6.dp))
        Text(
            text = cd,
            style = TextStyle(color = WidgetColors.secondary, fontSize = 10.sp, fontWeight = FontWeight.Medium),
            maxLines = 1,
        )
    }
}
