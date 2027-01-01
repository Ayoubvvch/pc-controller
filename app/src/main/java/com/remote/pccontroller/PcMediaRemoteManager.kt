package com.remote.pccontroller

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.service.quicksettings.TileService
import android.support.v4.media.MediaMetadataCompat
import android.support.v4.media.session.MediaSessionCompat
import android.support.v4.media.session.PlaybackStateCompat
import androidx.core.app.NotificationCompat
import androidx.media.VolumeProviderCompat
import androidx.media.app.NotificationCompat.MediaStyle
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONObject
import java.io.IOException

/**
 * Manages Option 1 (MediaSession + VolumeProviderCompat for hardware volume keys outside the app
 * and with the screen off) + Option 3 (lock-screen & notification shade quick controls).
 */
object PcMediaRemoteManager {
    const val CHANNEL_ID = "pc_media_remote_channel"
    const val NOTIFICATION_ID = 1002
    private const val PREF_ENABLED = "pc_media_remote_enabled"
    private const val VOL_STEP = 5

    const val ACTION_MEDIA_PREV = "com.remote.pccontroller.MEDIA_PREV"
    const val ACTION_MEDIA_PLAY_PAUSE = "com.remote.pccontroller.MEDIA_PLAY_PAUSE"
    const val ACTION_MEDIA_NEXT = "com.remote.pccontroller.MEDIA_NEXT"
    const val ACTION_MEDIA_MUTE = "com.remote.pccontroller.MEDIA_MUTE"
    const val ACTION_MEDIA_OFF = "com.remote.pccontroller.MEDIA_OFF"
    const val ACTION_MEDIA_ENABLE = "com.remote.pccontroller.MEDIA_ENABLE"
    const val ACTION_MEDIA_TOGGLE = "com.remote.pccontroller.MEDIA_TOGGLE"

    private val mainHandler = Handler(Looper.getMainLooper())
    private var mediaSession: MediaSessionCompat? = null
    private var volumeProvider: VolumeProviderCompat? = null
    private var pendingVolumeRunnable: Runnable? = null

    @Volatile var currentVolume: Int = 50
        private set
    @Volatile var isMuted: Boolean = false
        private set
    @Volatile var currentLabel: String = "PC TikTok Remote"
        private set
    @Volatile private var activeFlag: Boolean = false

    fun isEnabled(context: Context): Boolean =
        PcOutboxSyncEngine.prefs(context).getBoolean(PREF_ENABLED, false)

    fun setEnabled(context: Context, enable: Boolean) {
        val appCtx = context.applicationContext
        PcOutboxSyncEngine.prefs(appCtx).edit().putBoolean(PREF_ENABLED, enable).apply()
        if (enable) {
            PcBackgroundService.start(appCtx)
            enableInternal(appCtx)
        } else {
            disableInternal(appCtx)
        }
        requestTileRefresh(appCtx)
    }

    fun toggle(context: Context): Boolean {
        val next = !isEnabled(context)
        setEnabled(context, next)
        return next
    }

    fun restoreIfEnabled(context: Context) {
        val appCtx = context.applicationContext
        if (isEnabled(appCtx)) {
            enableInternal(appCtx)
        }
    }

    fun onVolumeObserved(context: Context, volume: Int, muted: Boolean) {
        val clamped = volume.coerceIn(0, 100)
        val changed = clamped != currentVolume || muted != isMuted
        currentVolume = clamped
        isMuted = muted
        if (!activeFlag) return
        if (changed) {
            val appCtx = context.applicationContext
            mainHandler.post {
                if (!activeFlag) return@post
                volumeProvider?.currentVolume = clamped
                updateMetadataAndState()
                updateNotification(appCtx)
                requestTileRefresh(appCtx)
            }
        }
    }

    fun onSourceObserved(context: Context, label: String) {
        val clean = label.trim()
        if (clean.isEmpty() || clean == currentLabel) return
        currentLabel = clean
        if (!activeFlag) return
        val appCtx = context.applicationContext
        mainHandler.post {
            if (!activeFlag) return@post
            updateMetadataAndState()
            updateNotification(appCtx)
        }
    }

    fun handleServiceAction(context: Context, action: String?): Boolean {
        val appCtx = context.applicationContext
        return when (action) {
            ACTION_MEDIA_PREV -> { sendTikTokAction(appCtx, "prev"); true }
            ACTION_MEDIA_PLAY_PAUSE -> { sendTikTokAction(appCtx, "play_pause"); true }
            ACTION_MEDIA_NEXT -> { sendTikTokAction(appCtx, "next"); true }
            ACTION_MEDIA_MUTE -> { togglePcMute(appCtx); true }
            ACTION_MEDIA_OFF -> { setEnabled(appCtx, false); true }
            ACTION_MEDIA_ENABLE -> { setEnabled(appCtx, true); true }
            ACTION_MEDIA_TOGGLE -> { toggle(appCtx); true }
            else -> false
        }
    }

    fun releaseSession() {
        mainHandler.post {
            pendingVolumeRunnable?.let { mainHandler.removeCallbacks(it) }
            pendingVolumeRunnable = null
            activeFlag = false
            try {
                mediaSession?.isActive = false
                mediaSession?.release()
            } catch (_: Exception) {}
            mediaSession = null
            volumeProvider = null
        }
    }

    private fun enableInternal(context: Context) {
        createChannel(context)
        mainHandler.post {
            activeFlag = true
            ensureSession(context)
            volumeProvider?.currentVolume = currentVolume
            updateMetadataAndState()
            mediaSession?.isActive = true
            updateNotification(context)
            requestTileRefresh(context)
        }
        syncVolumeFromPc(context)
    }

    private fun disableInternal(context: Context) {
        mainHandler.post {
            pendingVolumeRunnable?.let { mainHandler.removeCallbacks(it) }
            pendingVolumeRunnable = null
            activeFlag = false
            try {
                mediaSession?.isActive = false
                mediaSession?.release()
            } catch (_: Exception) {}
            mediaSession = null
            volumeProvider = null
            try {
                val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
                nm?.cancel(NOTIFICATION_ID)
            } catch (_: Exception) {}
            requestTileRefresh(context)
        }
    }

    private fun ensureSession(context: Context) {
        if (mediaSession != null) return
        val session = MediaSessionCompat(context, "PCRemoteMediaSession")
        @Suppress("DEPRECATION")
        session.setFlags(
            MediaSessionCompat.FLAG_HANDLES_MEDIA_BUTTONS or
                MediaSessionCompat.FLAG_HANDLES_TRANSPORT_CONTROLS
        )
        session.setCallback(object : MediaSessionCompat.Callback() {
            override fun onPlay() { sendTikTokAction(context, "play_pause") }
            override fun onPause() { sendTikTokAction(context, "play_pause") }
            override fun onSkipToNext() { sendTikTokAction(context, "next") }
            override fun onSkipToPrevious() { sendTikTokAction(context, "prev") }
            override fun onStop() { setEnabled(context, false) }
        }, mainHandler)

        val vp = object : VolumeProviderCompat(VOLUME_CONTROL_ABSOLUTE, 100, currentVolume) {
            override fun onAdjustVolume(direction: Int) {
                if (direction == 0) return
                val next = (currentVolume + if (direction > 0) VOL_STEP else -VOL_STEP).coerceIn(0, 100)
                applyLocalVolumeAndSend(context, next)
            }

            override fun onSetVolumeTo(volume: Int) {
                applyLocalVolumeAndSend(context, volume.coerceIn(0, 100))
            }
        }
        session.setPlaybackToRemote(vp)
        mediaSession = session
        volumeProvider = vp
    }

    private fun applyLocalVolumeAndSend(context: Context, target: Int) {
        val clamped = target.coerceIn(0, 100)
        currentVolume = clamped
        isMuted = false
        mainHandler.post {
            volumeProvider?.currentVolume = clamped
            updateMetadataAndState()
            updateNotification(context)
            requestTileRefresh(context)
        }
        scheduleVolumePost(context, clamped)
    }

    private fun scheduleVolumePost(context: Context, target: Int) {
        pendingVolumeRunnable?.let { mainHandler.removeCallbacks(it) }
        val r = Runnable { sendVolumeToPc(context, target) }
        pendingVolumeRunnable = r
        mainHandler.postDelayed(r, 45)
    }

    private fun updateMetadataAndState() {
        val session = mediaSession ?: return
        val subtitle = if (isMuted) "PC Muted • Vol keys control PC" else "Volume ${currentVolume}% • Vol keys control PC"
        session.setMetadata(
            MediaMetadataCompat.Builder()
                .putString(MediaMetadataCompat.METADATA_KEY_TITLE, currentLabel)
                .putString(MediaMetadataCompat.METADATA_KEY_ARTIST, subtitle)
                .putString(MediaMetadataCompat.METADATA_KEY_ALBUM, "PC Controller")
                .build()
        )
        session.setPlaybackState(
            PlaybackStateCompat.Builder()
                .setActions(
                    PlaybackStateCompat.ACTION_PLAY_PAUSE or
                        PlaybackStateCompat.ACTION_PLAY or
                        PlaybackStateCompat.ACTION_PAUSE or
                        PlaybackStateCompat.ACTION_SKIP_TO_NEXT or
                        PlaybackStateCompat.ACTION_SKIP_TO_PREVIOUS or
                        PlaybackStateCompat.ACTION_STOP
                )
                .setState(PlaybackStateCompat.STATE_PLAYING, PlaybackStateCompat.PLAYBACK_POSITION_UNKNOWN, 1.0f)
                .build()
        )
    }

    private fun createChannel(context: Context) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(
                CHANNEL_ID,
                "PC Media & Volume Controls",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "Hardware volume routing and quick TikTok/PC media controls"
                setShowBadge(false)
                lockscreenVisibility = Notification.VISIBILITY_PUBLIC
            }
            val nm = context.getSystemService(NotificationManager::class.java)
            nm?.createNotificationChannel(ch)
        }
    }

    private fun serviceActionPendingIntent(context: Context, requestCode: Int, action: String): PendingIntent {
        val intent = Intent(context, PcBackgroundService::class.java).apply { this.action = action }
        return PendingIntent.getService(
            context,
            requestCode,
            intent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
    }

    private fun updateNotification(context: Context) {
        if (!activeFlag) return
        val session = mediaSession ?: return
        val openIntent = Intent(context, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val openPi = PendingIntent.getActivity(
            context, 200, openIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val volText = if (isMuted) "PC Muted • Hardware keys active" else "PC Volume ${currentVolume}% • Hardware keys active"
        val notif = NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_hw_volume)
            .setContentTitle(currentLabel)
            .setContentText(volText)
            .setSubText("HW Vol ON")
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openPi)
            .addAction(R.drawable.ic_media_prev, "Prev", serviceActionPendingIntent(context, 201, ACTION_MEDIA_PREV))
            .addAction(R.drawable.ic_media_play_pause, "Play/Pause", serviceActionPendingIntent(context, 202, ACTION_MEDIA_PLAY_PAUSE))
            .addAction(R.drawable.ic_media_next, "Next", serviceActionPendingIntent(context, 203, ACTION_MEDIA_NEXT))
            .addAction(R.drawable.ic_media_mute, if (isMuted) "Unmute" else "Mute", serviceActionPendingIntent(context, 204, ACTION_MEDIA_MUTE))
            .addAction(R.drawable.ic_close, "Off", serviceActionPendingIntent(context, 205, ACTION_MEDIA_OFF))
            .setStyle(
                MediaStyle()
                    .setMediaSession(session.sessionToken)
                    .setShowActionsInCompactView(0, 1, 2)
            )
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setCategory(NotificationCompat.CATEGORY_TRANSPORT)
            .build()

        try {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
            nm?.notify(NOTIFICATION_ID, notif)
        } catch (_: Exception) {}
    }

    private fun syncVolumeFromPc(context: Context) {
        val base = PcOutboxSyncEngine.getBaseUrl(context).trimEnd('/')
        if (base.isEmpty()) return
        val client = PcOutboxSyncEngine.getSharedControlClient(context)
        val req = Request.Builder().url("$base/api/volume").get().build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                response.use { res ->
                    val raw = res.body?.string().orEmpty()
                    if (res.isSuccessful && raw.isNotBlank()) {
                        try {
                            val obj = JSONObject(raw)
                            onVolumeObserved(context, obj.optInt("volume", currentVolume), obj.optBoolean("muted", false))
                        } catch (_: Exception) {}
                    }
                }
            }
        })
    }

    private fun sendVolumeToPc(context: Context, target: Int) {
        val base = PcOutboxSyncEngine.getBaseUrl(context).trimEnd('/')
        if (base.isEmpty()) return
        val client = PcOutboxSyncEngine.getSharedControlClient(context)
        val body = JSONObject().put("volume", target.coerceIn(0, 100))
        val req = Request.Builder()
            .url("$base/api/volume")
            .post(body.toString().toRequestBody("application/json".toMediaType()))
            .build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                response.use { res ->
                    val raw = res.body?.string().orEmpty()
                    if (res.isSuccessful && raw.isNotBlank()) {
                        try {
                            val obj = JSONObject(raw)
                            onVolumeObserved(context, obj.optInt("volume", target), obj.optBoolean("muted", false))
                        } catch (_: Exception) {}
                    }
                }
            }
        })
    }

    private fun togglePcMute(context: Context) {
        val base = PcOutboxSyncEngine.getBaseUrl(context).trimEnd('/')
        if (base.isEmpty()) return
        val client = PcOutboxSyncEngine.getSharedControlClient(context)
        val body = JSONObject().put("mute", true)
        val req = Request.Builder()
            .url("$base/api/volume")
            .post(body.toString().toRequestBody("application/json".toMediaType()))
            .build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                response.use { res ->
                    val raw = res.body?.string().orEmpty()
                    if (res.isSuccessful && raw.isNotBlank()) {
                        try {
                            val obj = JSONObject(raw)
                            onVolumeObserved(context, obj.optInt("volume", currentVolume), obj.optBoolean("muted", !isMuted))
                        } catch (_: Exception) {}
                    }
                }
            }
        })
    }

    private fun sendTikTokAction(context: Context, action: String) {
        val base = PcOutboxSyncEngine.getBaseUrl(context).trimEnd('/')
        if (base.isEmpty()) return
        val client = PcOutboxSyncEngine.getSharedControlClient(context)
        val body = JSONObject().put("action", action)
        val req = Request.Builder()
            .url("$base/api/tiktok/action")
            .post(body.toString().toRequestBody("application/json".toMediaType()))
            .build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                response.use { res ->
                    val raw = res.body?.string().orEmpty()
                    if (res.isSuccessful && raw.isNotBlank()) {
                        try {
                            val obj = JSONObject(raw)
                            if (obj.has("volume")) {
                                onVolumeObserved(context, obj.optInt("volume", currentVolume), obj.optBoolean("pc_muted", isMuted))
                            }
                        } catch (_: Exception) {}
                    }
                }
            }
        })
    }

    private fun requestTileRefresh(context: Context) {
        try {
            TileService.requestListeningState(context, ComponentName(context, PcVolumeTileService::class.java))
        } catch (_: Exception) {}
    }
}
