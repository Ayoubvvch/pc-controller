package com.remote.pccontroller

import android.app.Dialog
import android.content.Context
import android.view.MotionEvent
import android.view.View
import android.view.Window
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageButton
import android.widget.SeekBar
import android.widget.TextView
import android.widget.Toast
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
import kotlin.math.roundToInt

class TrackpadDialog(
    private val context: Context,
    private val client: OkHttpClient,
    private val getBaseUrl: () -> String,
    private val onSendCommand: (String) -> Unit
) {
    private var sensitivity = 1.8f
    private var accumDx = 0f
    private var accumDy = 0f
    private var lastFlushMs = 0L

    fun show() {
        val dialog = Dialog(context, android.R.style.Theme_Black_NoTitleBar_Fullscreen)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_trackpad_remote)

        val btnClose = dialog.findViewById<ImageButton>(R.id.btnCloseTrackpad)
        val sbSens = dialog.findViewById<SeekBar>(R.id.sbTrackpadSensitivity)
        val tvSens = dialog.findViewById<TextView>(R.id.tvTrackpadSensitivityVal)
        val surface = dialog.findViewById<FrameLayout>(R.id.touchpadSurface)
        val btnLeft = dialog.findViewById<TextView>(R.id.btnMouseLeft)
        val btnMiddle = dialog.findViewById<TextView>(R.id.btnMouseMiddle)
        val btnRight = dialog.findViewById<TextView>(R.id.btnMouseRight)
        val etType = dialog.findViewById<EditText>(R.id.etRemoteType)
        val btnType = dialog.findViewById<TextView>(R.id.btnSendRemoteType)

        btnClose.setOnClickListener { dialog.dismiss() }

        sbSens.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(seekBar: SeekBar?, progress: Int, fromUser: Boolean) {
                sensitivity = (0.5f + progress * 0.1f)
                tvSens.text = String.format(java.util.Locale.US, "%.1fx", sensitivity)
            }
            override fun onStartTrackingTouch(seekBar: SeekBar?) {}
            override fun onStopTrackingTouch(seekBar: SeekBar?) {}
        })

        // Media Transport Deck
        dialog.findViewById<View>(R.id.btnMediaPrev)?.setOnClickListener { sendMedia("prev") }
        dialog.findViewById<View>(R.id.btnMediaPlayPause)?.setOnClickListener { sendMedia("play_pause") }
        dialog.findViewById<View>(R.id.btnMediaNext)?.setOnClickListener { sendMedia("next") }
        dialog.findViewById<View>(R.id.btnMediaVolDown)?.setOnClickListener { sendMedia("vol_down") }
        dialog.findViewById<View>(R.id.btnMediaVolUp)?.setOnClickListener { sendMedia("vol_up") }
        dialog.findViewById<View>(R.id.btnMediaMute)?.setOnClickListener { sendMedia("mute") }
        dialog.findViewById<View>(R.id.btnMediaScreenOff)?.setOnClickListener {
            postJson("/api/screen/off", JSONObject())
            Toast.makeText(context, "🖥️ Monitors turned off", Toast.LENGTH_SHORT).show()
        }
        dialog.findViewById<View>(R.id.btnMediaScreenOn)?.setOnClickListener {
            postJson("/api/screen/on", JSONObject())
            Toast.makeText(context, "☀️ Monitors woken up", Toast.LENGTH_SHORT).show()
        }

        // Mouse Buttons
        btnLeft.setOnClickListener { sendMouse("left_click") }
        btnMiddle.setOnClickListener { sendMouse("middle_click") }
        btnRight.setOnClickListener { sendMouse("right_click") }

        // Touchpad Gesture Engine
        var lastX = 0f
        var lastY = 0f
        var downX = 0f
        var downY = 0f
        var downTime = 0L
        var lastTapTime = 0L
        var maxPointers = 1
        var twoFingerScrollAccum = 0f
        var movedSignificantly = false
        var activePointerId = MotionEvent.INVALID_POINTER_ID

        surface.setOnTouchListener { _, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    activePointerId = event.getPointerId(0)
                    lastX = event.x
                    lastY = event.y
                    downX = event.x
                    downY = event.y
                    downTime = System.currentTimeMillis()
                    maxPointers = 1
                    twoFingerScrollAccum = 0f
                    movedSignificantly = false
                    true
                }
                MotionEvent.ACTION_POINTER_DOWN -> {
                    maxPointers = maxOf(maxPointers, event.pointerCount)
                    val idx = event.findPointerIndex(activePointerId).takeIf { it >= 0 } ?: 0
                    lastX = event.getX(idx)
                    lastY = event.getY(idx)
                    true
                }
                MotionEvent.ACTION_POINTER_UP -> {
                    val liftedIdx = event.actionIndex
                    val liftedId = event.getPointerId(liftedIdx)
                    if (liftedId == activePointerId) {
                        val newIdx = if (liftedIdx == 0) 1 else 0
                        if (newIdx < event.pointerCount) {
                            activePointerId = event.getPointerId(newIdx)
                            lastX = event.getX(newIdx)
                            lastY = event.getY(newIdx)
                        }
                    }
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    val idx = event.findPointerIndex(activePointerId).takeIf { it >= 0 } ?: 0
                    val curX = event.getX(idx)
                    val curY = event.getY(idx)
                    val dx = curX - lastX
                    val dy = curY - lastY
                    lastX = curX
                    lastY = curY

                    if (abs(curX - downX) > 10 || abs(curY - downY) > 10) {
                        movedSignificantly = true
                    }

                    if (event.pointerCount >= 2) {
                        twoFingerScrollAccum += dy
                        if (abs(twoFingerScrollAccum) >= 18f) {
                            val wheelDelta = (-twoFingerScrollAccum * 4f).roundToInt()
                            twoFingerScrollAccum = 0f
                            sendMouse("scroll", delta = wheelDelta)
                        }
                    } else if (maxPointers == 1) {
                        accumDx += dx * sensitivity
                        accumDy += dy * sensitivity
                        val now = System.currentTimeMillis()
                        if (now - lastFlushMs >= 22 && (abs(accumDx) >= 1f || abs(accumDy) >= 1f)) {
                            val sendX = accumDx.roundToInt()
                            val sendY = accumDy.roundToInt()
                            accumDx -= sendX
                            accumDy -= sendY
                            lastFlushMs = now
                            if (sendX != 0 || sendY != 0) {
                                sendMouse("move", dx = sendX, dy = sendY)
                            }
                        }
                    }
                    true
                }
                MotionEvent.ACTION_UP -> {
                    activePointerId = MotionEvent.INVALID_POINTER_ID
                    if (abs(accumDx) >= 1f || abs(accumDy) >= 1f) {
                        sendMouse("move", dx = accumDx.roundToInt(), dy = accumDy.roundToInt())
                        accumDx = 0f
                        accumDy = 0f
                    }
                    val elapsed = System.currentTimeMillis() - downTime
                    if (!movedSignificantly && elapsed < 260) {
                        if (maxPointers >= 2) {
                            sendMouse("right_click")
                        } else {
                            val now = System.currentTimeMillis()
                            if (now - lastTapTime < 280) {
                                sendMouse("double_click")
                                lastTapTime = 0L
                            } else {
                                sendMouse("left_click")
                                lastTapTime = now
                            }
                        }
                    }
                    true
                }
                else -> false
            }
        }

        // Shortcuts
        val shortcuts = mapOf(
            R.id.keyEsc to "esc",
            R.id.keySpace to "space",
            R.id.keyEnter to "enter",
            R.id.keyBack to "backspace",
            R.id.keyAltTab to "alt_tab",
            R.id.keyWinD to "win_d",
            R.id.keyCtrlC to "ctrl_c",
            R.id.keyCtrlV to "ctrl_v",
            R.id.keyCtrlZ to "ctrl_z",
            R.id.keyF11 to "f11",
            R.id.keyLeft to "left",
            R.id.keyRight to "right",
            R.id.keyUp to "up",
            R.id.keyDown to "down"
        )
        for ((id, code) in shortcuts) {
            dialog.findViewById<View>(id)?.setOnClickListener {
                postJson("/api/input/key", JSONObject().put("shortcut", code))
            }
        }

        val submitText = {
            val txt = etType.text.toString()
            if (txt.isNotEmpty()) {
                postJson("/api/input/key", JSONObject().put("text", txt))
                etType.text.clear()
            }
        }
        btnType.setOnClickListener { submitText() }
        etType.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_SEND) {
                submitText()
                true
            } else false
        }

        dialog.show()
    }

    private fun sendMouse(action: String, dx: Int = 0, dy: Int = 0, delta: Int = 0) {
        val body = JSONObject().apply {
            put("action", action)
            if (dx != 0) put("dx", dx)
            if (dy != 0) put("dy", dy)
            if (delta != 0) put("delta", delta)
        }
        postJson("/api/input/mouse", body)
    }

    private fun sendMedia(action: String) {
        postJson("/api/media", JSONObject().put("action", action))
    }

    private fun postJson(path: String, json: JSONObject) {
        val reqBody = json.toString().toRequestBody("application/json; charset=utf-8".toMediaType())
        val req = Request.Builder().url("${getBaseUrl()}$path").post(reqBody).build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                response.close()
            }
        })
    }
}
