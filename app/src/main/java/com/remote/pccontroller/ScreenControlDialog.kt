package com.remote.pccontroller

import android.app.AlertDialog
import android.app.Dialog
import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.HapticFeedbackConstants
import android.view.View
import android.view.Window
import android.widget.EditText
import android.widget.ImageButton
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import okhttp3.*
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

class ScreenControlDialog(
    private val context: Context,
    private val client: OkHttpClient,
    private val getBaseUrl: () -> String,
    private val initialScreen: String = "all"
) {
    private data class StreamPreset(
        val label: String,
        val fps: Int,
        val quality: Int,
        val maxWidth: Int
    )

    private data class DecodedFrame(
        val bitmap: Bitmap,
        val cursorNormX: Float,
        val cursorNormY: Float,
        val physW: Int,
        val physH: Int,
        val keepZoom: Boolean
    )

    private val presets = listOf(
        StreamPreset("Smooth", fps = 24, quality = 50, maxWidth = 960),
        StreamPreset("HD", fps = 20, quality = 62, maxWidth = 1280),
        StreamPreset("Full", fps = 12, quality = 75, maxWidth = 1920)
    )

    private val prefs = context.getSharedPreferences("pc_screen_control", Context.MODE_PRIVATE)
    private val mainHandler = Handler(Looper.getMainLooper())
    private val streamClient: OkHttpClient = client.newBuilder()
        .readTimeout(0, TimeUnit.SECONDS)
        .writeTimeout(15, TimeUnit.SECONDS)
        .build()

    private var currentScreen = initialScreen
    private var autoRefreshAfterAction = true
    private var isLiveMode = prefs.getBoolean("live_stream_enabled", true)
    private var qualityIdx = prefs.getInt("stream_quality_idx", 1).coerceIn(0, presets.lastIndex)
    @Volatile private var lastBounds: IntArray? = null

    @Volatile private var isDialogAlive = true
    @Volatile private var isStreamConnected = false
    @Volatile private var streamUnsupported = false
    @Volatile private var activeStreamCall: Call? = null
    @Volatile private var currentFps = 0
    private val streamGeneration = AtomicInteger(0)
    private val pendingUiFrame = AtomicReference<DecodedFrame?>(null)
    private val uiFrameQueued = AtomicBoolean(false)

    private var reconnectRunnable: Runnable? = null

    fun show() {
        val dialog = Dialog(context, android.R.style.Theme_Black_NoTitleBar_Fullscreen)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_screen_control)

        val btnClose = dialog.findViewById<ImageButton>(R.id.btnCloseScreenControl)
        val tvCoords = dialog.findViewById<TextView>(R.id.tvScreenCoords)
        val btnLiveToggle = dialog.findViewById<TextView>(R.id.btnScreenLiveToggle)
        val btnResetZoom = dialog.findViewById<TextView>(R.id.btnScreenResetZoom)
        val btnRefresh = dialog.findViewById<TextView>(R.id.btnScreenRefreshNow)
        val pbLoading = dialog.findViewById<ProgressBar>(R.id.pbScreenFrameLoading)
        val screenView = dialog.findViewById<ScreenControlView>(R.id.screenControlView)

        val chipMonAll = dialog.findViewById<TextView>(R.id.chipMonAll)
        val chipMon1 = dialog.findViewById<TextView>(R.id.chipMon1)
        val chipMon2 = dialog.findViewById<TextView>(R.id.chipMon2)
        val chipQuality = dialog.findViewById<TextView>(R.id.chipStreamQuality)
        val chipAutoRefresh = dialog.findViewById<TextView>(R.id.chipToggleAutoRefresh)
        val chipDirectTap = dialog.findViewById<TextView>(R.id.chipToggleDirectTap)

        val btnLeftClick = dialog.findViewById<TextView>(R.id.btnScreenLeftClick)
        val btnDoubleClick = dialog.findViewById<TextView>(R.id.btnScreenDoubleClick)
        val btnRightClick = dialog.findViewById<TextView>(R.id.btnScreenRightClick)
        val btnScrollUp = dialog.findViewById<TextView>(R.id.btnScreenScrollUp)
        val btnScrollDown = dialog.findViewById<TextView>(R.id.btnScreenScrollDown)

        // Restore user's preferred Direct Tap mode (release-to-click precision aiming)
        screenView.directTapEnabled = prefs.getBoolean("direct_tap_enabled", false)

        fun updateStatusSubtitle(px: Int, py: Int) {
            val modeText = when {
                isLiveMode && isStreamConnected -> "LIVE ${currentFps}fps"
                isLiveMode && streamUnsupported -> "Snapshot (Update PC)"
                isLiveMode -> "Connecting..."
                else -> "Paused"
            }
            val tapHint = if (screenView.directTapEnabled) "Release=Click" else "Aim"
            tvCoords.text = "($px, $py) • $modeText • $tapHint"
        }

        fun updateLiveUi() {
            if (isLiveMode) {
                btnLiveToggle.text = when {
                    streamUnsupported -> "◎ SNAP"
                    isStreamConnected -> "● LIVE"
                    else -> "◐ LIVE"
                }
                val colorHex = when {
                    streamUnsupported -> "#F59E0B"
                    isStreamConnected -> "#10B981"
                    else -> "#38BDF8"
                }
                btnLiveToggle.setTextColor(Color.parseColor(colorHex))
                chipAutoRefresh.visibility = if (streamUnsupported) View.VISIBLE else View.GONE
            } else {
                btnLiveToggle.text = "⏸ PAUSED"
                btnLiveToggle.setTextColor(Color.parseColor("#94A3B8"))
                chipAutoRefresh.visibility = View.VISIBLE
            }
            val preset = presets[qualityIdx]
            chipQuality.text = "🎬 ${preset.label}"
            chipQuality.setTextColor(Color.parseColor(if (isLiveMode) "#38BDF8" else "#94A3B8"))

            val (px, py) = screenView.getTargetPhysicalPixels()
            updateStatusSubtitle(px, py)
        }

        fun updateDirectTapChip() {
            chipDirectTap.text = if (screenView.directTapEnabled) "👆 Direct Tap: ON" else "👆 Direct Tap: OFF"
            chipDirectTap.setTextColor(Color.parseColor(if (screenView.directTapEnabled) "#10B981" else "#94A3B8"))
            val (px, py) = screenView.getTargetPhysicalPixels()
            updateStatusSubtitle(px, py)
        }

        fun scheduleUiFrameApply(frame: DecodedFrame) {
            pendingUiFrame.set(frame)
            if (uiFrameQueued.compareAndSet(false, true)) {
                mainHandler.post {
                    uiFrameQueued.set(false)
                    val latest = pendingUiFrame.getAndSet(null) ?: return@post
                    if (!isDialogAlive) return@post
                    pbLoading.visibility = View.GONE
                    screenView.setScreenBitmap(
                        latest.bitmap,
                        latest.cursorNormX,
                        latest.cursorNormY,
                        keepZoom = latest.keepZoom,
                        physicalWidth = latest.physW,
                        physicalHeight = latest.physH
                    )
                }
            }
        }

        fun parseBoundsAndCursor(boundsHdr: String?, cursorHdr: String?): Triple<IntArray?, Float, Float> {
            val bArr = boundsHdr?.split(",")?.mapNotNull { it.trim().toIntOrNull() }?.takeIf { it.size == 4 }?.toIntArray()
            if (bArr != null) lastBounds = bArr
            var curNx = -1f
            var curNy = -1f
            val cArr = cursorHdr?.split(",")?.mapNotNull { it.trim().toIntOrNull() }?.takeIf { it.size == 2 }
            if (cArr != null && bArr != null && bArr[2] > 0 && bArr[3] > 0) {
                curNx = (cArr[0] - bArr[0]).toFloat() / bArr[2].toFloat()
                curNy = (cArr[1] - bArr[1]).toFloat() / bArr[3].toFloat()
            }
            return Triple(bArr, curNx, curNy)
        }

        fun applyFrameResponse(response: Response, keepZoom: Boolean) {
            val boundsHdr = response.header("X-Screen-Bounds")
            val cursorHdr = response.header("X-Cursor-Pos")
            val bytes = if (response.isSuccessful) response.body?.bytes() else null
            response.close()

            if (bytes != null) {
                val bmp = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                if (bmp != null) {
                    val (bArr, curNx, curNy) = parseBoundsAndCursor(boundsHdr, cursorHdr)
                    scheduleUiFrameApply(
                        DecodedFrame(
                            bitmap = bmp,
                            cursorNormX = curNx,
                            cursorNormY = curNy,
                            physW = bArr?.get(2) ?: bmp.width,
                            physH = bArr?.get(3) ?: bmp.height,
                            keepZoom = keepZoom
                        )
                    )
                    return
                }
            }
            mainHandler.post {
                if (!isDialogAlive) return@post
                pbLoading.visibility = View.GONE
                Toast.makeText(context, "⚠️ Could not capture PC screen", Toast.LENGTH_SHORT).show()
            }
        }

        fun fetchFrame(keepZoom: Boolean = true) {
            if (!isDialogAlive) return
            pbLoading.visibility = View.VISIBLE
            val preset = presets[qualityIdx]
            val isBt = PcOutboxSyncEngine.getActiveTransport() == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH
            val reqQ = if (isBt) 48 else preset.quality
            val reqMaxW = if (isBt) 960 else preset.maxWidth
            val req = Request.Builder()
                .url("${getBaseUrl()}/api/screen/frame?screen=$currentScreen&q=$reqQ&max_w=$reqMaxW&t=${System.currentTimeMillis()}")
                .get()
                .build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    mainHandler.post {
                        if (!isDialogAlive) return@post
                        pbLoading.visibility = View.GONE
                        Toast.makeText(context, "❌ Connection failed: ${e.message}", Toast.LENGTH_SHORT).show()
                    }
                }

                override fun onResponse(call: Call, response: Response) {
                    applyFrameResponse(response, keepZoom)
                }
            })
        }

        fun stopLiveStream() {
            streamGeneration.incrementAndGet()
            isStreamConnected = false
            currentFps = 0
            reconnectRunnable?.let { mainHandler.removeCallbacks(it) }
            reconnectRunnable = null
            try { activeStreamCall?.cancel() } catch (_: Exception) {}
            activeStreamCall = null
        }

        lateinit var startLiveStream: (keepZoom: Boolean) -> Unit

        fun scheduleReconnect(gen: Int, delayMs: Long) {
            if (!isDialogAlive || !isLiveMode || streamUnsupported || streamGeneration.get() != gen) return
            reconnectRunnable?.let { mainHandler.removeCallbacks(it) }
            val r = Runnable {
                if (isDialogAlive && isLiveMode && !streamUnsupported && streamGeneration.get() == gen) {
                    startLiveStream(true)
                }
            }
            reconnectRunnable = r
            mainHandler.postDelayed(r, delayMs)
        }

        startLiveStream = { keepZoom ->
            stopLiveStream()
            if (isDialogAlive && isLiveMode && !streamUnsupported) {
                val myGen = streamGeneration.incrementAndGet()
                val preset = presets[qualityIdx]
                val isBt = PcOutboxSyncEngine.getActiveTransport() == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH
                val reqFps = if (isBt) 6 else preset.fps
                val reqQ = if (isBt) 42 else preset.quality
                val reqMaxW = if (isBt) 800 else preset.maxWidth
                val url = "${getBaseUrl()}/api/screen/stream?screen=$currentScreen&q=$reqQ&fps=$reqFps&max_w=$reqMaxW&t=${System.currentTimeMillis()}"

                mainHandler.post {
                    if (isDialogAlive && streamGeneration.get() == myGen) {
                        pbLoading.visibility = View.VISIBLE
                        updateLiveUi()
                    }
                }

                val req = Request.Builder().url(url).get().build()
                val call = streamClient.newCall(req)
                activeStreamCall = call

                Thread({
                    var response: Response? = null
                    var keepZoomForFirst = keepZoom
                    try {
                        response = call.execute()
                        if (!response.isSuccessful) {
                            val code = response.code
                            response.close()
                            if (code == 404 && streamGeneration.get() == myGen) {
                                streamUnsupported = true
                                isStreamConnected = false
                                mainHandler.post {
                                    if (!isDialogAlive) return@post
                                    updateLiveUi()
                                    Toast.makeText(
                                        context,
                                        "PC server needs update for video stream — using snapshots",
                                        Toast.LENGTH_SHORT
                                    ).show()
                                    fetchFrame(keepZoom = keepZoomForFirst)
                                }
                                return@Thread
                            }
                            throw IOException("HTTP $code")
                        }

                        val body = response.body ?: throw IOException("Empty stream body")
                        val bis = BufferedInputStream(body.byteStream(), 65536)

                        isStreamConnected = true
                        var fpsWindowStart = SystemClock.uptimeMillis()
                        var fpsFrames = 0
                        var frameBuf = ByteArray(131072)

                        mainHandler.post {
                            if (isDialogAlive && streamGeneration.get() == myGen) {
                                updateLiveUi()
                            }
                        }

                        while (isDialogAlive && isLiveMode && streamGeneration.get() == myGen) {
                            var contentLength = -1
                            var boundsHdr: String? = null
                            var cursorHdr: String? = null
                            var sawHeaderLine = false

                            // Parse multipart headers until blank line
                            while (true) {
                                val line = readAsciiLine(bis) ?: throw IOException("EOF")
                                if (line.isEmpty()) {
                                    if (sawHeaderLine) break
                                    continue
                                }
                                sawHeaderLine = true
                                val colon = line.indexOf(':')
                                if (colon > 0) {
                                    val key = line.substring(0, colon).trim().lowercase()
                                    val value = line.substring(colon + 1).trim()
                                    when (key) {
                                        "content-length" -> contentLength = value.toIntOrNull() ?: -1
                                        "x-screen-bounds" -> boundsHdr = value
                                        "x-cursor-pos" -> cursorHdr = value
                                    }
                                }
                            }

                            val jpegLen: Int
                            if (contentLength in 1..(16 * 1024 * 1024)) {
                                if (frameBuf.size < contentLength) {
                                    frameBuf = ByteArray(maxOf(contentLength, frameBuf.size * 2))
                                }
                                if (!readExact(bis, frameBuf, contentLength)) break
                                jpegLen = contentLength
                            } else {
                                // Fallback: read until next JPEG SOI..EOI if Content-Length missing
                                val fallback = readJpegByMarkers(bis) ?: break
                                frameBuf = fallback
                                jpegLen = fallback.size
                            }

                            val bmp = BitmapFactory.decodeByteArray(frameBuf, 0, jpegLen) ?: continue
                            val (bArr, curNx, curNy) = parseBoundsAndCursor(boundsHdr, cursorHdr)

                            fpsFrames++
                            val now = SystemClock.uptimeMillis()
                            if (now - fpsWindowStart >= 1000L) {
                                currentFps = fpsFrames
                                fpsFrames = 0
                                fpsWindowStart = now
                                mainHandler.post {
                                    if (isDialogAlive && streamGeneration.get() == myGen) {
                                        updateLiveUi()
                                    }
                                }
                            }

                            scheduleUiFrameApply(
                                DecodedFrame(
                                    bitmap = bmp,
                                    cursorNormX = curNx,
                                    cursorNormY = curNy,
                                    physW = bArr?.get(2) ?: bmp.width,
                                    physH = bArr?.get(3) ?: bmp.height,
                                    keepZoom = keepZoomForFirst
                                )
                            )
                            keepZoomForFirst = true
                        }
                    } catch (_: Exception) {
                        if (isDialogAlive && isLiveMode && !streamUnsupported && streamGeneration.get() == myGen) {
                            isStreamConnected = false
                            currentFps = 0
                            mainHandler.post {
                                if (isDialogAlive && streamGeneration.get() == myGen) {
                                    updateLiveUi()
                                }
                            }
                            scheduleReconnect(myGen, 1200L)
                        }
                    } finally {
                        try { response?.close() } catch (_: Exception) {}
                        if (streamGeneration.get() == myGen) {
                            isStreamConnected = false
                            activeStreamCall = null
                        }
                    }
                }, "ScreenMjpegStream").apply { isDaemon = true }.start()
            }
        }

        fun sendClickAt(action: String, normX: Float, normY: Float) {
            val useLiveStreamNoRefresh = isLiveMode && isStreamConnected && !streamUnsupported
            if (!useLiveStreamNoRefresh) pbLoading.visibility = View.VISIBLE
            screenView.performHapticFeedback(HapticFeedbackConstants.VIRTUAL_KEY)
            screenView.triggerClickFlash(normX, normY)

            val payload = JSONObject().apply {
                put("norm_x", normX.toDouble())
                put("norm_y", normY.toDouble())
                put("action", action)
                put("screen", currentScreen)
                put("refresh", if (useLiveStreamNoRefresh) false else autoRefreshAfterAction)
                put("delay_ms", if (useLiveStreamNoRefresh) 0 else 280)
                put("q", presets[qualityIdx].quality)
                lastBounds?.let { b ->
                    put("bounds", JSONArray().apply { b.forEach { put(it) } })
                }
            }.toString()

            val req = Request.Builder()
                .url("${getBaseUrl()}/api/input/click_at")
                .post(payload.toRequestBody("application/json; charset=utf-8".toMediaType()))
                .build()

            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    mainHandler.post {
                        if (!isDialogAlive) return@post
                        pbLoading.visibility = View.GONE
                        Toast.makeText(context, "❌ Click failed: ${e.message}", Toast.LENGTH_SHORT).show()
                    }
                }

                override fun onResponse(call: Call, response: Response) {
                    val ct = response.header("Content-Type") ?: ""
                    if (ct.contains("image/jpeg")) {
                        applyFrameResponse(response, keepZoom = true)
                    } else {
                        response.close()
                        mainHandler.post {
                            if (isDialogAlive && !useLiveStreamNoRefresh) pbLoading.visibility = View.GONE
                        }
                    }
                }
            })
        }

        fun sendKeyOrText(shortcut: String? = null, text: String? = null) {
            val payload = JSONObject().apply {
                if (shortcut != null) put("shortcut", shortcut)
                if (text != null) put("text", text)
            }.toString()
            val req = Request.Builder()
                .url("${getBaseUrl()}/api/input/key")
                .post(payload.toRequestBody("application/json; charset=utf-8".toMediaType()))
                .build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {}
                override fun onResponse(call: Call, response: Response) {
                    response.close()
                    if ((!isLiveMode || streamUnsupported) && autoRefreshAfterAction) {
                        mainHandler.postDelayed({ fetchFrame(keepZoom = true) }, 320)
                    }
                }
            })
        }

        screenView.onTargetChanged = { _, _, px, py ->
            updateStatusSubtitle(px, py)
        }
        screenView.onDirectTap = { nx, ny ->
            sendClickAt("left_click", nx, ny)
        }

        fun updateMonitorChips() {
            val activeColor = Color.parseColor("#38BDF8")
            val mutedColor = Color.parseColor("#94A3B8")
            chipMonAll.setTextColor(if (currentScreen == "all") activeColor else mutedColor)
            chipMon1.setTextColor(if (currentScreen == "1") activeColor else mutedColor)
            chipMon2.setTextColor(if (currentScreen == "2") activeColor else mutedColor)
        }

        fun switchMonitor(target: String) {
            currentScreen = target
            updateMonitorChips()
            if (isLiveMode && !streamUnsupported) startLiveStream(false) else fetchFrame(keepZoom = false)
        }

        chipMonAll.setOnClickListener { switchMonitor("all") }
        chipMon1.setOnClickListener { switchMonitor("1") }
        chipMon2.setOnClickListener { switchMonitor("2") }

        btnLiveToggle.setOnClickListener {
            if (streamUnsupported) {
                streamUnsupported = false
                isLiveMode = true
            } else {
                isLiveMode = !isLiveMode
            }
            prefs.edit().putBoolean("live_stream_enabled", isLiveMode).apply()
            if (isLiveMode) {
                startLiveStream(true)
            } else {
                stopLiveStream()
                pbLoading.visibility = View.GONE
            }
            updateLiveUi()
        }

        chipQuality.setOnClickListener {
            qualityIdx = (qualityIdx + 1) % presets.size
            prefs.edit().putInt("stream_quality_idx", qualityIdx).apply()
            updateLiveUi()
            val p = presets[qualityIdx]
            Toast.makeText(context, "Stream: ${p.label} (${p.fps} FPS, ${p.maxWidth}px)", Toast.LENGTH_SHORT).show()
            if (isLiveMode && !streamUnsupported) startLiveStream(true)
        }

        chipAutoRefresh.setOnClickListener {
            autoRefreshAfterAction = !autoRefreshAfterAction
            chipAutoRefresh.text = if (autoRefreshAfterAction) "⚡ Auto-Refresh: ON" else "⚡ Auto-Refresh: OFF"
            chipAutoRefresh.setTextColor(Color.parseColor(if (autoRefreshAfterAction) "#10B981" else "#94A3B8"))
        }

        chipDirectTap.setOnClickListener {
            screenView.directTapEnabled = !screenView.directTapEnabled
            prefs.edit().putBoolean("direct_tap_enabled", screenView.directTapEnabled).apply()
            updateDirectTapChip()
            Toast.makeText(
                context,
                if (screenView.directTapEnabled) "Hold & drag to aim • Release to click (2 fingers cancel)"
                else "Drag to aim, then tap Click button",
                Toast.LENGTH_SHORT
            ).show()
        }

        btnClose.setOnClickListener { dialog.dismiss() }
        btnResetZoom.setOnClickListener { screenView.resetZoom() }
        btnRefresh.setOnClickListener {
            if (isLiveMode && !streamUnsupported) {
                startLiveStream(true)
            } else {
                fetchFrame(keepZoom = true)
            }
        }

        // Micro-nudge buttons (4px per tap)
        dialog.findViewById<View>(R.id.btnNudgeUp)?.setOnClickListener { screenView.nudgeTargetPixels(0, -4) }
        dialog.findViewById<View>(R.id.btnNudgeDown)?.setOnClickListener { screenView.nudgeTargetPixels(0, 4) }
        dialog.findViewById<View>(R.id.btnNudgeLeft)?.setOnClickListener { screenView.nudgeTargetPixels(-4, 0) }
        dialog.findViewById<View>(R.id.btnNudgeRight)?.setOnClickListener { screenView.nudgeTargetPixels(4, 0) }

        btnLeftClick.setOnClickListener {
            val (nx, ny) = screenView.getTargetNorm()
            sendClickAt("left_click", nx, ny)
        }
        btnDoubleClick.setOnClickListener {
            val (nx, ny) = screenView.getTargetNorm()
            sendClickAt("double_click", nx, ny)
        }
        btnRightClick.setOnClickListener {
            val (nx, ny) = screenView.getTargetNorm()
            sendClickAt("right_click", nx, ny)
        }
        btnScrollUp.setOnClickListener {
            val (nx, ny) = screenView.getTargetNorm()
            sendClickAt("scroll_up", nx, ny)
        }
        btnScrollDown.setOnClickListener {
            val (nx, ny) = screenView.getTargetNorm()
            sendClickAt("scroll_down", nx, ny)
        }

        dialog.findViewById<View>(R.id.btnScreenEnter)?.setOnClickListener { sendKeyOrText(shortcut = "enter") }
        dialog.findViewById<View>(R.id.btnScreenBack)?.setOnClickListener { sendKeyOrText(shortcut = "backspace") }
        dialog.findViewById<View>(R.id.btnScreenEsc)?.setOnClickListener { sendKeyOrText(shortcut = "esc") }
        dialog.findViewById<View>(R.id.btnScreenCtrlV)?.setOnClickListener { sendKeyOrText(shortcut = "ctrl_v") }
        dialog.findViewById<View>(R.id.btnScreenAltTab)?.setOnClickListener { sendKeyOrText(shortcut = "alt_tab") }
        dialog.findViewById<View>(R.id.btnScreenWinD)?.setOnClickListener { sendKeyOrText(shortcut = "win_d") }

        dialog.findViewById<View>(R.id.btnScreenTypePopup)?.setOnClickListener {
            val input = EditText(context).apply {
                hint = "Type text to send to PC..."
                setTextColor(Color.WHITE)
                setHintTextColor(Color.GRAY)
                setPadding(48, 36, 48, 36)
            }
            AlertDialog.Builder(context)
                .setTitle("⌨️ Type onto PC Screen")
                .setView(input)
                .setPositiveButton("Send") { _, _ ->
                    val txt = input.text.toString()
                    if (txt.isNotEmpty()) sendKeyOrText(text = txt)
                }
                .setNeutralButton("Send + Enter") { _, _ ->
                    val txt = input.text.toString()
                    if (txt.isNotEmpty()) sendKeyOrText(text = txt + "\n")
                }
                .setNegativeButton("Cancel", null)
                .show()
        }

        dialog.setOnDismissListener {
            isDialogAlive = false
            stopLiveStream()
            pendingUiFrame.set(null)
            mainHandler.removeCallbacksAndMessages(null)
        }

        updateMonitorChips()
        updateDirectTapChip()
        updateLiveUi()
        dialog.show()

        if (isLiveMode) {
            startLiveStream(false)
        } else {
            fetchFrame(keepZoom = false)
        }
    }

    private fun readAsciiLine(bis: BufferedInputStream): String? {
        val sb = StringBuilder(64)
        while (true) {
            val b = bis.read()
            if (b < 0) {
                return if (sb.isEmpty()) null else sb.toString()
            }
            if (b == '\n'.code) {
                val len = sb.length
                if (len > 0 && sb[len - 1] == '\r') sb.setLength(len - 1)
                return sb.toString()
            }
            if (sb.length < 4096) sb.append(b.toChar())
        }
    }

    private fun readExact(bis: BufferedInputStream, dst: ByteArray, length: Int): Boolean {
        var offset = 0
        while (offset < length) {
            val n = bis.read(dst, offset, length - offset)
            if (n <= 0) return false
            offset += n
        }
        return true
    }

    private fun readJpegByMarkers(bis: BufferedInputStream): ByteArray? {
        var prev = -1
        var started = false
        val out = ByteArrayOutputStream(65536)
        while (out.size() < 16 * 1024 * 1024) {
            val b = bis.read()
            if (b < 0) return null
            if (!started) {
                if (prev == 0xFF && b == 0xD8) {
                    started = true
                    out.write(0xFF)
                    out.write(0xD8)
                }
            } else {
                out.write(b)
                if (prev == 0xFF && b == 0xD9) {
                    return out.toByteArray()
                }
            }
            prev = b
        }
        return null
    }
}
