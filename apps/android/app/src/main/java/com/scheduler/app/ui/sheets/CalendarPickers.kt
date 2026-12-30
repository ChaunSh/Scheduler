package com.scheduler.app.ui.sheets

import android.app.DatePickerDialog
import android.app.TimePickerDialog
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import com.scheduler.app.R
import com.scheduler.app.ui.components.ScheduleIcons
import java.time.LocalDate
import java.time.LocalTime
import java.time.format.DateTimeFormatter
import java.util.Locale

@Composable
internal fun DateButton(value: String, onPick: (String) -> Unit) {
    val context = LocalContext.current
    IconButton(onClick = {
        val date = parseFormDate(value) ?: LocalDate.now()
        DatePickerDialog(context, { _, y, m, d -> onPick(LocalDate.of(y, m + 1, d).toString()) },
            date.year, date.monthValue - 1, date.dayOfMonth).show()
    }) {
        Icon(ScheduleIcons.Month, stringResource(R.string.picker_date))
    }
}

@Composable
internal fun TimeButton(value: String, onPick: (String) -> Unit) {
    val context = LocalContext.current
    IconButton(onClick = {
        val time = parseFormTime(value) ?: LocalTime.now()
        TimePickerDialog(context, { _, h, m ->
            onPick(LocalTime.of(h, m).format(DateTimeFormatter.ofPattern("HH:mm", Locale.ROOT)))
        }, time.hour, time.minute, true).show()
    }) {
        Icon(ScheduleIcons.Time, stringResource(R.string.picker_time))
    }
}
