package com.scheduler.app.ui

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.v2.createEmptyComposeRule
import com.scheduler.app.ffi.FfiExamUpsertRequest
import com.scheduler.app.ui.sheets.ExamEditorBottomSheet
import com.scheduler.app.ui.theme.SchedulerTheme
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

class DraftHostActivity : ComponentActivity() {
    var saved: FfiExamUpsertRequest? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val exam = FfiExamUpsertRequest(
            id = "exam", courseId = null, title = "Midterm", examKind = "Midterm", examDateIso = "2026-12-31",
            startTime = "10:00", endTime = "11:30", notes = "Initial notes", location = null,
            seat = null, remindersMinutes = emptyList(),
        )
        setContent {
            SchedulerTheme(dynamicColor = false) {
                ExamEditorBottomSheet(exam, emptyList(), {}, { saved = it }, null)
            }
        }
    }
}

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [35], qualifiers = "en-rUS-w390dp-h800dp-port-xhdpi")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class DraftRecreationTest {
    @get:Rule val ui = createEmptyComposeRule()

    @Test fun draftSurvivesActivityRecreationButIsNotSavedAutomatically() {
        Robolectric.buildActivity(DraftHostActivity::class.java).setup().use { host ->
            ui.onNodeWithText("Midterm").performTextReplacement("Final")
            ui.onNodeWithText("Initial notes").performTextReplacement("Bring a pencil")
            val first = host.get()
            ui.runOnUiThread { host.recreate() }
            assertNotSame(first, host.get())
            ui.onNodeWithText("Final").assertExists()
            ui.onNodeWithText("Bring a pencil").assertExists()
            assertNull(first.saved)
            assertNull(host.get().saved)
            ui.onNodeWithText("Save").assertIsDisplayed().performClick()
            assertEquals("Final", host.get().saved?.title)
            assertEquals("Bring a pencil", host.get().saved?.notes)
        }
    }
}
