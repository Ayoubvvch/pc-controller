package com.remote.pccontroller

import android.app.Dialog
import android.content.Context
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.view.HapticFeedbackConstants
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.Window
import android.view.WindowManager
import android.widget.ImageButton
import android.widget.SeekBar
import android.widget.TextView
import androidx.core.view.WindowCompat
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONObject
import java.io.IOException
import kotlin.math.abs

class TikTokRemoteDialog(
    private val context: Context,
    private val client: OkHttpClient,
    private val getBaseUrl: () -> String,
    private val initialVolume: Int = 50
) {
    private val mainHandler = Handler(Looper.getMainLooper())
    @Volatile private var alive = true
    @Volatile private var currentVolume = initialVolume.coerceIn(0, 100)
    @Volatile private var isMuted = false
    @Volatile private var isUserDraggingVolume = false
    @Volatile private var lastVolumeSendMs = 0L
    @Volatile private var lastSwipeMs = 0L

    private var statusPollRunnable: Runnable? = null
    private var pulseResetRunnable: Runnable? = null

    fun show() {
        val dialog = Dialog(context, R.style.Theme_PCRemote_RemoteScreen)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_tiktok_remote)

        dialog.window?.apply {
            setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT)
            setBackgroundDrawable(ColorDrawable(Color.parseColor("#05070D")))
            clearFlags(WindowManager.LayoutParams.FLAG_FULLSCREEN)
            addFlags(WindowManager.LayoutParams.FLAG_DRAWS_SYSTEM_BAR_BACKGROUNDS)
            statusBarColor = Color.parseColor("#05070D")
            navigationBarColor = Color.parseColor("#05070D")
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                isNavigationBarContrastEnforced = false
            }
            WindowCompat.setDecorFitsSystemWindows(this, true)
            WindowCompat.getInsetsController(this, decorView).apply {
                isAppearanceLightStatusBars = false
                isAppearanceLightNavigationBars = false
            }
        }

        val swipeSurface = dialog.findViewById<View>(R.id.tiktokSwipeSurface)
        val dotStatus = dialog.findViewById<View>(R.id.dotTiktokStatus)
        val tvStatus = dialog.findViewById<TextView>(R.id.tvTiktokStatus)
        val tvPulseIcon = dialog.findViewById<TextView>(R.id.tvTiktokPulseIcon)
        val tvPulseLabel = dialog.findViewById<TextView>(R.id.tvTiktokPulseLabel)
        val btnCloseRemote = dialog.findViewById<ImageButton>(R.id.btnTiktokCloseRemote)
        val btnPrev = dialog.findViewById<TextView>(R.id.btnTiktokPrev)
        val btnNext = dialog.findViewById<TextView>(R.id.btnTiktokNext)
        val btnMute = dialog.findViewById<TextView>(R.id.btnTiktokMute)
        val sbVolume = dialog.findViewById<SeekBar>(R.id.sbTiktokVolume)
        val tvVolumeVal = dialog.findViewById<TextView>(R.id.tvTiktokVolumeVal)
        val btnLiked = dialog.findViewById<TextView>(R.id.btnTiktokLiked)
        val btnPin = dialog.findViewById<TextView>(R.id.btnTiktokPin)
        val btnToggleMini = dialog.findViewById<TextView>(R.id.btnTiktokToggleMini)
        val btnClosePc = dialog.findViewById<TextView>(R.id.btnTiktokClosePc)

        fun renderVolumeUi(vol: Int, muted: Boolean) {
            currentVolume = vol.coerceIn(0, 100)
            isMuted = muted
            if (!isUserDraggingVolume) {
                sbVolume.progress = currentVolume
            }
            tvVolumeVal.text = if (muted) "MUTE" else "${currentVolume}%"
            btnMute.text = when {
                muted || currentVolume == 0 -> "🔇"
                currentVolume < 45 -> "🔉"
                else -> "🔊"
            }
        }

        fun setStatusDot(colorHex: String) {
            dotStatus.background = GradientDrawable().apply {
                shape = GradientDrawable.OVAL
                setColor(Color.parseColor(colorHex))
            }
        }

        fun applyStatusJson(json: JSONObject) {
            val stage = json.optString("stage", "stopped")
            val msg = json.optString("message", "")
            val vol = json.optInt("volume", currentVolume)
            val muted = json.optBoolean("pc_muted", isMuted)
            val topmost = json.optBoolean("topmost", true)
            val miniOn = json.optBoolean("mini_mode", true)

            mainHandler.post {
                if (!alive) return@post
                renderVolumeUi(vol, muted)
                btnPin.text = if (topmost) "📌 Pinned" else "📌 Pin"
                btnPin.setTextColor(Color.parseColor(if (topmost) "#25F4EE" else "#94A3B8"))
                btnToggleMini.text = if (miniOn) "📱 Mini" else "🖥️ Full"
                btnToggleMini.setTextColor(Color.parseColor(if (miniOn) "#25F4EE" else "#94A3B8"))

                when (stage) {
                    "ready" -> {
                        setStatusDot("#10B981")
                        tvStatus.text = if (msg.isNotBlank()) msg else "Ready"
                    }
                    "login_required" -> {
                        setStatusDot("#F59E0B")
                        tvStatus.text = "Sign in on PC once…"
                    }
                    "error" -> {
                        setStatusDot("#EF4444")
                        tvStatus.text = if (msg.isNotBlank()) msg else "Error"
                    }
                    "stopped" -> {
                        setStatusDot("#64748B")
                        tvStatus.text = "Closed"
                    }
                    else -> {
                        setStatusDot("#25F4EE")
                        tvStatus.text = if (msg.isNotBlank()) msg else "Opening Liked…"
                    }
                }
            }
        }

        fun flashPulse(icon: String, label: String, colorHex: String) {
            pulseResetRunnable?.let { mainHandler.removeCallbacks(it) }
            tvPulseIcon.text = icon
            tvPulseIcon.setTextColor(Color.parseColor(colorHex))
            tvPulseLabel.text = label
            tvPulseIcon.animate().cancel()
            tvPulseIcon.alpha = 1f
            tvPulseIcon.scaleX = 0.85f
            tvPulseIcon.scaleY = 0.85f
            tvPulseIcon.animate().scaleX(1.1f).scaleY(1.1f).setDuration(140).start()
            tvPulseLabel.alpha = 0.9f

            val r = Runnable {
                if (!alive) return@Runnable
                tvPulseIcon.animate().alpha(0.32f).scaleX(1f).scaleY(1f).setDuration(320).start()
                tvPulseLabel.animate().alpha(0.36f).setDuration(320).start()
                mainHandler.postDelayed({
                    if (!alive) return@postDelayed
                    tvPulseIcon.text = "⇅"
                    tvPulseIcon.setTextColor(Color.parseColor("#25F4EE"))
                    tvPulseLabel.text = "Swipe up / down • Tap to pause"
                }, 340)
            }
            pulseResetRunnable = r
            mainHandler.postDelayed(r, 380)
        }

        fun postTikTokAction(action: String, reopenLiked: Boolean = false, onDone: ((JSONObject) -> Unit)? = null) {
            val base = getBaseUrl().trimEnd('/')
            if (base.isEmpty()) return
            val bodyJson = JSONObject().apply {
                put("action", action)
                if (reopenLiked) put("reopen_liked", true)
            }
            val req = Request.Builder()
                .url("$base/api/tiktok/action")
                .post(bodyJson.toString().toRequestBody("application/json".toMediaType()))
                .build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    mainHandler.post {
                        if (!alive) return@post
                        setStatusDot("#EF4444")
                        tvStatus.text = "PC unreachable"
                    }
                }

                override fun onResponse(call: Call, response: Response) {
                    response.use { res ->
                        val raw = res.body?.string().orEmpty()
                        if (res.isSuccessful && raw.isNotBlank()) {
                            try {
                                val obj = JSONObject(raw)
                                applyStatusJson(obj)
                                onDone?.invoke(obj)
                            } catch (_: Exception) {}
                        }
                    }
                }
            })
        }

        fun sendVolume(target: Int) {
            val clamped = target.coerceIn(0, 100)
            val base = getBaseUrl().trimEnd('/')
            if (base.isEmpty()) return
            val body = JSONObject().put("volume", clamped)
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
                                val vol = obj.optInt("volume", clamped)
                                val mut = obj.optBoolean("muted", false)
                                mainHandler.post {
                                    if (!alive) return@post
                                    renderVolumeUi(vol, mut)
                                }
                            } catch (_: Exception) {}
                        }
                    }
                }
            })
        }

        fun toggleMute() {
            val base = getBaseUrl().trimEnd('/')
            if (base.isEmpty()) return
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
                                val vol = obj.optInt("volume", currentVolume)
                                val mut = obj.optBoolean("muted", !isMuted)
                                mainHandler.post {
                                    if (!alive) return@post
                                    renderVolumeUi(vol, mut)
                                    flashPulse(if (mut) "🔇" else "🔊", if (mut) "Muted" else "Volume ${vol}%", if (mut) "#FE2C55" else "#25F4EE")
                                }
                            } catch (_: Exception) {}
                        }
                    }
                }
            })
        }

        fun triggerNext(sourceView: View) {
            val now = System.currentTimeMillis()
            if (now - lastSwipeMs < 140) return
            lastSwipeMs = now
            sourceView.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            flashPulse("↓", "Next video", "#25F4EE")
            postTikTokAction("next")
        }

        fun triggerPrev(sourceView: View) {
            val now = System.currentTimeMillis()
            if (now - lastSwipeMs < 140) return
            lastSwipeMs = now
            sourceView.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            flashPulse("↑", "Previous video", "#25F4EE")
            postTikTokAction("prev")
        }

        fun triggerPlayPause(sourceView: View) {
            sourceView.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            flashPulse("⏯", "Play / Pause", "#FE2C55")
            postTikTokAction("play_pause")
        }

        renderVolumeUi(currentVolume, false)
        setStatusDot("#25F4EE")
        tvStatus.text = "Connecting…"

        // Swipe + Tap Gesture Engine across full screen
        var downY = 0f
        var downX = 0f
        var handledSwipe = false

        swipeSurface.setOnTouchListener { _, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    downX = event.x
                    downY = event.y
                    handledSwipe = false
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    if (!handledSwipe) {
                        val dy = event.y - downY
                        val dx = event.x - downX
                        if (abs(dy) > 90f && abs(dy) > abs(dx) * 1.25f) {
                            handledSwipe = true
                            if (dy < 0) triggerNext(swipeSurface) // Swipe UP -> Next (down list)
                            else triggerPrev(swipeSurface)        // Swipe DOWN -> Previous (up list)
                        }
                    }
                    true
                }
                MotionEvent.ACTION_UP -> {
                    val dy = event.y - downY
                    val dx = event.x - downX
                    val elapsed = event.eventTime - event.downTime
                    if (!handledSwipe) {
                        if (abs(dy) > 55f && abs(dy) > abs(dx) * 1.35f) {
                            if (dy < 0) triggerNext(swipeSurface)
                            else triggerPrev(swipeSurface)
                        } else if (abs(dy) < 28f && abs(dx) < 28f && elapsed < 260L) {
                            triggerPlayPause(swipeSurface)
                        }
                    }
                    true
                }
                else -> false
            }
        }

        // Direct tactile buttons
        btnNext.setOnClickListener { triggerNext(btnNext) }
        btnPrev.setOnClickListener { triggerPrev(btnPrev) }
        btnMute.setOnClickListener {
            btnMute.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            toggleMute()
        }

        // Volume Slider
        sbVolume.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onStartTrackingTouch(seekBar: SeekBar?) {
                isUserDraggingVolume = true
            }

            override fun onProgressChanged(seekBar: SeekBar?, progress: Int, fromUser: Boolean) {
                if (!fromUser) return
                currentVolume = progress
                isMuted = false
                tvVolumeVal.text = "${progress}%"
                btnMute.text = if (progress == 0) "🔇" else if (progress < 45) "🔉" else "🔊"
                val now = System.currentTimeMillis()
                if (now - lastVolumeSendMs >= 65) {
                    lastVolumeSendMs = now
                    sendVolume(progress)
                }
            }

            override fun onStopTrackingTouch(seekBar: SeekBar?) {
                isUserDraggingVolume = false
                sendVolume(seekBar?.progress ?: currentVolume)
            }
        })

        // Hardware volume buttons control PC volume while remote is open!
        dialog.setOnKeyListener { _, keyCode, event ->
            if (event.action == KeyEvent.ACTION_DOWN) {
                when (keyCode) {
                    KeyEvent.KEYCODE_VOLUME_UP -> {
                        val next = (currentVolume + 5).coerceAtMost(100)
                        renderVolumeUi(next, false)
                        sendVolume(next)
                        flashPulse("🔊", "Volume ${next}%", "#25F4EE")
                        return@setOnKeyListener true
                    }
                    KeyEvent.KEYCODE_VOLUME_DOWN -> {
                        val next = (currentVolume - 5).coerceAtLeast(0)
                        renderVolumeUi(next, false)
                        sendVolume(next)
                        flashPulse(if (next == 0) "🔇" else "🔉", "Volume ${next}%", "#25F4EE")
                        return@setOnKeyListener true
                    }
                }
            }
            false
        }

        // Micro controls
        btnLiked.setOnClickListener {
            btnLiked.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            tvStatus.text = "Jumping to Liked…"
            setStatusDot("#25F4EE")
            postTikTokAction("liked", reopenLiked = true)
        }
        btnPin.setOnClickListener {
            btnPin.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            postTikTokAction("topmost")
        }
        btnToggleMini.setOnClickListener {
            btnToggleMini.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            postTikTokAction("toggle_mini")
        }
        btnClosePc.setOnClickListener {
            btnClosePc.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            postTikTokAction("close")
            dialog.dismiss()
        }
        btnCloseRemote.setOnClickListener { dialog.dismiss() }

        // Status Polling Loop
        fun schedulePoll(delayMs: Long) {
            if (!alive) return
            statusPollRunnable?.let { mainHandler.removeCallbacks(it) }
            val r = Runnable {
                if (!alive) return@Runnable
                val base = getBaseUrl().trimEnd('/')
                if (base.isEmpty()) {
                    schedulePoll(2500)
                    return@Runnable
                }
                val req = Request.Builder().url("$base/api/tiktok/status").get().build()
                client.newCall(req).enqueue(object : Callback {
                    override fun onFailure(call: Call, e: IOException) {
                        mainHandler.post { if (alive) schedulePoll(3000) }
                    }

                    override fun onResponse(call: Call, response: Response) {
                        var nextDelay = 3800L
                        response.use { res ->
                            val raw = res.body?.string().orEmpty()
                            if (res.isSuccessful && raw.isNotBlank()) {
                                try {
                                    val obj = JSONObject(raw)
                                    applyStatusJson(obj)
                                    val st = obj.optString("stage", "")
                                    if (st != "ready" && st != "stopped" && st != "error") {
                                        nextDelay = 1600L
                                    }
                                } catch (_: Exception) {}
                            }
                        }
                        mainHandler.post { if (alive) schedulePoll(nextDelay) }
                    }
                })
            }
            statusPollRunnable = r
            mainHandler.postDelayed(r, delayMs)
        }

        dialog.setOnDismissListener {
            alive = false
            statusPollRunnable?.let { mainHandler.removeCallbacks(it) }
            pulseResetRunnable?.let { mainHandler.removeCallbacks(it) }
        }

        // Smart reopen: attach directly if TikTok is already running on PC (keeps music/reel playing undisturbed!)
        fun attachOrLaunch() {
            val base = getBaseUrl().trimEnd('/')
            if (base.isEmpty()) {
                setStatusDot("#EF4444")
                tvStatus.text = "PC unreachable"
                schedulePoll(3000)
                return
            }
            val req = Request.Builder().url("$base/api/tiktok/status").get().build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    mainHandler.post {
                        if (!alive) return@post
                        setStatusDot("#EF4444")
                        tvStatus.text = "PC unreachable"
                        schedulePoll(3000)
                    }
                }

                override fun onResponse(call: Call, response: Response) {
                    var ok = false
                    var code = response.code
                    var alreadyRunning = false
                    response.use { res ->
                        code = res.code
                        val raw = res.body?.string().orEmpty()
                        if (res.isSuccessful && raw.isNotBlank()) {
                            ok = true
                            try {
                                val obj = JSONObject(raw)
                                alreadyRunning = obj.optBoolean("running", false)
                                applyStatusJson(obj)
                            } catch (_: Exception) {}
                        }
                    }
                    mainHandler.post {
                        if (!alive) return@post
                        if (!ok) {
                            setStatusDot("#EF4444")
                            tvStatus.text = "PC error ($code)"
                            schedulePoll(3500)
                            return@post
                        }
                        if (!alreadyRunning) {
                            setStatusDot("#25F4EE")
                            tvStatus.text = "Launching TikTok…"
                            postTikTokAction("launch")
                            schedulePoll(1400)
                        } else {
                            schedulePoll(3500)
                        }
                    }
                }
            })
        }

        attachOrLaunch()
        dialog.show()
    }
}
