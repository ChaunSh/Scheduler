package com.scheduler.app.data

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.Build
import com.scheduler.app.ffi.FfiDiscoveredPeer
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.withTimeoutOrNull
import java.net.Inet4Address

/** Windows advertises only IPv4 listeners. Discovery is never proof of identity. */
object LanDiscovery {
    private const val SERVICE = "_scheduler-sync._tcp."

    @Suppress("DEPRECATION")
    suspend fun find(context: Context): List<FfiDiscoveredPeer> {
        val nsd = context.getSystemService(NsdManager::class.java) ?: return emptyList()
        val queue = Channel<NsdServiceInfo>(32)
        val found = linkedMapOf<String, FfiDiscoveredPeer>()
        val listener = object : NsdManager.DiscoveryListener {
            override fun onServiceFound(info: NsdServiceInfo) {
                if (info.serviceType.trim('.') == SERVICE.trim('.')) queue.trySend(info)
            }
            override fun onDiscoveryStarted(type: String) = Unit
            override fun onServiceLost(info: NsdServiceInfo) = Unit
            override fun onDiscoveryStopped(type: String) { queue.close() }
            override fun onStopDiscoveryFailed(type: String, error: Int) { queue.close() }
            override fun onStartDiscoveryFailed(type: String, error: Int) { queue.close() }
        }
        try {
            nsd.discoverServices(SERVICE, NsdManager.PROTOCOL_DNS_SD, listener)
            withTimeoutOrNull(3500) {
                // Older Android releases support only one outstanding resolve.
                for (service in queue) {
                    if (service.serviceName in found) continue
                    val resolved = CompletableDeferred<NsdServiceInfo?>()
                    nsd.resolveService(service, object : NsdManager.ResolveListener {
                        override fun onResolveFailed(info: NsdServiceInfo, error: Int) { resolved.complete(null) }
                        override fun onServiceResolved(info: NsdServiceInfo) { resolved.complete(info) }
                    })
                    val info = withTimeoutOrNull(1400) { resolved.await() } ?: continue
                    val addresses = if (Build.VERSION.SDK_INT >= 34) info.hostAddresses else listOfNotNull(info.host)
                    val hosts = addresses.filterIsInstance<Inet4Address>()
                        .filterNot { it.isLoopbackAddress || it.isAnyLocalAddress || it.isMulticastAddress }
                        .mapNotNull { it.hostAddress }.distinct()
                    if (hosts.isEmpty() || info.port !in 1..65535) continue
                    fun field(key: String) = info.attributes[key]?.decodeToString()
                    if (field("proto") != "v1") continue
                    found[service.serviceName] = FfiDiscoveredPeer(
                        info.serviceName, hosts.first(), hosts, info.port.toUInt(), field("device_id"), field("fp"),
                    )
                }
            }
        } finally {
            queue.close()
            runCatching { nsd.stopServiceDiscovery(listener) }
        }
        return found.values.toList()
    }
}
