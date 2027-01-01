package com.remote.pccontroller

import android.app.AlertDialog
import android.app.Dialog
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.text.Editable
import android.text.TextWatcher
import android.util.Base64
import android.view.KeyEvent
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.view.Window
import android.view.inputmethod.EditorInfo
import android.widget.EditText
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.SeekBar
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.appcompat.widget.SwitchCompat
import androidx.core.content.FileProvider
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.bottomsheet.BottomSheetDialog
import okhttp3.*
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.HttpURLConnection
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.URL
import java.net.URLEncoder
import java.text.SimpleDateFormat
import java.util.*
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

class MainActivity : AppCompatActivity() {

    private lateinit var prefs: SharedPreferences

    private val authInterceptor = Interceptor { chain ->
        val token = prefs.getString("auth_token", null)
        val newReq = if (!token.isNullOrEmpty()) {
            chain.request().newBuilder().header("X-Auth-Token", token).build()
        } else {
            chain.request()
        }
        chain.proceed(newReq)
    }

    private val client: OkHttpClient by lazy {
        OkHttpClient.Builder()
            .connectTimeout(10, TimeUnit.SECONDS)
            .readTimeout(60, TimeUnit.SECONDS)
            .writeTimeout(60, TimeUnit.SECONDS)
            .addInterceptor(authInterceptor)
            .build()
    }

    private val pingClient: OkHttpClient by lazy {
        OkHttpClient.Builder()
            .connectTimeout(2, TimeUnit.SECONDS)
            .readTimeout(3, TimeUnit.SECONDS)
            .writeTimeout(3, TimeUnit.SECONDS)
            .addInterceptor(authInterceptor)
            .build()
    }

    private val btPingClient: OkHttpClient by lazy {
        OkHttpClient.Builder()
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(8, TimeUnit.SECONDS)
            .writeTimeout(8, TimeUnit.SECONDS)
            .addInterceptor(authInterceptor)
            .build()
    }

    private val transferClient: OkHttpClient by lazy {
        OkHttpClient.Builder()
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(0, TimeUnit.SECONDS)
            .writeTimeout(0, TimeUnit.SECONDS)
            .addInterceptor(authInterceptor)
            .build()
    }

    companion object {
        private const val TAB_CONTROL = 0
        private const val TAB_CLIPBOARD = 1
        private const val TAB_FILES = 2
        private const val TAB_SETTINGS = 3
    }

    // Active ephemeral transfers (Files tab — never saved as conversation)
    private val activeTransfers = mutableListOf<ChatMessage>()
    private lateinit var transferAdapter: TransferCardAdapter

    // Navigation & Tab Views
    private var currentTab = TAB_CONTROL
    private lateinit var tabControl: View
    private lateinit var tabClipboard: View
    private lateinit var tabFiles: View
    private lateinit var tabSettings: View
    private lateinit var navControl: View
    private lateinit var navClipboard: View
    private lateinit var navFiles: View
    private lateinit var navSettings: View
    private lateinit var tvNavControl: TextView
    private lateinit var tvNavClipboard: TextView
    private lateinit var tvNavFiles: TextView
    private lateinit var tvNavSettings: TextView

    // Header Views
    private lateinit var btnRefresh: ImageButton
    private lateinit var tvConnectionStatus: TextView
    private lateinit var tvHeaderVersion: TextView
    private lateinit var tvTransportPill: TextView

    // Ephemeral Feedback Banner
    private lateinit var layoutFeedbackBanner: View
    private lateinit var tvFeedbackText: TextView
    private val feedbackHandler = Handler(Looper.getMainLooper())
    private var hideFeedbackRunnable: Runnable? = null

    // Control Tab Views
    private var cardHeroUnlock: View? = null
    private var tvHeroUnlockTitle: TextView? = null
    private var tvHeroUnlockSub: TextView? = null
    private var tvHeroUnlockBadge: TextView? = null
    private var tvHomeHostTitle: TextView? = null
    private var tvHomeBatteryBadge: TextView? = null
    private var tvHomeCpu: TextView? = null
    private var pbHomeCpu: ProgressBar? = null
    private var tvHomeRam: TextView? = null
    private var pbHomeRam: ProgressBar? = null
    private var tvHomeDisk: TextView? = null
    private var pbHomeDisk: ProgressBar? = null
    private var tvHomeExtraInfo: TextView? = null
    private var layoutHomeActiveTimer: View? = null
    private var tvHomeTimerText: TextView? = null
    private var tvTileVolumeIcon: TextView? = null
    private var tvTileVolumeSub: TextView? = null
    private var tileBtSpeaker: View? = null
    private var tvTileBtSpeakerTitle: TextView? = null
    private var tvTileBtSpeakerSub: TextView? = null
    private var btnHomeDndToggle: TextView? = null
    private var currentDndState = false

    // Clipboard Tab Views
    private var clipTabReloadFn: (() -> Unit)? = null

    // Files Tab Views
    private var layoutActiveTransfers: View? = null
    private var rvActiveTransfers: RecyclerView? = null
    private var tvFilesVaultTitle: TextView? = null
    private var tvFilesVaultStatus: TextView? = null
    private var swFilesVaultSync: SwitchCompat? = null

    // Settings Tab refresh callback
    private var refreshSettingsTabFn: (() -> Unit)? = null

    private val timeFormat = SimpleDateFormat("hh:mm a", Locale.getDefault())

    private var isPcConnected: Boolean = false
    private var isCheckingConnection: Boolean = false
    private var connectedHostname: String = "PC"
    private val connectionGeneration = java.util.concurrent.atomic.AtomicInteger(0)
    private val pendingConnectionActions = Collections.synchronizedList(mutableListOf<() -> Unit>())
    private val connectionHandler = Handler(Looper.getMainLooper())
    private val connectionTimeoutRunnable = Runnable { handleConnectionTimeout() }

    private val telemetryHandler = Handler(Looper.getMainLooper())
    private var isForeground = false
    private val telemetryRunnable = object : Runnable {
        override fun run() {
            if (isForeground && isPcConnected) {
                fetchHeaderTelemetry()
            }
            if (isForeground) {
                telemetryHandler.postDelayed(this, 7000)
            }
        }
    }

    // Active upload calls & sequential upload queue
    private data class UploadTask(val uri: Uri, val playLoop: Boolean)
    private val uploadQueue = ArrayDeque<UploadTask>()
    private var isUploadingQueueActive = false
    private val activeTransfersCalls = Collections.synchronizedMap(mutableMapOf<String, Call>())
    private val cancelledLocalTransfers = Collections.synchronizedSet(mutableSetOf<String>())
    private val outboxUiHooks = object : PcOutboxSyncEngine.UiHooks {
        override fun onTransferCardAdded(card: ChatMessage) {
            if (!isFinishing && !isDestroyed) {
                addOrUpdateTransferCard(card)
            }
        }

        override fun onTransferCardUpdated(
            cardId: String,
            detail: String?,
            progress: Int?,
            badge: String?,
            canCancel: Boolean?,
            state: String?
        ) {
            if (!isFinishing && !isDestroyed) {
                updateTransferCard(
                    cardId = cardId,
                    detail = detail,
                    progress = progress,
                    badge = badge,
                    canCancel = canCancel,
                    state = state
                )
                if (state != null && state != "running") {
                    scheduleTransferCardAutoRemove(cardId)
                }
            }
        }

        override fun onShowToast(message: String) {
            if (!isFinishing && !isDestroyed && isForeground) {
                Toast.makeText(this@MainActivity, message, Toast.LENGTH_SHORT).show()
            }
        }
    }

    private val filePickerLauncher = registerForActivityResult(ActivityResultContracts.GetContent()) { uri: Uri? ->
        if (uri != null) enqueueUpload(uri, playLoop = false)
    }

    private val videoPickerLauncher = registerForActivityResult(ActivityResultContracts.GetContent()) { uri: Uri? ->
        if (uri != null) enqueueUpload(uri, playLoop = true)
    }

    private var pendingVaultForceSync = false
    private val requestMediaPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { grants ->
        val granted = grants.values.any { it }
        if (granted) {
            if (!pendingVaultForceSync) {
                PhotoVaultSyncEngine.setAutoSyncEnabled(this, true)
            }
            PhotoVaultSyncEngine.maybeTriggerAutoSync(this, force = pendingVaultForceSync)
            Toast.makeText(this, "📸 Photo Vault sync started!", Toast.LENGTH_SHORT).show()
        } else {
            PhotoVaultSyncEngine.setAutoSyncEnabled(this, false)
            Toast.makeText(this, "Photos permission required for Drive P: backup", Toast.LENGTH_LONG).show()
        }
    }

    private val requestNotificationPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { isGranted: Boolean ->
        if (isGranted) {
            PcBackgroundService.start(this)
            prefs.edit().putBoolean("keep_background", true).apply()
            Toast.makeText(this, "🔄 Persistent background service started", Toast.LENGTH_SHORT).show()
        } else {
            Toast.makeText(this, "Notification permission required for background service", Toast.LENGTH_LONG).show()
        }
    }

    private var pendingBtPermissionAction: (() -> Unit)? = null
    private val requestBluetoothPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { isGranted: Boolean ->
        val action = pendingBtPermissionAction
        pendingBtPermissionAction = null
        if (isGranted) {
            action?.invoke()
            PcBackgroundService.nudge()
        } else {
            Toast.makeText(this, "Bluetooth permission is needed to connect to your paired PC", Toast.LENGTH_LONG).show()
        }
    }

    private var activeDeleteConsentBatch: List<PhotoVaultSyncEngine.PendingDeleteItem> = emptyList()
    private var isDeleteConsentShowing = false
    private val deleteConsentLauncher = registerForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult()
    ) { result ->
        isDeleteConsentShowing = false
        val batch = activeDeleteConsentBatch
        activeDeleteConsentBatch = emptyList()
        if (batch.isNotEmpty()) {
            if (result.resultCode == RESULT_OK) {
                PhotoVaultSyncEngine.onPendingDeletesConfirmed(this, batch)
                Toast.makeText(this, "🗑️ Removed ${batch.size} item(s) synced from PC Gallery", Toast.LENGTH_SHORT).show()
            } else {
                PhotoVaultSyncEngine.onPendingDeletesDeclined(this, batch)
                Toast.makeText(this, "Skipped phone deletion for ${batch.size} item(s)", Toast.LENGTH_SHORT).show()
            }
        }
        // Prompt next queued item if API 29 processed one at a time
        if (isForeground) {
            Handler(Looper.getMainLooper()).postDelayed({ maybePromptPendingVaultDeletes() }, 250)
        }
    }

    private var pendingApkToInstall: File? = null
    private val installPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            if (packageManager.canRequestPackageInstalls()) {
                pendingApkToInstall?.let { launchPackageInstaller(it) }
            } else {
                Toast.makeText(this, "Permission not granted to install update", Toast.LENGTH_LONG).show()
            }
        }
    }

    private var cachedPcVolume: Int = 50
    @Volatile
    private var isBtSpeakerActive: Boolean = false
    @Volatile
    private var isBtSpeakerBusy: Boolean = false
    private var activeDashboardSheet: DashboardSheet? = null
    private val hudHandler = Handler(Looper.getMainLooper())
    private var hideHudRunnable: Runnable? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        prefs = getSharedPreferences("pc_remote_prefs", Context.MODE_PRIVATE)
        // v6.0.0: Permanently remove legacy saved conversation history
        prefs.edit().remove("chat_history_v3").apply()
        // v6.0.0: Enforce Biometric Unlock default = true once on upgrade
        if (!prefs.getBoolean("biometric_v6_default_set", false)) {
            prefs.edit()
                .putBoolean("unlock_require_biometric", true)
                .putBoolean("biometric_v6_default_set", true)
                .apply()
        }

        // Header
        btnRefresh = findViewById(R.id.btnRefresh)
        tvConnectionStatus = findViewById(R.id.tvConnectionStatus)
        tvHeaderVersion = findViewById(R.id.tvHeaderVersion)
        tvTransportPill = findViewById(R.id.tvTransportPill)
        tvHeaderVersion.text = "v${getAppVersionName()}"

        // Ephemeral Feedback Banner
        layoutFeedbackBanner = findViewById(R.id.layoutFeedbackBanner)
        tvFeedbackText = findViewById(R.id.tvFeedbackText)

        // Tabs & Navigation
        tabControl = findViewById(R.id.tabControl)
        tabClipboard = findViewById(R.id.tabClipboard)
        tabFiles = findViewById(R.id.tabFiles)
        tabSettings = findViewById(R.id.tabSettings)
        navControl = findViewById(R.id.navControl)
        navClipboard = findViewById(R.id.navClipboard)
        navFiles = findViewById(R.id.navFiles)
        navSettings = findViewById(R.id.navSettings)
        tvNavControl = findViewById(R.id.tvNavControl)
        tvNavClipboard = findViewById(R.id.tvNavClipboard)
        tvNavFiles = findViewById(R.id.tvNavFiles)
        tvNavSettings = findViewById(R.id.tvNavSettings)

        navControl.setOnClickListener { selectTab(TAB_CONTROL) }
        navClipboard.setOnClickListener { selectTab(TAB_CLIPBOARD) }
        navFiles.setOnClickListener { selectTab(TAB_FILES) }
        navSettings.setOnClickListener { selectTab(TAB_SETTINGS) }

        btnRefresh.setOnClickListener { checkConnection(autoDiscoverOnFail = true) }
        tvConnectionStatus.setOnClickListener { checkConnection(autoDiscoverOnFail = true) }

        setupControlTab()
        setupClipboardTab()
        setupFilesTab()
        setupSettingsTab()
        updateTransportPill()
        selectTab(TAB_CONTROL)

        checkConnection()
        handleIncomingShareIntent(intent)
        PcOutboxSyncEngine.setUiHooks(outboxUiHooks)

        if (!prefs.getBoolean("keep_bg_v44_init", false)) {
            prefs.edit()
                .putBoolean("keep_background", true)
                .putBoolean("keep_bg_v44_init", true)
                .apply()
        }
        if (prefs.getBoolean("keep_background", true)) {
            PcBackgroundService.start(this)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED &&
                !prefs.getBoolean("asked_notif_v44", false)
            ) {
                prefs.edit().putBoolean("asked_notif_v44", true).apply()
                requestNotificationPermissionLauncher.launch(android.Manifest.permission.POST_NOTIFICATIONS)
            }
        }
    }

    private fun selectTab(tab: Int) {
        currentTab = tab
        tabControl.visibility = if (tab == TAB_CONTROL) View.VISIBLE else View.GONE
        tabClipboard.visibility = if (tab == TAB_CLIPBOARD) View.VISIBLE else View.GONE
        tabFiles.visibility = if (tab == TAB_FILES) View.VISIBLE else View.GONE
        tabSettings.visibility = if (tab == TAB_SETTINGS) View.VISIBLE else View.GONE

        val navs = listOf(
            Triple(navControl, tvNavControl, TAB_CONTROL),
            Triple(navClipboard, tvNavClipboard, TAB_CLIPBOARD),
            Triple(navFiles, tvNavFiles, TAB_FILES),
            Triple(navSettings, tvNavSettings, TAB_SETTINGS)
        )
        for ((container, label, id) in navs) {
            if (id == tab) {
                container.setBackgroundResource(R.drawable.bg_nav_item_active)
                label.setTextColor(Color.parseColor("#38BDF8"))
            } else {
                container.background = null
                label.setTextColor(Color.parseColor("#64748B"))
            }
        }

        when (tab) {
            TAB_CONTROL -> if (isPcConnected) fetchHeaderTelemetry()
            TAB_CLIPBOARD -> if (isPcConnected) clipTabReloadFn?.invoke()
            TAB_FILES -> refreshFilesVaultCard()
            TAB_SETTINGS -> refreshSettingsTabFn?.invoke()
        }
    }

    private fun showFeedback(message: String, isError: Boolean = false) {
        runOnUiThread {
            if (isFinishing || isDestroyed) return@runOnUiThread
            tvFeedbackText.text = message
            tvFeedbackText.setTextColor(
                Color.parseColor(if (isError) "#FDA4AF" else "#F8FAFC")
            )
            val d = resources.displayMetrics.density
            layoutFeedbackBanner.background = android.graphics.drawable.GradientDrawable().apply {
                shape = android.graphics.drawable.GradientDrawable.RECTANGLE
                cornerRadius = 14f * d
                setColor(Color.parseColor(if (isError) "#E63B121D" else "#E6162235"))
                setStroke((1f * d).toInt().coerceAtLeast(1), Color.parseColor(if (isError) "#F43F5E" else "#38BDF8"))
            }
            hideFeedbackRunnable?.let { feedbackHandler.removeCallbacks(it) }
            layoutFeedbackBanner.alpha = 1f
            layoutFeedbackBanner.visibility = View.VISIBLE
            hideFeedbackRunnable = Runnable {
                layoutFeedbackBanner.animate().alpha(0f).setDuration(220).withEndAction {
                    layoutFeedbackBanner.visibility = View.GONE
                }.start()
            }
            feedbackHandler.postDelayed(hideFeedbackRunnable!!, 2400)
        }
    }

    private fun updateTransportPill() {
        val mode = PcOutboxSyncEngine.getConnectionMode(this)
        val active = PcOutboxSyncEngine.getActiveTransport()
        val label = when {
            mode == PcOutboxSyncEngine.MODE_BLUETOOTH -> "ᛒ BT"
            mode == PcOutboxSyncEngine.MODE_WIFI -> "WI-FI"
            active == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH -> "AUTO • BT"
            else -> "AUTO • WI-FI"
        }
        tvTransportPill.text = label
    }

    private fun getAppVersionName(): String {
        return try {
            packageManager.getPackageInfo(packageName, 0).versionName ?: "3.0.0"
        } catch (_: Exception) {
            "3.0.0"
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingShareIntent(intent)
        if (intent.getBooleanExtra(PhotoVaultSyncEngine.EXTRA_PROMPT_VAULT_DELETES, false)) {
            intent.removeExtra(PhotoVaultSyncEngine.EXTRA_PROMPT_VAULT_DELETES)
            maybePromptPendingVaultDeletes()
        }
    }

    override fun onResume() {
        super.onResume()
        isForeground = true
        PcOutboxSyncEngine.setUiHooks(outboxUiHooks)
        PhotoVaultSyncEngine.setPendingDeletesHook { maybePromptPendingVaultDeletes() }
        if (!isPcConnected && !isCheckingConnection) {
            checkConnection(autoDiscoverOnFail = true)
        } else {
            PcBackgroundService.nudge()
            fetchHeaderTelemetry()
        }
        telemetryHandler.removeCallbacks(telemetryRunnable)
        telemetryHandler.postDelayed(telemetryRunnable, 1200)
        activeDashboardSheet?.setHostPaused(false)
        maybePromptPendingVaultDeletes()
    }

    override fun onPause() {
        super.onPause()
        isForeground = false
        PhotoVaultSyncEngine.setPendingDeletesHook(null)
        telemetryHandler.removeCallbacks(telemetryRunnable)
        activeDashboardSheet?.setHostPaused(true)
    }

    override fun onDestroy() {
        super.onDestroy()
        PcOutboxSyncEngine.setUiHooks(null)
        PhotoVaultSyncEngine.setPendingDeletesHook(null)
        connectionHandler.removeCallbacks(connectionTimeoutRunnable)
        telemetryHandler.removeCallbacks(telemetryRunnable)
        feedbackHandler.removeCallbacksAndMessages(null)
        hudHandler.removeCallbacksAndMessages(null)
    }

    private fun maybePromptPendingVaultDeletes() {
        if (!isForeground || isFinishing || isDestroyed || isDeleteConsentShowing) return
        val pending = PhotoVaultSyncEngine.filterExistingPendingDeletes(this)
        if (pending.isEmpty()) return
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val uris = pending.map { Uri.parse(it.uriStr) }
                val pi = MediaStore.createDeleteRequest(contentResolver, uris)
                activeDeleteConsentBatch = pending
                isDeleteConsentShowing = true
                deleteConsentLauncher.launch(IntentSenderRequest.Builder(pi.intentSender).build())
            } else if (Build.VERSION.SDK_INT == Build.VERSION_CODES.Q) {
                val first = pending.first()
                var sender: android.content.IntentSender? = null
                try {
                    contentResolver.delete(Uri.parse(first.uriStr), null, null)
                    PhotoVaultSyncEngine.onPendingDeletesConfirmed(this, listOf(first))
                    Handler(Looper.getMainLooper()).postDelayed({ maybePromptPendingVaultDeletes() }, 150)
                    return
                } catch (e: SecurityException) {
                    if (e is android.app.RecoverableSecurityException) {
                        sender = e.userAction.actionIntent.intentSender
                    }
                }
                if (sender != null) {
                    activeDeleteConsentBatch = listOf(first)
                    isDeleteConsentShowing = true
                    deleteConsentLauncher.launch(IntentSenderRequest.Builder(sender).build())
                }
            }
        } catch (e: Exception) {
            isDeleteConsentShowing = false
            activeDeleteConsentBatch = emptyList()
        }
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent?): Boolean {
        // When Phone BT Speaker Mode is active, let hardware volume buttons control phone Bluetooth media volume directly (0-100%)
        if (prefs.getBoolean("hw_volume_control", true) && !isBtSpeakerActive) {
            when (keyCode) {
                KeyEvent.KEYCODE_VOLUME_UP -> { adjustPcVolumeDelta(+5); return true }
                KeyEvent.KEYCODE_VOLUME_DOWN -> { adjustPcVolumeDelta(-5); return true }
            }
        }
        return super.onKeyDown(keyCode, event)
    }

    override fun onKeyUp(keyCode: Int, event: KeyEvent?): Boolean {
        if (prefs.getBoolean("hw_volume_control", true) && !isBtSpeakerActive &&
            (keyCode == KeyEvent.KEYCODE_VOLUME_UP || keyCode == KeyEvent.KEYCODE_VOLUME_DOWN)) {
            return true
        }
        return super.onKeyUp(keyCode, event)
    }

    // ==========================================
    // Live Dashboard Telemetry
    // ==========================================
    private fun fetchHeaderTelemetry() {
        val reqTransport = PcOutboxSyncEngine.getActiveTransport()
        val reqGen = connectionGeneration.get()
        val req = Request.Builder().url("${getBaseUrl()}/api/system/stats").get().build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                val code = response.code
                response.close()
                if (code == 401 || reqGen != connectionGeneration.get() || reqTransport != PcOutboxSyncEngine.getActiveTransport()) return
                try {
                    val j = JSONObject(body)
                    if (j.optString("status") == "success") {
                        val host = j.optString("hostname", "PC")
                        val cpu = j.optDouble("cpu_percent", 0.0)
                        val ramPct = j.optInt("ram_percent", 0)
                        val ramUsed = j.optDouble("ram_used_gb", 0.0)
                        val ramTot = j.optDouble("ram_total_gb", 0.0)
                        val diskFree = j.optDouble("disk_free_gb", 0.0)
                        val diskPct = j.optInt("disk_percent", 0)
                        val uptime = j.optString("uptime_human", "")
                        val win = j.optString("active_window", "")
                        val vol = j.optInt("volume", cachedPcVolume)
                        val muted = j.optBoolean("muted", false)
                        val dndOn = j.optBoolean("dnd", j.optBoolean("silent_mode", false))
                        val isLocked = j.optBoolean("locked", false)
                        val unlockCfg = j.optBoolean("unlock_configured", false)
                        val svcMode = j.optBoolean("service_mode", false)
                        val batObj = j.optJSONObject("battery")
                        val timerObj = j.optJSONObject("power_timer")
                        cachedPcVolume = vol
                        connectedHostname = host
                        currentDndState = dndOn
                        val outboxPending = j.optInt("outbox_pending", 0)

                        runOnUiThread {
                            if (reqGen != connectionGeneration.get()) return@runOnUiThread
                            tvHomeHostTitle?.text = host
                            tvHomeCpu?.text = "${cpu.toInt()}%"
                            pbHomeCpu?.progress = cpu.toInt().coerceIn(0, 100)
                            tvHomeRam?.text = "$ramPct%"
                            pbHomeRam?.progress = ramPct.coerceIn(0, 100)
                            tvHomeDisk?.text = "${diskFree.toInt()}G"
                            pbHomeDisk?.progress = diskPct.coerceIn(0, 100)

                            if (batObj != null) {
                                val bp = batObj.optInt("percent", 0)
                                val plugged = batObj.optBoolean("plugged", false)
                                tvHomeBatteryBadge?.visibility = View.VISIBLE
                                tvHomeBatteryBadge?.text = "🔋 $bp%${if (plugged) " ⚡" else ""}"
                            } else {
                                tvHomeBatteryBadge?.visibility = View.GONE
                            }

                            val extra = StringBuilder()
                            if (uptime.isNotEmpty()) extra.append("🕒 $uptime")
                            if (ramTot > 0) extra.append("  •  RAM $ramUsed/$ramTot GB")
                            if (win.isNotEmpty()) extra.append("\n🪟 $win")
                            tvHomeExtraInfo?.text = extra.toString().ifEmpty { "Online & ready" }

                            tvTileVolumeIcon?.text = if (muted || vol == 0) "🔇" else if (vol < 35) "🔉" else "🔊"
                            tvTileVolumeSub?.text = if (muted) "Muted • Tap slider" else "Volume $vol% • Slider"

                            renderDndToggle(dndOn)
                            renderHeroUnlock(isLocked, unlockCfg, svcMode)

                            if (timerObj != null) {
                                val act = timerObj.optString("action", "Timer").replaceFirstChar { it.uppercase() }
                                val rem = timerObj.optString("remaining_human", "")
                                layoutHomeActiveTimer?.visibility = View.VISIBLE
                                tvHomeTimerText?.text = "⏱️ $act in $rem"
                            } else {
                                layoutHomeActiveTimer?.visibility = View.GONE
                            }

                            updateTransportPill()
                            if (isPcConnected) {
                                tvConnectionStatus.text = formatConnectedStatus(host)
                            }
                            if (currentTab == TAB_FILES) {
                                refreshFilesVaultCard()
                            }
                        }
                        if (outboxPending > 0) {
                            PcOutboxSyncEngine.fetchOutboxOnceAsync(this@MainActivity)
                        }
                    }
                } catch (_: Exception) {}
            }
        })
    }

    // ==========================================
    // Share Sheet & Sequential Upload Queue
    // ==========================================
    private fun handleIncomingShareIntent(intent: Intent?) {
        if (intent == null) return
        val action = intent.action ?: return
        if (intent.getBooleanExtra("EXTRA_SHARE_HANDLED", false)) return

        if (Intent.ACTION_SEND == action) {
            val uri = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                @Suppress("DEPRECATION")
                intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)
            }
            if (uri != null) {
                intent.putExtra("EXTRA_SHARE_HANDLED", true)
                runWhenConnected(description = "send shared file") {
                    Toast.makeText(this, "🚀 Sending file to PC...", Toast.LENGTH_SHORT).show()
                    enqueueUpload(uri, playLoop = false)
                }
            } else {
                val sharedText = intent.getStringExtra(Intent.EXTRA_TEXT)
                if (!sharedText.isNullOrBlank()) {
                    intent.putExtra("EXTRA_SHARE_HANDLED", true)
                    val trimmed = sharedText.trim()
                    runWhenConnected(description = "send shared text") {
                        if (trimmed.startsWith("http://") || trimmed.startsWith("https://")) {
                            Toast.makeText(this, "🌐 Opening link on PC...", Toast.LENGTH_SHORT).show()
                            sendCommand("open $trimmed")
                        } else {
                            val lower = trimmed.lowercase()
                            val isKnownCmd = lower.startsWith("screenshot") || lower.startsWith("ss") ||
                                    lower.startsWith("screen") || lower == "wake" ||
                                    lower.startsWith("sound") || lower.startsWith("vol") || lower.startsWith("s ") ||
                                    lower.startsWith("mute") || lower.startsWith("sleep") || lower.startsWith("shutdown") ||
                                    lower.startsWith("hibernate") || lower.startsWith("restart") || lower.startsWith("loop") ||
                                    lower.startsWith("play ") || lower.startsWith("open ") || lower.startsWith("files")
                            if (isKnownCmd) sendCommand(trimmed) else sendClipboardToPc(trimmed)
                        }
                    }
                }
            }
        } else if (Intent.ACTION_SEND_MULTIPLE == action) {
            val uris = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                @Suppress("DEPRECATION")
                intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)
            }
            if (!uris.isNullOrEmpty()) {
                intent.putExtra("EXTRA_SHARE_HANDLED", true)
                runWhenConnected(description = "send ${uris.size} files") {
                    Toast.makeText(this, "🚀 Queuing ${uris.size} files for PC...", Toast.LENGTH_SHORT).show()
                    for (u in uris) enqueueUpload(u, playLoop = false)
                }
            }
        }
    }

    private fun setupControlTab() {
        cardHeroUnlock = findViewById(R.id.cardHeroUnlock)
        tvHeroUnlockTitle = findViewById(R.id.tvHeroUnlockTitle)
        tvHeroUnlockSub = findViewById(R.id.tvHeroUnlockSub)
        tvHeroUnlockBadge = findViewById(R.id.tvHeroUnlockBadge)
        tvHomeHostTitle = findViewById(R.id.tvHomeHostTitle)
        tvHomeBatteryBadge = findViewById(R.id.tvHomeBatteryBadge)
        tvHomeCpu = findViewById(R.id.tvHomeCpu)
        pbHomeCpu = findViewById(R.id.pbHomeCpu)
        tvHomeRam = findViewById(R.id.tvHomeRam)
        pbHomeRam = findViewById(R.id.pbHomeRam)
        tvHomeDisk = findViewById(R.id.tvHomeDisk)
        pbHomeDisk = findViewById(R.id.pbHomeDisk)
        tvHomeExtraInfo = findViewById(R.id.tvHomeExtraInfo)
        layoutHomeActiveTimer = findViewById(R.id.layoutHomeActiveTimer)
        tvHomeTimerText = findViewById(R.id.tvHomeTimerText)
        tvTileVolumeIcon = findViewById(R.id.tvTileVolumeIcon)
        tvTileVolumeSub = findViewById(R.id.tvTileVolumeSub)
        tileBtSpeaker = findViewById(R.id.tileBtSpeaker)
        tvTileBtSpeakerTitle = findViewById(R.id.tvTileBtSpeakerTitle)
        tvTileBtSpeakerSub = findViewById(R.id.tvTileBtSpeakerSub)
        btnHomeDndToggle = findViewById(R.id.btnHomeDndToggle)

        cardHeroUnlock?.setOnClickListener { triggerRemoteUnlock() }
        renderHeroUnlock(locked = false, configured = false, serviceMode = false)

        findViewById<View>(R.id.tileScreenControl)?.setOnClickListener { openScreenControlDialog() }
        findViewById<View>(R.id.tileTrackpad)?.setOnClickListener { openTrackpadDialog() }
        findViewById<View>(R.id.tileVolume)?.setOnClickListener {
            fetchCurrentPcVolume()
            showVolumeBottomSheet(cachedPcVolume)
        }
        tileBtSpeaker?.setOnClickListener { toggleBtSpeakerMode() }
        renderBtSpeakerChip()
        findViewById<View>(R.id.tileLooper)?.setOnClickListener { showLoopVideoOptionsDialog() }
        findViewById<View>(R.id.tileScreenshot)?.setOnClickListener { showScreenshotHubDialog() }
        findViewById<View>(R.id.tileTikTok)?.setOnClickListener { openTikTokRemoteDialog() }

        findViewById<View>(R.id.btnHomeScreenOff)?.setOnClickListener { sendCommand("screen off") }
        findViewById<View>(R.id.btnHomeScreenOn)?.setOnClickListener { sendCommand("screen on") }
        findViewById<View>(R.id.btnHomeLock)?.setOnClickListener { sendCommand("lock") }
        findViewById<View>(R.id.btnHomeSleep)?.setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Sleep PC")
                .setMessage("Put PC to Sleep now?")
                .setPositiveButton("Yes") { _, _ -> sendCommand("sleep", confirmed = true) }
                .setNegativeButton("Cancel", null)
                .show()
        }
        findViewById<View>(R.id.btnHomeSleep15)?.setOnClickListener { sendCommand("sleep 15m") }
        findViewById<View>(R.id.btnHomeSleep30)?.setOnClickListener { sendCommand("sleep 30m") }
        findViewById<View>(R.id.btnHomeSleep60)?.setOnClickListener { sendCommand("sleep 1h") }
        findViewById<View>(R.id.btnHomeRain15)?.setOnClickListener { sendCommand("sleep rain 15m") }
        findViewById<View>(R.id.btnHomeCancelTimer)?.setOnClickListener {
            sendCommand("cancel")
            layoutHomeActiveTimer?.visibility = View.GONE
        }
        btnHomeDndToggle?.setOnClickListener { toggleDndMode() }
        findViewById<View>(R.id.btnHomeRestart)?.setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Restart PC")
                .setMessage("Are you sure you want to restart the PC?")
                .setPositiveButton("Yes") { _, _ -> sendCommand("restart", confirmed = true) }
                .setNegativeButton("Cancel", null)
                .show()
        }
        findViewById<View>(R.id.btnHomeShutdown)?.setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Shutdown PC")
                .setMessage("Are you sure you want to shut down the PC?")
                .setPositiveButton("Yes") { _, _ -> sendCommand("shutdown", confirmed = true) }
                .setNegativeButton("Cancel", null)
                .show()
        }
    }

    private fun renderHeroUnlock(locked: Boolean, configured: Boolean, serviceMode: Boolean) {
        val bioOn = prefs.getBoolean("unlock_require_biometric", true)
        tvHeroUnlockBadge?.text = if (bioOn) "BIOMETRIC" else "1-TAP"
        if (!serviceMode) {
            cardHeroUnlock?.setBackgroundResource(R.drawable.bg_card_hero_idle)
            tvHeroUnlockTitle?.text = "Unlock PC"
            tvHeroUnlockSub?.text = if (isPcConnected) "Install PCController MSI to enable" else "Waiting for PC connection..."
            return
        }
        if (locked) {
            cardHeroUnlock?.setBackgroundResource(R.drawable.bg_card_hero_emerald)
            tvHeroUnlockTitle?.text = "PC Locked — Unlock Now"
            tvHeroUnlockSub?.text = if (configured) {
                if (bioOn) "Tap & verify fingerprint to unlock" else "Tap to unlock immediately"
            } else {
                "Tap to unlock (one-time password)"
            }
        } else {
            cardHeroUnlock?.setBackgroundResource(R.drawable.bg_card_hero_idle)
            tvHeroUnlockTitle?.text = "Remote Unlock Ready"
            tvHeroUnlockSub?.text = if (bioOn) "PC is currently unlocked • Biometric ON" else "PC is currently unlocked"
        }
    }

    private fun renderDndToggle(on: Boolean) {
        currentDndState = on
        val btn = btnHomeDndToggle ?: return
        btn.text = if (on) "🌙 PC Focus Mode (DND): ON — Zero Popups" else "🌙 PC Focus Mode (DND): OFF"
        btn.setTextColor(Color.parseColor(if (on) "#DDD6FE" else "#94A3B8"))
        if (on) {
            val d = resources.displayMetrics.density
            btn.background = android.graphics.drawable.GradientDrawable().apply {
                shape = android.graphics.drawable.GradientDrawable.RECTANGLE
                cornerRadius = 20f * d
                setColor(Color.parseColor("#2E1065"))
                setStroke((1f * d).toInt().coerceAtLeast(1), Color.parseColor("#8B5CF6"))
            }
        } else {
            btn.setBackgroundResource(R.drawable.bg_chip)
        }
    }

    private fun toggleDndMode() {
        val next = !currentDndState
        val body = JSONObject().put("enabled", next).toString().toRequestBody("application/json".toMediaType())
        val req = Request.Builder().url("${getBaseUrl()}/api/dnd").post(body).build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                showFeedback("❌ Could not toggle Focus Mode", isError = true)
            }
            override fun onResponse(call: Call, response: Response) {
                val respText = response.body?.string() ?: ""
                val ok = response.isSuccessful
                response.close()
                if (!ok) {
                    showFeedback("❌ Focus Mode error (HTTP ${response.code})", isError = true)
                    return
                }
                try {
                    val state = JSONObject(respText).optBoolean("enabled", next)
                    runOnUiThread { renderDndToggle(state) }
                    showFeedback(if (state) "🌙 Focus Mode ON" else "☀️ Focus Mode OFF")
                } catch (_: Exception) {}
            }
        })
    }

    private fun setupFilesTab() {
        layoutActiveTransfers = findViewById(R.id.layoutActiveTransfers)
        rvActiveTransfers = findViewById(R.id.rvActiveTransfers)
        tvFilesVaultTitle = findViewById(R.id.tvFilesVaultTitle)
        tvFilesVaultStatus = findViewById(R.id.tvFilesVaultStatus)
        swFilesVaultSync = findViewById(R.id.swFilesVaultSync)

        transferAdapter = TransferCardAdapter(activeTransfers) { card -> cancelTransferCard(card) }
        rvActiveTransfers?.layoutManager = LinearLayoutManager(this)
        rvActiveTransfers?.adapter = transferAdapter

        findViewById<View>(R.id.cardOpenFileExplorer)?.setOnClickListener { showFileBrowserDialog() }
        findViewById<View>(R.id.btnFilesSendAny)?.setOnClickListener { filePickerLauncher.launch("*/*") }
        findViewById<View>(R.id.btnFilesLoopVideo)?.setOnClickListener { videoPickerLauncher.launch("video/*") }

        swFilesVaultSync?.setOnCheckedChangeListener { _, isChecked ->
            if (isChecked) {
                handleVaultSyncRequest(false)
            } else {
                PhotoVaultSyncEngine.setAutoSyncEnabled(this, false)
                tvFilesVaultStatus?.text = "Auto-backup paused"
            }
        }
        findViewById<View>(R.id.btnFilesVaultSyncNow)?.setOnClickListener {
            handleVaultSyncRequest(true)
            val letter = PhotoVaultSyncEngine.getCachedDriveLetter(this)
            tvFilesVaultStatus?.text = "Starting backup to Drive $letter:..."
        }
        refreshFilesVaultCard()
    }

    private fun refreshFilesVaultCard() {
        val letter = PhotoVaultSyncEngine.getCachedDriveLetter(this)
        tvFilesVaultTitle?.text = "📸 Photo Vault (Drive $letter:)"
        tvFilesVaultStatus?.text = PhotoVaultSyncEngine.getLastStatusText(this)
        val sw = swFilesVaultSync ?: return
        val enabled = PhotoVaultSyncEngine.isAutoSyncEnabled(this)
        if (sw.isChecked != enabled) {
            sw.setOnCheckedChangeListener(null)
            sw.isChecked = enabled
            sw.setOnCheckedChangeListener { _, isChecked ->
                if (isChecked) {
                    handleVaultSyncRequest(false)
                } else {
                    PhotoVaultSyncEngine.setAutoSyncEnabled(this, false)
                    tvFilesVaultStatus?.text = "Auto-backup paused"
                }
            }
        }
    }

    private fun openScreenControlDialog(screen: String = "all") {
        ScreenControlDialog(this, client, { getBaseUrl() }, initialScreen = screen).show()
    }

    private fun openTrackpadDialog() {
        TrackpadDialog(this, client, { getBaseUrl() }) { cmd -> sendCommand(cmd) }.show()
    }

    private fun openTikTokRemoteDialog() {
        TikTokRemoteDialog(this, client, { getBaseUrl() }, initialVolume = cachedPcVolume).show()
    }

    private fun handleVaultSyncRequest(forceNow: Boolean) {
        pendingVaultForceSync = forceNow
        if (!PhotoVaultSyncEngine.hasMediaPermission(this)) {
            requestMediaPermissionLauncher.launch(PhotoVaultSyncEngine.requiredMediaPermissions())
            return
        }
        if (!forceNow) {
            PhotoVaultSyncEngine.setAutoSyncEnabled(this, true)
        }
        PhotoVaultSyncEngine.maybeTriggerAutoSync(this, force = forceNow)
        Toast.makeText(
            this,
            if (forceNow) "🔄 Syncing new photos to PC Drive ${PhotoVaultSyncEngine.getCachedDriveLetter(this)}:..."
            else "📸 Auto-backup to PC Drive ${PhotoVaultSyncEngine.getCachedDriveLetter(this)}: enabled!",
            Toast.LENGTH_SHORT
        ).show()
    }

    private fun renderBtSpeakerChip() {
        val tile = tileBtSpeaker ?: return
        if (isBtSpeakerActive) {
            tvTileBtSpeakerTitle?.text = "BT Speaker ON"
            tvTileBtSpeakerTitle?.setTextColor(Color.parseColor("#CFFAFE"))
            tvTileBtSpeakerSub?.text = "Audio routed to phone"
            tvTileBtSpeakerSub?.setTextColor(Color.parseColor("#7DD3FC"))
            val density = resources.displayMetrics.density
            tile.background = android.graphics.drawable.GradientDrawable().apply {
                shape = android.graphics.drawable.GradientDrawable.RECTANGLE
                cornerRadius = 16f * density
                setColor(Color.parseColor("#083344"))
                setStroke((1.5f * density).toInt().coerceAtLeast(1), Color.parseColor("#38BDF8"))
            }
        } else {
            tvTileBtSpeakerTitle?.text = "BT Speaker"
            tvTileBtSpeakerTitle?.setTextColor(resources.getColor(R.color.text_primary, null))
            tvTileBtSpeakerSub?.text = "Phone audio • OFF"
            tvTileBtSpeakerSub?.setTextColor(resources.getColor(R.color.text_muted, null))
            tile.setBackgroundResource(R.drawable.bg_card_interactive)
        }
    }

    private fun fetchBtSpeakerState() {
        val req = Request.Builder().url("${getBaseUrl()}/api/bt_speaker").get().build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                response.close()
                try {
                    val on = JSONObject(body).optBoolean("enabled", false)
                    isBtSpeakerActive = on
                    runOnUiThread { renderBtSpeakerChip() }
                } catch (_: Exception) {}
            }
        })
    }

    private fun toggleBtSpeakerMode() {
        if (isBtSpeakerBusy) return
        val want = !isBtSpeakerActive
        if (want && !BluetoothTunnelManager.isAdapterEnabled(this)) {
            Toast.makeText(this, "ᛒ Turn phone Bluetooth ON first", Toast.LENGTH_SHORT).show()
            return
        }
        runWhenConnected(description = if (want) "enable PC BT Speaker" else "disable PC BT Speaker") {
            isBtSpeakerBusy = true
            tvTileBtSpeakerSub?.text = if (want) "Connecting..." else "Stopping..."
            val payload = JSONObject().apply {
                put("enabled", want)
                val mac = BluetoothTunnelManager.getSavedMac(this@MainActivity)
                if (mac.isNotEmpty()) put("bt_mac", mac)
                put("device_name", getDeviceName())
            }.toString().toRequestBody("application/json; charset=utf-8".toMediaType())
            val req = Request.Builder().url("${getBaseUrl()}/api/bt_speaker").post(payload).build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    isBtSpeakerBusy = false
                    runOnUiThread {
                        renderBtSpeakerChip()
                        showFeedback("❌ BT Speaker error: ${e.message}", isError = true)
                    }
                }
                override fun onResponse(call: Call, response: Response) {
                    isBtSpeakerBusy = false
                    val body = response.body?.string() ?: ""
                    val ok = response.isSuccessful
                    response.close()
                    var msg = if (ok) "Updated" else "BT Speaker failed (${response.code})"
                    try {
                        val j = JSONObject(body)
                        isBtSpeakerActive = j.optBoolean("enabled", false)
                        msg = j.optString("message", msg)
                    } catch (_: Exception) {}
                    runOnUiThread {
                        renderBtSpeakerChip()
                        showFeedback(msg, isError = !ok)
                        fetchCurrentPcVolume()
                    }
                }
            })
        }
    }

    private fun triggerRemoteUnlock() {
        val token = prefs.getString("auth_token", "") ?: ""
        RemoteUnlockHelper.startUnlockFlow(this, client, getBaseUrl(), token) { ok, msg ->
            runOnUiThread {
                showFeedback((if (ok) "🔓 " else "⚠️ ") + msg, isError = !ok)
                if (ok) fetchHeaderTelemetry()
            }
        }
    }

    private fun openDashboardSheet() {
        val sheet = DashboardSheet(
            this,
            client,
            { getBaseUrl() },
            { forceNow -> handleVaultSyncRequest(forceNow) },
            { active ->
                isBtSpeakerActive = active
                runOnUiThread { renderBtSpeakerChip() }
            },
            { triggerRemoteUnlock() }
        ) { cmd, confirmed -> sendCommand(cmd, confirmed = confirmed) }
        activeDashboardSheet = sheet
        sheet.show()
    }

    private fun showScreenshotHubDialog() {
        val options = arrayOf(
            "🎯 Live Screen Clicker (Aim & Tap + Auto-Refresh)",
            "📸 Capture All Displays (Preview)",
            "🖥️ Capture Display 1 (Primary)",
            "🖥️ Capture Display 2 (Secondary)"
        )
        AlertDialog.Builder(this)
            .setTitle("📸 Screen Control & Capture")
            .setItems(options) { _, which ->
                when (which) {
                    0 -> openScreenControlDialog("all")
                    1 -> sendCommand("screenshot all")
                    2 -> sendCommand("screenshot 1")
                    3 -> sendCommand("screenshot 2")
                }
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun showLoopVideoOptionsDialog() {
        val options = arrayOf(
            "📂 Select from PC Files Explorer",
            "📤 Upload Video from Phone & Loop",
            "🌧️ Ambient Rain 15m (Fullscreen)",
            "🖥️ Ambient Rain 15m (Black Desktop)",
            "🔁 Replay Last Video",
            "⏹️ Stop Video Playback"
        )
        AlertDialog.Builder(this)
            .setTitle("🎬 Video Looper & Ambient")
            .setItems(options) { _, which ->
                when (which) {
                    0 -> showFileBrowserDialog()
                    1 -> videoPickerLauncher.launch("video/*")
                    2 -> sendCommand("sleep rain 15m")
                    3 -> sendCommand("sleep rain 15m min")
                    4 -> sendCommand("loop")
                    5 -> sendCommand("stop")
                }
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    // ==========================================
    // Connection & Discovery (Wi-Fi + Bluetooth)
    // ==========================================
    private fun getBaseUrl(): String = PcOutboxSyncEngine.getBaseUrl(this)

    private fun formatConnectedStatus(host: String): String {
        return "🟢 $host • ${PcOutboxSyncEngine.getTransportDisplayBadge(this)}"
    }

    private fun formatDisconnectedStatus(fallbackUrl: String): String {
        val mode = PcOutboxSyncEngine.getConnectionMode(this)
        return when {
            mode == PcOutboxSyncEngine.MODE_BLUETOOTH -> "🔴 Bluetooth Disconnected"
            PcOutboxSyncEngine.getActiveTransport() == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH -> "🔴 Bluetooth Disconnected"
            else -> "🔴 Disconnected ($fallbackUrl)"
        }
    }

    private var isDiscovering = false
    private val discoverySuccessCallbacks = Collections.synchronizedList(mutableListOf<(String) -> Unit>())
    private val discoveryFailedCallbacks = Collections.synchronizedList(mutableListOf<() -> Unit>())

    private fun runWhenConnected(timeoutMs: Long = 12000L, description: String = "action", action: () -> Unit) {
        if (isPcConnected) {
            action.invoke()
            return
        }
        synchronized(pendingConnectionActions) { pendingConnectionActions.add(action) }
        Toast.makeText(this, "⏳ Connecting to PC to $description...", Toast.LENGTH_SHORT).show()
        val mode = PcOutboxSyncEngine.getConnectionMode(this)
        val label = if (mode == PcOutboxSyncEngine.MODE_BLUETOOTH) "Bluetooth" else getBaseUrl()
        tvConnectionStatus.text = "🟡 Connecting to PC... ($label)"
        tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
        connectionHandler.removeCallbacks(connectionTimeoutRunnable)
        connectionHandler.postDelayed(connectionTimeoutRunnable, timeoutMs)
        checkConnection(autoDiscoverOnFail = true)
    }

    private fun handleConnectionTimeout() {
        if (!isPcConnected) {
            val hadPending: Boolean
            synchronized(pendingConnectionActions) {
                hadPending = pendingConnectionActions.isNotEmpty()
                pendingConnectionActions.clear()
            }
            if (hadPending) {
                isCheckingConnection = false
                val baseUrl = getBaseUrl()
                tvConnectionStatus.text = "🔴 Connection Timeout (${PcOutboxSyncEngine.getTransportDisplayBadge(this)})"
                tvConnectionStatus.setTextColor(Color.parseColor("#EF4444"))
                showFeedback("⏳ Timed out waiting for PC ($baseUrl)", isError = true)
            }
        }
    }

    private fun markConnected(baseUrl: String) {
        isPcConnected = true
        isCheckingConnection = false
        connectionHandler.removeCallbacks(connectionTimeoutRunnable)
        tvConnectionStatus.text = formatConnectedStatus(connectedHostname)
        tvConnectionStatus.setTextColor(Color.parseColor("#10B981"))
        updateTransportPill()
        fetchHeaderTelemetry()
        fetchBtSpeakerState()
        if (currentTab == TAB_CLIPBOARD) clipTabReloadFn?.invoke()

        val actionsToRun: List<() -> Unit>
        synchronized(pendingConnectionActions) {
            actionsToRun = ArrayList(pendingConnectionActions)
            pendingConnectionActions.clear()
        }
        for (action in actionsToRun) {
            try { action.invoke() } catch (e: Exception) { e.printStackTrace() }
        }
        fetchHeaderTelemetry()
        fetchBtSpeakerState()
        PcBackgroundService.nudge()
    }

    private fun markDisconnected(baseUrl: String, errorMessage: String? = null) {
        isPcConnected = false
        isCheckingConnection = false
        connectionHandler.removeCallbacks(connectionTimeoutRunnable)
        tvConnectionStatus.text = formatDisconnectedStatus(baseUrl)
        tvConnectionStatus.setTextColor(Color.parseColor("#EF4444"))
        updateTransportPill()
        tvHomeExtraInfo?.text = "PC offline — waiting to reconnect"

        val hadPendingActions: Boolean
        synchronized(pendingConnectionActions) {
            hadPendingActions = pendingConnectionActions.isNotEmpty()
            pendingConnectionActions.clear()
        }
        if (hadPendingActions) {
            showFeedback(errorMessage ?: "❌ Could not connect to PC", isError = true)
        }
    }

    private fun attemptBluetoothPing(onSuccess: (String) -> Unit, onFailed: (String) -> Unit) {
        Thread {
            var lastErr = ""
            for (attempt in 0..1) {
                try {
                    BluetoothTunnelManager.ensureConnectedSync(this@MainActivity, forceRetry = true)
                    val btBase = BluetoothTunnelManager.getProxyBaseUrl(this@MainActivity)
                    val req = Request.Builder().url("$btBase/ping").get().build()
                    btPingClient.newCall(req).execute().use { resp ->
                        if (!resp.isSuccessful) {
                            val err = "Bluetooth HTTP ${resp.code}"
                            runOnUiThread { onFailed(err) }
                            return@Thread
                        }
                        val body = resp.body?.string() ?: ""
                        try {
                            val j = JSONObject(body)
                            if (j.has("hostname")) connectedHostname = j.optString("hostname", "PC")
                            val btCh = j.optInt("bluetooth_channel", 0)
                            if (btCh in 1..30) BluetoothTunnelManager.saveLastChannel(this@MainActivity, btCh)
                        } catch (_: Exception) {}
                    }
                    PcOutboxSyncEngine.setActiveTransport(PcOutboxSyncEngine.TRANSPORT_BLUETOOTH)
                    runOnUiThread { onSuccess(btBase) }
                    return@Thread
                } catch (e: Exception) {
                    BluetoothTunnelManager.disconnect()
                    lastErr = BluetoothTunnelManager.getLastError().ifEmpty { e.message ?: "Bluetooth unreachable" }
                    if (attempt == 0 && e is IOException &&
                        (e.message?.contains("reset", ignoreCase = true) == true ||
                            e.message?.contains("closed", ignoreCase = true) == true ||
                            e.message?.contains("timeout", ignoreCase = true) == true)
                    ) {
                        continue
                    }
                    break
                }
            }
            runOnUiThread { onFailed(lastErr.ifEmpty { "Bluetooth unreachable" }) }
        }.start()
    }

    private fun tryFallbackOrDiscover(onSuccess: (String) -> Unit, onFailed: () -> Unit) {
        val mode = PcOutboxSyncEngine.getConnectionMode(this)
        val currentTransport = PcOutboxSyncEngine.getActiveTransport()

        if (mode == PcOutboxSyncEngine.MODE_BLUETOOTH) {
            attemptBluetoothPing(onSuccess = { onSuccess(it) }, onFailed = { onFailed() })
            return
        }

        if (mode == PcOutboxSyncEngine.MODE_WIFI) {
            discoverPcServer(onSuccess = onSuccess, onFailed = onFailed)
            return
        }

        // MODE_AUTO: try complementary transport seamlessly
        if (currentTransport == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
            if (PcOutboxSyncEngine.isLocalNetworkAvailable(this)) {
                discoverPcServer(
                    onSuccess = { ip ->
                        PcOutboxSyncEngine.setActiveTransport(PcOutboxSyncEngine.TRANSPORT_WIFI)
                        onSuccess("http://$ip:${prefs.getString("pc_port", "5050") ?: "5050"}")
                    },
                    onFailed = {
                        if (BluetoothTunnelManager.isReadyToAttempt(this)) {
                            attemptBluetoothPing(onSuccess = { onSuccess(it) }, onFailed = { onFailed() })
                        } else {
                            onFailed()
                        }
                    }
                )
            } else {
                attemptBluetoothPing(onSuccess = { onSuccess(it) }, onFailed = { onFailed() })
            }
            return
        }

        // Currently on Wi-Fi: try UDP discovery if Wi-Fi is available, else jump straight to Bluetooth
        if (PcOutboxSyncEngine.isLocalNetworkAvailable(this)) {
            discoverPcServer(
                onSuccess = { ip ->
                    PcOutboxSyncEngine.setActiveTransport(PcOutboxSyncEngine.TRANSPORT_WIFI)
                    onSuccess("http://$ip:${prefs.getString("pc_port", "5050") ?: "5050"}")
                },
                onFailed = {
                    if (BluetoothTunnelManager.isReadyToAttempt(this)) {
                        runOnUiThread {
                            tvConnectionStatus.text = "🟡 Switching to Bluetooth..."
                            tvConnectionStatus.setTextColor(Color.parseColor("#38BDF8"))
                        }
                        attemptBluetoothPing(
                            onSuccess = { btUrl ->
                                Toast.makeText(this@MainActivity, "ᛒ Connected via Bluetooth!", Toast.LENGTH_SHORT).show()
                                onSuccess(btUrl)
                            },
                            onFailed = { onFailed() }
                        )
                    } else {
                        onFailed()
                    }
                }
            )
        } else if (BluetoothTunnelManager.isReadyToAttempt(this)) {
            attemptBluetoothPing(
                onSuccess = { btUrl -> onSuccess(btUrl) },
                onFailed = { onFailed() }
            )
        } else {
            onFailed()
        }
    }

    private fun discoverPcServer(onSuccess: (String) -> Unit, onFailed: (() -> Unit)? = null) {
        discoverySuccessCallbacks.add(onSuccess)
        if (onFailed != null) discoveryFailedCallbacks.add(onFailed)

        synchronized(this) {
            if (isDiscovering) return
            isDiscovering = true
        }

        runOnUiThread {
            tvConnectionStatus.text = "🟡 Auto-discovering PC in network..."
            tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
        }

        Thread {
            val port = prefs.getString("pc_port", "5050") ?: "5050"
            var foundIp: String? = null

            try {
                val udpSocket = DatagramSocket()
                udpSocket.broadcast = true
                udpSocket.soTimeout = 1200
                val sendData = "PC_REMOTE_DISCOVER".toByteArray()
                udpSocket.send(DatagramPacket(sendData, sendData.size, InetAddress.getByName("255.255.255.255"), 5051))
                val localSubnetBroadcast = getSubnetBroadcastAddress()
                if (localSubnetBroadcast != null) {
                    udpSocket.send(DatagramPacket(sendData, sendData.size, localSubnetBroadcast, 5051))
                }
                val buf = ByteArray(1024)
                val recvPacket = DatagramPacket(buf, buf.size)
                udpSocket.receive(recvPacket)
                val respStr = String(recvPacket.data, 0, recvPacket.length)
                if (respStr.contains("pc-remote-controller") || respStr.contains("ready") || respStr.contains("status")) {
                    foundIp = recvPacket.address.hostAddress
                    try {
                        val j = JSONObject(respStr)
                        if (j.has("hostname")) connectedHostname = j.optString("hostname", "PC")
                    } catch (_: Exception) {}
                }
                udpSocket.close()
            } catch (_: Exception) {}

            if (foundIp == null) foundIp = scanSubnetForServer(port)

            val successList: List<(String) -> Unit>
            val failedList: List<() -> Unit>
            synchronized(this) {
                isDiscovering = false
                successList = ArrayList(discoverySuccessCallbacks)
                failedList = ArrayList(discoveryFailedCallbacks)
                discoverySuccessCallbacks.clear()
                discoveryFailedCallbacks.clear()
            }

            runOnUiThread {
                val modeNow = PcOutboxSyncEngine.getConnectionMode(this@MainActivity)
                if (foundIp != null && modeNow != PcOutboxSyncEngine.MODE_BLUETOOTH) {
                    prefs.edit().putString("pc_ip", foundIp).apply()
                    PcOutboxSyncEngine.setActiveTransport(PcOutboxSyncEngine.TRANSPORT_WIFI)
                    if (BluetoothTunnelManager.isConnected() && modeNow == PcOutboxSyncEngine.MODE_AUTO) {
                        BluetoothTunnelManager.disconnect()
                    }
                    val newBaseUrl = "http://$foundIp:$port"
                    markConnected(newBaseUrl)
                    Toast.makeText(this@MainActivity, "🔍 Found PC: $foundIp", Toast.LENGTH_SHORT).show()
                    for (cb in successList) try { cb.invoke(foundIp) } catch (_: Exception) {}
                } else {
                    for (cb in failedList) try { cb.invoke() } catch (_: Exception) {}
                }
            }
        }.start()
    }

    private fun getSubnetBroadcastAddress(): InetAddress? {
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces()
            while (interfaces.hasMoreElements()) {
                val ni = interfaces.nextElement()
                if (ni.isLoopback || !ni.isUp) continue
                for (ia in ni.interfaceAddresses) {
                    if (ia.broadcast != null) return ia.broadcast
                }
            }
        } catch (_: Exception) {}
        return null
    }

    private fun getPhoneLocalIp(): String? {
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces()
            while (interfaces.hasMoreElements()) {
                val ni = interfaces.nextElement()
                if (ni.isLoopback || !ni.isUp) continue
                val addrs = ni.inetAddresses
                while (addrs.hasMoreElements()) {
                    val addr = addrs.nextElement()
                    if (!addr.isLoopbackAddress && addr is Inet4Address) {
                        val host = addr.hostAddress
                        if (host != null && (host.startsWith("192.168.") || host.startsWith("10.") || host.startsWith("172."))) {
                            return host
                        }
                    }
                }
            }
        } catch (_: Exception) {}
        return null
    }

    private fun scanSubnetForServer(port: String): String? {
        try {
            val phoneIp = getPhoneLocalIp() ?: return null
            val parts = phoneIp.split(".")
            if (parts.size != 4) return null
            val prefix = "${parts[0]}.${parts[1]}.${parts[2]}."

            val candidateIps = mutableListOf<String>()
            val currentConfiguredIp = prefs.getString("pc_ip", null)
            if (!currentConfiguredIp.isNullOrEmpty() && currentConfiguredIp.startsWith(prefix)) {
                candidateIps.add(currentConfiguredIp)
            }
            for (i in 100..130) {
                val ip = "$prefix$i"
                if (!candidateIps.contains(ip) && ip != phoneIp) candidateIps.add(ip)
            }
            for (i in 1..254) {
                val ip = "$prefix$i"
                if (!candidateIps.contains(ip) && ip != phoneIp) candidateIps.add(ip)
            }

            val found = AtomicReference<String?>(null)
            val executor = Executors.newFixedThreadPool(25)
            for (ip in candidateIps) {
                if (found.get() != null) break
                executor.execute {
                    if (found.get() != null) return@execute
                    if (pingServerCandidate(ip, port)) found.compareAndSet(null, ip)
                }
            }
            executor.shutdown()
            executor.awaitTermination(3, TimeUnit.SECONDS)
            executor.shutdownNow()
            return found.get()
        } catch (_: Exception) {
            return null
        }
    }

    private fun pingServerCandidate(ip: String, port: String): Boolean {
        try {
            val conn = URL("http://$ip:$port/ping").openConnection() as HttpURLConnection
            conn.connectTimeout = 400
            conn.readTimeout = 400
            conn.requestMethod = "GET"
            conn.instanceFollowRedirects = false
            if (conn.responseCode == 200) {
                val text = conn.inputStream.bufferedReader().use { it.readText() }
                conn.disconnect()
                return text.contains("status") || text.contains("success")
            }
            conn.disconnect()
        } catch (_: Exception) {}
        return false
    }

    // ==========================================
    // Device Pairing
    // ==========================================
    private fun getOrCreateDeviceId(): String {
        var devId = prefs.getString("device_id", null)
        if (devId.isNullOrEmpty()) {
            devId = UUID.randomUUID().toString()
            prefs.edit().putString("device_id", devId).apply()
        }
        return devId
    }

    private fun getDeviceName(): String {
        val manufacturer = Build.MANUFACTURER.replaceFirstChar { it.uppercase() }
        val model = Build.MODEL
        return if (model.startsWith(manufacturer, ignoreCase = true)) model else "$manufacturer $model"
    }

    private var pairingDialog: AlertDialog? = null
    private var isPairingCancelled = false
    private val pairingHandler = Handler(Looper.getMainLooper())

    private fun startDevicePairingFlow() {
        if (isFinishing || isDestroyed) return
        pairingDialog?.dismiss()
        val baseUrl = getBaseUrl()
        val deviceId = getOrCreateDeviceId()
        val deviceName = getDeviceName()
        isPairingCancelled = false

        pairingDialog = AlertDialog.Builder(this)
            .setTitle("🛡️ PC Pairing Authorization")
            .setMessage(
                "First-Time Connection Request:\n\n" +
                "📱 Device: $deviceName\n" +
                "🌐 PC Address: $baseUrl\n\n" +
                "A sleek confirmation prompt has appeared on your PC.\nClick 'Allow Device' on Windows to pair."
            )
            .setCancelable(false)
            .setNegativeButton("Cancel") { dialog, _ ->
                isPairingCancelled = true
                pairingHandler.removeCallbacksAndMessages(null)
                dialog.dismiss()
                tvConnectionStatus.text = "🔒 Pairing Cancelled"
                tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
            }
            .create()
        pairingDialog?.show()

        val jsonPayload = JSONObject().apply {
            put("device_id", deviceId)
            put("device_name", deviceName)
        }.toString()
        val req = Request.Builder()
            .url("$baseUrl/api/auth/pair_request")
            .post(jsonPayload.toRequestBody("application/json; charset=utf-8".toMediaType()))
            .build()

        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread {
                    if (!isPairingCancelled) {
                        pairingDialog?.dismiss()
                        Toast.makeText(this@MainActivity, "Could not reach PC: ${e.message}", Toast.LENGTH_LONG).show()
                        tvConnectionStatus.text = "🔴 PC Unreachable"
                        tvConnectionStatus.setTextColor(Color.parseColor("#EF4444"))
                    }
                }
            }
            override fun onResponse(call: Call, response: Response) {
                val respStr = response.body?.string() ?: ""
                response.close()
                try {
                    val json = JSONObject(respStr)
                    val status = json.optString("status")
                    if (status == "approved" && json.has("auth_token")) {
                        runOnUiThread { onPairingApproved(json.getString("auth_token")) }
                    } else if (status == "busy") {
                        runOnUiThread {
                            if (!isPairingCancelled) {
                                pairingDialog?.dismiss()
                                showFeedback("⏳ Pairing prompt already active on PC", isError = true)
                            }
                        }
                    } else {
                        val pairNonce = json.optString("pair_nonce", "")
                        startPollingPairStatus(baseUrl, deviceId, pairNonce, 0)
                    }
                } catch (_: Exception) {
                    runOnUiThread {
                        if (!isPairingCancelled) {
                            pairingDialog?.dismiss()
                            showFeedback("❌ Invalid pairing response from PC", isError = true)
                        }
                    }
                }
            }
        })
    }

    private fun startPollingPairStatus(baseUrl: String, deviceId: String, pairNonce: String, attempt: Int) {
        if (isPairingCancelled || attempt > 42) {
            if (attempt > 42) {
                runOnUiThread {
                    pairingDialog?.dismiss()
                    Toast.makeText(this@MainActivity, "⏳ Pairing timed out on PC", Toast.LENGTH_LONG).show()
                    tvConnectionStatus.text = "⏳ Pairing Timed Out"
                    tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                }
            }
            return
        }
        pairingHandler.postDelayed({
            if (isPairingCancelled) return@postDelayed
            val qs = "device_id=${URLEncoder.encode(deviceId, "UTF-8")}&nonce=${URLEncoder.encode(pairNonce, "UTF-8")}"
            val req = Request.Builder().url("$baseUrl/api/auth/pair_status?$qs").get().build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) = startPollingPairStatus(baseUrl, deviceId, pairNonce, attempt + 1)
                override fun onResponse(call: Call, response: Response) {
                    val str = response.body?.string() ?: ""
                    response.close()
                    try {
                        val json = JSONObject(str)
                        when (json.optString("status")) {
                            "approved" -> {
                                val tok = json.optString("auth_token", "")
                                if (tok.isNotEmpty()) {
                                    runOnUiThread { onPairingApproved(tok) }
                                } else {
                                    runOnUiThread {
                                        pairingDialog?.dismiss()
                                        showFeedback("❌ Pairing token missing — please try again", isError = true)
                                    }
                                }
                            }
                            "rejected" -> runOnUiThread {
                                pairingDialog?.dismiss()
                                Toast.makeText(this@MainActivity, "❌ Pairing declined on PC", Toast.LENGTH_LONG).show()
                                tvConnectionStatus.text = "❌ Pairing Declined"
                                tvConnectionStatus.setTextColor(Color.parseColor("#EF4444"))
                            }
                            "unauthorized", "already_paired", "not_found" -> runOnUiThread {
                                pairingDialog?.dismiss()
                                showFeedback("🔒 Pairing session expired — tap Refresh to retry", isError = true)
                            }
                            else -> startPollingPairStatus(baseUrl, deviceId, pairNonce, attempt + 1)
                        }
                    } catch (_: Exception) {
                        startPollingPairStatus(baseUrl, deviceId, pairNonce, attempt + 1)
                    }
                }
            })
        }, 1500)
    }

    private fun onPairingApproved(token: String) {
        prefs.edit().putString("auth_token", token).apply()
        pairingDialog?.dismiss()
        Toast.makeText(this, "✅ Phone paired successfully with PC!", Toast.LENGTH_SHORT).show()
        PcBackgroundService.nudge()
        checkConnection(autoDiscoverOnFail = false)
    }

    private fun checkConnection(autoDiscoverOnFail: Boolean = true) {
        val myGen = connectionGeneration.incrementAndGet()
        val mode = PcOutboxSyncEngine.getConnectionMode(this)
        val authToken = prefs.getString("auth_token", null)
        isCheckingConnection = true

        // Pure Bluetooth mode OR Auto mode when Wi-Fi is offline & BT is ready
        val tryBtDirectly = mode == PcOutboxSyncEngine.MODE_BLUETOOTH ||
            (mode == PcOutboxSyncEngine.MODE_AUTO && !PcOutboxSyncEngine.isLocalNetworkAvailable(this) && BluetoothTunnelManager.isReadyToAttempt(this))

        if (tryBtDirectly) {
            if (!BluetoothTunnelManager.isConfigured(this)) {
                isCheckingConnection = false
                isPcConnected = false
                tvConnectionStatus.text = "ᛒ Select Paired Bluetooth PC in Settings"
                tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                return
            }
            if (!BluetoothTunnelManager.hasConnectPermission(this)) {
                isCheckingConnection = false
                isPcConnected = false
                tvConnectionStatus.text = "ᛒ Grant Bluetooth Permission in Settings"
                tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                return
            }
            if (!BluetoothTunnelManager.isAdapterEnabled(this)) {
                isCheckingConnection = false
                isPcConnected = false
                tvConnectionStatus.text = "ᛒ Turn Phone Bluetooth ON"
                tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                return
            }
            tvConnectionStatus.text = "🟡 Connecting via Bluetooth..."
            tvConnectionStatus.setTextColor(Color.parseColor("#38BDF8"))
            attemptBluetoothPing(
                onSuccess = { btUrl ->
                    if (myGen != connectionGeneration.get()) return@attemptBluetoothPing
                    if (authToken.isNullOrEmpty()) {
                        isCheckingConnection = false
                        isPcConnected = false
                        tvConnectionStatus.text = "🔒 Pairing Required (Bluetooth)"
                        tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                        startDevicePairingFlow()
                    } else {
                        verifyAuthentication(btUrl, myGen)
                    }
                },
                onFailed = { err ->
                    if (myGen != connectionGeneration.get()) return@attemptBluetoothPing
                    markDisconnected("Bluetooth", "🔴 $err")
                }
            )
            return
        }

        val wifiBaseUrl = PcOutboxSyncEngine.getWifiBaseUrl(this)
        tvConnectionStatus.text = "🟡 Checking Wi-Fi... ($wifiBaseUrl)"
        tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))

        val req = Request.Builder().url("$wifiBaseUrl/ping").get().build()
        pingClient.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread {
                    if (myGen != connectionGeneration.get()) return@runOnUiThread
                    if (PcOutboxSyncEngine.getConnectionMode(this@MainActivity) == PcOutboxSyncEngine.MODE_BLUETOOTH) return@runOnUiThread
                    if (autoDiscoverOnFail) {
                        PcOutboxSyncEngine.setActiveTransport(PcOutboxSyncEngine.TRANSPORT_WIFI)
                        tryFallbackOrDiscover(
                            onSuccess = {
                                if (myGen != connectionGeneration.get()) return@tryFallbackOrDiscover
                                if (PcOutboxSyncEngine.getActiveTransport() == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
                                    val btUrl = getBaseUrl()
                                    if (authToken.isNullOrEmpty()) {
                                        isCheckingConnection = false
                                        isPcConnected = false
                                        tvConnectionStatus.text = "🔒 Pairing Required (Bluetooth)"
                                        tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                                        startDevicePairingFlow()
                                    } else {
                                        verifyAuthentication(btUrl, myGen)
                                    }
                                } else {
                                    checkConnection(autoDiscoverOnFail = false)
                                }
                            },
                            onFailed = {
                                if (myGen != connectionGeneration.get()) return@tryFallbackOrDiscover
                                markDisconnected(wifiBaseUrl)
                            }
                        )
                    } else {
                        markDisconnected(wifiBaseUrl)
                    }
                }
            }
            override fun onResponse(call: Call, response: Response) {
                val ok = response.isSuccessful
                val body = response.body?.string() ?: ""
                response.close()
                if (myGen != connectionGeneration.get()) return
                try {
                    val j = JSONObject(body)
                    if (j.has("hostname")) connectedHostname = j.optString("hostname", "PC")
                    val btCh = j.optInt("bluetooth_channel", 0)
                    if (btCh in 1..30) BluetoothTunnelManager.saveLastChannel(this@MainActivity, btCh)
                } catch (_: Exception) {}
                runOnUiThread {
                    if (myGen != connectionGeneration.get()) return@runOnUiThread
                    if (PcOutboxSyncEngine.getConnectionMode(this@MainActivity) == PcOutboxSyncEngine.MODE_BLUETOOTH) return@runOnUiThread
                    if (ok) {
                        PcOutboxSyncEngine.setActiveTransport(PcOutboxSyncEngine.TRANSPORT_WIFI)
                        if (mode == PcOutboxSyncEngine.MODE_AUTO && BluetoothTunnelManager.isConnected()) {
                            BluetoothTunnelManager.disconnect()
                        }
                        if (authToken.isNullOrEmpty()) {
                            isCheckingConnection = false
                            isPcConnected = false
                            tvConnectionStatus.text = "🔒 Pairing Required ($wifiBaseUrl)"
                            tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                            startDevicePairingFlow()
                        } else {
                            verifyAuthentication(wifiBaseUrl, myGen)
                        }
                    } else {
                        markDisconnected(wifiBaseUrl, "🔴 Response Error ($wifiBaseUrl)")
                    }
                }
            }
        })
    }

    private fun verifyAuthentication(baseUrl: String, expectedGen: Int = connectionGeneration.get()) {
        val isBt = PcOutboxSyncEngine.getActiveTransport() == PcOutboxSyncEngine.TRANSPORT_BLUETOOTH ||
            PcOutboxSyncEngine.getConnectionMode(this) == PcOutboxSyncEngine.MODE_BLUETOOTH
        val label = if (isBt) "Bluetooth" else baseUrl
        val httpCli = if (isBt) btPingClient else pingClient
        val req = Request.Builder().url("$baseUrl/api/volume").get().build()
        httpCli.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread {
                    if (expectedGen != connectionGeneration.get()) return@runOnUiThread
                    markDisconnected(label, "🔴 Auth check failed ($label)")
                }
            }
            override fun onResponse(call: Call, response: Response) {
                val code = response.code
                val ok = response.isSuccessful
                response.close()
                runOnUiThread {
                    if (expectedGen != connectionGeneration.get()) return@runOnUiThread
                    if (code == 401) {
                        isCheckingConnection = false
                        isPcConnected = false
                        prefs.edit().remove("auth_token").apply()
                        tvConnectionStatus.text = "🔒 Pairing Required ($label)"
                        tvConnectionStatus.setTextColor(Color.parseColor("#F59E0B"))
                        startDevicePairingFlow()
                    } else if (ok) {
                        markConnected(baseUrl)
                        fetchCurrentPcVolume()
                    } else {
                        markDisconnected(label, "🔴 PC error (HTTP $code)")
                    }
                }
            }
        })
    }

    // ==========================================
    // Commands Execution (Zero Chat Clutter)
    // ==========================================
    private fun sendCommand(command: String, isRetry: Boolean = false, confirmed: Boolean = false) {
        val baseUrl = getBaseUrl()
        val jsonPayload = JSONObject().apply {
            put("command", command)
            if (confirmed) put("confirmed", true)
        }.toString()
        val request = Request.Builder()
            .url("$baseUrl/command")
            .post(jsonPayload.toRequestBody("application/json; charset=utf-8".toMediaType()))
            .build()

        client.newCall(request).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread {
                    if (!isRetry) {
                        tryFallbackOrDiscover(
                            onSuccess = { sendCommand(command, isRetry = true, confirmed = confirmed) },
                            onFailed = {
                                showFeedback("❌ PC unreachable (${PcOutboxSyncEngine.getTransportDisplayBadge(this@MainActivity)})", isError = true)
                                markDisconnected(baseUrl)
                            }
                        )
                    } else {
                        showFeedback("❌ Could not connect to PC", isError = true)
                        markDisconnected(baseUrl)
                    }
                }
            }

            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                val code = response.code
                val ok = response.isSuccessful
                response.close()

                if (code == 401) {
                    runOnUiThread {
                        prefs.edit().remove("auth_token").apply()
                        isPcConnected = false
                        showFeedback("🔒 Pairing required", isError = true)
                        startDevicePairingFlow()
                    }
                    return
                }
                if (!ok) {
                    var errMsg = "Server error (HTTP $code)"
                    try { errMsg = JSONObject(body).optString("message", errMsg) } catch (_: Exception) {}
                    showFeedback("❌ $errMsg", isError = true)
                    return
                }

                var reply = ""
                var replyStatus = "success"
                var imageUrl: String? = null
                var isVolumeControl = false
                var volumeLevel = cachedPcVolume
                val cmdClean = command.trim().lowercase()
                val isSoundCmd = cmdClean in listOf("sound", "vol", "volume", "صوت", "s", "mute", "كتم") ||
                        cmdClean.startsWith("sound") || cmdClean.startsWith("vol") || cmdClean.startsWith("s ")
                try {
                    val json = JSONObject(body)
                    replyStatus = json.optString("status", "success")
                    if (json.has("message")) reply = json.getString("message")
                    if (json.has("image_url")) {
                        val path = json.getString("image_url")
                        imageUrl = if (path.startsWith("http")) path else "$baseUrl$path"
                    }
                    if (isSoundCmd || json.optString("type") == "volume" || json.has("volume")) {
                        isVolumeControl = true
                        volumeLevel = json.optInt("volume", cachedPcVolume)
                        cachedPcVolume = volumeLevel
                    }
                } catch (_: Exception) {
                    if (isSoundCmd) isVolumeControl = true
                }

                runOnUiThread {
                    if (!isPcConnected) markConnected(baseUrl)
                    if (!imageUrl.isNullOrEmpty()) {
                        showFullscreenImage(imageUrl)
                    }
                    if (isVolumeControl) {
                        tvTileVolumeSub?.text = "Volume $volumeLevel% • Slider"
                        showVolumeBottomSheet(volumeLevel)
                    }
                    val isErrOrWarn = replyStatus.equals("error", ignoreCase = true) ||
                        replyStatus.equals("warning", ignoreCase = true)
                    val concise = if (isErrOrWarn) {
                        reply.trim().take(160).ifEmpty { "⚠️ Command returned warning" }
                    } else {
                        reply.lineSequence().firstOrNull()?.take(90) ?: "✅ Done"
                    }
                    showFeedback(concise, isError = isErrOrWarn)
                    fetchHeaderTelemetry()
                }
            }
        })
    }

    // ==========================================
    // Upload Phone -> PC (Sequential Queue + Live Progress Card)
    // ==========================================
    private fun enqueueUpload(uri: Uri, playLoop: Boolean = false) {
        synchronized(uploadQueue) {
            uploadQueue.addLast(UploadTask(uri, playLoop))
            if (isUploadingQueueActive) return
            isUploadingQueueActive = true
        }
        processNextUpload()
    }

    private fun processNextUpload() {
        val nextTask: UploadTask? = synchronized(uploadQueue) {
            if (uploadQueue.isEmpty()) {
                isUploadingQueueActive = false
                null
            } else {
                uploadQueue.removeFirst()
            }
        }
        if (nextTask == null) return
        uploadFileToPc(nextTask.uri, nextTask.playLoop, isRetry = false) {
            processNextUpload()
        }
    }

    private fun uploadFileToPc(uri: Uri, playLoop: Boolean = false, isRetry: Boolean = false, onComplete: () -> Unit) {
        var fileName = "file_${System.currentTimeMillis()}"
        var fileSize: Long = 0
        try {
            contentResolver.query(uri, null, null, null, null)?.use { cursor ->
                val nameIndex = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val sizeIndex = cursor.getColumnIndex(OpenableColumns.SIZE)
                if (cursor.moveToFirst()) {
                    if (nameIndex != -1) fileName = cursor.getString(nameIndex) ?: fileName
                    if (sizeIndex != -1) fileSize = cursor.getLong(sizeIndex)
                }
            }
        } catch (_: Exception) {}

        val sizeFormatted = formatFileSize(fileSize)
        val localCardId = UUID.randomUUID().toString()
        if (!isRetry) {
            runOnUiThread { selectTab(TAB_FILES) }
            showFeedback(if (playLoop) "🎬 Uploading & Looping: $fileName" else "📤 Sending: $fileName")
        }

        val card = ChatMessage(
            message = "",
            isUser = false,
            time = timeFormat.format(Date()),
            id = localCardId,
            isTransferCard = true,
            transferJobId = localCardId,
            transferTitle = "📤 Uploading $fileName",
            transferDetail = "0 B / $sizeFormatted",
            transferProgress = 0,
            transferBadge = "0%",
            transferCanCancel = true,
            transferState = "running"
        )
        runOnUiThread { addOrUpdateTransferCard(card) }

        val baseUrl = getBaseUrl()
        val encodedName = Base64.encodeToString(fileName.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)
        val startMs = System.currentTimeMillis()
        var lastUiMs = 0L

        val requestBody = object : RequestBody() {
            override fun contentType(): MediaType? = "application/octet-stream".toMediaTypeOrNull()
            override fun contentLength(): Long = if (fileSize > 0) fileSize else -1L
            override fun writeTo(sink: okio.BufferedSink) {
                contentResolver.openInputStream(uri)?.use { inputStream ->
                    val buffer = ByteArray(131072)
                    var bytesRead: Int
                    var totalSent = 0L
                    while (inputStream.read(buffer).also { bytesRead = it } != -1) {
                        if (cancelledLocalTransfers.contains(localCardId)) {
                            throw IOException("Cancelled by user")
                        }
                        sink.write(buffer, 0, bytesRead)
                        totalSent += bytesRead
                        val now = System.currentTimeMillis()
                        if (now - lastUiMs >= 120 || totalSent == fileSize) {
                            lastUiMs = now
                            val pct = if (fileSize > 0) ((totalSent * 100) / fileSize).toInt().coerceIn(0, 100) else -1
                            val elapsedSec = ((now - startMs) / 1000.0).coerceAtLeast(0.05)
                            val spd = formatFileSize((totalSent / elapsedSec).toLong()) + "/s"
                            val detail = "${formatFileSize(totalSent)} / $sizeFormatted • $spd"
                            runOnUiThread {
                                updateTransferCard(localCardId, detail = detail, progress = pct, badge = if (pct >= 0) "$pct%" else "...")
                            }
                        }
                    }
                }
            }
        }

        val reqBuilder = Request.Builder()
            .url("$baseUrl/upload")
            .header("X-Filename-B64", encodedName)
            .post(requestBody)
        if (playLoop) reqBuilder.header("X-Play-Loop", "true")

        val call = transferClient.newCall(reqBuilder.build())
        activeTransfersCalls[localCardId] = call

        call.enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                activeTransfersCalls.remove(localCardId)
                val wasCancelled = call.isCanceled() || cancelledLocalTransfers.remove(localCardId)
                runOnUiThread {
                    if (wasCancelled) {
                        updateTransferCard(localCardId, detail = "Upload cancelled", progress = 0, badge = "Cancelled", canCancel = false, state = "cancelled")
                        onComplete()
                    } else if (!isRetry) {
                        tryFallbackOrDiscover(
                            onSuccess = { uploadFileToPc(uri, playLoop, isRetry = true, onComplete = onComplete) },
                            onFailed = {
                                updateTransferCard(localCardId, detail = "Failed: ${e.message}", progress = 0, badge = "Failed", canCancel = false, state = "failed")
                                markDisconnected(baseUrl)
                                onComplete()
                            }
                        )
                    } else {
                        updateTransferCard(localCardId, detail = "Failed: ${e.message}", progress = 0, badge = "Failed", canCancel = false, state = "failed")
                        markDisconnected(baseUrl)
                        onComplete()
                    }
                }
            }

            override fun onResponse(call: Call, response: Response) {
                activeTransfersCalls.remove(localCardId)
                val body = response.body?.string() ?: ""
                val ok = response.isSuccessful
                response.close()
                var detailMsg = "Saved to PC Downloads ($sizeFormatted)"
                try {
                    val json = JSONObject(body)
                    if (json.has("message")) detailMsg = json.getString("message")
                } catch (_: Exception) {}
                runOnUiThread {
                    markConnected(baseUrl)
                    if (ok) {
                        updateTransferCard(localCardId, detail = detailMsg, progress = 100, badge = "Saved ✅", canCancel = false, state = "completed")
                    } else {
                        updateTransferCard(localCardId, detail = detailMsg, progress = 0, badge = "Failed", canCancel = false, state = "failed")
                    }
                    onComplete()
                }
            }
        })
    }

    private fun cancelTransferCard(card: ChatMessage) {
        val id = card.id
        cancelledLocalTransfers.add(id)
        activeTransfersCalls[id]?.cancel()
        PcOutboxSyncEngine.cancelTransfer(id)
        val jobId = card.transferJobId
        if (!jobId.isNullOrEmpty() && jobId != id) {
            val req = Request.Builder()
                .url("${getBaseUrl()}/api/transfers/cancel")
                .post(JSONObject().put("job_id", jobId).toString().toRequestBody("application/json".toMediaType()))
                .build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {}
                override fun onResponse(call: Call, response: Response) { response.close() }
            })
        }
        updateTransferCard(id, detail = "Cancelled by user", progress = 0, badge = "Cancelled", canCancel = false, state = "cancelled")
    }

    private fun addOrUpdateTransferCard(card: ChatMessage) {
        val existingIdx = activeTransfers.indexOfFirst { it.id == card.id }
        if (existingIdx != -1) {
            activeTransfers[existingIdx] = card
            transferAdapter.notifyItemChanged(existingIdx)
        } else {
            activeTransfers.add(0, card)
            transferAdapter.notifyItemInserted(0)
        }
        layoutActiveTransfers?.visibility = View.VISIBLE
    }

    private fun updateTransferCard(
        cardId: String,
        title: String? = null,
        detail: String? = null,
        progress: Int? = null,
        badge: String? = null,
        canCancel: Boolean? = null,
        state: String? = null
    ) {
        val idx = activeTransfers.indexOfFirst { it.id == cardId }
        if (idx == -1) return
        val m = activeTransfers[idx]
        if (title != null) m.transferTitle = title
        if (detail != null) m.transferDetail = detail
        if (progress != null) m.transferProgress = progress
        if (badge != null) m.transferBadge = badge
        if (canCancel != null) m.transferCanCancel = canCancel
        if (state != null) m.transferState = state
        transferAdapter.notifyItemChanged(idx, TransferCardAdapter.PAYLOAD_PROGRESS)
        if (state != null && state != "running") {
            scheduleTransferCardAutoRemove(cardId)
        }
    }

    private fun scheduleTransferCardAutoRemove(cardId: String) {
        Handler(Looper.getMainLooper()).postDelayed({
            val idx = activeTransfers.indexOfFirst { it.id == cardId && it.transferState != "running" }
            if (idx != -1) {
                activeTransfers.removeAt(idx)
                transferAdapter.notifyItemRemoved(idx)
            }
            if (activeTransfers.isEmpty()) {
                layoutActiveTransfers?.visibility = View.GONE
            }
        }, 5500L)
    }

    // ==========================================
    // PC File Explorer & Dual-Engine Transfer (Silent SSH + Direct HTTP)
    // ==========================================
    private fun showFileBrowserDialog() {
        val dialog = Dialog(this, android.R.style.Theme_Black_NoTitleBar_Fullscreen)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_file_browser)

        val btnBackFolder = dialog.findViewById<ImageButton>(R.id.btnBackFolder)
        val btnCloseBrowser = dialog.findViewById<ImageButton>(R.id.btnCloseBrowser)
        val btnRefreshBrowser = dialog.findViewById<ImageButton>(R.id.btnRefreshBrowser)
        val tvCurrentPath = dialog.findViewById<TextView>(R.id.tvCurrentPath)
        val etSearchFiles = dialog.findViewById<EditText>(R.id.etSearchFiles)
        val layoutShortcuts = dialog.findViewById<LinearLayout>(R.id.layoutShortcuts)
        val rvPcFiles = dialog.findViewById<RecyclerView>(R.id.rvPcFiles)
        val pbBrowserLoading = dialog.findViewById<ProgressBar>(R.id.pbBrowserLoading)
        val tvEmptyFiles = dialog.findViewById<TextView>(R.id.tvEmptyFiles)
        val btnDownloadCurrentFolder = dialog.findViewById<ImageButton>(R.id.btnDownloadCurrentFolder)

        rvPcFiles.layoutManager = LinearLayoutManager(this)

        var currentFolder = ""
        var parentFolder: String? = null
        var allFolderItems = listOf<PcFileItem>()
        val displayedList = mutableListOf<PcFileItem>()
        lateinit var loadFolder: (String?) -> Unit

        val fileAdapter = PcFileAdapter(
            items = displayedList,
            onItemClick = { item ->
                if (item.isDirectory) {
                    etSearchFiles.setText("")
                    loadFolder(item.path)
                } else {
                    val lower = item.name.lowercase()
                    val isVideo = lower.endsWith(".mp4") || lower.endsWith(".mkv") || lower.endsWith(".mov") ||
                            lower.endsWith(".avi") || lower.endsWith(".webm") || lower.endsWith(".flv") ||
                            lower.endsWith(".wmv") || lower.endsWith(".m4v")
                    val isImage = lower.endsWith(".jpg") || lower.endsWith(".jpeg") || lower.endsWith(".png") ||
                            lower.endsWith(".webp") || lower.endsWith(".bmp") || lower.endsWith(".gif")

                    val opts = mutableListOf<String>()
                    opts.add("📥 Send to Phone (Silent PC Toast)")
                    opts.add("⬇️ Direct HTTP Download to Phone")
                    opts.add("🖥️ Open on PC")
                    if (isVideo) opts.add("🎬 Loop on PC (16% Vol)")
                    if (isImage) opts.add("🖼️ Preview Image")

                    AlertDialog.Builder(this)
                        .setTitle(item.name)
                        .setItems(opts.toTypedArray()) { _, which ->
                            val chosen = opts[which]
                            when {
                                chosen.startsWith("📥") -> downloadFileFromPc(item, forceHttp = false)
                                chosen.startsWith("⬇️") -> downloadFileFromPc(item, forceHttp = true)
                                chosen.startsWith("🖥️") -> sendCommand("open ${item.path}")
                                chosen.startsWith("🎬") -> { sendCommand("loop ${item.path}"); dialog.dismiss() }
                                chosen.startsWith("🖼️") -> {
                                    val encoded = URLEncoder.encode(item.path, "UTF-8")
                                    showFullscreenImage("${getBaseUrl()}/api/download?path=$encoded&toast=0")
                                }
                            }
                        }
                        .setNegativeButton("Cancel", null)
                        .show()
                }
            },
            onDownloadClick = { item ->
                if (item.isDirectory) downloadFolderFromPc(item) else downloadFileFromPc(item, forceHttp = false)
            }
        )
        rvPcFiles.adapter = fileAdapter

        fun applyFileFilter(q: String) {
            val query = q.trim().lowercase()
            displayedList.clear()
            if (query.isEmpty()) {
                displayedList.addAll(allFolderItems)
            } else {
                displayedList.addAll(allFolderItems.filter { it.name.lowercase().contains(query) })
            }
            fileAdapter.notifyDataSetChanged()
            tvEmptyFiles.visibility = if (displayedList.isEmpty()) View.VISIBLE else View.GONE
        }

        etSearchFiles.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {
                applyFileFilter(s?.toString() ?: "")
            }
            override fun afterTextChanged(s: Editable?) {}
        })

        loadFolder = { folderPath: String? ->
            pbBrowserLoading.visibility = View.VISIBLE
            tvEmptyFiles.visibility = View.GONE
            val baseUrl = getBaseUrl()
            val encoded = if (!folderPath.isNullOrEmpty()) URLEncoder.encode(folderPath, "UTF-8") else ""
            val url = "$baseUrl/api/browse" + if (encoded.isNotEmpty()) "?path=$encoded" else ""

            client.newCall(Request.Builder().url(url).build()).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    runOnUiThread {
                        pbBrowserLoading.visibility = View.GONE
                        Toast.makeText(this@MainActivity, "Could not load folder: ${e.message}", Toast.LENGTH_SHORT).show()
                    }
                }
                override fun onResponse(call: Call, response: Response) {
                    val body = response.body?.string() ?: ""
                    response.close()
                    try {
                        val json = JSONObject(body)
                        if (json.optString("status") == "success") {
                            currentFolder = json.optString("current_path")
                            parentFolder = if (json.has("parent_path") && !json.isNull("parent_path")) json.optString("parent_path") else null
                            val foldersJson = json.optJSONArray("folders") ?: JSONArray()
                            val filesJson = json.optJSONArray("files") ?: JSONArray()
                            val shortcutsJson = json.optJSONArray("shortcuts") ?: JSONArray()
                            val drivesJson = json.optJSONArray("drives") ?: JSONArray()

                            val newItems = mutableListOf<PcFileItem>()
                            for (i in 0 until foldersJson.length()) {
                                val f = foldersJson.getJSONObject(i)
                                newItems.add(PcFileItem(f.getString("name"), f.getString("path"), isDirectory = true))
                            }
                            for (i in 0 until filesJson.length()) {
                                val f = filesJson.getJSONObject(i)
                                newItems.add(
                                    PcFileItem(
                                        name = f.getString("name"),
                                        path = f.getString("path"),
                                        isDirectory = false,
                                        sizeStr = f.optString("size_str", ""),
                                        sizeBytes = f.optLong("size", 0),
                                        ext = f.optString("ext", "")
                                    )
                                )
                            }

                            runOnUiThread {
                                pbBrowserLoading.visibility = View.GONE
                                tvCurrentPath.text = currentFolder
                                btnBackFolder.isEnabled = !parentFolder.isNullOrEmpty()
                                btnBackFolder.alpha = if (!parentFolder.isNullOrEmpty()) 1.0f else 0.3f
                                btnDownloadCurrentFolder.visibility = if (!isDriveRoot(currentFolder)) View.VISIBLE else View.GONE

                                allFolderItems = newItems
                                applyFileFilter(etSearchFiles.text?.toString() ?: "")

                                layoutShortcuts.removeAllViews()
                                for (i in 0 until shortcutsJson.length()) {
                                    val s = shortcutsJson.getJSONObject(i)
                                    layoutShortcuts.addView(createShortcutChip(s.getString("name"), s.optString("icon", "📁")) {
                                        etSearchFiles.setText("")
                                        loadFolder(s.getString("path"))
                                    })
                                }
                                for (i in 0 until drivesJson.length()) {
                                    val d = drivesJson.getString(i)
                                    layoutShortcuts.addView(createShortcutChip(d, "💾") {
                                        etSearchFiles.setText("")
                                        loadFolder(d)
                                    })
                                }
                            }
                            return
                        }
                    } catch (_: Exception) {}
                    runOnUiThread { pbBrowserLoading.visibility = View.GONE }
                }
            })
        }

        btnBackFolder.setOnClickListener {
            if (!parentFolder.isNullOrEmpty()) {
                etSearchFiles.setText("")
                loadFolder(parentFolder)
            }
        }
        btnRefreshBrowser.setOnClickListener { loadFolder(currentFolder.ifEmpty { null }) }
        btnDownloadCurrentFolder.setOnClickListener {
            if (currentFolder.isNotEmpty() && !isDriveRoot(currentFolder)) {
                val folderName = currentFolder.substringAfterLast('\\').ifEmpty { currentFolder.substringAfterLast('/') }
                downloadFolderFromPc(PcFileItem(folderName, currentFolder, isDirectory = true))
            }
        }
        btnCloseBrowser.setOnClickListener { dialog.dismiss() }

        loadFolder(null)
        dialog.show()
    }

    private fun createShortcutChip(title: String, icon: String, onClick: () -> Unit): TextView {
        return TextView(this).apply {
            text = "$icon $title"
            textSize = 12f
            setTextColor(Color.WHITE)
            setBackgroundResource(R.drawable.bg_chip)
            setPadding(28, 14, 28, 14)
            isClickable = true
            isFocusable = true
            layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
                marginEnd = 14
            }
            setOnClickListener { onClick() }
        }
    }

    private fun isDriveRoot(path: String?): Boolean {
        if (path.isNullOrBlank()) return true
        val trimmed = path.trim().replace('/', '\\').trimEnd('\\')
        return (trimmed.length <= 2 && trimmed.endsWith(":")) || trimmed == "\\" || trimmed == "/"
    }

    private fun downloadFolderFromPc(item: PcFileItem) {
        if (isDriveRoot(item.path)) {
            Toast.makeText(this, "❌ Transferring an entire drive root is not allowed.", Toast.LENGTH_SHORT).show()
            return
        }
        val encoded = URLEncoder.encode(item.path, "UTF-8")
        Toast.makeText(this, "⏳ Checking folder size on PC...", Toast.LENGTH_SHORT).show()

        client.newCall(Request.Builder().url("${getBaseUrl()}/api/files/folder_info?path=$encoded").build()).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread { showChooseDestinationDialog(item, "Folder", isLarge = false) }
            }
            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                response.close()
                var isLarge = false
                var isDrive = false
                var sizeStr = "Folder"
                try {
                    val json = JSONObject(body)
                    if (json.optString("status") == "success") {
                        isLarge = json.optBoolean("is_large", false)
                        isDrive = json.optBoolean("is_drive", false)
                        sizeStr = json.optString("size_str", "Folder")
                    } else if (json.optBoolean("is_drive", false)) isDrive = true
                } catch (_: Exception) {}

                runOnUiThread {
                    if (isDrive) {
                        Toast.makeText(this@MainActivity, "❌ Transferring an entire drive root is not allowed.", Toast.LENGTH_SHORT).show()
                        return@runOnUiThread
                    }
                    if (isLarge) {
                        AlertDialog.Builder(this@MainActivity)
                            .setTitle("⚠️ Large Folder ($sizeStr)")
                            .setMessage("This folder exceeds 500 MB ($sizeStr).\nLive progress & Cancel will show smoothly on both your PC Glass Notification and Phone.\n\nProceed?")
                            .setPositiveButton("Proceed") { _, _ -> showChooseDestinationDialog(item, sizeStr, isLarge = true) }
                            .setNegativeButton("Cancel", null)
                            .show()
                    } else {
                        showChooseDestinationDialog(item, sizeStr, isLarge = false)
                    }
                }
            }
        })
    }

    private fun showChooseDestinationDialog(item: PcFileItem, sizeStr: String, isLarge: Boolean) {
        val dialog = Dialog(this)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_choose_destination)
        dialog.window?.setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
        dialog.window?.setLayout((resources.displayMetrics.widthPixels * 0.92).toInt(), ViewGroup.LayoutParams.WRAP_CONTENT)

        val tvFolderTitle = dialog.findViewById<TextView>(R.id.tvFolderTitle)
        val tvFolderSubtitle = dialog.findViewById<TextView>(R.id.tvFolderSubtitle)
        val layoutLargeWarning = dialog.findViewById<LinearLayout>(R.id.layoutLargeWarning)
        val tvLargeWarningText = dialog.findViewById<TextView>(R.id.tvLargeWarningText)
        val etTargetDestPath = dialog.findViewById<EditText>(R.id.etTargetDestPath)
        val btnCancelTransfer = dialog.findViewById<TextView>(R.id.btnCancelTransfer)
        val btnConfirmTransfer = dialog.findViewById<TextView>(R.id.btnConfirmTransfer)

        val chipDestDownload = dialog.findViewById<TextView>(R.id.chipDestDownload)
        val chipDestDocuments = dialog.findViewById<TextView>(R.id.chipDestDocuments)
        val chipDestPictures = dialog.findViewById<TextView>(R.id.chipDestPictures)
        val chipDestMovies = dialog.findViewById<TextView>(R.id.chipDestMovies)
        val chipDestMusic = dialog.findViewById<TextView>(R.id.chipDestMusic)

        tvFolderTitle.text = item.name
        tvFolderSubtitle.text = "Size: $sizeStr • Source: ${item.path}"
        if (isLarge) {
            layoutLargeWarning.visibility = View.VISIBLE
            tvLargeWarningText.text = "Large Folder ($sizeStr): Smooth progress toast on PC & live cancelable card in app."
        } else {
            layoutLargeWarning.visibility = View.GONE
        }

        fun selectChip(selectedChip: TextView, path: String) {
            for (c in listOf(chipDestDownload, chipDestDocuments, chipDestPictures, chipDestMovies, chipDestMusic)) {
                if (c == selectedChip) {
                    c.setTextColor(Color.WHITE)
                    c.setBackgroundResource(R.drawable.bg_input)
                } else {
                    c.setTextColor(resources.getColor(R.color.text_secondary, null))
                    c.setBackgroundResource(R.drawable.bg_chip)
                }
            }
            etTargetDestPath.setText(path)
            etTargetDestPath.setSelection(path.length)
        }

        chipDestDownload.setOnClickListener { selectChip(chipDestDownload, "/sdcard/Download/") }
        chipDestDocuments.setOnClickListener { selectChip(chipDestDocuments, "/sdcard/Documents/") }
        chipDestPictures.setOnClickListener { selectChip(chipDestPictures, "/sdcard/Pictures/") }
        chipDestMovies.setOnClickListener { selectChip(chipDestMovies, "/sdcard/Movies/") }
        chipDestMusic.setOnClickListener { selectChip(chipDestMusic, "/sdcard/Music/") }
        btnCancelTransfer.setOnClickListener { dialog.dismiss() }

        btnConfirmTransfer.setOnClickListener {
            var destPath = etTargetDestPath.text.toString().trim().ifEmpty { "/sdcard/Download/" }
            if (!destPath.endsWith("/")) destPath += "/"
            dialog.dismiss()
            if (prefs.getBoolean("prefer_ssh", true) && PcOutboxSyncEngine.getActiveTransport() != PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
                startSshTransfer(item, destPath, sizeStr, isFolder = true)
            } else {
                PcOutboxSyncEngine.enqueueManualFolderDownload(this, item, destPath)
            }
        }
        dialog.show()
    }

    private fun downloadFileFromPc(item: PcFileItem, forceHttp: Boolean = false) {
        if (item.isDirectory) {
            downloadFolderFromPc(item)
            return
        }
        val ext = item.name.substringAfterLast('.', "").lowercase()
        val isMedia = ext in listOf("jpg", "jpeg", "png", "gif", "webp", "bmp", "heic", "heif", "svg", "raw", "dng",
            "mp4", "mkv", "mov", "avi", "webm", "flv", "wmv", "3gp", "m4v", "ts")
        val targetDest = if (isMedia) "/sdcard/Pictures/" else "/sdcard/Download/"

        if (!forceHttp && prefs.getBoolean("prefer_ssh", true) && PcOutboxSyncEngine.getActiveTransport() != PcOutboxSyncEngine.TRANSPORT_BLUETOOTH) {
            startSshTransfer(item, targetDest, item.sizeStr, isFolder = false)
        } else {
            PcOutboxSyncEngine.enqueueManualFileDownload(this, item)
        }
    }

    private fun startSshTransfer(item: PcFileItem, destPath: String, sizeStr: String, isFolder: Boolean) {
        val baseUrl = getBaseUrl()
        val phoneIp = getPhoneLocalIp() ?: ""
        val typeLabel = if (isFolder) "Folder" else "File"
        val cardId = UUID.randomUUID().toString()

        val card = ChatMessage(
            message = "",
            isUser = false,
            time = timeFormat.format(Date()),
            id = cardId,
            isTransferCard = true,
            transferJobId = cardId,
            transferTitle = "🚀 Sending $typeLabel: ${item.name}",
            transferDetail = "Starting silent transfer to $destPath...",
            transferProgress = -1,
            transferBadge = "0%",
            transferCanCancel = true,
            transferState = "running"
        )
        addOrUpdateTransferCard(card)

        val jsonPayload = JSONObject().apply {
            put("path", item.path)
            put("name", item.name)
            put("size", sizeStr)
            put("phone_ip", phoneIp)
            put("dest", destPath)
            put("is_folder", isFolder)
        }.toString()

        val req = Request.Builder()
            .url("$baseUrl/api/files/send_ssh")
            .post(jsonPayload.toRequestBody("application/json; charset=utf-8".toMediaType()))
            .build()

        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread {
                    updateTransferCard(cardId, detail = "SSH request unreachable, switching to Direct HTTP...", badge = "Fallback", canCancel = false, state = "cancelled")
                    if (isFolder) {
                        PcOutboxSyncEngine.enqueueManualFolderDownload(this@MainActivity, item, destPath)
                    } else {
                        PcOutboxSyncEngine.enqueueManualFileDownload(this@MainActivity, item)
                    }
                }
            }

            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                response.close()
                try {
                    val json = JSONObject(body)
                    if (json.optString("status") == "success") {
                        val jobId = json.optString("job_id", "")
                        runOnUiThread {
                            val idx = activeTransfers.indexOfFirst { it.id == cardId }
                            if (idx != -1 && jobId.isNotEmpty()) activeTransfers[idx].transferJobId = jobId
                            Toast.makeText(this@MainActivity, "✨ Smooth transfer started on PC!", Toast.LENGTH_SHORT).show()
                        }
                        if (jobId.isNotEmpty()) {
                            pollSshTransferProgress(cardId, jobId, item, destPath, isFolder)
                        }
                        return
                    }
                } catch (_: Exception) {}

                runOnUiThread {
                    updateTransferCard(cardId, detail = "Switching to Direct HTTP download...", badge = "HTTP", canCancel = false, state = "cancelled")
                    if (isFolder) {
                        PcOutboxSyncEngine.enqueueManualFolderDownload(this@MainActivity, item, destPath)
                    } else {
                        PcOutboxSyncEngine.enqueueManualFileDownload(this@MainActivity, item)
                    }
                }
            }
        })
    }

    private fun pollSshTransferProgress(cardId: String, jobId: String, item: PcFileItem, destPath: String, isFolder: Boolean) {
        val scheduleNext = { delayMs: Long ->
            connectionHandler.postDelayed({
                pollSshTransferProgress(cardId, jobId, item, destPath, isFolder)
            }, delayMs)
        }

        connectionHandler.postDelayed({
            val card = activeTransfers.firstOrNull { it.id == cardId } ?: return@postDelayed
            if (card.transferState != "running") return@postDelayed

            val req = Request.Builder().url("${getBaseUrl()}/api/transfers?id=$jobId").get().build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    scheduleNext(800L)
                }

                override fun onResponse(call: Call, response: Response) {
                    val body = response.body?.string() ?: ""
                    response.close()
                    try {
                        val j = JSONObject(body)
                        val job = j.optJSONObject("job")
                        if (job != null) {
                            val st = job.optString("status", "running")
                            val pct = job.optInt("progress", 0)
                            val msg = job.optString("message", "")
                            val spd = job.optString("speed", "")
                            val detail = if (msg.isNotEmpty()) msg else if (spd.isNotEmpty()) "$pct% • $spd" else "Transferring to $destPath..."

                            runOnUiThread {
                                when (st) {
                                    "completed" -> updateTransferCard(cardId, detail = "✅ Saved on phone: $destPath", progress = 100, badge = "100% ✅", canCancel = false, state = "completed")
                                    "cancelled" -> updateTransferCard(cardId, detail = "⏹ Transfer cancelled", progress = 0, badge = "Cancelled", canCancel = false, state = "cancelled")
                                    "failed" -> {
                                        updateTransferCard(cardId, detail = "SSH unreachable ($msg) — auto-switching to HTTP...", progress = 0, badge = "HTTP Fallback", canCancel = false, state = "failed")
                                        if (isFolder) {
                                            PcOutboxSyncEngine.enqueueManualFolderDownload(this@MainActivity, item, destPath)
                                        } else {
                                            PcOutboxSyncEngine.enqueueManualFileDownload(this@MainActivity, item)
                                        }
                                    }
                                    else -> {
                                        updateTransferCard(cardId, detail = detail, progress = if (pct > 0) pct else -1, badge = "$pct%")
                                        scheduleNext(450L)
                                    }
                                }
                            }
                            return
                        }
                    } catch (_: Exception) {}
                    scheduleNext(700L)
                }
            })
        }, 400L)
    }

    // ==========================================
    // Fullscreen Image Viewer & Screenshots
    // ==========================================
    private fun showFullscreenImage(imageUrl: String) {
        val dialog = Dialog(this, android.R.style.Theme_Black_NoTitleBar_Fullscreen)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_image_preview)

        val ivFullImage = dialog.findViewById<ImageView>(R.id.ivFullImage)
        val pbLoading = dialog.findViewById<ProgressBar>(R.id.pbLoading)
        val btnClose = dialog.findViewById<ImageButton>(R.id.btnClose)
        val btnOpenGallery = dialog.findViewById<TextView>(R.id.btnOpenGallery)
        val btnDownloadImage = dialog.findViewById<TextView>(R.id.btnDownloadImage)
        val btnShareImage = dialog.findViewById<TextView>(R.id.btnShareImage)

        val zoomListener = ZoomTouchListener(ivFullImage)
        ivFullImage.setOnTouchListener(zoomListener)
        btnClose.setOnClickListener { dialog.dismiss() }
        btnDownloadImage.setOnClickListener { saveScreenshotToDevice(imageUrl) }
        btnOpenGallery.setOnClickListener { openImageInGallery(imageUrl) }
        btnShareImage.setOnClickListener { shareScreenshotImage(imageUrl) }

        pbLoading.visibility = View.VISIBLE
        val cached = ChatAdapter.imageMemoryCache.get(imageUrl)
        if (cached != null) {
            ivFullImage.setImageBitmap(cached)
            pbLoading.visibility = View.GONE
            ivFullImage.post { zoomListener.resetZoom() }
        } else {
            client.newCall(Request.Builder().url(imageUrl).build()).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) { runOnUiThread { pbLoading.visibility = View.GONE } }
                override fun onResponse(call: Call, response: Response) {
                    val bytes = if (response.isSuccessful) response.body?.bytes() else null
                    response.close()
                    if (bytes != null) {
                        val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                        if (bitmap != null) {
                            ChatAdapter.imageMemoryCache.put(imageUrl, bitmap)
                            runOnUiThread {
                                pbLoading.visibility = View.GONE
                                ivFullImage.setImageBitmap(bitmap)
                                ivFullImage.post { zoomListener.resetZoom() }
                            }
                            return
                        }
                    }
                    runOnUiThread { pbLoading.visibility = View.GONE }
                }
            })
        }
        dialog.show()
    }

    private fun saveScreenshotToDevice(imageUrl: String, onFinished: ((File?) -> Unit)? = null) {
        Toast.makeText(this, "⏳ Saving image...", Toast.LENGTH_SHORT).show()
        val filename = "PC_${SimpleDateFormat("yyyyMMdd_HHmmss", Locale.getDefault()).format(Date())}.jpg"
        val cachedBitmap = ChatAdapter.imageMemoryCache.get(imageUrl)

        Thread {
            try {
                val bytes: ByteArray? = if (cachedBitmap != null) {
                    java.io.ByteArrayOutputStream().use { bos ->
                        cachedBitmap.compress(Bitmap.CompressFormat.JPEG, 95, bos)
                        bos.toByteArray()
                    }
                } else {
                    val resp = client.newCall(Request.Builder().url(imageUrl).build()).execute()
                    val b = if (resp.isSuccessful) resp.body?.bytes() else null
                    resp.close()
                    b
                }

                if (bytes != null) {
                    PcOutboxSyncEngine.saveStreamToDevice(this@MainActivity, filename, Environment.DIRECTORY_PICTURES, "PCController") { out ->
                        out.write(bytes)
                    }
                    val shareFile = File(cacheDir, filename).apply { writeBytes(bytes) }
                    runOnUiThread {
                        Toast.makeText(this@MainActivity, "✅ Image saved to Pictures/PCController!", Toast.LENGTH_LONG).show()
                        onFinished?.invoke(shareFile)
                    }
                } else {
                    runOnUiThread {
                        Toast.makeText(this@MainActivity, "❌ Failed to save image", Toast.LENGTH_SHORT).show()
                        onFinished?.invoke(null)
                    }
                }
            } catch (e: Exception) {
                runOnUiThread {
                    Toast.makeText(this@MainActivity, "❌ Save error: ${e.message}", Toast.LENGTH_SHORT).show()
                    onFinished?.invoke(null)
                }
            }
        }.start()
    }

    private fun openImageInGallery(imageUrl: String) {
        val cacheFile = File(cacheDir, "preview_screenshot.jpg")
        val cachedBitmap = ChatAdapter.imageMemoryCache.get(imageUrl)
        if (cachedBitmap != null) {
            try {
                FileOutputStream(cacheFile).use { cachedBitmap.compress(Bitmap.CompressFormat.JPEG, 95, it) }
                launchGalleryIntent(cacheFile)
                return
            } catch (_: Exception) {}
        }
        client.newCall(Request.Builder().url(imageUrl).build()).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread { Toast.makeText(this@MainActivity, "❌ Failed to fetch image", Toast.LENGTH_SHORT).show() }
            }
            override fun onResponse(call: Call, response: Response) {
                if (response.isSuccessful) {
                    response.body?.byteStream()?.use { input -> FileOutputStream(cacheFile).use { input.copyTo(it) } }
                    response.close()
                    runOnUiThread { launchGalleryIntent(cacheFile) }
                } else response.close()
            }
        })
    }

    private fun launchGalleryIntent(file: File) {
        try {
            val uri = FileProvider.getUriForFile(this, "${packageName}.provider", file)
            val intent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, "image/*")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            startActivity(Intent.createChooser(intent, "Open in Gallery"))
        } catch (e: Exception) {
            Toast.makeText(this, "❌ Could not open gallery: ${e.message}", Toast.LENGTH_SHORT).show()
        }
    }

    private fun shareScreenshotImage(imageUrl: String) {
        saveScreenshotToDevice(imageUrl) { file ->
            if (file != null) {
                try {
                    val uri = FileProvider.getUriForFile(this, "${packageName}.provider", file)
                    val intent = Intent(Intent.ACTION_SEND).apply {
                        type = "image/*"
                        putExtra(Intent.EXTRA_STREAM, uri)
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                    startActivity(Intent.createChooser(intent, "Share Image"))
                } catch (e: Exception) {
                    Toast.makeText(this, "❌ Could not share: ${e.message}", Toast.LENGTH_SHORT).show()
                }
            }
        }
    }

    // ==========================================
    // Messages & Volume HUD
    // ==========================================
    private fun formatFileSize(bytes: Long): String {
        if (bytes >= 1024L * 1024 * 1024) return String.format(Locale.US, "%.1f GB", bytes / (1024.0 * 1024.0 * 1024.0))
        if (bytes >= 1024L * 1024) return String.format(Locale.US, "%.1f MB", bytes / (1024.0 * 1024.0))
        if (bytes >= 1024L) return String.format(Locale.US, "%.1f KB", bytes / 1024.0)
        return "$bytes B"
    }

    private var lastVolumeSendTime = 0L
    private var pendingVolumeRunnable: Runnable? = null
    private val volumeHandler = Handler(Looper.getMainLooper())

    private fun sendVolumeUpdate(volume: Int) {
        pendingVolumeRunnable?.let { volumeHandler.removeCallbacks(it) }
        val now = System.currentTimeMillis()
        if (now - lastVolumeSendTime > 90) {
            lastVolumeSendTime = now
            executeVolumeRequest(volume)
        } else {
            pendingVolumeRunnable = Runnable {
                lastVolumeSendTime = System.currentTimeMillis()
                executeVolumeRequest(volume)
            }
            volumeHandler.postDelayed(pendingVolumeRunnable!!, 90)
        }
    }

    private fun executeVolumeRequest(volume: Int) {
        val req = Request.Builder()
            .url("${getBaseUrl()}/api/volume")
            .post(JSONObject().put("volume", volume).toString().toRequestBody("application/json; charset=utf-8".toMediaType()))
            .build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) { response.close() }
        })
    }

    private var activeVolumeBottomSheet: BottomSheetDialog? = null

    private fun showVolumeBottomSheet(initialVolume: Int) {
        if (isFinishing || isDestroyed) return
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as? android.view.inputmethod.InputMethodManager
        imm?.hideSoftInputFromWindow(currentFocus?.windowToken ?: window.decorView.windowToken, 0)

        activeVolumeBottomSheet?.let { dialog ->
            if (dialog.isShowing) {
                dialog.findViewById<SeekBar>(R.id.sbBsVolume)?.progress = initialVolume
                dialog.findViewById<TextView>(R.id.tvBsVolumePercent)?.text = "$initialVolume%"
                return
            }
        }

        val dialog = BottomSheetDialog(this)
        val view = layoutInflater.inflate(R.layout.dialog_volume_slider, null)
        dialog.setContentView(view)

        val tvPercent = view.findViewById<TextView>(R.id.tvBsVolumePercent)
        val sbVolume = view.findViewById<SeekBar>(R.id.sbBsVolume)
        tvPercent.text = "$initialVolume%"
        sbVolume.progress = initialVolume

        val updateDialogVol = { vol: Int ->
            tvPercent.text = "$vol%"
            sbVolume.progress = vol
            sendVolumeUpdate(vol)
        }

        sbVolume.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(seekBar: SeekBar?, progress: Int, fromUser: Boolean) {
                if (fromUser) { tvPercent.text = "$progress%"; sendVolumeUpdate(progress) }
            }
            override fun onStartTrackingTouch(seekBar: SeekBar?) {}
            override fun onStopTrackingTouch(seekBar: SeekBar?) {
                val p = seekBar?.progress ?: 50
                tvPercent.text = "$p%"; sendVolumeUpdate(p)
            }
        })

        view.findViewById<TextView>(R.id.btnBsMute).setOnClickListener { sendCommand("mute") }
        view.findViewById<TextView>(R.id.btnBsVol15).setOnClickListener { updateDialogVol(15) }
        view.findViewById<TextView>(R.id.btnBsVol30).setOnClickListener { updateDialogVol(30) }
        view.findViewById<TextView>(R.id.btnBsVol50).setOnClickListener { updateDialogVol(50) }
        view.findViewById<TextView>(R.id.btnBsVol75).setOnClickListener { updateDialogVol(75) }
        view.findViewById<TextView>(R.id.btnBsVol100).setOnClickListener { updateDialogVol(100) }
        view.findViewById<TextView>(R.id.btnBsClose).setOnClickListener { dialog.dismiss() }

        activeVolumeBottomSheet = dialog
        dialog.show()
    }

    private fun adjustPcVolumeDelta(delta: Int) {
        cachedPcVolume = (cachedPcVolume + delta).coerceIn(0, 100)
        showVolumeHud(cachedPcVolume)
        sendVolumeUpdate(cachedPcVolume)
    }

    private fun showVolumeHud(volume: Int) {
        val hud = findViewById<LinearLayout>(R.id.layoutVolumeHud) ?: return
        findViewById<TextView>(R.id.tvVolumeHudText)?.text = "PC Volume: $volume%"
        findViewById<TextView>(R.id.tvVolumeHudIcon)?.text = if (volume == 0) "🔇" else if (volume < 30) "🔉" else "🔊"
        findViewById<ProgressBar>(R.id.pbVolumeHud)?.progress = volume
        hud.alpha = 1f
        hud.visibility = View.VISIBLE

        activeVolumeBottomSheet?.let { dialog ->
            if (dialog.isShowing) {
                dialog.findViewById<SeekBar>(R.id.sbBsVolume)?.progress = volume
                dialog.findViewById<TextView>(R.id.tvBsVolumePercent)?.text = "$volume%"
            }
        }
        hideHudRunnable?.let { hudHandler.removeCallbacks(it) }
        hideHudRunnable = Runnable {
            hud.animate().alpha(0f).setDuration(250).withEndAction { hud.visibility = View.GONE }.start()
        }
        hudHandler.postDelayed(hideHudRunnable!!, 1500)
    }

    private fun fetchCurrentPcVolume() {
        client.newCall(Request.Builder().url("${getBaseUrl()}/api/volume").get().build()).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                response.close()
                try {
                    val vol = JSONObject(body).optInt("volume", -1)
                    if (vol >= 0) cachedPcVolume = vol
                } catch (_: Exception) {}
            }
        })
    }

    // ==========================================
    // Settings Tab (Inline — v6.0.0) & Updates
    // ==========================================
    private fun setupSettingsTab() {
        val view = tabSettings
        val btnModeAuto = view.findViewById<TextView>(R.id.btnModeAuto)
        val btnModeWifi = view.findViewById<TextView>(R.id.btnModeWifi)
        val btnModeBluetooth = view.findViewById<TextView>(R.id.btnModeBluetooth)
        val tvBtStatusBadge = view.findViewById<TextView>(R.id.tvBtStatusBadge)
        val tvBtDeviceInfo = view.findViewById<TextView>(R.id.tvBtDeviceInfo)
        val btnPickBtDevice = view.findViewById<View>(R.id.btnPickBtDevice)
        val btnTestBtLink = view.findViewById<View>(R.id.btnTestBtLink)
        val tvTestBtLinkText = view.findViewById<TextView>(R.id.tvTestBtLinkText)

        val etIp = view.findViewById<EditText>(R.id.etIpAddress)
        val etPort = view.findViewById<EditText>(R.id.etPort)
        val btnAutoDiscover = view.findViewById<View>(R.id.btnAutoDiscover)
        val tvAutoDiscoverText = view.findViewById<TextView>(R.id.tvAutoDiscoverText)
        val switchBiometricUnlock = view.findViewById<SwitchCompat>(R.id.switchBiometricUnlock)
        val switchKeepBackground = view.findViewById<SwitchCompat>(R.id.switchKeepBackground)
        val switchHwVolume = view.findViewById<SwitchCompat>(R.id.switchHwVolume)
        val switchPreferSsh = view.findViewById<SwitchCompat>(R.id.switchPreferSsh)
        val btnTestPcToast = view.findViewById<View>(R.id.btnTestPcToast)
        val btnCheckUpdates = view.findViewById<View>(R.id.btnCheckUpdates)
        val tvCheckUpdatesText = view.findViewById<TextView>(R.id.tvCheckUpdatesText)
        val btnSaveSettings = view.findViewById<View>(R.id.btnSaveSettings)
        val btnRePair = view.findViewById<View>(R.id.btnRePair)
        val tvPairStatusText = view.findViewById<TextView>(R.id.tvPairStatusText)
        val tvPairBadge = view.findViewById<TextView>(R.id.tvPairBadge)
        val tvVersionBadge = view.findViewById<TextView>(R.id.tvVersionBadge)

        var selectedMode = PcOutboxSyncEngine.getConnectionMode(this)

        fun renderModeUi() {
            selectedMode = PcOutboxSyncEngine.getConnectionMode(this)
            val pills = listOf(
                Pair(btnModeAuto, PcOutboxSyncEngine.MODE_AUTO),
                Pair(btnModeWifi, PcOutboxSyncEngine.MODE_WIFI),
                Pair(btnModeBluetooth, PcOutboxSyncEngine.MODE_BLUETOOTH)
            )
            for ((pill, m) in pills) {
                if (m == selectedMode) {
                    pill?.setBackgroundResource(R.drawable.bg_chip_accent)
                    pill?.setTextColor(Color.WHITE)
                } else {
                    pill?.setBackgroundResource(R.drawable.bg_chip)
                    pill?.setTextColor(Color.parseColor("#94A3B8"))
                }
            }
            tvBtStatusBadge?.text = when (selectedMode) {
                PcOutboxSyncEngine.MODE_BLUETOOTH -> "BT ONLY"
                PcOutboxSyncEngine.MODE_WIFI -> "WIFI ONLY"
                else -> "AUTO"
            }
            val savedMac = BluetoothTunnelManager.getSavedMac(this)
            val savedName = BluetoothTunnelManager.getSavedName(this)
            tvBtDeviceInfo?.text = if (savedMac.isNotEmpty()) {
                val activeMark = if (BluetoothTunnelManager.isConnected()) "  •  Connected ✅" else ""
                "Paired PC: ${savedName.ifEmpty { savedMac }} ($savedMac)$activeMark"
            } else {
                "Paired PC: Not selected yet (tap 'Pick Paired PC')"
            }
            updateTransportPill()
        }

        fun refreshAll() {
            renderModeUi()
            tvVersionBadge?.text = "v${getAppVersionName()}"
            etIp.setText(prefs.getString("pc_ip", "192.168.11.110"))
            etPort.setText(prefs.getString("pc_port", "5050"))
            switchBiometricUnlock?.isChecked = prefs.getBoolean("unlock_require_biometric", true)
            switchKeepBackground?.isChecked = prefs.getBoolean("keep_background", true)
            switchHwVolume?.isChecked = prefs.getBoolean("hw_volume_control", true)
            switchPreferSsh?.isChecked = prefs.getBoolean("prefer_ssh", true)

            val hasToken = !prefs.getString("auth_token", null).isNullOrEmpty()
            tvPairStatusText?.text = if (hasToken) "🛡️ Re-pair Device with PC" else "🛡️ Pair Device with PC"
            tvPairBadge?.text = if (hasToken) "Paired ✅" else "Unpaired ⚠️"
            tvPairBadge?.setTextColor(Color.parseColor(if (hasToken) "#10B981" else "#F59E0B"))
        }

        refreshSettingsTabFn = { refreshAll() }
        refreshAll()

        fun applyModeImmediately(newMode: String) {
            selectedMode = newMode
            PcOutboxSyncEngine.setConnectionMode(this, newMode)
            PcBackgroundService.onConnectionModeChanged()
            renderModeUi()
            val label = when (newMode) {
                PcOutboxSyncEngine.MODE_BLUETOOTH -> "ᛒ Bluetooth Only enabled"
                PcOutboxSyncEngine.MODE_WIFI -> "📶 Wi-Fi Only enabled"
                else -> "⚡ Auto mode enabled (Wi-Fi ⇄ BT)"
            }
            showFeedback(label)
            checkConnection(autoDiscoverOnFail = true)
        }

        btnModeAuto?.setOnClickListener { applyModeImmediately(PcOutboxSyncEngine.MODE_AUTO) }
        btnModeWifi?.setOnClickListener { applyModeImmediately(PcOutboxSyncEngine.MODE_WIFI) }
        btnModeBluetooth?.setOnClickListener {
            applyModeImmediately(PcOutboxSyncEngine.MODE_BLUETOOTH)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && !BluetoothTunnelManager.hasConnectPermission(this)) {
                pendingBtPermissionAction = {
                    renderModeUi()
                    checkConnection(autoDiscoverOnFail = false)
                }
                requestBluetoothPermissionLauncher.launch(android.Manifest.permission.BLUETOOTH_CONNECT)
            }
        }

        btnPickBtDevice?.setOnClickListener { openBluetoothDevicePicker { renderModeUi() } }

        btnTestBtLink?.setOnClickListener {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && !BluetoothTunnelManager.hasConnectPermission(this)) {
                pendingBtPermissionAction = { btnTestBtLink.performClick() }
                requestBluetoothPermissionLauncher.launch(android.Manifest.permission.BLUETOOTH_CONNECT)
                return@setOnClickListener
            }
            if (!BluetoothTunnelManager.isConfigured(this)) {
                showFeedback("Pick your paired Bluetooth PC first", isError = true)
                openBluetoothDevicePicker { renderModeUi() }
                return@setOnClickListener
            }
            if (!BluetoothTunnelManager.isAdapterEnabled(this)) {
                showFeedback("Turn phone Bluetooth ON first", isError = true)
                return@setOnClickListener
            }
            tvTestBtLinkText?.text = "⏳ Connecting..."
            attemptBluetoothPing(
                onSuccess = {
                    tvTestBtLinkText?.text = "✅ BT OK"
                    renderModeUi()
                    showFeedback("✅ Connected to $connectedHostname over Bluetooth!")
                },
                onFailed = { err ->
                    tvTestBtLinkText?.text = "❌ BT Failed"
                    renderModeUi()
                    showFeedback("❌ $err", isError = true)
                }
            )
        }

        switchBiometricUnlock?.setOnCheckedChangeListener { _, isChecked ->
            prefs.edit().putBoolean("unlock_require_biometric", isChecked).apply()
            fetchHeaderTelemetry()
            showFeedback(if (isChecked) "🔐 Biometric Unlock enabled" else "⚡ 1-Tap Unlock enabled")
        }

        btnAutoDiscover?.setOnClickListener {
            tvAutoDiscoverText?.text = "⏳ Searching network..."
            discoverPcServer(
                onSuccess = { foundIp ->
                    etIp.setText(foundIp)
                    tvAutoDiscoverText?.text = "✅ Found PC: $foundIp"
                    showFeedback("🔍 Found PC: $foundIp")
                },
                onFailed = {
                    tvAutoDiscoverText?.text = "❌ PC not found."
                    showFeedback("❌ PC not found on Wi-Fi", isError = true)
                }
            )
        }

        btnRePair?.setOnClickListener {
            prefs.edit().remove("auth_token").apply()
            refreshAll()
            startDevicePairingFlow()
        }

        btnTestPcToast?.setOnClickListener {
            val req = Request.Builder()
                .url("${getBaseUrl()}/api/notify/test")
                .post("{}".toRequestBody("application/json".toMediaType()))
                .build()
            client.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    showFeedback("❌ Could not reach PC", isError = true)
                }
                override fun onResponse(call: Call, response: Response) {
                    val ok = response.isSuccessful
                    response.close()
                    showFeedback(if (ok) "✨ Check your Windows PC screen!" else "⚠️ Auth required", isError = !ok)
                }
            })
        }

        btnCheckUpdates?.setOnClickListener { checkForUpdates(tvCheckUpdatesText) }

        btnSaveSettings?.setOnClickListener {
            val newIp = etIp.text.toString().trim()
            val newPort = etPort.text.toString().trim()
            val isBgEnabled = switchKeepBackground?.isChecked ?: true
            val isHwVolEnabled = switchHwVolume?.isChecked ?: true
            val isPreferSsh = switchPreferSsh?.isChecked ?: true
            val isBioEnabled = switchBiometricUnlock?.isChecked ?: true

            prefs.edit()
                .putBoolean("hw_volume_control", isHwVolEnabled)
                .putBoolean("prefer_ssh", isPreferSsh)
                .putBoolean("unlock_require_biometric", isBioEnabled)
                .apply()

            PcOutboxSyncEngine.setConnectionMode(this, selectedMode)

            if (newIp.isNotEmpty()) {
                prefs.edit().putString("pc_ip", newIp).putString("pc_port", newPort.ifEmpty { "5050" }).apply()
            }
            showFeedback("✅ Settings saved")
            PcBackgroundService.nudge()
            checkConnection(autoDiscoverOnFail = true)

            val wasBgEnabled = prefs.getBoolean("keep_background", true)
            if (isBgEnabled != wasBgEnabled) {
                if (isBgEnabled) {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                        checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                        requestNotificationPermissionLauncher.launch(android.Manifest.permission.POST_NOTIFICATIONS)
                    } else {
                        PcBackgroundService.start(this)
                        prefs.edit().putBoolean("keep_background", true).apply()
                    }
                } else {
                    PcBackgroundService.stop(this)
                    prefs.edit().putBoolean("keep_background", false).apply()
                }
            }
        }
    }

    private fun showSettingsDialog() {
        selectTab(TAB_SETTINGS)
    }

    private fun openBluetoothDevicePicker(onSelected: () -> Unit) {
        if (!BluetoothTunnelManager.isAdapterSupported(this)) {
            Toast.makeText(this, "This device does not support Bluetooth", Toast.LENGTH_SHORT).show()
            return
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && !BluetoothTunnelManager.hasConnectPermission(this)) {
            pendingBtPermissionAction = { openBluetoothDevicePicker(onSelected) }
            requestBluetoothPermissionLauncher.launch(android.Manifest.permission.BLUETOOTH_CONNECT)
            return
        }
        if (!BluetoothTunnelManager.isAdapterEnabled(this)) {
            AlertDialog.Builder(this)
                .setTitle("ᛒ Phone Bluetooth is OFF")
                .setMessage("Please turn on Bluetooth to choose your paired Windows PC.")
                .setPositiveButton("Open Bluetooth Settings") { _, _ ->
                    try { startActivity(Intent(android.provider.Settings.ACTION_BLUETOOTH_SETTINGS)) } catch (_: Exception) {}
                }
                .setNegativeButton("Cancel", null)
                .show()
            return
        }

        val devices = BluetoothTunnelManager.getPairedDevices(this)
        if (devices.isEmpty()) {
            AlertDialog.Builder(this)
                .setTitle("ᛒ No Paired Devices Found")
                .setMessage("Pair your phone with your Windows PC in Android Bluetooth settings first, then come back and pick it here.")
                .setPositiveButton("Open Bluetooth Settings") { _, _ ->
                    try { startActivity(Intent(android.provider.Settings.ACTION_BLUETOOTH_SETTINGS)) } catch (_: Exception) {}
                }
                .setNegativeButton("Cancel", null)
                .show()
            return
        }

        val labels = devices.map { "${it.typeLabel}  ${it.name}\n${it.address}" }.toTypedArray()
        AlertDialog.Builder(this)
            .setTitle("ᛒ Select Your Windows PC")
            .setItems(labels) { _, which ->
                val chosen = devices[which]
                BluetoothTunnelManager.saveTargetDevice(this, chosen.address, chosen.name)
                Toast.makeText(this, "ᛒ Selected: ${chosen.name}", Toast.LENGTH_SHORT).show()
                onSelected()
                PcBackgroundService.nudge()
            }
            .setNeutralButton("Bluetooth Settings") { _, _ ->
                try { startActivity(Intent(android.provider.Settings.ACTION_BLUETOOTH_SETTINGS)) } catch (_: Exception) {}
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun isNewerVersion(remoteTag: String, currentVer: String): Boolean {
        val rParts = remoteTag.trimStart('v', 'V').split('.').mapNotNull { it.toIntOrNull() }
        val cParts = currentVer.trimStart('v', 'V').split('.').mapNotNull { it.toIntOrNull() }
        val maxLen = maxOf(rParts.size, cParts.size)
        for (i in 0 until maxLen) {
            val r = rParts.getOrElse(i) { 0 }
            val c = cParts.getOrElse(i) { 0 }
            if (r > c) return true
            if (r < c) return false
        }
        return false
    }

    private fun checkForUpdates(statusView: TextView?) {
        statusView?.text = "⏳ Checking GitHub Releases..."
        val request = Request.Builder()
            .url("https://api.github.com/repos/Ayoubvvch/pc-controller/releases/latest")
            .header("User-Agent", "PCRemote-Android")
            .build()

        client.newCall(request).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread {
                    statusView?.text = "❌ Check failed: ${e.message}"
                    Toast.makeText(this@MainActivity, "Could not check updates", Toast.LENGTH_SHORT).show()
                }
            }
            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                response.close()
                try {
                    val json = JSONObject(body)
                    val tagName = json.optString("tag_name", "")
                    val assets = json.optJSONArray("assets")
                    var apkUrl: String? = null
                    if (assets != null) {
                        for (i in 0 until assets.length()) {
                            val asset = assets.getJSONObject(i)
                            if (asset.optString("name", "").endsWith(".apk")) {
                                apkUrl = asset.optString("browser_download_url")
                                break
                            }
                        }
                    }
                    runOnUiThread {
                        val currentVersion = getAppVersionName()
                        if (tagName.isNotEmpty() && isNewerVersion(tagName, currentVersion)) {
                            statusView?.text = "🚀 Update available: $tagName"
                            AlertDialog.Builder(this@MainActivity)
                                .setTitle("🚀 New Version Available: $tagName")
                                .setMessage("A new release ($tagName) is ready! Current: v$currentVersion.\n\nDownload and install directly?")
                                .setPositiveButton("🚀 Download & Install") { _, _ ->
                                    if (apkUrl != null) {
                                        startInAppUpdateDownload(apkUrl, tagName)
                                    } else {
                                        startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/Ayoubvvch/pc-controller/releases/latest")))
                                    }
                                }
                                .setNegativeButton("Later", null)
                                .show()
                        } else {
                            statusView?.text = "✅ Up to date (v$currentVersion)"
                            Toast.makeText(this@MainActivity, "You have the latest version (v$currentVersion)!", Toast.LENGTH_SHORT).show()
                        }
                    }
                } catch (_: Exception) {
                    runOnUiThread { statusView?.text = "❌ Error checking updates" }
                }
            }
        })
    }

    private fun startInAppUpdateDownload(apkUrl: String, tagName: String) {
        val dialogView = LayoutInflater.from(this).inflate(R.layout.dialog_download_update, null)
        val tvTitle = dialogView.findViewById<TextView>(R.id.tvDownloadTitle)
        val tvStatus = dialogView.findViewById<TextView>(R.id.tvDownloadStatus)
        val tvBytes = dialogView.findViewById<TextView>(R.id.tvDownloadBytes)
        val tvPercent = dialogView.findViewById<TextView>(R.id.tvDownloadPercent)
        val pb = dialogView.findViewById<ProgressBar>(R.id.pbDownloadProgress)
        val btnCancel = dialogView.findViewById<TextView>(R.id.btnCancelDownload)

        tvTitle.text = "📥 Downloading Update ($tagName)"
        val downloadDialog = AlertDialog.Builder(this).setView(dialogView).setCancelable(false).create()
        downloadDialog.show()

        val downloadCall = transferClient.newCall(Request.Builder().url(apkUrl).header("User-Agent", "PCRemote-Android").build())
        btnCancel.setOnClickListener { downloadCall.cancel(); downloadDialog.dismiss() }

        downloadCall.enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                if (call.isCanceled()) return
                runOnUiThread { downloadDialog.dismiss(); Toast.makeText(this@MainActivity, "Download failed: ${e.message}", Toast.LENGTH_LONG).show() }
            }
            override fun onResponse(call: Call, response: Response) {
                if (!response.isSuccessful || response.body == null) {
                    response.close()
                    runOnUiThread { downloadDialog.dismiss(); Toast.makeText(this@MainActivity, "Server error ${response.code}", Toast.LENGTH_LONG).show() }
                    return
                }
                val body = response.body!!
                val totalLength = body.contentLength()
                val apkFile = File(getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) ?: cacheDir, "PCRemote-$tagName.apk")
                try {
                    body.byteStream().use { inp ->
                        FileOutputStream(apkFile).use { out ->
                            val buf = ByteArray(16384)
                            var bytesDownloaded = 0L
                            var lastUpdateMs = 0L
                            while (true) {
                                val read = inp.read(buf)
                                if (read == -1) break
                                out.write(buf, 0, read)
                                bytesDownloaded += read
                                val now = System.currentTimeMillis()
                                if (now - lastUpdateMs > 100 || bytesDownloaded == totalLength) {
                                    lastUpdateMs = now
                                    val pct = if (totalLength > 0) ((bytesDownloaded * 100) / totalLength).toInt() else 0
                                    val dStr = String.format(Locale.US, "%.1f MB", bytesDownloaded / (1024.0 * 1024.0))
                                    val tStr = if (totalLength > 0) String.format(Locale.US, "%.1f MB", totalLength / (1024.0 * 1024.0)) else "?"
                                    runOnUiThread {
                                        pb.isIndeterminate = totalLength <= 0
                                        if (totalLength > 0) { pb.progress = pct; tvPercent.text = "$pct%" }
                                        tvStatus.text = "Downloading PCRemote-$tagName.apk..."
                                        tvBytes.text = "$dStr / $tStr"
                                    }
                                }
                            }
                        }
                    }
                    response.close()
                    runOnUiThread { downloadDialog.dismiss(); installDownloadedApk(apkFile) }
                } catch (e: Exception) {
                    response.close()
                    if (!call.isCanceled()) runOnUiThread { downloadDialog.dismiss(); Toast.makeText(this@MainActivity, "Failed: ${e.message}", Toast.LENGTH_LONG).show() }
                }
            }
        })
    }

    private fun installDownloadedApk(apkFile: File) {
        if (!apkFile.exists()) return
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !packageManager.canRequestPackageInstalls()) {
            pendingApkToInstall = apkFile
            AlertDialog.Builder(this)
                .setTitle("Permission Required")
                .setMessage("Please enable 'Allow from this source' to install updates directly.")
                .setPositiveButton("Settings") { _, _ ->
                    installPermissionLauncher.launch(Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:$packageName")))
                }
                .setNegativeButton("Cancel", null)
                .show()
            return
        }
        launchPackageInstaller(apkFile)
    }

    private fun launchPackageInstaller(apkFile: File) {
        try {
            val apkUri = FileProvider.getUriForFile(this, "${applicationContext.packageName}.provider", apkFile)
            val intent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(apkUri, "application/vnd.android.package-archive")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            startActivity(intent)
        } catch (e: Exception) {
            Toast.makeText(this, "Installer error: ${e.message}", Toast.LENGTH_LONG).show()
        }
    }

    private fun setupClipboardTab() {
        val btnSendPhone = findViewById<View>(R.id.btnClipSendPhone)
        val btnGetPc = findViewById<View>(R.id.btnClipGetPc)
        val btnCompose = findViewById<View>(R.id.btnClipCompose)
        val etSearch = findViewById<EditText>(R.id.etClipTabSearch)
        val btnRefreshClip = findViewById<ImageButton>(R.id.btnClipTabRefresh)
        val btnClearClip = findViewById<ImageButton>(R.id.btnClipTabClear)
        val layoutImgBanner = findViewById<View>(R.id.layoutClipTabImageBanner)
        val tvCount = findViewById<TextView>(R.id.tvClipTabCount)
        val pbLoading = findViewById<ProgressBar>(R.id.pbClipTabLoading)
        val tvEmpty = findViewById<TextView>(R.id.tvClipTabEmpty)
        val rvHistory = findViewById<RecyclerView>(R.id.rvClipTabHistory)

        rvHistory.layoutManager = LinearLayoutManager(this)
        var allItems = listOf<PcClipboardHistoryItem>()
        lateinit var loadHistory: () -> Unit

        val clipAdapter = ClipboardHistoryAdapter(
            items = emptyList(),
            onCopyPhone = { item ->
                val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                cm?.setPrimaryClip(ClipData.newPlainText("PC Clipboard", item.text))
                showFeedback("📋 Copied to phone!")
            },
            onSetPc = { item ->
                sendClipboardToPc(item.text)
            },
            onPin = { item ->
                val body = JSONObject().put("id", item.id).put("text", item.text).toString()
                    .toRequestBody("application/json".toMediaType())
                client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/pin").post(body).build()).enqueue(object : Callback {
                    override fun onFailure(call: Call, e: IOException) {}
                    override fun onResponse(call: Call, response: Response) {
                        response.close()
                        runOnUiThread { loadHistory() }
                    }
                })
            },
            onDelete = { item ->
                val body = JSONObject().put("id", item.id).put("text", item.text).toString()
                    .toRequestBody("application/json".toMediaType())
                client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/delete").post(body).build()).enqueue(object : Callback {
                    override fun onFailure(call: Call, e: IOException) {}
                    override fun onResponse(call: Call, response: Response) {
                        response.close()
                        runOnUiThread { loadHistory() }
                    }
                })
            }
        )
        rvHistory.adapter = clipAdapter

        fun applyFilter(query: String) {
            val q = query.trim().lowercase()
            val filtered = if (q.isEmpty()) allItems else allItems.filter { it.text.lowercase().contains(q) }
            clipAdapter.updateList(filtered)
            tvCount.text = "${filtered.size} item${if (filtered.size == 1) "" else "s"}"
            tvEmpty.visibility = if (filtered.isEmpty()) View.VISIBLE else View.GONE
        }

        loadHistory = {
            pbLoading.visibility = View.VISIBLE
            tvEmpty.visibility = View.GONE
            client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/history").get().build()).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    runOnUiThread {
                        pbLoading.visibility = View.GONE
                        tvEmpty.visibility = View.VISIBLE
                        tvEmpty.text = "PC offline — connect to load Win+V history."
                    }
                }
                override fun onResponse(call: Call, response: Response) {
                    val body = response.body?.string() ?: ""
                    val ok = response.isSuccessful
                    val code = response.code
                    response.close()
                    val list = mutableListOf<PcClipboardHistoryItem>()
                    var hasImg = false
                    if (ok) {
                        try {
                            val json = JSONObject(body)
                            hasImg = json.optBoolean("has_image", false)
                            val arr = json.optJSONArray("history") ?: JSONArray()
                            for (i in 0 until arr.length()) {
                                val o = arr.getJSONObject(i)
                                list.add(
                                    PcClipboardHistoryItem(
                                        id = o.optString("id", ""),
                                        text = o.optString("text", ""),
                                        time = o.optString("time", ""),
                                        timestamp = o.optDouble("timestamp", 0.0),
                                        length = o.optInt("len", 0),
                                        pinned = o.optBoolean("pinned", false)
                                    )
                                )
                            }
                        } catch (_: Exception) {}
                    }
                    runOnUiThread {
                        pbLoading.visibility = View.GONE
                        layoutImgBanner.visibility = if (hasImg) View.VISIBLE else View.GONE
                        allItems = list
                        tvEmpty.text = if (ok) "No clipboard items yet." else "Could not load clipboard (HTTP $code)."
                        applyFilter(etSearch.text?.toString() ?: "")
                    }
                }
            })
        }

        clipTabReloadFn = { loadHistory() }

        btnSendPhone.setOnClickListener {
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
            val text = cm?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(this)?.toString() ?: ""
            if (text.isBlank()) {
                showFeedback("⚠️ Phone clipboard is empty", isError = true)
            } else {
                sendClipboardToPc(text)
            }
        }

        btnGetPc.setOnClickListener {
            client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard").get().build()).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    showFeedback("❌ Failed to get PC clipboard", isError = true)
                }
                override fun onResponse(call: Call, response: Response) {
                    val body = response.body?.string() ?: ""
                    val ok = response.isSuccessful
                    val code = response.code
                    response.close()
                    if (!ok) {
                        showFeedback("❌ PC clipboard error (HTTP $code)", isError = true)
                        return
                    }
                    try {
                        val txt = JSONObject(body).optString("text", "")
                        if (txt.isBlank()) {
                            showFeedback("ℹ️ PC clipboard is empty")
                        } else {
                            runOnUiThread {
                                val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                                cm?.setPrimaryClip(ClipData.newPlainText("PC Clipboard", txt))
                            }
                            showFeedback("📥 Copied PC clip to phone!")
                        }
                    } catch (_: Exception) {
                        showFeedback("❌ Invalid clipboard response", isError = true)
                    }
                }
            })
        }

        btnCompose.setOnClickListener { showPasteToPcDialog() }

        layoutImgBanner.setOnClickListener {
            showFullscreenImage("${getBaseUrl()}/api/clipboard/image?t=${System.currentTimeMillis()}")
        }

        etSearch.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) { applyFilter(s?.toString() ?: "") }
            override fun afterTextChanged(s: Editable?) {}
        })

        btnRefreshClip.setOnClickListener { loadHistory() }
        btnClearClip.setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Clear Clipboard History")
                .setMessage("Clear unpinned items or everything?")
                .setPositiveButton("Clear Unpinned") { _, _ ->
                    client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/clear").post("".toRequestBody("application/json".toMediaTypeOrNull())).build())
                        .enqueue(object : Callback {
                            override fun onFailure(call: Call, e: IOException) {}
                            override fun onResponse(call: Call, response: Response) { response.close(); runOnUiThread { loadHistory() } }
                        })
                }
                .setNeutralButton("Clear ALL") { _, _ ->
                    client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/clear?all=1").post("".toRequestBody("application/json".toMediaTypeOrNull())).build())
                        .enqueue(object : Callback {
                            override fun onFailure(call: Call, e: IOException) {}
                            override fun onResponse(call: Call, response: Response) { response.close(); runOnUiThread { loadHistory() } }
                        })
                }
                .setNegativeButton("Cancel", null)
                .show()
        }
    }

    // ==========================================
    // Clipboard Paste & Enhanced Win+V History
    // ==========================================
    private fun showPasteToPcDialog() {
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_paste_clipboard, null)
        val etText = view.findViewById<EditText>(R.id.etClipboardText)
        val btnPasteFromPhone = view.findViewById<TextView>(R.id.btnPasteFromPhone)
        val btnClear = view.findViewById<TextView>(R.id.btnClearText)
        val tvCharCount = view.findViewById<TextView>(R.id.tvCharCount)

        fun updateCount() {
            val len = etText?.text?.length ?: 0
            tvCharCount?.text = "$len char${if (len == 1) "" else "s"}"
        }
        etText?.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) { updateCount() }
            override fun afterTextChanged(s: Editable?) {}
        })

        val clipboardManager = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
        val initialClip = clipboardManager?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(this)?.toString()
        if (!initialClip.isNullOrBlank()) {
            etText?.setText(initialClip)
            etText?.setSelection(initialClip.length)
            updateCount()
        }

        btnPasteFromPhone?.setOnClickListener {
            val txt = clipboardManager?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(this)?.toString()
            if (!txt.isNullOrBlank()) {
                etText?.setText(txt); etText?.setSelection(txt.length); updateCount()
            } else {
                Toast.makeText(this, "Phone clipboard is empty", Toast.LENGTH_SHORT).show()
            }
        }
        btnClear?.setOnClickListener { etText?.setText(""); updateCount() }

        AlertDialog.Builder(this)
            .setView(view)
            .setPositiveButton("🚀 Send to PC") { _, _ ->
                val textToSend = etText?.text?.toString() ?: ""
                if (textToSend.isNotBlank()) sendClipboardToPc(textToSend)
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun sendClipboardToPc(text: String, isRetry: Boolean = false) {
        val baseUrl = getBaseUrl()
        val req = Request.Builder()
            .url("$baseUrl/api/clipboard")
            .post(JSONObject().put("text", text).toString().toRequestBody("application/json; charset=utf-8".toMediaType()))
            .build()

        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                runOnUiThread {
                    if (!isRetry) {
                        tryFallbackOrDiscover(
                            onSuccess = { sendClipboardToPc(text, isRetry = true) },
                            onFailed = {
                                showFeedback("❌ Failed to send clipboard", isError = true)
                                markDisconnected(baseUrl)
                            }
                        )
                    } else {
                        showFeedback("❌ Failed to send clipboard", isError = true)
                        markDisconnected(baseUrl)
                    }
                }
            }
            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                val ok = response.isSuccessful
                val code = response.code
                response.close()
                var msg = "📋 Copied to PC clipboard!"
                try { msg = JSONObject(body).optString("message", msg) } catch (_: Exception) {}
                runOnUiThread {
                    if (code == 401) {
                        prefs.edit().remove("auth_token").apply()
                        startDevicePairingFlow()
                        return@runOnUiThread
                    }
                    if (ok) {
                        if (!isPcConnected) markConnected(baseUrl)
                        showFeedback(msg)
                        if (currentTab == TAB_CLIPBOARD) clipTabReloadFn?.invoke()
                    } else {
                        showFeedback("❌ $msg", isError = true)
                    }
                }
            }
        })
    }

    private fun showClipboardHistoryDialog() {
        val dialog = Dialog(this, android.R.style.Theme_Black_NoTitleBar_Fullscreen)
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setContentView(R.layout.dialog_clipboard_history)

        val btnRefreshHistory = dialog.findViewById<ImageButton>(R.id.btnRefreshHistory)
        val btnClearHistory = dialog.findViewById<ImageButton>(R.id.btnClearHistory)
        val btnCloseHistory = dialog.findViewById<ImageButton>(R.id.btnCloseHistory)
        val btnCloseHistoryBottom = dialog.findViewById<TextView>(R.id.btnCloseHistoryBottom)
        val btnQuickPasteToPc = dialog.findViewById<TextView>(R.id.btnQuickPasteToPc)
        val etSearchHistory = dialog.findViewById<EditText>(R.id.etSearchHistory)
        val tvHistoryCount = dialog.findViewById<TextView>(R.id.tvHistoryCount)
        val pbHistoryLoading = dialog.findViewById<ProgressBar>(R.id.pbHistoryLoading)
        val tvEmptyHistory = dialog.findViewById<TextView>(R.id.tvEmptyHistory)
        val rvClipboardHistory = dialog.findViewById<RecyclerView>(R.id.rvClipboardHistory)
        val layoutClipboardImageBanner = dialog.findViewById<View>(R.id.layoutClipboardImageBanner)

        rvClipboardHistory.layoutManager = LinearLayoutManager(this)
        var allItems = listOf<PcClipboardHistoryItem>()
        lateinit var loadHistory: () -> Unit

        val clipAdapter = ClipboardHistoryAdapter(
            items = emptyList(),
            onCopyPhone = { item ->
                val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                cm?.setPrimaryClip(ClipData.newPlainText("PC Clipboard", item.text))
                Toast.makeText(this, "📋 Copied to phone!", Toast.LENGTH_SHORT).show()
            },
            onSetPc = { item ->
                sendClipboardToPc(item.text)
                Toast.makeText(this, "💻 Activated on PC!", Toast.LENGTH_SHORT).show()
            },
            onPin = { item ->
                val body = JSONObject().put("id", item.id).put("text", item.text).toString()
                    .toRequestBody("application/json".toMediaType())
                client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/pin").post(body).build()).enqueue(object : Callback {
                    override fun onFailure(call: Call, e: IOException) {}
                    override fun onResponse(call: Call, response: Response) {
                        response.close()
                        runOnUiThread { loadHistory() }
                    }
                })
            },
            onDelete = { item ->
                val body = JSONObject().put("id", item.id).put("text", item.text).toString()
                    .toRequestBody("application/json".toMediaType())
                client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/delete").post(body).build()).enqueue(object : Callback {
                    override fun onFailure(call: Call, e: IOException) {}
                    override fun onResponse(call: Call, response: Response) {
                        response.close()
                        runOnUiThread { loadHistory() }
                    }
                })
            }
        )
        rvClipboardHistory.adapter = clipAdapter

        fun applyFilter(query: String) {
            val q = query.trim().lowercase()
            val filtered = if (q.isEmpty()) allItems else allItems.filter { it.text.lowercase().contains(q) }
            clipAdapter.updateList(filtered)
            tvHistoryCount.text = "${filtered.size} item${if (filtered.size == 1) "" else "s"}"
            tvEmptyHistory.visibility = if (filtered.isEmpty()) View.VISIBLE else View.GONE
        }

        loadHistory = {
            pbHistoryLoading.visibility = View.VISIBLE
            tvEmptyHistory.visibility = View.GONE
            client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/history").get().build()).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    runOnUiThread {
                        pbHistoryLoading.visibility = View.GONE
                        tvEmptyHistory.visibility = View.VISIBLE
                        tvEmptyHistory.text = "❌ Failed to connect to PC."
                    }
                }
                override fun onResponse(call: Call, response: Response) {
                    val body = response.body?.string() ?: ""
                    response.close()
                    val list = mutableListOf<PcClipboardHistoryItem>()
                    var hasImg = false
                    try {
                        val json = JSONObject(body)
                        hasImg = json.optBoolean("has_image", false)
                        val arr = json.optJSONArray("history") ?: JSONArray()
                        for (i in 0 until arr.length()) {
                            val o = arr.getJSONObject(i)
                            list.add(
                                PcClipboardHistoryItem(
                                    id = o.optString("id", ""),
                                    text = o.optString("text", ""),
                                    time = o.optString("time", ""),
                                    timestamp = o.optDouble("timestamp", 0.0),
                                    length = o.optInt("len", 0),
                                    pinned = o.optBoolean("pinned", false)
                                )
                            )
                        }
                    } catch (_: Exception) {}
                    runOnUiThread {
                        pbHistoryLoading.visibility = View.GONE
                        layoutClipboardImageBanner.visibility = if (hasImg) View.VISIBLE else View.GONE
                        allItems = list
                        applyFilter(etSearchHistory.text?.toString() ?: "")
                    }
                }
            })
        }

        layoutClipboardImageBanner.setOnClickListener {
            showFullscreenImage("${getBaseUrl()}/api/clipboard/image?t=${System.currentTimeMillis()}")
        }

        etSearchHistory.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) { applyFilter(s?.toString() ?: "") }
            override fun afterTextChanged(s: Editable?) {}
        })

        btnRefreshHistory.setOnClickListener { loadHistory() }
        btnClearHistory.setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Clear Clipboard History")
                .setMessage("Clear unpinned items or everything?")
                .setPositiveButton("Clear Unpinned") { _, _ ->
                    client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/clear").post("".toRequestBody("application/json".toMediaTypeOrNull())).build())
                        .enqueue(object : Callback {
                            override fun onFailure(call: Call, e: IOException) {}
                            override fun onResponse(call: Call, response: Response) { response.close(); runOnUiThread { loadHistory() } }
                        })
                }
                .setNeutralButton("Clear ALL") { _, _ ->
                    client.newCall(Request.Builder().url("${getBaseUrl()}/api/clipboard/clear?all=1").post("".toRequestBody("application/json".toMediaTypeOrNull())).build())
                        .enqueue(object : Callback {
                            override fun onFailure(call: Call, e: IOException) {}
                            override fun onResponse(call: Call, response: Response) { response.close(); runOnUiThread { loadHistory() } }
                        })
                }
                .setNegativeButton("Cancel", null)
                .show()
        }
        btnQuickPasteToPc.setOnClickListener { showPasteToPcDialog() }
        btnCloseHistory.setOnClickListener { dialog.dismiss() }
        btnCloseHistoryBottom.setOnClickListener { dialog.dismiss() }

        dialog.show()
        loadHistory()
    }
}

data class PcClipboardHistoryItem(
    val id: String,
    val text: String,
    val time: String,
    val timestamp: Double,
    val length: Int,
    val pinned: Boolean = false
)

class ClipboardHistoryAdapter(
    private var items: List<PcClipboardHistoryItem>,
    private val onCopyPhone: (PcClipboardHistoryItem) -> Unit,
    private val onSetPc: (PcClipboardHistoryItem) -> Unit,
    private val onPin: (PcClipboardHistoryItem) -> Unit,
    private val onDelete: (PcClipboardHistoryItem) -> Unit
) : RecyclerView.Adapter<ClipboardHistoryAdapter.ViewHolder>() {

    class ViewHolder(view: View) : RecyclerView.ViewHolder(view) {
        val tvTime: TextView = view.findViewById(R.id.tvItemTime)
        val tvLength: TextView = view.findViewById(R.id.tvItemLength)
        val tvContent: TextView = view.findViewById(R.id.tvItemContent)
        val btnPin: TextView = view.findViewById(R.id.btnItemPin)
        val btnDelete: TextView = view.findViewById(R.id.btnItemDelete)
        val btnCopyPhone: TextView = view.findViewById(R.id.btnItemCopyPhone)
        val btnSetPc: TextView = view.findViewById(R.id.btnItemSetPc)
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): ViewHolder {
        return ViewHolder(LayoutInflater.from(parent.context).inflate(R.layout.item_clipboard_history, parent, false))
    }

    override fun onBindViewHolder(holder: ViewHolder, position: Int) {
        val item = items[position]
        val pinPrefix = if (item.pinned) "📌 " else "🕒 "
        holder.tvTime.text = pinPrefix + item.time.ifBlank { "Now" }
        holder.btnPin.text = if (item.pinned) "📌" else "📍"
        val chars = if (item.length > 0) item.length else item.text.length
        holder.tvLength.text = "• ${chars}c"
        holder.tvContent.text = item.text

        holder.btnPin.setOnClickListener { onPin(item) }
        holder.btnDelete.setOnClickListener { onDelete(item) }
        holder.btnCopyPhone.setOnClickListener { onCopyPhone(item) }
        holder.btnSetPc.setOnClickListener { onSetPc(item) }
        holder.itemView.setOnClickListener { onCopyPhone(item) }
    }

    override fun getItemCount() = items.size

    fun updateList(newItems: List<PcClipboardHistoryItem>) {
        items = newItems
        notifyDataSetChanged()
    }
}
