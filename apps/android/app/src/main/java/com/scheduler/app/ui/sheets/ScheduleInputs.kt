package com.scheduler.app.ui.sheets

import androidx.compose.foundation.clickable
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.ui.components.ScheduleIcons
import com.scheduler.app.ffi.FfiSemester
import java.time.DateTimeException
import java.time.LocalDate
import java.time.LocalTime

internal fun parseFormDate(text: String): LocalDate? = try {
    LocalDate.parse(text.trim()).takeIf { it.year in 1..9999 }
} catch (_: DateTimeException) {
    null
}

internal fun effectiveStartDate(text: String, repeating: Boolean, termStart: String?): LocalDate? =
    if (text.isBlank() && repeating) termStart?.let(::parseFormDate) else parseFormDate(text)

internal fun validSemesterRange(start: String, end: String): Boolean {
    val first = parseFormDate(start) ?: return false
    val last = parseFormDate(end) ?: return false
    return first <= last
}

/** Loading a snapshot or rotating the device is not confirmation of a submitted semester. */
internal data class SubmittedTerm(val name: String, val start: String, val end: String, val existingIds: Set<String>) {
    fun findCreated(terms: List<FfiSemester>): FfiSemester? = terms.singleOrNull {
        it.id !in existingIds && it.name == name && it.startDateIso == start && it.endDateIso == end
    }
}

internal fun parseFormTime(raw: String): LocalTime? {
    val text = buildString {
        for (c in raw.trim()) append(when (c) {
            in '０'..'９' -> '0' + (c - '０')
            '：', '．', '.' -> ':'
            else -> c
        })
    }
    val parts = when {
        ':' in text -> text.split(':').map { it.trim() }
        text.length in 1..2 -> listOf(text, "0")
        text.length in 3..4 -> listOf(text.dropLast(2), text.takeLast(2))
        else -> return null
    }
    if (parts.size !in 2..3 || parts.any { p -> p.length !in 1..2 || p.any { it !in '0'..'9' } }) return null
    return try {
        LocalTime.of(parts[0].toInt(), parts[1].toInt(), parts.getOrNull(2)?.toInt() ?: 0)
    } catch (_: DateTimeException) {
        null
    }
}

internal data class FormTimes(val start: LocalTime?, val end: LocalTime?) {
    constructor(start: String, end: String) : this(parseFormTime(start), parseFormTime(end))
    val valid: Boolean get() = start != null && end != null && start != end
    val overnight: Boolean get() = start != null && end != null && end.isBefore(start)
}

/** Keep the primary action in reach while the user scrolls through a form or opens the keyboard. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun EditorSheet(
    title: Int,
    enabled: Boolean,
    onDismiss: () -> Unit,
    onSave: () -> Unit,
    fields: @Composable ColumnScope.() -> Unit,
) {
    ModalBottomSheet(
        onDismissRequest = onDismiss, dragHandle = null,
        sheetState = rememberBottomSheetState(
            initialValue = SheetValue.Hidden, enabledValues = setOf(SheetValue.Hidden, SheetValue.Expanded),
        ),
        containerColor = MaterialTheme.colorScheme.surface,
    ) {
        Row(
            Modifier.fillMaxWidth().padding(start = 8.dp, end = 16.dp, top = 8.dp, bottom = 8.dp),
            verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            IconButton(onClick = onDismiss) {
                Icon(ScheduleIcons.Close, stringResource(R.string.action_close), Modifier.size(20.dp))
            }
            Text(
                stringResource(title), modifier = Modifier.weight(1f).semantics { heading() },
                style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold,
                maxLines = 2, overflow = TextOverflow.Ellipsis,
            )
            Button(onClick = onSave, enabled = enabled, contentPadding = PaddingValues(horizontal = 18.dp)) {
                Text(stringResource(R.string.action_save))
            }
        }
        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
        Column(
            modifier = Modifier.weight(1f, fill = false).fillMaxWidth()
                .verticalScroll(rememberScrollState()).padding(horizontal = 20.dp)
                .padding(top = 12.dp, bottom = 28.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp),
            content = fields,
        )
    }
}

@Composable
internal fun ChoiceField(
    label: Int, value: String, choices: List<String>, selectedIndex: Int,
    onPick: (Int) -> Unit,
) {
    var expanded by remember { mutableStateOf(false) }
    val colors = MaterialTheme.colorScheme
    Box(Modifier.fillMaxWidth()) {
        Row(
            Modifier.fillMaxWidth().clickable(role = Role.Button) { expanded = true }.heightIn(min = 48.dp),
            horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(stringResource(label), style = MaterialTheme.typography.bodyMedium,
                modifier = Modifier.weight(1f))
            Text(value, style = MaterialTheme.typography.bodyMedium, color = colors.onSurfaceVariant,
                modifier = Modifier.weight(1.2f), textAlign = androidx.compose.ui.text.style.TextAlign.End,
                maxLines = 2, overflow = TextOverflow.Ellipsis)
            Icon(ScheduleIcons.ChevronRight, null, Modifier.size(18.dp).rotate(90f), tint = colors.onSurfaceVariant)
        }
        DropdownMenu(expanded = expanded, onDismissRequest = { expanded = false }, modifier = Modifier.widthIn(min = 200.dp)) {
            choices.forEachIndexed { index, option ->
                DropdownMenuItem(
                    text = { Text(option, color = if (index == selectedIndex) colors.primary else colors.onSurface) },
                    modifier = Modifier.semantics { selected = index == selectedIndex },
                    onClick = { expanded = false; onPick(index) },
                )
            }
        }
    }
}

@Composable
internal fun ReminderField(value: String, invalid: Boolean, onChange: (String) -> Unit) {
    OutlinedTextField(
        value = value, onValueChange = onChange, label = { Text(stringResource(R.string.form_reminders_min)) },
        isError = invalid, singleLine = true, modifier = Modifier.fillMaxWidth(),
        supportingText = { Text(stringResource(if (invalid) R.string.reminder_error else R.string.reminder_disabled)) },
    )
}

@Composable
internal fun DateField(
    value: String,
    label: Int,
    readOnly: Boolean = false,
    inherited: String? = null,
    earliest: LocalDate? = null,
    onChange: (String) -> Unit,
) {
    val date = parseFormDate(value)
    val badDate = date == null && (value.isNotBlank() || inherited == null)
    val reversed = earliest != null && date != null && date < earliest
    val hint = when {
        badDate -> stringResource(R.string.form_date_invalid)
        reversed -> stringResource(R.string.form_date_order, earliest.toString())
        else -> inherited
    }
    OutlinedTextField(
        value = value, onValueChange = onChange, singleLine = true, readOnly = readOnly,
        label = { Text(stringResource(label)) },
        trailingIcon = { if (!readOnly) DateButton(value, onChange) },
        isError = badDate || reversed,
        supportingText = hint?.let { { Text(it) } },
        modifier = Modifier.fillMaxWidth(),
    )
}

@Composable
internal fun TimeFields(
    start: String, end: String, times: FormTimes,
    onStart: (String) -> Unit, onEnd: (String) -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    val endInvalid = times.end == null || times.end == times.start
    @Composable
    fun Field(value: String, change: (String) -> Unit, label: Int, invalid: Boolean, modifier: Modifier) {
        OutlinedTextField(
            value = value, onValueChange = change, singleLine = true,
            label = { Text(stringResource(label), maxLines = 1) },
            trailingIcon = { TimeButton(value, change) },
            isError = invalid, modifier = modifier,
        )
    }
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        BoxWithConstraints(Modifier.fillMaxWidth()) {
            if (maxWidth < 320.dp * LocalDensity.current.fontScale) {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Field(start, onStart, R.string.form_start_time, times.start == null, Modifier.fillMaxWidth())
                    Field(end, onEnd, R.string.form_end_time, endInvalid, Modifier.fillMaxWidth())
                }
            } else {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Field(start, onStart, R.string.form_start_time, times.start == null, Modifier.weight(1f))
                    Field(end, onEnd, R.string.form_end_time, endInvalid, Modifier.weight(1f))
                }
            }
        }
        val hint = when {
            times.start == null || times.end == null -> R.string.form_time_format
            !times.valid -> R.string.form_same_time
            times.overnight -> R.string.form_overnight
            else -> null
        }
        if (hint != null) Text(
            stringResource(hint), style = MaterialTheme.typography.bodySmall,
            color = if (times.valid) colors.tertiary else colors.error,
        )
        if (times.start != null) {
            val durationLabel = stringResource(R.string.form_duration)
            OptionRows(listOf(30L, 60L, 90L, 120L), 78) { minutes, modifier ->
                val endTime = times.start.plusMinutes(minutes)
                val label = stringResource(R.string.form_minutes, minutes)
                OptionButton(label, endTime == times.end,
                    modifier.semantics { contentDescription = "$durationLabel $label" }) { onEnd(endTime.toString()) }
            }
        }
    }
}

@Composable
internal fun <T> OptionRows(
    choices: List<T>, minDp: Int, item: @Composable (T, Modifier) -> Unit,
) {
    val fontScale = LocalDensity.current.fontScale.coerceAtLeast(1f)
    BoxWithConstraints(Modifier.fillMaxWidth()) {
        if (choices.isEmpty()) return@BoxWithConstraints
        val maxColumns = (maxWidth.value / (minDp * fontScale)).toInt().coerceIn(1, choices.size)
        val rows = (choices.size + maxColumns - 1) / maxColumns
        val columns = (choices.size + rows - 1) / rows
        Column(Modifier.fillMaxWidth()) {
            choices.chunked(columns).forEach { group ->
                Row(Modifier.fillMaxWidth()) {
                    group.forEach { option -> item(option, Modifier.weight(1f)) }
                    if (group.size < columns) Spacer(Modifier.weight((columns - group.size).toFloat()))
                }
            }
        }
    }
}

@Composable
internal fun OptionButton(text: String, active: Boolean, modifier: Modifier, onClick: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    TextButton(
        onClick = onClick, modifier = modifier.semantics { selected = active },
        shape = MaterialTheme.shapes.small,
        colors = ButtonDefaults.textButtonColors(
            containerColor = if (active) colors.primaryContainer else androidx.compose.ui.graphics.Color.Transparent,
            contentColor = if (active) colors.onPrimaryContainer else colors.onSurfaceVariant,
        ),
        contentPadding = PaddingValues(horizontal = 2.dp),
    ) {
        Text(text, style = MaterialTheme.typography.labelLarge,
            fontWeight = if (active) FontWeight.Bold else FontWeight.Normal)
    }
}

@Composable
internal fun SwitchRow(label: Int, checked: Boolean, onToggle: (Boolean) -> Unit) {
    Row(
        Modifier.fillMaxWidth().toggleable(value = checked, role = Role.Switch, onValueChange = onToggle)
            .heightIn(min = 48.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Text(stringResource(label), modifier = Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
        Switch(checked, onCheckedChange = null)
    }
}
