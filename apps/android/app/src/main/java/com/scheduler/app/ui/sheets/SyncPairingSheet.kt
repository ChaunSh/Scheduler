package com.scheduler.app.ui.sheets

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import com.scheduler.app.R
import com.scheduler.app.ffi.FfiPairingTicket
import com.scheduler.app.ffi.parsePairingTicket
import com.scheduler.app.ui.SchedulerStateController
import com.scheduler.app.ui.syncFailureText
import com.scheduler.app.ui.components.ScheduleIcons
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SyncPairingBottomSheet(controller: SchedulerStateController, onDismiss: () -> Unit) {
    val status = controller.syncStatus
    val paired = status?.isPaired == true
    val context = LocalContext.current
    val busy = controller.isSyncing || controller.isScanningLan
    var confirm by remember { mutableStateOf(false) }
    var camera by remember { mutableStateOf(false) }
    var error by remember { mutableIntStateOf(0) }
    var ticket by remember { mutableStateOf<FfiPairingTicket?>(null) }
    var automaticAddress by remember { mutableStateOf(true) }
    var code by remember { mutableStateOf("") }
    var address by remember(status?.endpoint) { mutableStateOf(status?.endpoint?.removePrefix("https://").orEmpty()) }
    var device by remember { mutableStateOf(Build.MODEL) }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {
        camera = it
        error = if (it) 0 else R.string.camera_error
    }
    val colors = MaterialTheme.colorScheme
    val type = MaterialTheme.typography
    ModalBottomSheet(onDismissRequest = onDismiss,
        sheetState = rememberBottomSheetState(initialValue = SheetValue.Hidden, enabledValues = setOf(SheetValue.Hidden, SheetValue.Expanded))) {
        Column(Modifier.fillMaxWidth().imePadding().verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp).padding(bottom = 24.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text(stringResource(R.string.sync_title), style = type.headlineSmall)
            Surface(shape = MaterialTheme.shapes.large, color = if (paired) colors.primaryContainer else colors.surfaceContainerHigh) {
                Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text(stringResource(if (paired) R.string.sync_connected else R.string.sync_pair_guide),
                        style = type.titleMedium, color = if (paired) colors.onPrimaryContainer else colors.onSurface)
                    if (paired) {
                        Text(status.endpoint.orEmpty(), style = type.bodyMedium)
                        val time = status.lastSyncedAtRfc3339?.let {
                            runCatching { DateTimeFormatter.ofLocalizedDateTime(FormatStyle.SHORT)
                                .withZone(ZoneId.systemDefault()).format(Instant.parse(it)) }.getOrNull()
                        }
                        Text(if (time == null) stringResource(R.string.sync_never) else stringResource(R.string.sync_at, time))
                        Text(stringResource(R.string.sync_fingerprint, status.certFingerprintPrefix.orEmpty()), style = type.bodySmall)
                    }
                    Text(stringResource(R.string.sync_pending_ops, status?.pendingOpsCount?.toInt() ?: 0), style = type.labelLarge)
                }
            }
            DisplaySharing()
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
            if (error != 0) Text(stringResource(error), color = colors.error)
            if (!busy) {
                val feedback = controller.syncMessage ?: status?.lastError?.let {
                    stringResource(syncFailureText(it))
                }
                if (feedback != null) Text(feedback, color = if (status?.lastError != null) colors.error else colors.onSurface)
            }
            if (paired) {
                val conflicts = status.pendingConflicts.toInt()
                if (conflicts > 0) Surface(color = colors.tertiaryContainer, shape = MaterialTheme.shapes.medium) {
                    Text(stringResource(R.string.sync_conflicts, conflicts), Modifier.fillMaxWidth().padding(12.dp))
                }
                Button(onClick = { controller.syncNow() }, enabled = !busy, modifier = Modifier.fillMaxWidth()) {
                    Icon(ScheduleIcons.Sync, null)
                    Spacer(Modifier.width(8.dp))
                    Text(stringResource(R.string.sync_now))
                }
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                    Column(Modifier.weight(1f)) {
                        Text(stringResource(R.string.sync_auto), style = type.titleMedium)
                        Text(stringResource(R.string.sync_auto_detail), style = type.bodySmall, color = colors.onSurfaceVariant)
                    }
                    Switch(checked = controller.autoSync, onCheckedChange = controller::setSyncPreference)
                }
                HorizontalDivider()
            } else {
                if (camera) {
                    PairingCamera(onRead = { raw ->
                        camera = false
                        val result = runCatching { parsePairingTicket(raw) }.getOrNull()
                        if (result == null) error = R.string.qr_invalid
                        else {
                            error = 0
                            ticket = result
                            automaticAddress = true
                            code = result.code
                            address = result.endpoints.first()
                        }
                    }, onFailure = { camera = false; error = R.string.camera_error })
                }
                FilledTonalButton(onClick = {
                    error = 0
                    if (camera) camera = false
                    else if (context.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) camera = true
                    else permission.launch(Manifest.permission.CAMERA)
                }, enabled = !busy, modifier = Modifier.fillMaxWidth()) {
                    Text(stringResource(if (camera) R.string.action_cancel else R.string.qr_scan))
                }
                ticket?.let { qr ->
                    Text(stringResource(R.string.sync_fingerprint, qr.fp.take(16)), style = type.labelLarge)
                    if (qr.endpoints.size > 1) {
                        FilterChip(selected = automaticAddress, enabled = !busy, onClick = { automaticAddress = true },
                            label = { Text(stringResource(R.string.sync_search_ticket)) })
                    }
                    qr.endpoints.forEach { ep ->
                        FilterChip(selected = (!automaticAddress || qr.endpoints.size == 1) && ep == address,
                            enabled = !busy, onClick = { automaticAddress = false; address = ep }, label = { Text(ep) })
                    }
                    TextButton(onClick = { ticket = null; code = ""; address = "" }) {
                        Text(stringResource(R.string.sync_manual))
                    }
                }
            }
            if (ticket == null && !camera) {
                OutlinedButton(onClick = controller::scanLan, enabled = !busy, modifier = Modifier.fillMaxWidth()) {
                    Text(stringResource(R.string.sync_scan_lan))
                }
                val peers = controller.discoveredPeers.filter { !paired || it.serverDeviceId == status.serverDeviceId }
                if (controller.hasScanned && peers.isEmpty()) Text(stringResource(R.string.sync_no_peers), style = type.bodySmall)
                peers.forEach { peer ->
                    peer.addresses.forEach { host ->
                        val ep = "$host:${peer.port}"
                        FilterChip(selected = address == ep, enabled = !busy, onClick = { address = ep },
                            label = { Text("${peer.instanceName} · $ep") })
                    }
                }
                OutlinedTextField(value = address, onValueChange = { address = it }, singleLine = true,
                    label = { Text(stringResource(R.string.sync_host)) }, placeholder = { Text("192.168.1.20:8443") },
                    enabled = !busy, modifier = Modifier.fillMaxWidth())
                if (paired) {
                    OutlinedButton(onClick = { controller.syncNow(address = address.trim()) },
                        enabled = !busy && address.isNotBlank(), modifier = Modifier.fillMaxWidth()) {
                        Text(stringResource(R.string.sync_update_address))
                    }
                } else {
                    OutlinedTextField(value = code, onValueChange = { code = cleanCode(it) }, enabled = !busy,
                        label = { Text(stringResource(R.string.sync_pairing_code)) }, singleLine = true,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword),
                        visualTransformation = PasswordVisualTransformation(), modifier = Modifier.fillMaxWidth())
                }
            }
            if (!paired && !camera) {
                OutlinedTextField(value = device, onValueChange = { device = it.take(64) }, singleLine = true,
                    label = { Text(stringResource(R.string.sync_device_name)) }, enabled = !busy, modifier = Modifier.fillMaxWidth())
                Button(onClick = {
                    error = 0
                    controller.pairWithWindows(address.trim(), code, device.trim(), ticket?.fp,
                        if (automaticAddress) ticket?.endpoints.orEmpty() else emptyList())
                },
                    enabled = !busy && device.isNotBlank() && code.length == 6 && address.isNotBlank(), modifier = Modifier.fillMaxWidth()) {
                    Text(stringResource(R.string.sync_pair))
                }
            }
            if (paired) TextButton(onClick = { confirm = true }, enabled = !busy) {
                Text(stringResource(R.string.sync_unpair), color = colors.error)
            }
        }
    }
    LaunchedEffect(paired) { if (paired) { ticket = null; code = ""; camera = false } }
    if (confirm) AlertDialog(
        onDismissRequest = { confirm = false }, title = { Text(stringResource(R.string.sync_unpair)) },
        text = { Text(stringResource(R.string.sync_disconnect_info)) },
        confirmButton = { TextButton(onClick = { confirm = false; controller.unpairWindows() }) {
            Text(stringResource(R.string.sync_unpair), color = colors.error)
        } },
        dismissButton = { TextButton(onClick = { confirm = false }) { Text(stringResource(R.string.action_cancel)) } },
    )
}

internal fun cleanCode(input: String) = input.filter { it in '0'..'9' }.take(6)
