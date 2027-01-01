package com.remote.pccontroller

import android.app.Dialog
import android.content.Context
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.text.TextUtils
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.Window
import android.view.WindowManager
import android.widget.ImageButton
import android.widget.LinearLayout
import android.widget.SeekBar
import android.widget.TextView
import androidx.core.view.WindowCompat
import com.google.android.material.bottomsheet.BottomSheetDialog
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONArray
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
    private var collectionsPollRunnable: Runnable? = null

    data class CollectionItem(val id: String, val name: String, val href: String, val count: String)

    @Volatile private var activeSource = "liked"
    @Volatile private var activeCollectionName = ""
    @Volatile private var activeCollectionHref = ""
    @Volatile private var cachedCollections: List<CollectionItem> = emptyList()
    @Volatile private var collectionsScanning = false
    @Volatile private var collectionsStatusText = ""
    private var activeSheetRender: (() -> Unit)? = null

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
        val btnSaved = dialog.findViewById<TextView>(R.id.btnTiktokSaved)
        val btnPin = dialog.findViewById<TextView>(R.id.btnTiktokPin)
        val btnToggleMini = dialog.findViewById<TextView>(R.id.btnTiktokToggleMini)
        val btnHwVol = dialog.findViewById<TextView>(R.id.btnTiktokHwVol)
        val btnClosePc = dialog.findViewById<TextView>(R.id.btnTiktokClosePc)

        fun renderHwVolUi() {
            val on = PcMediaRemoteManager.isEnabled(context)
            btnHwVol.setBackgroundResource(if (on) R.drawable.bg_tiktok_source_active else R.drawable.bg_tiktok_arrow_pill)
            btnHwVol.setTextColor(Color.parseColor(if (on) "#25F4EE" else "#94A3B8"))
            btnHwVol.text = if (on) "🎚️ HW ON" else "🎚️ HW"
        }

        fun parseCollections(arr: JSONArray?): List<CollectionItem> {
            if (arr == null) return emptyList()
            val list = ArrayList<CollectionItem>(arr.length())
            for (i in 0 until arr.length()) {
                val o = arr.optJSONObject(i) ?: continue
                val name = o.optString("name", "").trim()
                val href = o.optString("href", "").trim()
                if (name.isEmpty() && href.isEmpty()) continue
                list.add(
                    CollectionItem(
                        id = o.optString("id", href.ifEmpty { name }),
                        name = name.ifEmpty { href },
                        href = href,
                        count = o.optString("count", "").trim()
                    )
                )
            }
            return list
        }

        fun renderSourceUi() {
            val isLiked = activeSource == "liked"
            val isCol = activeSource == "collection" && activeCollectionName.isNotBlank()
            val isSaved = activeSource == "saved" || isCol

            btnLiked.setBackgroundResource(if (isLiked) R.drawable.bg_tiktok_source_active else R.drawable.bg_tiktok_arrow_pill)
            btnLiked.setTextColor(Color.parseColor(if (isLiked) "#FDA4AF" else "#94A3B8"))

            btnSaved.setBackgroundResource(if (isSaved) R.drawable.bg_tiktok_source_active else R.drawable.bg_tiktok_arrow_pill)
            btnSaved.setTextColor(Color.parseColor(if (isSaved) "#25F4EE" else "#CBD5E1"))
            btnSaved.text = when {
                isCol -> "🔖 ${activeCollectionName} ▾"
                activeSource == "saved" -> "🔖 All Saved ▾"
                else -> "🔖 Saved ▾"
            }
            val remoteLabel = when {
                isCol -> "PC TikTok • $activeCollectionName"
                activeSource == "saved" -> "PC TikTok • Saved"
                else -> "PC TikTok • Liked"
            }
            PcMediaRemoteManager.onSourceObserved(context, remoteLabel)
        }

        fun renderVolumeUi(vol: Int, muted: Boolean) {
            currentVolume = vol.coerceIn(0, 100)
            isMuted = muted
            PcMediaRemoteManager.onVolumeObserved(context, currentVolume, muted)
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
            if (json.has("source")) {
                activeSource = json.optString("source", activeSource)
                activeCollectionName = json.optString("collection_name", "")
                activeCollectionHref = json.optString("collection_href", "")
            }
            if (json.has("collections")) {
                cachedCollections = parseCollections(json.optJSONArray("collections"))
            }
            if (json.has("collections_scanning")) {
                collectionsScanning = json.optBoolean("collections_scanning", false)
            }
            if (json.has("collections_status")) {
                collectionsStatusText = json.optString("collections_status", "")
            }

            mainHandler.post {
                if (!alive) return@post
                renderVolumeUi(vol, muted)
                renderSourceUi()
                renderHwVolUi()
                activeSheetRender?.invoke()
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
                    tvPulseLabel.text = "Swipe upper area • Tap to pause"
                }, 340)
            }
            pulseResetRunnable = r
            mainHandler.postDelayed(r, 380)
        }

        fun postTikTokAction(
            action: String,
            reopenLiked: Boolean = false,
            collectionName: String = "",
            collectionHref: String = "",
            onDone: ((JSONObject) -> Unit)? = null
        ) {
            val base = getBaseUrl().trimEnd('/')
            if (base.isEmpty()) return
            val bodyJson = JSONObject().apply {
                put("action", action)
                if (reopenLiked) put("reopen_liked", true)
                if (collectionName.isNotBlank()) put("collection_name", collectionName)
                if (collectionHref.isNotBlank()) put("collection_href", collectionHref)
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
        renderHwVolUi()
        setStatusDot("#25F4EE")
        tvStatus.text = "Connecting…"

        // Swipe + Tap Gesture Engine strictly inside the UPPER-MIDDLE safe zone
        // (ignores bottom 30% / 190dp so Android's Home/Recents swipe-up gesture never flips reels!)
        val density = context.resources.displayMetrics.density
        val swipeThresholdPx = 46f * density
        val swipeUpReleasePx = 32f * density
        val topSafePx = 80f * density
        val sideSafePx = 24f * density
        val tapSlopPx = 14f * density
        var downY = 0f
        var downX = 0f
        var handledSwipe = false
        var touchActive = false

        swipeSurface.setOnTouchListener { v, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    val h = v.height.toFloat()
                    val w = v.width.toFloat()
                    val bottomSafePx = maxOf(190f * density, h * 0.30f)
                    val inSafeZone = event.y >= topSafePx &&
                        event.y <= (h - bottomSafePx) &&
                        event.x >= sideSafePx &&
                        event.x <= (w - sideSafePx)
                    if (!inSafeZone) {
                        touchActive = false
                        handledSwipe = false
                        return@setOnTouchListener false
                    }
                    downX = event.x
                    downY = event.y
                    handledSwipe = false
                    touchActive = true
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    if (!touchActive) return@setOnTouchListener false
                    if (!handledSwipe) {
                        val dy = event.y - downY
                        val dx = event.x - downX
                        if (abs(dy) > swipeThresholdPx && abs(dy) > abs(dx) * 1.25f) {
                            handledSwipe = true
                            if (dy < 0) triggerNext(swipeSurface) // Swipe UP -> Next (down list)
                            else triggerPrev(swipeSurface)        // Swipe DOWN -> Previous (up list)
                        }
                    }
                    true
                }
                MotionEvent.ACTION_UP -> {
                    if (!touchActive) return@setOnTouchListener false
                    touchActive = false
                    val dy = event.y - downY
                    val dx = event.x - downX
                    val elapsed = event.eventTime - event.downTime
                    if (!handledSwipe) {
                        if (abs(dy) > swipeUpReleasePx && abs(dy) > abs(dx) * 1.35f) {
                            if (dy < 0) triggerNext(swipeSurface)
                            else triggerPrev(swipeSurface)
                        } else if (abs(dy) < tapSlopPx && abs(dx) < tapSlopPx && elapsed < 260L) {
                            triggerPlayPause(swipeSurface)
                        }
                    }
                    true
                }
                MotionEvent.ACTION_CANCEL -> {
                    touchActive = false
                    handledSwipe = false
                    false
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

        fun dp(v: Int): Int = (v * context.resources.displayMetrics.density).toInt()

        fun showCollectionsSheet() {
            val sheet = BottomSheetDialog(context)
            sheet.setContentView(R.layout.dialog_tiktok_collections)
            sheet.findViewById<View>(com.google.android.material.R.id.design_bottom_sheet)
                ?.setBackgroundColor(Color.TRANSPARENT)

            val tvColStatus = sheet.findViewById<TextView>(R.id.tvCollectionsStatus)
            val btnCloseSheet = sheet.findViewById<ImageButton>(R.id.btnCloseCollections)
            val rowAllSaved = sheet.findViewById<View>(R.id.rowAllSaved)
            val tvAllSavedLabel = sheet.findViewById<TextView>(R.id.tvAllSavedLabel)
            val listContainer = sheet.findViewById<LinearLayout>(R.id.collectionsListContainer)
            val scrollView = sheet.findViewById<View>(R.id.collectionsScrollView)
            val tvEmpty = sheet.findViewById<TextView>(R.id.tvCollectionsEmpty)
            val btnRefresh = sheet.findViewById<TextView>(R.id.btnRefreshCollections)

            fun applyCollectionsPayload(obj: JSONObject) {
                if (obj.has("collections")) {
                    cachedCollections = parseCollections(obj.optJSONArray("collections"))
                }
                collectionsScanning = obj.optBoolean("scanning", obj.optBoolean("collections_scanning", false))
                val msg = obj.optString("message", obj.optString("collections_status", ""))
                if (msg.isNotBlank()) collectionsStatusText = msg
            }

            fun renderSheet() {
                if (!sheet.isShowing) return
                tvColStatus?.text = when {
                    collectionsScanning -> "⏳ Scanning Saved collections on PC…"
                    collectionsStatusText.isNotBlank() -> collectionsStatusText
                    cachedCollections.isNotEmpty() -> "${cachedCollections.size} collections • Tap to play latest"
                    else -> "Pick a collection to play its latest video"
                }
                btnRefresh?.text = if (collectionsScanning) "⏳ Scanning…" else "🔄 Refresh collections from PC"
                btnRefresh?.isEnabled = !collectionsScanning
                btnRefresh?.alpha = if (collectionsScanning) 0.6f else 1f

                val allSavedActive = activeSource == "saved"
                rowAllSaved?.setBackgroundResource(if (allSavedActive) R.drawable.bg_tiktok_source_active else R.drawable.bg_tiktok_arrow_pill)
                tvAllSavedLabel?.setTextColor(Color.parseColor(if (allSavedActive) "#25F4EE" else "#F8FAFC"))

                listContainer?.removeAllViews()
                if (cachedCollections.isEmpty()) {
                    tvEmpty?.visibility = View.VISIBLE
                    tvEmpty?.text = if (collectionsScanning) {
                        "Scanning your TikTok Saved collections…\nYour playing video won't be interrupted."
                    } else {
                        "No collections loaded yet.\nTap Refresh to scan from your Chrome."
                    }
                } else {
                    tvEmpty?.visibility = View.GONE
                    for (col in cachedCollections) {
                        val isActive = activeSource == "collection" && (
                            (col.href.isNotBlank() && col.href.equals(activeCollectionHref, ignoreCase = true)) ||
                                col.name.equals(activeCollectionName, ignoreCase = true)
                            )
                        val row = LinearLayout(context).apply {
                            orientation = LinearLayout.HORIZONTAL
                            gravity = Gravity.CENTER_VERTICAL
                            setBackgroundResource(if (isActive) R.drawable.bg_tiktok_source_active else R.drawable.bg_tiktok_arrow_pill)
                            isClickable = true
                            isFocusable = true
                            setPadding(dp(14), dp(11), dp(14), dp(11))
                            layoutParams = LinearLayout.LayoutParams(
                                LinearLayout.LayoutParams.MATCH_PARENT,
                                LinearLayout.LayoutParams.WRAP_CONTENT
                            ).apply { bottomMargin = dp(8) }
                        }
                        val icon = TextView(context).apply {
                            text = "📁"
                            textSize = 15f
                        }
                        val nameTv = TextView(context).apply {
                            text = col.name
                            textSize = 13.5f
                            setTextColor(Color.parseColor(if (isActive) "#25F4EE" else "#F8FAFC"))
                            maxLines = 1
                            ellipsize = TextUtils.TruncateAt.END
                            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply {
                                marginStart = dp(10)
                                marginEnd = dp(8)
                            }
                        }
                        row.addView(icon)
                        row.addView(nameTv)
                        if (col.count.isNotBlank()) {
                            val cntTv = TextView(context).apply {
                                text = col.count
                                textSize = 11f
                                setTextColor(Color.parseColor("#94A3B8"))
                                layoutParams = LinearLayout.LayoutParams(
                                    LinearLayout.LayoutParams.WRAP_CONTENT,
                                    LinearLayout.LayoutParams.WRAP_CONTENT
                                ).apply { marginEnd = dp(8) }
                            }
                            row.addView(cntTv)
                        }
                        val playTv = TextView(context).apply {
                            text = if (isActive) "PLAYING" else "PLAY"
                            textSize = 10.5f
                            setTextColor(Color.parseColor("#25F4EE"))
                            setTypeface(typeface, android.graphics.Typeface.BOLD)
                        }
                        row.addView(playTv)

                        row.setOnClickListener {
                            it.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
                            activeSource = "collection"
                            activeCollectionName = col.name
                            activeCollectionHref = col.href
                            renderSourceUi()
                            setStatusDot("#25F4EE")
                            tvStatus.text = "Opening \"${col.name}\"…"
                            postTikTokAction(
                                action = "collection",
                                collectionName = col.name,
                                collectionHref = col.href
                            )
                            sheet.dismiss()
                        }
                        listContainer?.addView(row)
                    }
                    scrollView?.post {
                        val lp = scrollView.layoutParams ?: return@post
                        val maxPx = dp(260)
                        if (scrollView.height > maxPx && lp.height != maxPx) {
                            lp.height = maxPx
                            scrollView.layoutParams = lp
                        }
                    }
                }
            }

            fun pollCollections(delayMs: Long) {
                collectionsPollRunnable?.let { mainHandler.removeCallbacks(it) }
                if (!sheet.isShowing || !alive) return
                val r = Runnable {
                    if (!sheet.isShowing || !alive) return@Runnable
                    val base = getBaseUrl().trimEnd('/')
                    if (base.isEmpty()) return@Runnable
                    val req = Request.Builder().url("$base/api/tiktok/collections").get().build()
                    client.newCall(req).enqueue(object : Callback {
                        override fun onFailure(call: Call, e: IOException) {
                            mainHandler.post { if (sheet.isShowing && alive) pollCollections(2500) }
                        }

                        override fun onResponse(call: Call, response: Response) {
                            response.use { res ->
                                val raw = res.body?.string().orEmpty()
                                if (res.isSuccessful && raw.isNotBlank()) {
                                    try {
                                        applyCollectionsPayload(JSONObject(raw))
                                    } catch (_: Exception) {}
                                }
                            }
                            mainHandler.post {
                                if (!sheet.isShowing || !alive) return@post
                                renderSheet()
                                if (collectionsScanning) pollCollections(1300)
                            }
                        }
                    })
                }
                collectionsPollRunnable = r
                mainHandler.postDelayed(r, delayMs)
            }

            fun triggerRefresh() {
                collectionsScanning = true
                collectionsStatusText = "Scanning Saved collections on PC…"
                renderSheet()
                postTikTokAction("collections_refresh") { obj ->
                    applyCollectionsPayload(obj)
                    mainHandler.post {
                        renderSheet()
                        if (collectionsScanning) pollCollections(1200)
                    }
                }
                pollCollections(1400)
            }

            rowAllSaved?.setOnClickListener {
                it.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
                activeSource = "saved"
                activeCollectionName = ""
                activeCollectionHref = ""
                renderSourceUi()
                setStatusDot("#25F4EE")
                tvStatus.text = "Opening Saved (Latest)…"
                postTikTokAction("saved")
                sheet.dismiss()
            }
            btnRefresh?.setOnClickListener {
                it.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
                triggerRefresh()
            }
            btnCloseSheet?.setOnClickListener { sheet.dismiss() }

            activeSheetRender = { renderSheet() }
            sheet.setOnDismissListener {
                activeSheetRender = null
                collectionsPollRunnable?.let { mainHandler.removeCallbacks(it) }
            }

            renderSheet()
            sheet.show()
            // Sync latest list from PC; auto-scan once if empty!
            if (cachedCollections.isEmpty() && !collectionsScanning) {
                triggerRefresh()
            } else {
                pollCollections(100)
            }
        }

        // Micro controls
        btnLiked.setOnClickListener {
            btnLiked.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            activeSource = "liked"
            activeCollectionName = ""
            activeCollectionHref = ""
            renderSourceUi()
            tvStatus.text = "Jumping to Liked…"
            setStatusDot("#25F4EE")
            postTikTokAction("liked", reopenLiked = true)
        }
        btnSaved.setOnClickListener {
            btnSaved.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            showCollectionsSheet()
        }
        btnPin.setOnClickListener {
            btnPin.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            postTikTokAction("topmost")
        }
        btnToggleMini.setOnClickListener {
            btnToggleMini.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            postTikTokAction("toggle_mini")
        }
        btnHwVol.setOnClickListener {
            btnHwVol.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
            val nowOn = PcMediaRemoteManager.toggle(context)
            renderHwVolUi()
            flashPulse(
                if (nowOn) "🎚️" else "🔕",
                if (nowOn) "HW Volume ON (outside app)" else "HW Volume OFF",
                if (nowOn) "#25F4EE" else "#94A3B8"
            )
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
            activeSheetRender = null
            statusPollRunnable?.let { mainHandler.removeCallbacks(it) }
            pulseResetRunnable?.let { mainHandler.removeCallbacks(it) }
            collectionsPollRunnable?.let { mainHandler.removeCallbacks(it) }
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
