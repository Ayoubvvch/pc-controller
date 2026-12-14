package com.remote.pccontroller

import android.app.AlertDialog
import android.app.Dialog
import android.content.Context
import android.graphics.BitmapFactory
import android.graphics.Color
import android.os.Handler
import android.os.Looper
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
import java.io.IOException

class ScreenControlDialog(
    private val context: Context,
    private val client: OkHttpClient,
    private val getBaseUrl: () -> String,
    private val initialScreen: String = "all"
) {
    private val mainHandler = Handler(Looper.getMainLooper())
    private var currentScreen = initialScreen
    private var autoRefreshAfterAction = true
    private var lastBounds: IntArray? = null

    fun show() {
        val dialog = Dialog(context, android.R.style.Theme_Black_NoTitleBar_Fullscreen)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_screen_control)

        val btnClose = dialog.findViewById<ImageButton>(R.id.btnCloseScreenControl)
        val tvCoords = dialog.findViewById<TextView>(R.id.tvScreenCoords)
        val btnResetZoom = dialog.findViewById<TextView>(R.id.btnScreenResetZoom)
        val btnRefresh = dialog.findViewById<TextView>(R.id.btnScreenRefreshNow)
        val pbLoading = dialog.findViewById<ProgressBar>(R.id.pbScreenFrameLoading)
        val screenView = dialog.findViewById<ScreenControlView>(R.id.screenControlView)

        val chipMonAll = dialog.findViewById<TextView>(R.id.chipMonAll)
        val chipMon1 = dialog.findViewById<TextView>(R.id.chipMon1)
        val chipMon2 = dialog.findViewById<TextView>(R.id.chipMon2)
        val chipAutoRefresh = dialog.findViewById<TextView>(R.id.chipToggleAutoRefresh)
        val chipDirectTap = dialog.findViewById<TextView>(R.id.chipToggleDirectTap)

        val btnLeftClick = dialog.findViewById<TextView>(R.id.btnScreenLeftClick)
        val btnDoubleClick = dialog.findViewById<TextView>(R.id.btnScreenDoubleClick)
        val btnRightClick = dialog.findViewById<TextView>(R.id.btnScreenRightClick)
        val btnScrollUp = dialog.findViewById<TextView>(R.id.btnScreenScrollUp)
        val btnScrollDown = dialog.findViewById<TextView>(R.id.btnScreenScrollDown)

        fun applyFrameResponse(response: Response, keepZoom: Boolean) {
            val boundsHdr = response.header("X-Screen-Bounds")
            val cursorHdr = response.header("X-Cursor-Pos")
            val bytes = if (response.isSuccessful) response.body?.bytes() else null
            response.close()

            if (bytes != null) {
                val bmp = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                if (bmp != null) {
                    val bArr = boundsHdr?.split(",")?.mapNotNull { it.trim().toIntOrNull() }?.takeIf { it.size == 4 }?.toIntArray()
                    if (bArr != null) lastBounds = bArr

                    var curNx = -1f
                    var curNy = -1f
                    val cArr = cursorHdr?.split(",")?.mapNotNull { it.trim().toIntOrNull() }?.takeIf { it.size == 2 }
                    if (cArr != null && bArr != null && bArr[2] > 0 && bArr[3] > 0) {
                        curNx = (cArr[0] - bArr[0]).toFloat() / bArr[2].toFloat()
                        curNy = (cArr[1] - bArr[1]).toFloat() / bArr[3].toFloat()
                    }

                    mainHandler.post {
                        pbLoading.visibility = View.GONE
                        screenView.setScreenBitmap(bmp, curNx, curNy, keepZoom = keepZoom)
                    }
                    return
                }
            }
            mainHandler.post {
                pbLoading.visibility = View.GONE
                Toast.makeText(context, "⚠️ Could not capture PC screen", Toast.LENGTH_SHORT).show()
            }
        }

        fun fetchFrame(keepZoom: Boolean = true) {
            pbLoading.visibility = View.VISIBLE
            val req = Request.Builder()
                .url("${getBaseUrl()}/api/screen/frame?screen=$currentScreen&q=70&t=${System.currentTimeMillis()}")
                .get()
                .build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    mainHandler.post {
                        pbLoading.visibility = View.GONE
                        Toast.makeText(context, "❌ Connection failed: ${e.message}", Toast.LENGTH_SHORT).show()
                    }
                }
                override fun onResponse(call: Call, response: Response) {
                    applyFrameResponse(response, keepZoom)
                }
            })
        }

        fun sendClickAt(action: String, normX: Float, normY: Float) {
            pbLoading.visibility = View.VISIBLE
            screenView.performHapticFeedback(HapticFeedbackConstants.VIRTUAL_KEY)

            val payload = JSONObject().apply {
                put("norm_x", normX.toDouble())
                put("norm_y", normY.toDouble())
                put("action", action)
                put("screen", currentScreen)
                put("refresh", autoRefreshAfterAction)
                put("delay_ms", 360)
                put("q", 70)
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
                        mainHandler.post { pbLoading.visibility = View.GONE }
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
                    if (autoRefreshAfterAction) {
                        mainHandler.postDelayed({ fetchFrame(keepZoom = true) }, 320)
                    }
                }
            })
        }

        screenView.onTargetChanged = { _, _, px, py ->
            tvCoords.text = "🎯 Target: ($px, $py)  •  ${if (autoRefreshAfterAction) "Auto-Refresh ON" else "Manual Refresh"}"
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

        chipMonAll.setOnClickListener { currentScreen = "all"; updateMonitorChips(); fetchFrame(keepZoom = false) }
        chipMon1.setOnClickListener { currentScreen = "1"; updateMonitorChips(); fetchFrame(keepZoom = false) }
        chipMon2.setOnClickListener { currentScreen = "2"; updateMonitorChips(); fetchFrame(keepZoom = false) }

        chipAutoRefresh.setOnClickListener {
            autoRefreshAfterAction = !autoRefreshAfterAction
            chipAutoRefresh.text = if (autoRefreshAfterAction) "⚡ Auto-Refresh: ON" else "⚡ Auto-Refresh: OFF"
            chipAutoRefresh.setTextColor(Color.parseColor(if (autoRefreshAfterAction) "#10B981" else "#94A3B8"))
        }

        chipDirectTap.setOnClickListener {
            screenView.directTapEnabled = !screenView.directTapEnabled
            chipDirectTap.text = if (screenView.directTapEnabled) "👆 Direct Tap: ON" else "👆 Direct Tap: OFF"
            chipDirectTap.setTextColor(Color.parseColor(if (screenView.directTapEnabled) "#38BDF8" else "#94A3B8"))
            Toast.makeText(
                context,
                if (screenView.directTapEnabled) "Tap anywhere to click immediately" else "Drag to aim, then tap Click button",
                Toast.LENGTH_SHORT
            ).show()
        }

        btnClose.setOnClickListener { dialog.dismiss() }
        btnResetZoom.setOnClickListener { screenView.resetZoom() }
        btnRefresh.setOnClickListener { fetchFrame(keepZoom = true) }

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

        updateMonitorChips()
        dialog.show()
        fetchFrame(keepZoom = false)
    }
}
