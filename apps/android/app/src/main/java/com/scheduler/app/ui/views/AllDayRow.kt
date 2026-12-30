package com.scheduler.app.ui.views

import androidx.compose.runtime.Composable
import androidx.compose.ui.res.stringResource
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiAllDayItem
import com.scheduler.app.ui.components.ScheduleRow

@Composable
internal fun AllDayRow(item: FfiAllDayItem, onClick: (FfiAllDayItem) -> Unit) {
    ScheduleRow(
        start = stringResource(R.string.badge_all_day), title = item.title,
        detail = item.location, onClick = { onClick(item) },
    )
}
