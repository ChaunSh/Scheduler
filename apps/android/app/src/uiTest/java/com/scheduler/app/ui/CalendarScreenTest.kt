package com.scheduler.app.ui

import android.graphics.Bitmap
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.Density
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asAndroidBitmap
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.v2.createComposeRule
import com.scheduler.app.ui.CalendarSample.course
import com.scheduler.app.ui.CalendarSample.date
import com.scheduler.app.ui.CalendarSample.day
import com.scheduler.app.ui.views.*
import com.scheduler.app.ui.theme.SchedulerTheme
import com.scheduler.app.CalendarSurface
import com.scheduler.app.ui.sheets.ExamEditorBottomSheet
import com.scheduler.app.ui.sheets.SettingsBottomSheet
import com.scheduler.app.ui.sheets.InstanceOverrideBottomSheet
import com.scheduler.app.ffi.FfiCourseSummary
import com.scheduler.app.ffi.FfiCourseSlotSummary
import com.scheduler.app.ffi.FfiInstanceOverrideRequest
import com.scheduler.app.ui.sheets.L2EditorBottomSheet
import com.scheduler.app.ffi.FfiL2UpsertRequest
import com.scheduler.app.ui.sheets.ManageSemestersBottomSheet
import com.scheduler.app.ffi.FfiSemester
import com.scheduler.app.ffi.FfiExamUpsertRequest
import java.io.File
import java.time.YearMonth
import org.junit.*
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], qualifiers = "zh-rCN-w390dp-h800dp-port-xhdpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class CalendarScreenTest {
    @get:Rule val ui = createComposeRule()

    private val sample = day.copy(timelineItems = listOf(course, course.copy(entityId = "test", kind = "EXAM",
        title = "离散数学 · 期末考试", startMinutes = 590u, endMinutes = 700u,
        startTime = "09:50", endTime = "11:40", location = "E2-101")))

    private fun campusMonth() = (-30L..30).map { offset ->
        val current = date.plusDays(offset)
        val iso = current.toString()
        if (offset == 0L) return@map sample.copy(
            timelineItems = listOf(course.copy(title = "算法设计"), sample.timelineItems.last()),
        )
        val classes = buildList {
            if (current.dayOfWeek.value in listOf(1, 3, 5)) add(course.copy(
                title = "算法设计", dateIso = iso, originalDateIso = iso))
            if (current.dayOfWeek.value in listOf(1, 2, 3, 5)) add(course.copy(
                title = "概率与统计", courseCode = "MATH 230", dateIso = iso, originalDateIso = iso,
                startTime = "11:00", endTime = "12:20", startMinutes = 660u, endMinutes = 740u,
                location = "E2-101", entityId = "statistics", colorHex = "#508286"))
        }
        day.copy(dateIso = iso, banners = emptyList(), allDayItems = emptyList(), deadlines = emptyList(),
            hasDdl = false, hasActivityOrPersonal = false, hasCourse = classes.isNotEmpty(), timelineItems = classes)
    }
    private fun snap(name: String, root: SemanticsNodeInteraction = ui.onRoot()) {
        val dest = File(System.getProperty("scheduler.shots") ?: return)
        ui.waitForIdle()
        dest.mkdirs()
        File(dest, name + ".png").outputStream().use {
            root.captureToImage().asAndroidBitmap().compress(Bitmap.CompressFormat.PNG, 100, it)
        }
    }

    private fun snapSheet(name: String) {
        val dest = File(System.getProperty("scheduler.shots") ?: return)
        dest.mkdirs()
        ui.waitForIdle()
        // Material sheets are drawn in a second window. PixelCopy on the activity misses it in Robolectric.
        val bitmap = ui.runOnIdle {
            val view = requireNotNull(org.robolectric.shadows.ShadowDialog.getLatestDialog().window).decorView
            Bitmap.createBitmap(view.width, view.height, Bitmap.Config.ARGB_8888).also {
                view.draw(android.graphics.Canvas(it))
            }
        }
        File(dest, "$name.png").outputStream().use { bitmap.compress(Bitmap.CompressFormat.PNG, 100, it) }
    }

    private fun render(dark: Boolean = false, content: @Composable () -> Unit) {
        ui.setContent {
            SchedulerTheme(darkTheme = dark, dynamicColor = false) {
                Surface(Modifier.fillMaxSize()) { content() }
            }
        }
    }

    // Dispatch UI actions only. Do not activate the controller lifecycle or open a native store.
    private fun calendar(tab: Int = 2, dark: Boolean = false, fontScale: Float = 1f): SchedulerStateController {
        lateinit var controller: SchedulerStateController
        render(dark) {
            val context = LocalContext.current
            val scope = rememberCoroutineScope()
            controller = remember {
                SchedulerStateController(context, scope).apply {
                    selectedDate = date
                    visibleMonth = YearMonth.from(date)
                    selectedTab = tab
                    evaluatedDays = campusMonth()
                    loading = false
                }
            }
            CompositionLocalProvider(LocalDensity provides Density(LocalDensity.current.density, fontScale)) {
                CalendarSurface(controller, remember { SnackbarHostState() })
            }
        }
        return controller
    }

    @Test fun agendaSearchAndReset() {
        render { AgendaTimelineView(date, listOf(sample), {}, {}, { _, _ -> }) }
        snap("agenda")
        ui.onNode(hasSetTextAction()).performTextInput("comp lt")
        ui.onNodeWithText("Algorithms", substring = true).assertExists()
        ui.onAllNodesWithText("Lab 1", substring = true).assertCountEquals(0)
        snap("agenda-search")
        ui.onNodeWithText("重置筛选").performClick()
        ui.onAllNodesWithText("Lab 1", substring = true).onFirst().assertExists()
        ui.onNodeWithText("全部类型").performClick()
        ui.onNode(hasText("校历") and hasClickAction()).performClick()
        ui.onNodeWithText("关闭").performClick()
        ui.onNodeWithText("类型 5/6").assertExists()
        ui.onAllNodesWithText("学院开放日", substring = true).assertCountEquals(0)
        ui.onNodeWithText("重置筛选").performClick()
        ui.onNodeWithText("全部类型").assertExists()
    }

    @Test fun weekShowsSelectedDay() {
        var selected = ""
        render(true) {
            DayWeekTimelineView(true, date, 8, 18, mapOf(sample.dateIso to sample),
                {}, {}, { selected = it.entityId }, { _, _ -> })
        }
        ui.onNodeWithContentDescription("Algorithms", substring = true).assertIsDisplayed()
        snap("week")
        ui.onNodeWithContentDescription("离散数学", substring = true).performClick()
        Assert.assertEquals("test", selected)
    }

    @Test fun agendaOverviewCanExpandWithoutDuplicatingTheDefaultList() {
        render { AgendaTimelineView(date, listOf(sample), {}, {}, { _, _ -> }) }
        ui.onAllNodesWithText("Lab 1").assertCountEquals(1)
        val overview = ui.onNode(hasText("近期考试", substring = true) and hasClickAction())
        overview.performClick()
        ui.onAllNodesWithText("Lab 1").assertCountEquals(2)
        overview.performClick()
        ui.onAllNodesWithText("Lab 1").assertCountEquals(1)
    }

    private fun checkTabletRail(agenda: String, name: String, dark: Boolean) {
        val controller = calendar(dark = dark)
        val rail = ui.onNodeWithTag("calendar-rail")
        val bounds = rail.fetchSemanticsNode().boundsInRoot
        Assert.assertEquals(ui.onRoot().fetchSemanticsNode().boundsInRoot.height, bounds.height, 1f)
        val last = ui.onNode(hasText(agenda) and hasAnyAncestor(hasTestTag("calendar-rail")))
        last.assertIsDisplayed()
        Assert.assertTrue(last.fetchSemanticsNode().boundsInRoot.center.y > bounds.height * 0.75f)
        snap(name)
        last.performClick()
        ui.runOnIdle { Assert.assertEquals(3, controller.selectedTab) }
    }

    @Config(qualifiers = "zh-rCN-w800dp-h1200dp-port-mdpi")
    @Test fun portraitTabletRail() = checkTabletRail("议程", "tablet-portrait", false)

    @Config(qualifiers = "en-rUS-w1280dp-h800dp-land-mdpi")
    @Test fun landscapeTabletRail() = checkTabletRail("Agenda", "tablet-landscape", true)

    @Config(qualifiers = "en-rUS-w720dp-h280dp-land-mdpi")
    @Test fun shortRailCanScroll() {
        val controller = calendar(fontScale = 1.4f)
        ui.onNode(hasText("Agenda") and hasAnyAncestor(hasTestTag("calendar-rail")))
            .performScrollTo().assertIsDisplayed().performClick()
        ui.runOnIdle { Assert.assertEquals(3, controller.selectedTab) }
    }

    @Config(qualifiers = "en-rUS-w720dp-h320dp-land-xhdpi")
    @Test fun addMenuInLandscape() {
        val controller = calendar()
        snap("landscape")
        ui.onNodeWithContentDescription("Add to calendar").performClick()
        snap("landscape-add", ui.onNode(isPopup()))
        ui.onNodeWithText("Class Override").assertIsDisplayed()
        ui.onNodeWithText("Personal Event").assertIsDisplayed().performClick()
        ui.onNodeWithContentDescription("Add to calendar").assertIsDisplayed()
        Assert.assertTrue(controller.activeSheet is ActiveSheet.EditPersonal)
    }

    @Test fun tabsPreserveSearchAndMenuUsesSelectedDate() {
        val controller = calendar()
        snap("home")
        ui.onNodeWithText("议程").performClick()
        snap("home-agenda")
        ui.onNode(hasSetTextAction()).performTextInput("comp lt")
        ui.onNodeWithText("周").performClick()
        ui.onNodeWithText("周").assertIsSelected()
        ui.onNodeWithText("议程").performClick()
        ui.onNodeWithText("议程").assertIsSelected()
        ui.onNode(hasSetTextAction()).assert(hasText("comp lt"))
        snap("home-search")
        ui.onNodeWithContentDescription("新建日程").performClick()
        snap("home-add", ui.onNode(isPopup()))
        ui.onNodeWithText("考试").performClick()
        Assert.assertEquals(date.toString(), (controller.activeSheet as ActiveSheet.EditExam).initial.examDateIso)
    }

    @Test fun weekHeaderOpensTappedDayAndPreservesSelectionOnReturn() {
        val controller = calendar(tab = 1)
        ui.onNodeWithText("周四 31").assertIsSelected().assertIsDisplayed()
        snap("home-week")
        ui.onNodeWithText("周三 30").assertIsNotSelected().assertIsDisplayed().performClick()
        ui.onNodeWithText("日").assertIsSelected()
        Assert.assertEquals(date.minusDays(1), controller.selectedDate)
        ui.onNodeWithContentDescription("概率与统计", substring = true).assertIsDisplayed()
        ui.onNodeWithText("周").performClick()
        ui.onNodeWithText("周三 30").assertIsSelected().assertIsDisplayed()
        ui.onNodeWithText("周四 31").assertIsNotSelected()
    }

    @Test fun dayViewOpensCourseAdjustment() {
        val controller = calendar(tab = 0)
        snap("home-day")
        ui.onNodeWithContentDescription("算法设计", substring = true).performClick()
        Assert.assertTrue(controller.activeSheet is ActiveSheet.OverrideClass)
    }

    @Config(qualifiers = "zh-rCN-w320dp-h560dp-port-xhdpi")
    @Test fun smallWindowWithLargeText() {
        calendar(dark = true, fontScale = 1.5f)
        snap("home-small")
        ui.onNodeWithText("收起月历").assertIsDisplayed().performClick()
        ui.onNodeWithText("议程").performClick()
        snap("home-small-agenda")
        ui.onNode(hasSetTextAction()).assertIsDisplayed()
    }

    @Test fun monthSelect() {
        render {
            var selected by remember { mutableStateOf(date) }
            var full by remember { mutableStateOf(true) }
            MonthExpressiveView(YearMonth.from(selected), selected, full, mapOf(sample.dateIso to sample),
                { selected = it }, { full = it }, {}, {}, { _, _ -> })
        }
        snap("month")
        ui.onNodeWithContentDescription("2026-12-31", substring = true).assertIsSelected()
        ui.onNodeWithText("收起月历").performClick()
        ui.onNodeWithContentDescription("2026-12-29", substring = true).performClick()
        ui.onNodeWithContentDescription("2026-12-29", substring = true).assertIsSelected()
        ui.onNodeWithText("展开月历").performClick()
        ui.onNodeWithContentDescription("2026-12-01", substring = true).assertIsDisplayed()
    }

    @Config(qualifiers = "zh-rCN-w320dp-h560dp-port-xhdpi")
    @Test fun narrowMonthKeepsLastRowAndToggleInReach() {
        render(true) {
            CompositionLocalProvider(LocalDensity provides Density(LocalDensity.current.density, 1.5f)) {
                MonthExpressiveView(YearMonth.from(date), date, true, mapOf(sample.dateIso to sample),
                    {}, {}, {}, {}, { _, _ -> })
            }
        }
        snap("month-large")
        ui.onNodeWithContentDescription("2026-12-31", substring = true).assertIsDisplayed()
        ui.onNodeWithText("收起月历").assertIsDisplayed()
    }

    @Test fun detailsDoNotCompleteTask() {
        var completed = false
        render {
            MonthExpressiveView(YearMonth.from(date), date, false, mapOf(sample.dateIso to sample),
                {}, {}, {}, {}, { id, checked -> completed = checked && id == "task" })
        }
        ui.onNodeWithText("Lab 1").performClick()
        ui.onNodeWithText("关闭").performClick()
        Assert.assertFalse(completed)
        ui.onNodeWithContentDescription("将“Lab 1”标为已完成").performClick()
        Assert.assertTrue(completed)
    }

    private val exam = FfiExamUpsertRequest(
        id = "exam", courseId = null, title = "Exam A", examKind = "Midterm", examDateIso = date.toString(),
        startTime = "09:00", endTime = "11:00", notes = "Room B", location = "LT 3",
        seat = "26", remindersMinutes = listOf(120),
    )

    @Test fun monthlyWeekdayDoesNotOverwriteWeeklyDays() {
        val initial = FfiL2UpsertRequest(
            id = "event", semesterId = null, title = "Study", location = "Library", notes = "Chapter 5",
            colorHex = "#475569", startDateIso = date.toString(), isAllDay = true, startTime = null, endTime = null,
            recurrenceKind = "WEEKLY", interval = 2u, weekdays = listOf("MON", "WED"), dayOfMonth = null,
            ordinal = null, endKind = "NEVER", untilDateIso = null, count = null, skipOnHoliday = false,
            allowCrossSemester = false, remindersMinutes = listOf(15),
        )
        var saved: FfiL2UpsertRequest? = null
        render { L2EditorBottomSheet(false, initial, null, emptyList(), {}, { _, _, _, _ -> }, { saved = it }, null, null) }
        ui.onNodeWithText("重复规则").performScrollTo().performClick()
        ui.onNodeWithText("每月按星期").performScrollTo().performClick()
        ui.onNodeWithText("周五").performScrollTo().performClick()
        ui.onNodeWithText("第五个周五").performScrollTo().performClick()
        ui.onNodeWithText("最后一个周五").performScrollTo().performClick()
        ui.onNodeWithText("重复规则").performScrollTo().performClick()
        ui.onNodeWithText("每周").performScrollTo().performClick()
        ui.onNodeWithText("周一").assertIsSelected()
        ui.onNodeWithText("周三").assertIsSelected()
        ui.onNodeWithText("周五").assertIsNotSelected()
        ui.onNodeWithText("重复规则").performScrollTo().performClick()
        ui.onNodeWithText("每月按星期").performScrollTo().performClick()
        ui.onNodeWithText("最后一个周五").performScrollTo().assertIsDisplayed()
        snapSheet("edit-repeat")
        ui.onNodeWithText("保存").assertIsDisplayed().performClick()
        Assert.assertEquals(initial.copy(recurrenceKind = "MONTHLY_WEEKDAY", weekdays = listOf("FRI"), ordinal = -1), saved)
    }

    @Test fun examRejectsSameTimesAndPreservesNotes() {
        val initial = exam
        var result: FfiExamUpsertRequest? = null
        render { ExamEditorBottomSheet(initial, emptyList(), {}, { result = it }, {}) }
        snapSheet("edit-exam")
        ui.onNodeWithText("11:00").performTextReplacement("900")
        ui.onNodeWithText("保存").assertIsNotEnabled()
        ui.onNodeWithText("开始和结束时间不能相同。").assertExists()
        ui.onNodeWithText("900").performTextReplacement("8.30")
        ui.onNodeWithText("结束时间在次日").assertExists()
        ui.onNodeWithText("保存").assertIsDisplayed().assertIsEnabled().performClick()
        Assert.assertEquals(initial.copy(endTime = "08:30"), result)
    }

    @Test fun cancelDeletionKeepsDraftAndOnlyConfirmationDeletes() {
        var deleted: String? = null
        render { ExamEditorBottomSheet(exam, emptyList(), {}, {}, { deleted = it }) }
        ui.onNodeWithText("Exam A").performTextReplacement("Draft")
        ui.onNodeWithText("删除").performScrollTo().performClick()
        ui.onNodeWithText("删除这项日程？").assertIsDisplayed()
        ui.onNodeWithText("取消").performClick()
        ui.onNodeWithText("Draft").assertExists()
        Assert.assertNull(deleted)
        ui.onNodeWithText("删除").performScrollTo().performClick()
        ui.onAllNodesWithText("删除").onLast().performClick()
        Assert.assertEquals(exam.id, deleted)
    }

    @Config(qualifiers = "zh-rCN-w320dp-h520dp-port-xhdpi")
    @Test fun saveRemainsAccessibleAndDurationWrapsWithLargeType() {
        var draft: FfiExamUpsertRequest? = null
        render(dark = true) {
            CompositionLocalProvider(LocalDensity provides Density(LocalDensity.current.density, 1.5f)) {
                ExamEditorBottomSheet(exam, emptyList(), {}, { draft = it }, null)
            }
        }
        ui.onNodeWithText("120 分钟").performScrollTo().assertIsDisplayed().assertIsSelected()
        ui.onNodeWithText("90 分钟").performScrollTo().performClick()
        ui.onNodeWithText("10:30").assertExists()
        ui.onNodeWithText("Room B").performScrollTo().performTextReplacement("GZ")
        snapSheet("edit-large")
        ui.onNodeWithText("保存").assertIsDisplayed().performClick()
        Assert.assertEquals(exam.copy(notes = "GZ", endTime = "10:30"), draft)
    }

    @Test fun changingRoomKeepsTheTappedSessionAndDate() {
        val slot = FfiCourseSlotSummary("lecture", "class", "L1", "LECTURE", listOf("MON", "WED"),
            "09:00", "11:00", null, null, "LT 1", "ALL")
        val course = FfiCourseSummary("class", "term", "COMP 201", "算法设计", null, null, emptyList(),
            listOf(slot, slot.copy(id = "tutorial", section = "T1", weekdays = listOf("THU"))))
        var saved: FfiInstanceOverrideRequest? = null
        render { InstanceOverrideBottomSheet(listOf(course), "tutorial", null, date.toString(), {}, { saved = it }) }
        ui.onNodeWithText("COMP 201 T1 · 周四 09:00–11:00").assertIsDisplayed()
        ui.onNodeWithText("仅改教室").performClick()
        ui.onNodeWithText("保存").assertIsNotEnabled()
        ui.onNodeWithText("新教室").performScrollTo().performTextInput("LT 2")
        ui.onNodeWithText("保存").assertIsDisplayed().performClick()
        Assert.assertEquals(FfiInstanceOverrideRequest(null, "tutorial", date.toString(),
            "MODIFY_LOCATION", null, null, null, null, "LT 2"), saved)
    }

    @Test fun settingsEntryPointsStayAccessible() {
        var sync = false
        var calendar = false
        var semesters = false
        render {
            SettingsBottomSheet(false, 8, 21, { _, _ -> }, { sync = true }, {}, { calendar = it }, {},
                { semesters = true })
        }
        snapSheet("settings")
        ui.onNodeWithText("局域网同步与配对").performClick()
        ui.onNodeWithText("显示已停课 / 已调走课程").performScrollTo().performClick()
        ui.onNodeWithText("管理学期").performScrollTo().performClick()
        ui.onNodeWithText("日程提醒通知").performScrollTo().assertIsDisplayed()
        Assert.assertTrue(sync && calendar && semesters)
    }

    @Test fun unrelatedSemesterRefreshDoesNotWipeDraft() {
        var terms by mutableStateOf(emptyList<FfiSemester>())
        var saved: FfiSemester? = null
        var selected: String? = null
        render {
            ManageSemestersBottomSheet(terms, {}, { _, name, start, end ->
                saved = FfiSemester("added", name, start, end, "MON", 17u)
            }, onCreated = { selected = it.id })
        }
        val other = FfiSemester("old", "Winter", "2026-01-01", "2026-04-30", "MON", 17u)
        ui.onNodeWithText("学期名称").performTextInput("Spring")
        ui.runOnIdle { terms = listOf(other) }
        ui.onNodeWithText("Spring").assertExists()
        ui.onNodeWithText("开始日期 (YYYY-MM-DD)").performTextReplacement("2027-01-01")
        ui.onNodeWithText("结束日期 (YYYY-MM-DD)").performTextReplacement("2026-04-30")
        ui.onNodeWithText("+ 新建学期").assertIsNotEnabled()
        ui.onNodeWithText("2026-04-30").performTextReplacement("2027-04-30")
        ui.onNodeWithText("+ 新建学期").performScrollTo().performClick()
        ui.runOnIdle { terms = listOf(other, other.copy(id = "other")) }
        ui.onNodeWithText("Spring").assertExists()
        Assert.assertNull(selected)
        ui.runOnIdle { terms += requireNotNull(saved) }
        ui.waitForIdle()
        Assert.assertEquals("added", selected)
    }
}
