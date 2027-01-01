package com.remote.pccontroller

import android.app.AlertDialog
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.view.LayoutInflater
import android.view.View
import android.widget.ImageButton
import android.widget.ProgressBar
import android.widget.TextView
import androidx.appcompat.widget.SwitchCompat
import com.google.android.material.bottomsheet.BottomSheetDialog
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONObject
import java.io.IOException

class DashboardSheet(
    private val context: Context,
    private val client: OkHttpClient,
    private val getBaseUrl: () -> String,
    private val onRequestVaultSync: (Boolean) -> Unit,
    private val onBtSpeakerChanged: (Boolean) -> Unit = {},
    private val onRequestUnlock: (() -> Unit)? = null,
    private val onSendCommand: (String, Boolean) -> Unit
) {
    private val handler = Handler(Looper.getMainLooper())
    private var isOpen = false
    private var isHostPaused = false
    private var pollerRunnable: Runnable? = null

    fun setHostPaused(paused: Boolean) {
        isHostPaused = paused
        val p = pollerRunnable ?: return
        handler.removeCallbacks(p)
        if (!paused && isOpen) {
            handler.post(p)
        }
    }

    fun show() {
        val dialog = BottomSheetDialog(context)
        val view = LayoutInflater.from(context).inflate(R.layout.bottom_sheet_dashboard, null)
        dialog.setContentView(view)

        val tvTitle = view.findViewById<TextView>(R.id.tvDashTitle)
        val tvSub = view.findViewById<TextView>(R.id.tvDashSubtitle)
        val tvCpu = view.findViewById<TextView>(R.id.tvDashCpu)
        val pbCpu = view.findViewById<ProgressBar>(R.id.pbDashCpu)
        val tvRam = view.findViewById<TextView>(R.id.tvDashRam)
        val pbRam = view.findViewById<ProgressBar>(R.id.pbDashRam)
        val tvDisk = view.findViewById<TextView>(R.id.tvDashDisk)
        val pbDisk = view.findViewById<ProgressBar>(R.id.pbDashDisk)
        val tvExtra = view.findViewById<TextView>(R.id.tvDashExtraInfo)
        val layoutTimer = view.findViewById<View>(R.id.layoutDashActiveTimer)
        val tvTimer = view.findViewById<TextView>(R.id.tvDashTimerText)
        val btnCancelTimer = view.findViewById<View>(R.id.btnDashCancelTimer)
        val tvVaultTitle = view.findViewById<TextView>(R.id.tvDashVaultTitle)
        val tvVaultStatus = view.findViewById<TextView>(R.id.tvDashVaultStatus)
        val swVaultSync = view.findViewById<SwitchCompat>(R.id.swDashVaultSync)
        val btnVaultSyncNow = view.findViewById<View>(R.id.btnDashVaultSyncNow)
        val btnDndToggle = view.findViewById<TextView>(R.id.btnDashDndToggle)
        val btnBtSpeaker = view.findViewById<TextView>(R.id.btnDashBtSpeaker)
        val btnUnlock = view.findViewById<TextView>(R.id.btnDashUnlock)

        btnUnlock?.setOnClickListener {
            onRequestUnlock?.invoke()
        }

        fun renderUnlockButton(locked: Boolean, configured: Boolean, serviceMode: Boolean) {
            if (!serviceMode) {
                btnUnlock?.text = "🔓 Unlock PC (Install PCController MSI)"
                btnUnlock?.setTextColor(android.graphics.Color.parseColor("#94A3B8"))
                return
            }
            if (locked) {
                btnUnlock?.text = if (configured) "🔓 PC LOCKED — Biometric Unlock" else "🔓 PC LOCKED — Unlock (Setup Vault for 1-Tap)"
                btnUnlock?.setTextColor(android.graphics.Color.parseColor("#ECFDF5"))
                val density = context.resources.displayMetrics.density
                btnUnlock?.background = android.graphics.drawable.GradientDrawable().apply {
                    shape = android.graphics.drawable.GradientDrawable.RECTANGLE
                    cornerRadius = 20f * density
                    setColor(android.graphics.Color.parseColor("#065F46"))
                    setStroke((1f * density).toInt().coerceAtLeast(1), android.graphics.Color.parseColor("#34D399"))
                }
            } else {
                btnUnlock?.text = "🔓 Remote Unlock Ready (PC is Unlocked)"
                btnUnlock?.setTextColor(android.graphics.Color.parseColor("#6EE7B7"))
                btnUnlock?.setBackgroundResource(R.drawable.bg_chip)
            }
        }

        var currentBtSpeaker = false
        var btSpeakerBusy = false
        fun renderBtSpeakerButton(on: Boolean, savedVol: Int = -1) {
            currentBtSpeaker = on
            btnBtSpeaker?.text = if (on) {
                if (savedVol >= 0) "🔊 Phone BT Speaker: ON (PC 100%, saved $savedVol%)"
                else "🔊 Phone BT Speaker: ON (PC 100%)"
            } else {
                "🔊 Phone Bluetooth Speaker: OFF"
            }
            btnBtSpeaker?.setTextColor(
                android.graphics.Color.parseColor(if (on) "#CFFAFE" else "#94A3B8")
            )
            if (on) {
                val density = context.resources.displayMetrics.density
                val bg = android.graphics.drawable.GradientDrawable().apply {
                    shape = android.graphics.drawable.GradientDrawable.RECTANGLE
                    cornerRadius = 20f * density
                    setColor(android.graphics.Color.parseColor("#083344"))
                    setStroke((1f * density).toInt().coerceAtLeast(1), android.graphics.Color.parseColor("#38BDF8"))
                }
                btnBtSpeaker?.background = bg
            } else {
                btnBtSpeaker?.setBackgroundResource(R.drawable.bg_chip)
            }
        }

        fun fetchBtSpeakerState() {
            val req = Request.Builder().url("${getBaseUrl()}/api/bt_speaker").get().build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {}
                override fun onResponse(call: Call, response: Response) {
                    val text = response.body?.string() ?: ""
                    response.close()
                    try {
                        val j = JSONObject(text)
                        val on = j.optBoolean("enabled", false)
                        val saved = if (j.optBoolean("has_saved_volume", false)) j.optInt("saved_prev_volume", -1) else -1
                        onBtSpeakerChanged(on)
                        handler.post { if (isOpen) renderBtSpeakerButton(on, saved) }
                    } catch (_: Exception) {}
                }
            })
        }

        btnBtSpeaker?.setOnClickListener {
            if (btSpeakerBusy) return@setOnClickListener
            val want = !currentBtSpeaker
            if (want && !BluetoothTunnelManager.isAdapterEnabled(context)) {
                android.widget.Toast.makeText(context, "ᛒ Turn phone Bluetooth ON first", android.widget.Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            btSpeakerBusy = true
            btnBtSpeaker.text = if (want) "⏳ Connecting PC BT Speaker..." else "⏳ Disconnecting..."
            val payload = JSONObject().apply {
                put("enabled", want)
                val mac = BluetoothTunnelManager.getSavedMac(context)
                if (mac.isNotEmpty()) put("bt_mac", mac)
                put("device_name", android.os.Build.MODEL ?: "")
            }.toString().toRequestBody("application/json".toMediaType())
            val req = Request.Builder().url("${getBaseUrl()}/api/bt_speaker").post(payload).build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    btSpeakerBusy = false
                    handler.post {
                        if (isOpen) renderBtSpeakerButton(currentBtSpeaker)
                        android.widget.Toast.makeText(context, "❌ BT Speaker error: ${e.message}", android.widget.Toast.LENGTH_LONG).show()
                    }
                }
                override fun onResponse(call: Call, response: Response) {
                    btSpeakerBusy = false
                    val respText = response.body?.string() ?: ""
                    val ok = response.isSuccessful
                    response.close()
                    try {
                        val j = JSONObject(respText)
                        val on = j.optBoolean("enabled", false)
                        val saved = if (j.optBoolean("has_saved_volume", false)) j.optInt("saved_prev_volume", -1) else -1
                        val msg = j.optString("message", if (ok) "Updated" else "BT Speaker failed")
                        onBtSpeakerChanged(on)
                        handler.post {
                            if (isOpen) renderBtSpeakerButton(on, saved)
                            android.widget.Toast.makeText(context, msg, android.widget.Toast.LENGTH_LONG).show()
                        }
                    } catch (_: Exception) {
                        handler.post { if (isOpen) renderBtSpeakerButton(currentBtSpeaker) }
                    }
                }
            })
        }

        var currentDnd = false
        fun renderDndButton(on: Boolean) {
            currentDnd = on
            btnDndToggle?.text = if (on) "🌙 PC Focus Mode (DND): ON — Zero Popups" else "🌙 PC Focus Mode (DND): OFF"
            btnDndToggle?.setTextColor(
                android.graphics.Color.parseColor(if (on) "#DDD6FE" else "#94A3B8")
            )
            if (on) {
                val density = context.resources.displayMetrics.density
                val bg = android.graphics.drawable.GradientDrawable().apply {
                    shape = android.graphics.drawable.GradientDrawable.RECTANGLE
                    cornerRadius = 20f * density
                    setColor(android.graphics.Color.parseColor("#2E1065"))
                    setStroke((1f * density).toInt().coerceAtLeast(1), android.graphics.Color.parseColor("#8B5CF6"))
                }
                btnDndToggle?.background = bg
            } else {
                btnDndToggle?.setBackgroundResource(R.drawable.bg_chip)
            }
        }

        btnDndToggle?.setOnClickListener {
            val next = !currentDnd
            val body = JSONObject().put("enabled", next).toString().toRequestBody("application/json".toMediaType())
            val req = Request.Builder().url("${getBaseUrl()}/api/dnd").post(body).build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {}
                override fun onResponse(call: Call, response: Response) {
                    val respText = response.body?.string() ?: ""
                    response.close()
                    try {
                        val j = JSONObject(respText)
                        val state = j.optBoolean("enabled", next)
                        handler.post { if (isOpen) renderDndButton(state) }
                    } catch (_: Exception) {}
                }
            })
        }

        val cachedLetter = PhotoVaultSyncEngine.getCachedDriveLetter(context)
        tvVaultTitle?.text = "📸 Photo Vault (Drive $cachedLetter:)"
        tvVaultStatus?.text = PhotoVaultSyncEngine.getLastStatusText(context)
        swVaultSync?.isChecked = PhotoVaultSyncEngine.isAutoSyncEnabled(context)
        swVaultSync?.setOnCheckedChangeListener { _, isChecked ->
            if (isChecked) {
                onRequestVaultSync(false)
            } else {
                PhotoVaultSyncEngine.setAutoSyncEnabled(context, false)
                tvVaultStatus?.text = "Auto-backup paused"
            }
        }
        btnVaultSyncNow?.setOnClickListener {
            onRequestVaultSync(true)
            tvVaultStatus?.text = "Starting backup to Drive $cachedLetter:..."
        }

        view.findViewById<ImageButton>(R.id.btnCloseDashboard)?.setOnClickListener { dialog.dismiss() }

        view.findViewById<View>(R.id.btnDashScreenOff)?.setOnClickListener {
            onSendCommand("screen off", false)
            dialog.dismiss()
        }
        view.findViewById<View>(R.id.btnDashScreenOn)?.setOnClickListener {
            onSendCommand("screen on", false)
            dialog.dismiss()
        }
        view.findViewById<View>(R.id.btnDashLock)?.setOnClickListener {
            onSendCommand("lock", false)
            dialog.dismiss()
        }
        view.findViewById<View>(R.id.btnDashSleepNow)?.setOnClickListener {
            confirm("Sleep PC", "Put PC to Sleep now?") {
                onSendCommand("sleep", true)
                dialog.dismiss()
            }
        }
        view.findViewById<View>(R.id.btnDashSleep15)?.setOnClickListener { onSendCommand("sleep 15m", false); dialog.dismiss() }
        view.findViewById<View>(R.id.btnDashSleep30)?.setOnClickListener { onSendCommand("sleep 30m", false); dialog.dismiss() }
        view.findViewById<View>(R.id.btnDashSleep60)?.setOnClickListener { onSendCommand("sleep 1h", false); dialog.dismiss() }
        view.findViewById<View>(R.id.btnDashRain15)?.setOnClickListener { onSendCommand("sleep rain 15m", false); dialog.dismiss() }
        view.findViewById<View>(R.id.btnDashRestart)?.setOnClickListener {
            confirm("Restart PC", "Are you sure you want to restart the PC?") {
                onSendCommand("restart", true)
                dialog.dismiss()
            }
        }
        view.findViewById<View>(R.id.btnDashShutdown)?.setOnClickListener {
            confirm("Shutdown PC", "Are you sure you want to shut down the PC?") {
                onSendCommand("shutdown", true)
                dialog.dismiss()
            }
        }
        btnCancelTimer?.setOnClickListener {
            onSendCommand("cancel", false)
            layoutTimer.visibility = View.GONE
        }

        fun fetchOnce() {
            if (!isOpen) return
            val req = Request.Builder().url("${getBaseUrl()}/api/system/stats").get().build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {}
                override fun onResponse(call: Call, response: Response) {
                    val body = response.body?.string() ?: ""
                    response.close()
                    try {
                        val j = JSONObject(body)
                        if (j.optString("status") == "success") {
                            val host = j.optString("hostname", "PC")
                            val os = j.optString("os", "Windows")
                            val ip = j.optString("primary_ip", "")
                            val cpu = j.optDouble("cpu_percent", 0.0)
                            val ramUsed = j.optDouble("ram_used_gb", 0.0)
                            val ramTot = j.optDouble("ram_total_gb", 0.0)
                            val ramPct = j.optInt("ram_percent", 0)
                            val diskFree = j.optDouble("disk_free_gb", 0.0)
                            val diskTot = j.optDouble("disk_total_gb", 0.0)
                            val diskPct = j.optInt("disk_percent", 0)
                            val uptime = j.optString("uptime_human", "")
                            val win = j.optString("active_window", "")
                            val batObj = j.optJSONObject("battery")
                            val timerObj = j.optJSONObject("power_timer")
                            val dndOn = j.optBoolean("dnd", j.optBoolean("silent_mode", false))
                            val isLocked = j.optBoolean("locked", false)
                            val unlockCfg = j.optBoolean("unlock_configured", false)
                            val svcMode = j.optBoolean("service_mode", false)

                            handler.post {
                                if (!isOpen) return@post
                                renderDndButton(dndOn)
                                renderUnlockButton(isLocked, unlockCfg, svcMode)
                                tvTitle.text = "📊 $host"
                                tvSub.text = "$os • $ip"
                                tvCpu.text = "${cpu}%"
                                pbCpu.progress = cpu.toInt().coerceIn(0, 100)
                                tvRam.text = "$ramUsed / $ramTot GB ($ramPct%)"
                                pbRam.progress = ramPct.coerceIn(0, 100)
                                tvDisk.text = "$diskFree GB free / $diskTot GB"
                                pbDisk.progress = diskPct.coerceIn(0, 100)

                                val sb = StringBuilder("🕒 Uptime: $uptime")
                                if (batObj != null) {
                                    val bp = batObj.optInt("percent", 0)
                                    val plugged = batObj.optBoolean("plugged", false)
                                    sb.append("  •  🔋 $bp%${if (plugged) " ⚡" else ""}")
                                }
                                if (win.isNotEmpty()) {
                                    sb.append("\n🪟 Active: $win")
                                }
                                tvExtra.text = sb.toString()
                                val letterNow = PhotoVaultSyncEngine.getCachedDriveLetter(context)
                                tvVaultTitle?.text = "📸 Photo Vault (Drive $letterNow:)"
                                tvVaultStatus?.text = PhotoVaultSyncEngine.getLastStatusText(context)

                                if (timerObj != null) {
                                    val act = timerObj.optString("action", "Timer").replaceFirstChar { it.uppercase() }
                                    val rem = timerObj.optString("remaining_human", "")
                                    layoutTimer.visibility = View.VISIBLE
                                    tvTimer.text = "⏱️ $act in $rem"
                                } else {
                                    layoutTimer.visibility = View.GONE
                                }
                            }
                        }
                    } catch (_: Exception) {}
                }
            })
        }

        val poller = object : Runnable {
            override fun run() {
                if (!isOpen || isHostPaused) return
                fetchOnce()
                handler.postDelayed(this, 3000)
            }
        }
        pollerRunnable = poller

        isOpen = true
        dialog.setOnDismissListener {
            isOpen = false
            pollerRunnable = null
            handler.removeCallbacks(poller)
        }
        dialog.show()
        fetchBtSpeakerState()
        if (!isHostPaused) handler.post(poller)
    }

    private fun confirm(title: String, msg: String, onYes: () -> Unit) {
        AlertDialog.Builder(context)
            .setTitle(title)
            .setMessage(msg)
            .setPositiveButton("Yes") { _, _ -> onYes() }
            .setNegativeButton("Cancel", null)
            .show()
    }
}
