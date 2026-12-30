package com.scheduler.app.ui.sheets

import android.content.Context
import android.graphics.Bitmap
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.google.zxing.BarcodeFormat
import com.google.zxing.qrcode.QRCodeWriter
import com.scheduler.app.R
import com.scheduler.app.data.ScheduleRepositoryHolder
import com.scheduler.app.ffi.AndroidScheduleEngine
import com.scheduler.app.ffi.FfiDisplayDevice
import com.scheduler.app.ffi.FfiDisplayShare
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.net.Inet4Address

private fun lanAddress(context: Context): String? {
    val manager = context.getSystemService(ConnectivityManager::class.java) ?: return null
    val network = manager.activeNetwork ?: return null
    val caps = manager.getNetworkCapabilities(network) ?: return null
    if (!caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) &&
        !caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) return null
    return manager.getLinkProperties(network)?.linkAddresses?.map { it.address }
        ?.firstOrNull { it is Inet4Address && !it.isLoopbackAddress }?.hostAddress
}

// Native values are a numeric IPv4 endpoint, a six-digit code and hexadecimal pin.
internal fun displayTicket(status: FfiDisplayShare): String? {
    val code = status.code ?: return null
    val endpoint = status.endpoint ?: return null
    val fp = status.fingerprint ?: return null
    return """{"code":"$code","endpoints":["$endpoint"],"fp":"$fp","role":"display"}"""
}

@Composable
private fun DisplayQr(ticket: String) {
    val image by produceState<Bitmap?>(null, ticket) {
        value = null
        value = withContext(Dispatchers.Default) {
            val size = 420
            val bits = QRCodeWriter().encode(ticket, BarcodeFormat.QR_CODE, size, size)
            val pixels = IntArray(size * size) { if (bits[it % size, it / size]) -0x1000000 else -1 }
            Bitmap.createBitmap(pixels, size, size, Bitmap.Config.ARGB_8888)
        }
    }
    image?.let {
        Image(it.asImageBitmap(), stringResource(R.string.display_qr), Modifier.size(196.dp))
    }
}

@Composable
internal fun DisplaySharing() {
    val context = LocalContext.current.applicationContext
    val scope = rememberCoroutineScope()
    var state by remember { mutableStateOf<FfiDisplayShare?>(null) }
    var busy by remember { mutableStateOf(false) }
    var error by remember { mutableIntStateOf(0) }
    var revoke by remember { mutableStateOf<FfiDisplayDevice?>(null) }

    // Never save codes in a Bundle. Reopening the sheet reads the native deadline.
    LaunchedEffect(busy) {
        if (busy) return@LaunchedEffect
        do {
            try {
                state = withContext(Dispatchers.IO) { ScheduleRepositoryHolder.getOrOpen(context).displayShareStatus() }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                error = R.string.display_failure
                state = null
                break
            }
            if (state?.endpoint == null) break
            delay(1000)
        } while (true)
    }

    fun runAction(block: (AndroidScheduleEngine) -> Int) {
        if (busy) return
        busy = true
        error = 0
        scope.launch {
            try {
                error = withContext(Dispatchers.IO) { block(ScheduleRepositoryHolder.getOrOpen(context)) }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                error = R.string.display_failure
            } finally {
                busy = false
            }
        }
    }

    val colors = MaterialTheme.colorScheme
    val type = MaterialTheme.typography
    val active = state?.takeIf { it.endpoint != null }
    Surface(shape = MaterialTheme.shapes.medium, color = colors.surfaceContainer) {
        Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(stringResource(R.string.display_share), style = type.titleMedium)
            Text(stringResource(R.string.display_hint), style = type.bodySmall, color = colors.onSurfaceVariant)
            if (active == null) {
                FilledTonalButton(onClick = {
                    runAction { engine ->
                        val ip = lanAddress(context) ?: return@runAction R.string.display_network
                        engine.startDisplayShare(ip)
                        0
                    }
                }, enabled = !busy) { Text(stringResource(R.string.display_start)) }
            } else {
                val seconds = active.remainingSecs.toInt()
                Text(stringResource(R.string.display_left, seconds / 60, seconds % 60),
                    style = type.titleMedium, color = colors.primary)
                OutlinedButton(onClick = { runAction { it.stopDisplayShare(); 0 } }, enabled = !busy) {
                    Text(stringResource(R.string.display_stop))
                }
                SelectionContainer { Text(active.endpoint.orEmpty(), style = type.bodyLarge) }
                val ticket = displayTicket(active)
                if (ticket != null) {
                    Text(stringResource(R.string.display_pair), style = type.bodyMedium)
                    Column(Modifier.fillMaxWidth(), horizontalAlignment = Alignment.CenterHorizontally) {
                        DisplayQr(ticket)
                        Text(active.code.orEmpty(), style = type.headlineSmall)
                    }
                    SelectionContainer { Text(ticket, style = type.bodySmall) }
                } else {
                    Text(stringResource(R.string.display_paired), style = type.bodyMedium)
                }
            }
            if (error != 0) Text(stringResource(error), color = colors.error)
            state?.devices?.forEach { device ->
                HorizontalDivider()
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Column(Modifier.weight(1f)) {
                        Text(device.name, style = type.titleSmall)
                        Text(device.id, style = type.bodySmall)
                    }
                    TextButton(onClick = { revoke = device }, enabled = !busy) {
                        Text(stringResource(R.string.display_revoke), color = colors.error)
                    }
                }
            }
        }
    }
    revoke?.let { device ->
        AlertDialog(onDismissRequest = { revoke = null },
            title = { Text(stringResource(R.string.display_revoke)) },
            text = { Text(stringResource(R.string.display_confirm, device.name)) },
            confirmButton = { TextButton(onClick = {
                revoke = null
                runAction { it.revokeDisplay(device.id); 0 }
            }) { Text(stringResource(R.string.display_revoke)) } },
            dismissButton = { TextButton(onClick = { revoke = null }) { Text(stringResource(R.string.action_cancel)) } })
    }
}
