package com.scheduler.app.ui.sheets

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberBottomSheetState
import androidx.compose.material3.SheetValue
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.retain.retain
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiCourseSummary
import com.scheduler.app.ffi.FfiExamUpsertRequest
import com.scheduler.app.ffi.FfiInstanceOverrideRequest
import com.scheduler.app.ffi.FfiL2UpsertRequest
import com.scheduler.app.ffi.FfiSemester
import com.scheduler.app.ui.components.ScheduleIcons
import com.scheduler.app.ui.components.weekdayShortLabel

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun L2EditorBottomSheet(
    isActivity: Boolean,
    initial: FfiL2UpsertRequest,
    occurrence: String?,
    semesters: List<FfiSemester>,
    onDismiss: () -> Unit,
    onSaveSemester: (String?, String, String, String) -> Unit,
    onSave: (FfiL2UpsertRequest) -> Unit,
    onDelete: ((String) -> Unit)?,
    onSkipOccurrence: ((String, String) -> Unit)?,
) {
    var title by retain { mutableStateOf(initial.title) }
    var location by retain { mutableStateOf(initial.location ?: "") }
    var notes by retain { mutableStateOf(initial.notes ?: "") }
    var semesterId by retain { mutableStateOf(initial.semesterId) }
    var startDate by retain { mutableStateOf(initial.startDateIso ?: "") }
    var isAllDay by retain { mutableStateOf(initial.isAllDay) }
    var startTime by retain { mutableStateOf(initial.startTime ?: "10:00") }
    var endTime by retain { mutableStateOf(initial.endTime ?: "11:00") }
    var recKind by retain { mutableStateOf(initial.recurrenceKind) }
    var weeklyDays by retain {
        mutableStateOf(initial.weekdays.toSet().takeIf { initial.recurrenceKind in listOf("WEEKLY", "ODD_WEEK", "EVEN_WEEK") })
    }
    var monthlyWeekday by retain {
        mutableStateOf(initial.weekdays.firstOrNull().takeIf { initial.recurrenceKind == "MONTHLY_WEEKDAY" })
    }
    var interval by retain { mutableStateOf(initial.interval.toString()) }
    var monthDayText by retain { mutableStateOf(initial.dayOfMonth?.toString().takeIf { initial.recurrenceKind == "MONTHLY_DAY" }) }
    var ordinalChoice by retain { mutableStateOf(initial.ordinal.takeIf { initial.recurrenceKind == "MONTHLY_WEEKDAY" }) }
    var endKind by retain { mutableStateOf(initial.endKind) }
    var until by retain { mutableStateOf(initial.untilDateIso.orEmpty()) }
    var count by retain { mutableStateOf((initial.count ?: 10u).toString()) }
    val repeating = recKind != "NONE"
    val selectedSem = semesters.firstOrNull { it.id == semesterId }
    val anchor = effectiveStartDate(startDate, repeating, selectedSem?.startDateIso)
    // Keep the two weekday rules independent. An untouched rule follows the form's current start date.
    val defaultWeekday = anchor?.dayOfWeek?.name?.take(3) ?: "MON"
    val monthDay = monthDayText ?: anchor?.dayOfMonth?.toString().orEmpty()
    val ordinal = ordinalChoice ?: anchor?.let { (it.dayOfMonth - 1) / 7 + 1 } ?: 1
    val weekday = monthlyWeekday ?: defaultWeekday
    val selectedDays = if (recKind == "MONTHLY_WEEKDAY") setOf(weekday)
        else weeklyDays?.takeIf { it.isNotEmpty() } ?: setOf(defaultWeekday)
    val times = FormTimes(startTime, endTime)
    var skipOnHoliday by retain { mutableStateOf(initial.skipOnHoliday) }
    var remindersText by retain { mutableStateOf(initial.remindersMinutes.joinToString(",")) }
    val reminders = parseReminders(remindersText)
    var deleting by remember { mutableStateOf(false) }

    val isParity = recKind == "ODD_WEEK" || recKind == "EVEN_WEEK"
    val parityMissingSemester = isParity && selectedSem == null
    if (deleting) ConfirmDeletion(initial.title, initial.recurrenceKind != "NONE", { deleting = false }) {
        initial.id?.let { onDelete?.invoke(it) }
    }
    var creatingTerm by retain { mutableStateOf(false) }
    if (creatingTerm) {
        ManageSemestersBottomSheet(semesters, { creatingTerm = false }, onSaveSemester) { created ->
            semesterId = created.id
            creatingTerm = false
        }
    }
    val intervalValid = interval.toUIntOrNull()?.let { it > 0u } == true
    val dayValid = monthDay.toIntOrNull()?.let { it in 1..31 } == true
    val ordinalValid = ordinal in monthlyPositions
    val untilDate = parseFormDate(until)
    val untilValid = untilDate != null && (anchor == null || untilDate >= anchor)
    val countValid = count.toUIntOrNull()?.let { it > 0u } == true
    val recurrenceValid = !repeating || ((isParity || intervalValid) &&
        (recKind != "MONTHLY_DAY" || dayValid) && (recKind != "MONTHLY_WEEKDAY" || ordinalValid) &&
        (endKind != "UNTIL" || untilValid) && (endKind != "COUNT" || countValid))
    val canSave = recurrenceValid && reminders != null && title.isNotBlank() && !parityMissingSemester &&
        anchor != null && (isAllDay || times.valid)

    if (!creatingTerm) EditorSheet(
        title = if (isActivity) R.string.entity_activity else R.string.entity_personal,
        enabled = canSave,
        onDismiss = onDismiss,
        onSave = save@ {
            onSave(
                initial.copy(
                    semesterId = semesterId,
                    title = title.trim(),
                    location = location.trim().ifBlank { null },
                    notes = notes.trim().ifBlank { null },
                    startDateIso = startDate.trim().ifBlank { null },
                    isAllDay = isAllDay,
                    startTime = if (isAllDay) null else times.start?.toString(),
                    endTime = if (isAllDay) null else times.end?.toString(),
                    recurrenceKind = recKind,
                    weekdays = selectedDays.toList(),
                    interval = interval.toUIntOrNull() ?: 1u,
                    ordinal = ordinal.takeIf { recKind == "MONTHLY_WEEKDAY" },
                    dayOfMonth = monthDay.toUIntOrNull()?.takeIf { recKind == "MONTHLY_DAY" },
                    endKind = endKind,
                    untilDateIso = until.trim().takeIf { endKind == "UNTIL" },
                    count = count.toUIntOrNull()?.takeIf { endKind == "COUNT" },
                    skipOnHoliday = skipOnHoliday,
                    remindersMinutes = reminders ?: return@save,
                ),
            )
        },
    ) {
        OutlinedTextField(
            value = title,
            onValueChange = { title = it },
            label = { Text(stringResource(R.string.form_title)) },
            singleLine = true,
            modifier = Modifier.fillMaxWidth(),
        )

        val fallback = if (repeating && selectedSem != null)
            stringResource(R.string.form_date_fallback_term, selectedSem.startDateIso, selectedSem.endDateIso)
        else null
        DateField(startDate, R.string.form_date, inherited = fallback) { startDate = it }
        SwitchRow(R.string.form_all_day, isAllDay) { isAllDay = it }
        if (!isAllDay) {
            TimeFields(startTime, endTime, times, { startTime = it }, { endTime = it })
        }

        OutlinedTextField(
            value = location,
            onValueChange = { location = it },
            label = { Text(stringResource(R.string.form_location)) },
            singleLine = true,
            modifier = Modifier.fillMaxWidth(),
        )

        val termOptions = listOf(stringResource(R.string.form_unbound)) + semesters.map { it.name } +
            stringResource(R.string.action_new_semester)
        ChoiceField(
            if (isParity) R.string.form_semester_required else R.string.form_semester_optional,
            selectedSem?.name ?: termOptions.first(), termOptions,
            semesters.indexOfFirst { it.id == semesterId } + 1,
        ) { index ->
            if (index == termOptions.lastIndex) creatingTerm = true
            else semesterId = semesters.getOrNull(index - 1)?.id
        }
        if (parityMissingSemester) {
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(12.dp))
                    .background(MaterialTheme.colorScheme.errorContainer)
                    .padding(12.dp),
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                ) {
                    Text(
                        text = stringResource(R.string.form_parity_requires_semester),
                        color = MaterialTheme.colorScheme.error,
                        style = MaterialTheme.typography.bodySmall,
                        fontWeight = FontWeight.SemiBold,
                        modifier = Modifier.weight(1f),
                    )
                    TextButton(onClick = { creatingTerm = true }) {
                        Text(stringResource(R.string.action_new_semester))
                    }
                }
            }
        }

        val recOptions = listOf(
            "NONE" to R.string.form_rec_none,
            "DAILY" to R.string.form_rec_daily,
            "WEEKLY" to R.string.form_rec_weekly,
            "ODD_WEEK" to R.string.form_rec_odd_week,
            "EVEN_WEEK" to R.string.form_rec_even_week,
            "MONTHLY_DAY" to R.string.form_rec_monthly_day,
            "MONTHLY_WEEKDAY" to R.string.form_rec_monthly_weekday,
        )
        val ruleLabels = recOptions.map { stringResource(it.second) }
        val selectedRule = recOptions.indexOfFirst { it.first == recKind }.coerceAtLeast(0)
        ChoiceField(R.string.form_recurrence, ruleLabels[selectedRule], ruleLabels, selectedRule) {
            recKind = recOptions[it].first
        }
        if (recKind == "WEEKLY" || isParity || recKind == "MONTHLY_WEEKDAY") {
            val allDays = listOf("MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN")
            OptionRows(allDays, 48) { wd, modifier ->
                OptionButton(weekdayShortLabel(wd), wd in selectedDays, modifier) {
                    when {
                        recKind == "MONTHLY_WEEKDAY" -> monthlyWeekday = wd
                        wd !in selectedDays -> weeklyDays = selectedDays + wd
                        selectedDays.size > 1 -> weeklyDays = selectedDays - wd
                    }
                }
            }
        }

        if (repeating) {
            if (!isParity) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    RuleNumber(interval, R.string.form_interval, intervalValid, Modifier.weight(1f)) { interval = it }
                    if (recKind == "MONTHLY_DAY") {
                        RuleNumber(monthDay, R.string.form_monthday, dayValid, Modifier.weight(1f)) { monthDayText = it }
                    }
                }
            }
            if (recKind == "MONTHLY_WEEKDAY") {
                MonthlyPosition(weekday, ordinal) { ordinalChoice = it }
            }
            FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                listOf("NEVER" to R.string.form_never, "UNTIL" to R.string.form_until,
                    "COUNT" to R.string.form_count).forEach { (key, label) ->
                    FilterChip(selected = endKind == key, onClick = { endKind = key },
                        label = { Text(stringResource(label)) })
                }
            }
            if (endKind == "UNTIL") {
                DateField(until, R.string.form_end_date, earliest = anchor) { until = it }
            } else if (endKind == "COUNT") {
                RuleNumber(count, R.string.form_count, countValid, Modifier.fillMaxWidth()) { count = it }
            }
        }

        SwitchRow(R.string.form_skip_holiday, skipOnHoliday) { skipOnHoliday = it }
        ReminderField(remindersText, reminders == null) { remindersText = it }
        OutlinedTextField(
            value = notes,
            onValueChange = { notes = it },
            label = { Text(stringResource(R.string.form_notes)) },
            modifier = Modifier.fillMaxWidth(),
        )

        val existingId = initial.id
        if (existingId != null && initial.recurrenceKind != "NONE" && occurrence != null && onSkipOccurrence != null) {
            OutlinedButton(onClick = { onSkipOccurrence(existingId, occurrence) }, modifier = Modifier.fillMaxWidth()) {
                Text("${stringResource(R.string.action_skip_once)} · $occurrence")
            }
        }
        if (initial.id != null && onDelete != null) {
            TextButton(onClick = { deleting = true }, modifier = Modifier.fillMaxWidth(),
                colors = ButtonDefaults.textButtonColors(contentColor = MaterialTheme.colorScheme.error)) {
                Text(stringResource(R.string.action_delete))
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ExamEditorBottomSheet(
    initial: FfiExamUpsertRequest,
    courses: List<FfiCourseSummary>,
    onDismiss: () -> Unit,
    onSave: (FfiExamUpsertRequest) -> Unit,
    onDelete: ((String) -> Unit)?,
) {
    var title by retain { mutableStateOf(initial.title) }
    var courseId by retain { mutableStateOf(initial.courseId) }
    var notes by retain { mutableStateOf(initial.notes.orEmpty()) }
    var examDate by retain { mutableStateOf(initial.examDateIso) }
    var startTime by retain { mutableStateOf(initial.startTime) }
    var endTime by retain { mutableStateOf(initial.endTime) }
    var location by retain { mutableStateOf(initial.location ?: "") }
    var seat by retain { mutableStateOf(initial.seat ?: "") }
    var remindersText by retain { mutableStateOf(initial.remindersMinutes.joinToString(",")) }
    val reminders = parseReminders(remindersText)
    var deleting by remember { mutableStateOf(false) }
    val times = FormTimes(startTime, endTime)
    if (deleting) ConfirmDeletion(initial.title, false, { deleting = false }) {
        initial.id?.let { onDelete?.invoke(it) }
    }

    EditorSheet(
        title = R.string.entity_exam,
        enabled = reminders != null && title.isNotBlank() && parseFormDate(examDate) != null && times.valid,
        onDismiss = onDismiss,
        onSave = save@ {
            onSave(
                initial.copy(
                    courseId = courseId,
                    title = title.trim(),
                    examDateIso = examDate.trim(),
                    startTime = times.start?.toString() ?: return@save,
                    endTime = times.end?.toString() ?: return@save,
                    location = location.trim().ifBlank { null },
                    seat = seat.trim().ifBlank { null },
                    notes = notes.trim().ifBlank { null },
                    remindersMinutes = reminders ?: return@save,
                ),
            )
        },
    ) {
        OutlinedTextField(value = title, onValueChange = { title = it }, label = { Text(stringResource(R.string.form_title)) }, singleLine = true, modifier = Modifier.fillMaxWidth())
        DateField(examDate, R.string.form_date) { examDate = it }
        TimeFields(startTime, endTime, times, { startTime = it }, { endTime = it })
        OutlinedTextField(value = location, onValueChange = { location = it }, label = { Text(stringResource(R.string.form_location)) }, singleLine = true, modifier = Modifier.fillMaxWidth())
        OutlinedTextField(value = notes, onValueChange = { notes = it }, label = { Text(stringResource(R.string.form_notes)) }, modifier = Modifier.fillMaxWidth())
        OutlinedTextField(value = seat, onValueChange = { seat = it }, label = { Text(stringResource(R.string.form_seat)) }, singleLine = true, modifier = Modifier.fillMaxWidth())
        val courseOptions = listOf(stringResource(R.string.form_standalone_exam)) + courses.map { it.code }
        val courseIndex = courses.indexOfFirst { it.id == courseId } + 1
        ChoiceField(R.string.entity_course, courseOptions[courseIndex], courseOptions, courseIndex) {
            courseId = courses.getOrNull(it - 1)?.id
        }
        ReminderField(remindersText, reminders == null) { remindersText = it }
        if (initial.id != null && onDelete != null) {
            TextButton(onClick = { deleting = true }, modifier = Modifier.fillMaxWidth(),
                colors = ButtonDefaults.textButtonColors(contentColor = MaterialTheme.colorScheme.error)) {
                Text(stringResource(R.string.action_delete))
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun InstanceOverrideBottomSheet(
    courses: List<FfiCourseSummary>,
    preselectedSlotId: String?,
    existing: FfiInstanceOverrideRequest?,
    defaultDateIso: String,
    onDismiss: () -> Unit,
    onSave: (FfiInstanceOverrideRequest) -> Unit,
) {
    val allSlots = remember(courses) {
        courses.flatMap { c -> c.slots.map { s -> s to "${c.code} ${s.section ?: s.component}" } }
    }
    var selectedSlotId by retain { mutableStateOf(existing?.slotId ?: preselectedSlotId ?: allSlots.firstOrNull()?.first?.id) }
    var dateIso by retain { mutableStateOf(existing?.originalDateIso ?: defaultDateIso) }
    var mode by retain { mutableStateOf(existing?.overrideKind ?: "CANCEL") }
    var reason by retain { mutableStateOf(existing?.reason.orEmpty()) }
    var newDate by retain { mutableStateOf(existing?.newDateIso ?: defaultDateIso) }
    var newStart by retain { mutableStateOf(existing?.newStartTime ?: "14:00") }
    var newEnd by retain { mutableStateOf(existing?.newEndTime ?: "15:20") }
    var newLocation by retain { mutableStateOf(existing?.newLocation.orEmpty()) }
    val times = FormTimes(newStart, newEnd)
    val slotExists = allSlots.any { it.first.id == selectedSlotId }
    androidx.compose.runtime.LaunchedEffect(allSlots) {
        if (selectedSlotId == null) selectedSlotId = allSlots.firstOrNull()?.first?.id
    }

    EditorSheet(
        title = R.string.entity_override,
        enabled = slotExists && parseFormDate(dateIso) != null &&
            (mode != "RESCHEDULE" || parseFormDate(newDate) != null && times.valid) &&
            (mode != "MODIFY_LOCATION" || newLocation.isNotBlank()),
        onDismiss = onDismiss,
        onSave = save@ {
            val sid = selectedSlotId ?: return@save
            onSave(
                FfiInstanceOverrideRequest(
                    id = existing?.id,
                    slotId = sid,
                    originalDateIso = dateIso.trim(),
                    overrideKind = mode,
                    reason = reason.trim().ifBlank { null },
                    newDateIso = if (mode == "RESCHEDULE") newDate.trim() else null,
                    newStartTime = if (mode == "RESCHEDULE") times.start?.toString() else null,
                    newEndTime = if (mode == "RESCHEDULE") times.end?.toString() else null,
                    newLocation = if (mode == "RESCHEDULE" || mode == "MODIFY_LOCATION") newLocation.trim().ifBlank { null } else null,
                ),
            )
        },
    ) {
        if (!slotExists && allSlots.isNotEmpty() && selectedSlotId != null) {
            Text(stringResource(R.string.form_missing_slot), color = MaterialTheme.colorScheme.error)
        }
        if (allSlots.isEmpty()) {
            Text(stringResource(R.string.form_no_courses), color = MaterialTheme.colorScheme.onSurfaceVariant)
        } else {
            val names = allSlots.map { (slot, name) ->
                val days = slot.weekdays.map { weekdayShortLabel(it) }.joinToString("/")
                "$name · $days ${slot.startTime}–${slot.endTime}"
            }
            val active = allSlots.indexOfFirst { it.first.id == selectedSlotId }
            if (existing != null) {
                if (slotExists) Text(names[active], style = MaterialTheme.typography.titleSmall)
            } else {
                ChoiceField(R.string.form_course_slot, names.getOrNull(active).orEmpty(), names, active) {
                    selectedSlotId = allSlots[it].first.id
                }
            }
        }

        val modes = listOf("CANCEL" to R.string.form_override_cancel,
            "RESCHEDULE" to R.string.form_override_reschedule, "MODIFY_LOCATION" to R.string.form_override_location)
        FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            modes.forEach { (choice, name) ->
                FilterChip(selected = mode == choice, onClick = { mode = choice }, label = { Text(stringResource(name)) })
            }
        }

        DateField(dateIso, R.string.form_date, readOnly = existing != null) { dateIso = it }
        if (mode == "RESCHEDULE") {
            DateField(newDate, R.string.form_new_date) { newDate = it }
            TimeFields(newStart, newEnd, times, { newStart = it }, { newEnd = it })
        }
        if (mode == "RESCHEDULE" || mode == "MODIFY_LOCATION") {
            OutlinedTextField(value = newLocation, onValueChange = { newLocation = it }, label = { Text(stringResource(R.string.form_new_location)) }, singleLine = true, modifier = Modifier.fillMaxWidth())
        }
        OutlinedTextField(value = reason, onValueChange = { reason = it }, label = { Text(stringResource(R.string.form_reason)) }, modifier = Modifier.fillMaxWidth())
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ManageSemestersBottomSheet(
    semesters: List<FfiSemester>,
    onDismiss: () -> Unit,
    onSaveSemester: (id: String?, name: String, startIso: String, endIso: String) -> Unit,
    onCreated: (FfiSemester) -> Unit = {},
) {
    var name by retain { mutableStateOf("") }
    var startIso by retain { mutableStateOf(java.time.LocalDate.now().toString()) }
    var endIso by retain { mutableStateOf("") }
    var submitted by retain { mutableStateOf<SubmittedTerm?>(null) }
    androidx.compose.runtime.LaunchedEffect(semesters, submitted) {
        val request = submitted ?: return@LaunchedEffect
        val created = request.findCreated(semesters) ?: return@LaunchedEffect
        submitted = null
        if (name.trim() == request.name && startIso.trim() == request.start && endIso.trim() == request.end) {
            name = ""
            onCreated(created)
        }
    }

    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = rememberBottomSheetState(initialValue = SheetValue.Hidden, enabledValues = setOf(SheetValue.Hidden, SheetValue.Expanded))) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 20.dp)
                .padding(bottom = 28.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            Text(stringResource(R.string.entity_semester), style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)
            semesters.forEach { sem ->
                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .clip(RoundedCornerShape(12.dp))
                        .background(MaterialTheme.colorScheme.surfaceVariant)
                        .padding(12.dp),
                ) {
                    Text(
                        text = "${sem.name} · ${sem.startDateIso} ~ ${sem.endDateIso} (${stringResource(R.string.badge_teaching_week, sem.totalTeachingWeeks.toInt())})",
                        style = MaterialTheme.typography.bodyMedium,
                        fontWeight = FontWeight.Medium,
                    )
                }
            }
            OutlinedTextField(value = name, onValueChange = { name = it }, label = { Text(stringResource(R.string.form_term_name)) }, singleLine = true, modifier = Modifier.fillMaxWidth())
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                DateField(startIso, R.string.form_start_date) { startIso = it }
                DateField(endIso, R.string.form_end_date, earliest = parseFormDate(startIso)) { endIso = it }
            }
            Button(
                onClick = {
                    val request = SubmittedTerm(name.trim(), startIso.trim(), endIso.trim(), semesters.map { it.id }.toSet())
                    submitted = request
                    onSaveSemester(null, request.name, request.start, request.end)
                },
                enabled = name.isNotBlank() && validSemesterRange(startIso, endIso),
                modifier = Modifier.fillMaxWidth(),
            ) {
                Text("+ ${stringResource(R.string.action_new_semester)}")
            }
        }
    }
}

@Composable
private fun ConfirmDeletion(title: String, series: Boolean, dismiss: () -> Unit, confirm: () -> Unit) {
    androidx.compose.material3.AlertDialog(
        onDismissRequest = dismiss,
        title = { Text(stringResource(R.string.delete_confirm)) },
        text = { Text(if (series) stringResource(R.string.form_delete_series_named, title) else title) },
        confirmButton = {
            Button(onClick = { dismiss(); confirm() }) { Text(stringResource(R.string.action_delete)) }
        },
        dismissButton = { OutlinedButton(onClick = dismiss) { Text(stringResource(R.string.action_cancel)) } },
    )
}

internal fun parseReminders(raw: String): List<Int>? {
    if (raw.isBlank()) return emptyList()
    val values = raw.trim().split(Regex("[,;，；\\s]+")).filter { it.isNotEmpty() }
    if (values.isEmpty()) return null
    return values.map { it.toIntOrNull()?.takeIf { n -> n >= 0 } ?: return null }.distinct()
}

private val monthlyPositions = mapOf(
    1 to R.string.ordinal_first, 2 to R.string.ordinal_second, 3 to R.string.ordinal_third,
    4 to R.string.ordinal_fourth, 5 to R.string.ordinal_fifth,
    -1 to R.string.ordinal_last, -2 to R.string.ordinal_second_last, -3 to R.string.ordinal_third_last,
    -4 to R.string.ordinal_fourth_last, -5 to R.string.ordinal_fifth_last,
)

@Composable
private fun MonthlyPosition(weekday: String, ordinal: Int, onSelect: (Int) -> Unit) {
    var expanded by remember { mutableStateOf(false) }
    val label = weekdayShortLabel(weekday)
    Box {
        OutlinedButton(onClick = { expanded = true }, modifier = Modifier.fillMaxWidth()) {
            val position = monthlyPositions[ordinal]
            Text(if (position == null) stringResource(R.string.form_ordinal) else stringResource(position, label),
                modifier = Modifier.weight(1f))
            Icon(ScheduleIcons.ChevronRight, null, Modifier.rotate(if (expanded) -90f else 90f))
        }
        DropdownMenu(expanded = expanded, onDismissRequest = { expanded = false }) {
            monthlyPositions.forEach { (value, textId) ->
                DropdownMenuItem(
                    text = { Text(stringResource(textId, label)) },
                    modifier = Modifier.semantics { selected = value == ordinal },
                    onClick = { onSelect(value); expanded = false },
                )
            }
        }
    }
}

@Composable
private fun RuleNumber(value: String, label: Int, valid: Boolean, modifier: Modifier, onChange: (String) -> Unit) {
    OutlinedTextField(value = value, onValueChange = onChange, modifier = modifier,
        label = { Text(stringResource(label)) }, isError = !valid, singleLine = true,
        keyboardOptions = androidx.compose.foundation.text.KeyboardOptions(
            keyboardType = androidx.compose.ui.text.input.KeyboardType.Number))
}
