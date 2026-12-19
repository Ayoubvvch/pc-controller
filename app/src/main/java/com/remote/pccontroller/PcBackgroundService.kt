package com.remote.pccontroller

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.util.concurrent.atomic.AtomicBoolean

class PcBackgroundService : Service() {

    companion object {
        const val CHANNEL_ID = "pc_remote_bg_channel"
        const val NOTIFICATION_ID = 1001
        private const val ACTION_NUDGE = "com.remote.pccontroller.ACTION_NUDGE_SYNC"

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
            activeInstance?.wakeSyncLoop()
        }
    }

    private val running = AtomicBoolean(false)
    private val syncLock = Object()
    private var syncThread: Thread? = null
    private var connectivityManager: ConnectivityManager? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private var lastSubtitle: String = ""

    private val longPollClient: OkHttpClient by lazy {
        PcOutboxSyncEngine.buildAuthedClient(this, connectSec = 5, readSec = 28, writeSec = 10)
    }

    override fun onCreate() {
        super.onCreate()
        activeInstance = this
        isServiceRunning.set(true)
        createNotificationChannel()
        registerWifiCallback()
        startSyncWorker()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val subtitle = if (lastSubtitle.isNotEmpty()) lastSubtitle else "Instant PC -> Phone file & clipboard sync"
        startForeground(NOTIFICATION_ID, buildNotification(subtitle))
        if (intent?.action == ACTION_NUDGE) {
            wakeSyncLoop()
        }
        return START_STICKY
    }

    override fun onDestroy() {
        running.set(false)
        isServiceRunning.set(false)
        activeInstance = null
        wakeSyncLoop()
        unregisterWifiCallback()
        try {
            syncThread?.interrupt()
        } catch (_: Exception) {}
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    fun wakeSyncLoop() {
        synchronized(syncLock) {
            syncLock.notifyAll()
        }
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

    private fun runOutboxLongPollLoop() {
        var lastVersion = 0L
        var consecutiveFailures = 0

        while (running.get()) {
            try {
                val token = PcOutboxSyncEngine.getAuthToken(this)
                if (token.isNullOrEmpty()) {
                    updateSubtitleIfChanged("Open app to pair with your PC")
                    sleepInterruptible(5000L)
                    continue
                }

                if (!PcOutboxSyncEngine.isLocalNetworkAvailable(this)) {
                    updateSubtitleIfChanged("Waiting for Wi-Fi connection...")
                    sleepInterruptible(60000L)
                    continue
                }

                val url = "${PcOutboxSyncEngine.getBaseUrl(this)}/api/outbox/wait?version=$lastVersion&wait=18"
                val req = Request.Builder().url(url).get().build()

                longPollClient.newCall(req).execute().use { resp ->
                    if (resp.code == 401) {
                        updateSubtitleIfChanged("Device unpaired • Open app to pair")
                        sleepInterruptible(15000L)
                        return@use
                    }
                    if (!resp.isSuccessful) {
                        consecutiveFailures++
                        sleepInterruptible(minOf(15000L, 3000L * consecutiveFailures))
                        return@use
                    }

                    val body = resp.body?.string() ?: ""
                    consecutiveFailures = 0
                    updateSubtitleIfChanged("Connected on LAN • Instant background receive")
                    PhotoVaultSyncEngine.maybeTriggerAutoSync(this, force = false)

                    if (body.isNotEmpty()) {
                        val json = JSONObject(body)
                        val ver = json.optLong("version", lastVersion)
                        lastVersion = ver
                        val items = json.optJSONArray("items")
                        if (items != null && items.length() > 0) {
                            PcOutboxSyncEngine.processOutboxJsonArray(this, items)
                        }
                    }
                }
            } catch (_: InterruptedException) {
                if (!running.get()) break
            } catch (_: Exception) {
                consecutiveFailures++
                if (consecutiveFailures == 1 || consecutiveFailures % 4 == 0) {
                    val prevIp = PcOutboxSyncEngine.prefs(this).getString("pc_ip", "")
                    val found = PcOutboxSyncEngine.discoverPcIpUdp(this)
                    if (!found.isNullOrEmpty() && found != prevIp) {
                        consecutiveFailures = 0
                        continue
                    }
                }
                if (consecutiveFailures >= 2) {
                    updateSubtitleIfChanged("Waiting for PC on Wi-Fi...")
                }
                sleepInterruptible(minOf(15000L, 3000L * consecutiveFailures))
            }
        }
    }

    private fun sleepInterruptible(ms: Long) {
        synchronized(syncLock) {
            if (!running.get()) return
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
                    wakeSyncLoop()
                }

                override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                    if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
                        wakeSyncLoop()
                    }
                }
            }
            networkCallback = cb
            val req = NetworkRequest.Builder()
                .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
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
                description = "Receives shared files from your Windows PC instantly in the background"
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
