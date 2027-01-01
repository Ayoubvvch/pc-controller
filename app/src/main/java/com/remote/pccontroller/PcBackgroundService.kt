package com.remote.pccontroller

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import androidx.core.app.NotificationCompat
import okhttp3.Call
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

class PcBackgroundService : Service() {

    companion object {
        const val CHANNEL_ID = "pc_remote_bg_channel"
        const val NOTIFICATION_ID = 1001
        private const val ACTION_NUDGE = "com.remote.pccontroller.ACTION_NUDGE_SYNC"
        private const val LONG_POLL_WAIT_SEC = 90
        private const val UDP_DISCOVERY_COOLDOWN_MS = 10 * 60 * 1000L
        private const val SCREEN_ON_RETRY_MIN_AGE_MS = 60 * 1000L

        private val isServiceRunning = AtomicBoolean(false)
        @Volatile
        private var activeInstance: PcBackgroundService? = null

        fun start(context: Context) {
            val appCtx = context.applicationContext
            val intent = Intent(appCtx, PcBackgroundService::class.java)
            try {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    appCtx.startForegroundService(intent)
                } else {
                    appCtx.startService(intent)
                }
            } catch (_: Exception) {}
        }

        fun stop(context: Context) {
            val appCtx = context.applicationContext
            try {
                appCtx.stopService(Intent(appCtx, PcBackgroundService::class.java))
            } catch (_: Exception) {}
        }

        fun nudge() {
            activeInstance?.wakeSyncLoop(resetBackoff = true)
        }

        fun onConnectionModeChanged() {
            val svc = activeInstance ?: return
            svc.cancelActiveCall()
            svc.wakeSyncLoop(resetBackoff = true)
        }
    }

    private val running = AtomicBoolean(false)
    private val syncLock = Object()
    private val wasWifiConnected = AtomicBoolean(false)
    private val isScreenInteractive = AtomicBoolean(true)
    private val lastNetworkHandle = AtomicLong(0L)
    private val lastAttemptMs = AtomicLong(0L)
    private val lastUdpDiscoveryMs = AtomicLong(0L)
    private val resetBackoffFlag = AtomicBoolean(false)

    @Volatile
    private var activeCall: Call? = null
    private var syncThread: Thread? = null
    private var connectivityManager: ConnectivityManager? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private var powerReceiver: BroadcastReceiver? = null
    private var lastSubtitle: String = ""

    private val longPollClient: OkHttpClient by lazy {
        PcOutboxSyncEngine.buildAuthedClient(this, connectSec = 5, readSec = LONG_POLL_WAIT_SEC + 25L, writeSec = 10)
    }

    override fun onCreate() {
        super.onCreate()
        activeInstance = this
        isServiceRunning.set(true)
        try {
            val pm = getSystemService(Context.POWER_SERVICE) as? PowerManager
            isScreenInteractive.set(pm?.isInteractive ?: true)
        } catch (_: Exception) {}
        wasWifiConnected.set(PcOutboxSyncEngine.isLocalNetworkAvailable(this))

        createNotificationChannel()
        registerWifiCallback()
        registerPowerReceiver()
        BluetoothTunnelManager.registerStateReceiver(this) { isReadyEvent ->
            val mode = PcOutboxSyncEngine.getConnectionMode(this)
            if (mode == PcOutboxSyncEngine.MODE_WIFI) return@registerStateReceiver
            if (!isReadyEvent) {
                if (PcOutboxSyncEngine.getActiveTransport() == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
                    cancelActiveCall()
                }
            }
            wakeSyncLoop(resetBackoff = isReadyEvent)
        }
        PhotoVaultSyncEngine.registerMediaObserver(this)
        PcMediaRemoteManager.restoreIfEnabled(this)
        startSyncWorker()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val subtitle = if (lastSubtitle.isNotEmpty()) lastSubtitle else "Zero-drain background sync ready"
        startForeground(NOTIFICATION_ID, buildNotification(subtitle))
        val act = intent?.action
        if (act == ACTION_NUDGE) {
            wakeSyncLoop(resetBackoff = true)
        } else if (PcMediaRemoteManager.handleServiceAction(this, act)) {
            return START_STICKY
        }
        return START_STICKY
    }

    override fun onDestroy() {
        running.set(false)
        isServiceRunning.set(false)
        activeInstance = null
        PcMediaRemoteManager.releaseSession()
        cancelActiveCall()
        try { longPollClient.dispatcher.cancelAll() } catch (_: Exception) {}
        try { longPollClient.connectionPool.evictAll() } catch (_: Exception) {}
        wakeSyncLoop(resetBackoff = false)
        unregisterWifiCallback()
        unregisterPowerReceiver()
        BluetoothTunnelManager.unregisterStateReceiver()
        BluetoothTunnelManager.disconnect()
        PhotoVaultSyncEngine.unregisterMediaObserver(this)
        try { syncThread?.interrupt() } catch (_: Exception) {}
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    fun wakeSyncLoop(resetBackoff: Boolean = false) {
        if (resetBackoff) {
            resetBackoffFlag.set(true)
        }
        synchronized(syncLock) {
            syncLock.notifyAll()
        }
    }

    private fun cancelActiveCall() {
        try { activeCall?.cancel() } catch (_: Exception) {}
        activeCall = null
    }

    private fun startSyncWorker() {
        if (!running.compareAndSet(false, true)) return
        syncThread = Thread({
            runOutboxLongPollLoop()
        }, "PCControllerOutboxSync").apply {
            isDaemon = true
            start()
        }
    }

    private fun computeBackoffMs(failures: Int): Long {
        val screenOn = isScreenInteractive.get()
        val steps = if (screenOn) {
            longArrayOf(15_000L, 30_000L, 60_000L, 120_000L, 300_000L)
        } else {
            longArrayOf(30_000L, 60_000L, 120_000L, 300_000L, 600_000L)
        }
        val idx = (failures - 1).coerceIn(0, steps.lastIndex)
        return steps[idx]
    }

    private fun runOutboxLongPollLoop() {
        var lastVersion = 0L
        var lastVaultOpsVer = 0L
        var consecutiveFailures = 0
        var didVaultSyncOnThisConnect = false
        var wifiCooldownUntilMs = 0L
        var activeLoopTransport = ""

        while (running.get()) {
            try {
                if (resetBackoffFlag.getAndSet(false)) {
                    consecutiveFailures = 0
                    wifiCooldownUntilMs = 0L
                }

                // TRUE ZERO-WAKEUP PARK: wait indefinitely until paired (MainActivity calls nudge())
                val token = PcOutboxSyncEngine.getAuthToken(this)
                if (token.isNullOrEmpty()) {
                    didVaultSyncOnThisConnect = false
                    lastVaultOpsVer = 0L
                    updateSubtitleIfChanged("Open app to pair with your PC")
                    sleepIndefinitely()
                    continue
                }

                val mode = PcOutboxSyncEngine.getConnectionMode(this)
                val wifiReady = (mode != PcOutboxSyncEngine.MODE_BLUETOOTH) && PcOutboxSyncEngine.isLocalNetworkAvailable(this)
                val btReady = (mode != PcOutboxSyncEngine.MODE_WIFI) && BluetoothTunnelManager.isReadyToAttempt(this)

                if (!wifiReady && !btReady) {
                    didVaultSyncOnThisConnect = false
                    lastVaultOpsVer = 0L
                    activeLoopTransport = ""
                    val msg = when {
                        mode == PcOutboxSyncEngine.MODE_BLUETOOTH && !BluetoothTunnelManager.isConfigured(this) ->
                            "Select paired PC in Bluetooth settings"
                        mode == PcOutboxSyncEngine.MODE_BLUETOOTH ->
                            "Waiting for phone Bluetooth..."
                        BluetoothTunnelManager.isConfigured(this) ->
                            "Waiting for Wi-Fi or Bluetooth..."
                        else -> "Waiting for Wi-Fi connection..."
                    }
                    updateSubtitleIfChanged(msg)
                    sleepIndefinitely()
                    continue
                }

                val nowMs = System.currentTimeMillis()
                val chosenTransport = when (mode) {
                    PcOutboxSyncEngine.MODE_BLUETOOTH -> PcOutboxSyncEngine.TRANSPORT_BLUETOOTH
                    PcOutboxSyncEngine.MODE_WIFI -> PcOutboxSyncEngine.TRANSPORT_WIFI
                    else -> {
                        if (wifiReady && (nowMs >= wifiCooldownUntilMs || !btReady)) {
                            PcOutboxSyncEngine.TRANSPORT_WIFI
                        } else {
                            PcOutboxSyncEngine.TRANSPORT_BLUETOOTH
                        }
                    }
                }
                activeLoopTransport = chosenTransport
                lastAttemptMs.set(nowMs)

                val baseUrl = if (chosenTransport == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
                    // Establish RFCOMM cleanly before issuing HTTP long-poll
                    BluetoothTunnelManager.ensureConnectedSync(this)
                    BluetoothTunnelManager.getProxyBaseUrl(this)
                } else {
                    PcOutboxSyncEngine.getWifiBaseUrl(this)
                }

                val url = "$baseUrl/api/outbox/wait?version=$lastVersion&vault_ops_ver=$lastVaultOpsVer&wait=$LONG_POLL_WAIT_SEC"
                val req = Request.Builder().url(url).get().build()
                val call = longPollClient.newCall(req)
                activeCall = call

                call.execute().use { resp ->
                    if (resp.code == 401) {
                        didVaultSyncOnThisConnect = false
                        updateSubtitleIfChanged("Device unpaired • Open app to pair")
                        sleepIndefinitely()
                        return@use
                    }
                    if (!resp.isSuccessful) {
                        consecutiveFailures++
                        sleepInterruptible(computeBackoffMs(consecutiveFailures))
                        return@use
                    }

                    val body = resp.body?.string() ?: ""
                    val latestMode = PcOutboxSyncEngine.getConnectionMode(this)
                    // If user switched connection mode while this long-poll was open, ignore stale result
                    if ((latestMode == PcOutboxSyncEngine.MODE_BLUETOOTH && chosenTransport != PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) ||
                        (latestMode == PcOutboxSyncEngine.MODE_WIFI && chosenTransport != PcOutboxSyncEngine.TRANSPORT_WIFI)) {
                        return@use
                    }
                    consecutiveFailures = 0
                    PcOutboxSyncEngine.setActiveTransport(chosenTransport)
                    if (chosenTransport == PcOutboxSyncEngine.TRANSPORT_WIFI) {
                        wifiCooldownUntilMs = 0L
                        // Free Bluetooth radio when Wi-Fi is healthy in Auto mode
                        if (latestMode == PcOutboxSyncEngine.MODE_AUTO && BluetoothTunnelManager.isConnected()) {
                            BluetoothTunnelManager.disconnect()
                        }
                        updateSubtitleIfChanged("Connected • Wi-Fi instant receive")
                        // Check PhotoVault only over Wi-Fi once per connect session
                        if (!didVaultSyncOnThisConnect) {
                            didVaultSyncOnThisConnect = true
                            PhotoVaultSyncEngine.maybeTriggerAutoSync(this, force = false)
                        }
                    } else {
                        updateSubtitleIfChanged("Connected • Bluetooth instant receive")
                    }

                    if (body.isNotEmpty()) {
                        val json = JSONObject(body)
                        val ver = json.optLong("version", lastVersion)
                        lastVersion = ver
                        val opsVer = json.optLong("vault_ops_version", lastVaultOpsVer)
                        val vaultOpsPending = json.optInt("vault_ops_pending", 0)
                        val opsChanged = opsVer != lastVaultOpsVer
                        lastVaultOpsVer = opsVer
                        val items = json.optJSONArray("items")
                        if (items != null && items.length() > 0) {
                            PcOutboxSyncEngine.processOutboxJsonArray(this, items)
                        }
                        // PhotoVault 2-way sync runs over Wi-Fi only
                        if (chosenTransport == PcOutboxSyncEngine.TRANSPORT_WIFI && vaultOpsPending > 0 && opsChanged) {
                            PhotoVaultSyncEngine.processPendingPcOpsAsync(this)
                        }
                    }
                }
            } catch (_: InterruptedException) {
                if (!running.get()) break
            } catch (_: Exception) {
                if (!running.get()) break
                val mode = PcOutboxSyncEngine.getConnectionMode(this)
                val wifiReady = (mode != PcOutboxSyncEngine.MODE_BLUETOOTH) && PcOutboxSyncEngine.isLocalNetworkAvailable(this)
                val btReady = (mode != PcOutboxSyncEngine.MODE_WIFI) && BluetoothTunnelManager.isReadyToAttempt(this)

                if (!wifiReady && !btReady) {
                    didVaultSyncOnThisConnect = false
                    lastVaultOpsVer = 0L
                    updateSubtitleIfChanged(if (mode == PcOutboxSyncEngine.MODE_BLUETOOTH) "Waiting for phone Bluetooth..." else "Waiting for Wi-Fi or Bluetooth...")
                    sleepIndefinitely()
                    continue
                }

                // In Auto mode: if Wi-Fi failed and Bluetooth is ready, fail over immediately!
                if (activeLoopTransport == PcOutboxSyncEngine.TRANSPORT_WIFI) {
                    val now = System.currentTimeMillis()
                    val lastUdp = lastUdpDiscoveryMs.get()
                    if (wifiReady && (consecutiveFailures == 0 || (now - lastUdp) >= UDP_DISCOVERY_COOLDOWN_MS)) {
                        lastUdpDiscoveryMs.set(now)
                        val prevIp = PcOutboxSyncEngine.prefs(this).getString("pc_ip", "")
                        val found = PcOutboxSyncEngine.discoverPcIpUdp(this)
                        if (!found.isNullOrEmpty() && found != prevIp) {
                            consecutiveFailures = 0
                            continue
                        }
                    }
                    if (mode == PcOutboxSyncEngine.MODE_AUTO && btReady) {
                        wifiCooldownUntilMs = System.currentTimeMillis() + 120_000L
                        didVaultSyncOnThisConnect = false
                        updateSubtitleIfChanged("Wi-Fi unreachable • Switching to Bluetooth...")
                        continue
                    }
                } else if (activeLoopTransport == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
                    if (!BluetoothTunnelManager.isConnected() || consecutiveFailures >= 1) {
                        BluetoothTunnelManager.disconnect()
                    }
                    if (mode == PcOutboxSyncEngine.MODE_AUTO && wifiReady && System.currentTimeMillis() >= wifiCooldownUntilMs) {
                        continue
                    }
                }

                consecutiveFailures++
                didVaultSyncOnThisConnect = false
                lastVaultOpsVer = 0L

                if (consecutiveFailures >= 2) {
                    val label = if (activeLoopTransport == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
                        "PC Bluetooth offline • Low-power standby"
                    } else {
                        "PC offline • Low-power standby"
                    }
                    updateSubtitleIfChanged(label)
                }
                sleepInterruptible(computeBackoffMs(consecutiveFailures))
            } finally {
                activeCall = null
            }
        }
    }

    private fun sleepIndefinitely() {
        synchronized(syncLock) {
            if (!running.get() || resetBackoffFlag.get()) return
            try {
                syncLock.wait()
            } catch (_: InterruptedException) {}
        }
    }

    private fun sleepInterruptible(ms: Long) {
        if (ms <= 0L) return
        synchronized(syncLock) {
            if (!running.get() || resetBackoffFlag.get()) return
            try {
                syncLock.wait(ms)
            } catch (_: InterruptedException) {}
        }
    }

    private fun registerWifiCallback() {
        try {
            val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
            connectivityManager = cm
            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) {
                    val handle = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) network.networkHandle else network.hashCode().toLong()
                    val wasConnected = wasWifiConnected.getAndSet(true)
                    val prevHandle = lastNetworkHandle.getAndSet(handle)
                    // Wake ONLY when transitioning from offline -> Wi-Fi or switching to a different Wi-Fi network
                    if (!wasConnected || handle != prevHandle) {
                        lastUdpDiscoveryMs.set(0L)
                        if (PcOutboxSyncEngine.getConnectionMode(this@PcBackgroundService) != PcOutboxSyncEngine.MODE_BLUETOOTH) {
                            if (PcOutboxSyncEngine.getActiveTransport() == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
                                cancelActiveCall()
                            }
                            wakeSyncLoop(resetBackoff = true)
                        }
                    }
                }

                override fun onLost(network: Network) {
                    val stillLocal = PcOutboxSyncEngine.isLocalNetworkAvailable(this@PcBackgroundService)
                    if (!stillLocal) {
                        wasWifiConnected.set(false)
                        lastNetworkHandle.set(0L)
                        val mode = PcOutboxSyncEngine.getConnectionMode(this@PcBackgroundService)
                        if (mode != PcOutboxSyncEngine.MODE_BLUETOOTH) {
                            cancelActiveCall()
                            if (mode == PcOutboxSyncEngine.MODE_AUTO && BluetoothTunnelManager.isReadyToAttempt(this@PcBackgroundService)) {
                                wakeSyncLoop(resetBackoff = true)
                            } else {
                                updateSubtitleIfChanged("Waiting for Wi-Fi connection...")
                            }
                        }
                    }
                }
                // Intentionally NO onCapabilitiesChanged() wakeups — avoids RSSI signal fluctuations breaking backoff!
            }
            networkCallback = cb
            val req = NetworkRequest.Builder()
                .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
                .build()
            cm.registerNetworkCallback(req, cb)
        } catch (_: Exception) {}
    }

    private fun unregisterWifiCallback() {
        try {
            val cb = networkCallback ?: return
            connectivityManager?.unregisterNetworkCallback(cb)
        } catch (_: Exception) {}
    }

    private fun registerPowerReceiver() {
        try {
            val filter = IntentFilter().apply {
                addAction(Intent.ACTION_SCREEN_ON)
                addAction(Intent.ACTION_SCREEN_OFF)
                addAction(Intent.ACTION_POWER_CONNECTED)
            }
            val rx = object : BroadcastReceiver() {
                override fun onReceive(context: Context, intent: Intent?) {
                    when (intent?.action) {
                        Intent.ACTION_SCREEN_ON -> {
                            isScreenInteractive.set(true)
                            // Gentle wakeup only if we've been parked in offline backoff >= 60s
                            val age = System.currentTimeMillis() - lastAttemptMs.get()
                            val anyReady = wasWifiConnected.get() ||
                                (PcOutboxSyncEngine.getConnectionMode(this@PcBackgroundService) != PcOutboxSyncEngine.MODE_WIFI &&
                                    BluetoothTunnelManager.isReadyToAttempt(this@PcBackgroundService))
                            if (anyReady && age >= SCREEN_ON_RETRY_MIN_AGE_MS && activeCall == null) {
                                wakeSyncLoop(resetBackoff = true)
                            }
                        }
                        Intent.ACTION_SCREEN_OFF -> {
                            isScreenInteractive.set(false)
                        }
                        Intent.ACTION_POWER_CONNECTED -> {
                            if (wasWifiConnected.get()) {
                                PhotoVaultSyncEngine.maybeTriggerAutoSync(this@PcBackgroundService, force = false)
                            }
                        }
                    }
                }
            }
            powerReceiver = rx
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                registerReceiver(rx, filter, Context.RECEIVER_NOT_EXPORTED)
            } else {
                registerReceiver(rx, filter)
            }
        } catch (_: Exception) {}
    }

    private fun unregisterPowerReceiver() {
        try {
            val rx = powerReceiver ?: return
            unregisterReceiver(rx)
            powerReceiver = null
        } catch (_: Exception) {}
    }

    private fun updateSubtitleIfChanged(subtitle: String) {
        if (subtitle == lastSubtitle) return
        lastSubtitle = subtitle
        try {
            val nm = getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            nm.notify(NOTIFICATION_ID, buildNotification(subtitle))
        } catch (_: Exception) {}
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                "PC Controller Background Link",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "Receives shared files from your Windows PC instantly with ultra-low idle battery usage"
                setShowBadge(false)
            }
            val manager = getSystemService(NotificationManager::class.java)
            manager?.createNotificationChannel(channel)
        }
    }

    private fun buildNotification(subtitle: String): Notification {
        val openAppIntent = Intent(this, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val openAppPendingIntent = PendingIntent.getActivity(
            this, 0, openAppIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val sendClipboardIntent = Intent(this, SendClipboardActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val sendClipboardPendingIntent = PendingIntent.getActivity(
            this, 1, sendClipboardIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val getClipboardIntent = Intent(this, GetClipboardActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val getClipboardPendingIntent = PendingIntent.getActivity(
            this, 2, getClipboardIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_clipboard)
            .setContentTitle("💻 PC Controller")
            .setContentText(subtitle)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openAppPendingIntent)
            .addAction(R.drawable.ic_clipboard, "📋 Send Clip", sendClipboardPendingIntent)
            .addAction(R.drawable.ic_download, "📥 Get PC Clip", getClipboardPendingIntent)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .build()
    }
}
