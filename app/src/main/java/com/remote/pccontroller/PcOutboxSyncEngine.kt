package com.remote.pccontroller

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.provider.MediaStore
import androidx.core.app.NotificationCompat
import okhttp3.Call
import okhttp3.Interceptor
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.OutputStream
import java.lang.ref.WeakReference
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.URLEncoder
import java.text.SimpleDateFormat
import java.util.Collections
import java.util.Date
import java.util.Locale
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

object PcOutboxSyncEngine {

    const val PREFS_NAME = "pc_remote_prefs"
    const val KEY_CONNECTION_MODE = "connection_mode"
    const val MODE_AUTO = "auto"
    const val MODE_WIFI = "wifi"
    const val MODE_BLUETOOTH = "bluetooth"
    const val TRANSPORT_WIFI = "wifi"
    const val TRANSPORT_BLUETOOTH = "bluetooth"
    const val CHANNEL_PROGRESS_ID = "pc_remote_transfers_progress"
    const val CHANNEL_DONE_ID = "pc_remote_transfers_done"
    private const val CHAT_HISTORY_KEY = "chat_history_v3"

    @Volatile
    private var activeTransport: String = TRANSPORT_WIFI
    @Volatile
    private var cachedMode: String = ""

    interface UiHooks {
        fun onTransferCardAdded(card: ChatMessage)
        fun onTransferCardUpdated(
            cardId: String,
            detail: String? = null,
            progress: Int? = null,
            badge: String? = null,
            canCancel: Boolean? = null,
            state: String? = null
        )
        fun onShowToast(message: String)
    }

    private val mainHandler = Handler(Looper.getMainLooper())
    private val historyLock = Any()
    private val historyDirty = AtomicBoolean(false)

    @Volatile
    private var uiHooksRef: WeakReference<UiHooks>? = null

    private val outboxFetching = AtomicBoolean(false)
    private val handledOutboxIds = Collections.synchronizedSet(mutableSetOf<String>())
    private val retryCounts = ConcurrentHashMap<String, Int>()
    private val activeCalls = Collections.synchronizedMap(mutableMapOf<String, Call>())
    private val cancelledIds = Collections.synchronizedSet(mutableSetOf<String>())

    private val outboxExecutor = Executors.newSingleThreadExecutor()
    private val manualExecutor = Executors.newCachedThreadPool()
    private val notifIdCounter = AtomicInteger(2100)

    fun setUiHooks(hooks: UiHooks?) {
        uiHooksRef = if (hooks != null) WeakReference(hooks) else null
    }

    private fun getUiHooks(): UiHooks? = uiHooksRef?.get()

    fun consumeHistoryDirty(): Boolean = historyDirty.getAndSet(false)

    fun prefs(context: Context): SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    fun getConnectionMode(context: Context): String {
        val raw = prefs(context).getString(KEY_CONNECTION_MODE, MODE_AUTO) ?: MODE_AUTO
        val clean = when (raw) {
            MODE_WIFI, MODE_BLUETOOTH, MODE_AUTO -> raw
            else -> MODE_AUTO
        }
        cachedMode = clean
        return clean
    }

    fun setConnectionMode(context: Context, mode: String) {
        val clean = when (mode) {
            MODE_WIFI, MODE_BLUETOOTH, MODE_AUTO -> mode
            else -> MODE_AUTO
        }
        cachedMode = clean
        prefs(context).edit().putString(KEY_CONNECTION_MODE, clean).commit()
        when (clean) {
            MODE_WIFI -> {
                activeTransport = TRANSPORT_WIFI
                BluetoothTunnelManager.disconnect()
            }
            MODE_BLUETOOTH -> {
                activeTransport = TRANSPORT_BLUETOOTH
            }
        }
    }

    fun getActiveTransport(): String = activeTransport

    fun setActiveTransport(transport: String) {
        val mode = cachedMode
        if (mode == MODE_BLUETOOTH && transport != TRANSPORT_BLUETOOTH) return
        if (mode == MODE_WIFI && transport != TRANSPORT_WIFI) return
        if (transport == TRANSPORT_WIFI || transport == TRANSPORT_BLUETOOTH) {
            activeTransport = transport
        }
    }

    fun getWifiBaseUrl(context: Context): String {
        val p = prefs(context)
        val ip = p.getString("pc_ip", "192.168.11.110") ?: "192.168.11.110"
        val port = p.getString("pc_port", "5050") ?: "5050"
        return "http://$ip:$port"
    }

    fun getBaseUrl(context: Context): String {
        val mode = getConnectionMode(context)
        if (mode == MODE_BLUETOOTH) {
            return BluetoothTunnelManager.getProxyBaseUrl(context)
        }
        if (mode == MODE_AUTO && activeTransport == TRANSPORT_BLUETOOTH && BluetoothTunnelManager.isConfigured(context)) {
            return BluetoothTunnelManager.getProxyBaseUrl(context)
        }
        return getWifiBaseUrl(context)
    }

    fun getTransportDisplayBadge(context: Context): String {
        val mode = getConnectionMode(context)
        return if (mode == MODE_BLUETOOTH || (activeTransport == TRANSPORT_BLUETOOTH && mode != MODE_WIFI)) {
            val btName = BluetoothTunnelManager.getSavedName(context).ifEmpty { BluetoothTunnelManager.getSavedMac(context) }
            if (btName.isNotEmpty()) "Bluetooth ($btName)" else "Bluetooth"
        } else {
            val p = prefs(context)
            val ip = p.getString("pc_ip", "192.168.11.110") ?: "192.168.11.110"
            val port = p.getString("pc_port", "5050") ?: "5050"
            "Wi-Fi ($ip:$port)"
        }
    }

    fun getAuthToken(context: Context): String? = prefs(context).getString("auth_token", null)

    fun buildAuthedClient(context: Context, connectSec: Long, readSec: Long, writeSec: Long): OkHttpClient {
        val appCtx = context.applicationContext
        val authInterceptor = Interceptor { chain ->
            val token = getAuthToken(appCtx)
            val req = if (!token.isNullOrEmpty()) {
                chain.request().newBuilder().header("X-Auth-Token", token).build()
            } else {
                chain.request()
            }
            chain.proceed(req)
        }
        return OkHttpClient.Builder()
            .connectTimeout(connectSec, TimeUnit.SECONDS)
            .readTimeout(readSec, TimeUnit.SECONDS)
            .writeTimeout(writeSec, TimeUnit.SECONDS)
            .addInterceptor(authInterceptor)
            .build()
    }

    @Volatile
    private var sharedTransferClient: OkHttpClient? = null
    @Volatile
    private var sharedControlClient: OkHttpClient? = null
    @Volatile
    private var sharedUploadClient: OkHttpClient? = null

    private fun getTransferClient(context: Context): OkHttpClient {
        sharedTransferClient?.let { return it }
        return synchronized(this) {
            // Realistic 90s timeouts prevent dead TCP sockets from pinning WakeLocks indefinitely
            sharedTransferClient ?: buildAuthedClient(context, 10, 90, 90).also { sharedTransferClient = it }
        }
    }

    fun getSharedTransferClient(context: Context): OkHttpClient = getTransferClient(context)

    fun getSharedControlClient(context: Context): OkHttpClient = getControlClient(context)

    fun getSharedUploadClient(context: Context): OkHttpClient {
        sharedUploadClient?.let { return it }
        return synchronized(this) {
            sharedUploadClient ?: buildAuthedClient(context, 10, 60, 90).also { sharedUploadClient = it }
        }
    }

    private fun getControlClient(context: Context): OkHttpClient {
        sharedControlClient?.let { return it }
        return synchronized(this) {
            sharedControlClient ?: buildAuthedClient(context, 5, 15, 15).also { sharedControlClient = it }
        }
    }

    fun registerCall(id: String, call: Call) {
        activeCalls[id] = call
    }

    fun unregisterCall(id: String) {
        activeCalls.remove(id)
    }

    fun isCancelled(id: String): Boolean = cancelledIds.contains(id)

    fun consumeCancelled(id: String): Boolean = cancelledIds.remove(id)

    fun cancelTransfer(id: String) {
        cancelledIds.add(id)
        activeCalls[id]?.cancel()
    }

    fun formatFileSize(bytes: Long): String {
        if (bytes < 1024L) return "$bytes B"
        val kb = bytes / 1024.0
        if (kb < 1024.0) return String.format(Locale.US, "%.1f KB", kb)
        val mb = kb / 1024.0
        if (mb < 1024.0) return String.format(Locale.US, "%.1f MB", mb)
        return String.format(Locale.US, "%.2f GB", mb / 1024.0)
    }

    fun isLocalNetworkAvailable(context: Context): Boolean {
        return try {
            val cm = context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
                ?: return true
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                val net = cm.activeNetwork ?: return false
                val caps = cm.getNetworkCapabilities(net) ?: return false
                caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
            } else {
                @Suppress("DEPRECATION")
                val info = cm.activeNetworkInfo
                info != null && info.isConnected
            }
        } catch (_: Exception) {
            true
        }
    }

    fun discoverPcIpUdp(context: Context): String? {
        val p = prefs(context)
        var foundIp: String? = null
        try {
            DatagramSocket().use { udpSocket ->
                udpSocket.broadcast = true
                udpSocket.soTimeout = 1200
                val sendData = "PC_REMOTE_DISCOVER".toByteArray()
                udpSocket.send(DatagramPacket(sendData, sendData.size, InetAddress.getByName("255.255.255.255"), 5051))
                val interfaces = NetworkInterface.getNetworkInterfaces()
                while (interfaces != null && interfaces.hasMoreElements()) {
                    val ni = interfaces.nextElement()
                    if (ni.isLoopback || !ni.isUp) continue
                    for (ia in ni.interfaceAddresses) {
                        val bcast = ia.broadcast ?: continue
                        try {
                            udpSocket.send(DatagramPacket(sendData, sendData.size, bcast, 5051))
                        } catch (_: Exception) {}
                    }
                }
                val buf = ByteArray(1024)
                val recvPacket = DatagramPacket(buf, buf.size)
                udpSocket.receive(recvPacket)
                val respStr = String(recvPacket.data, 0, recvPacket.length)
                if (respStr.contains("pc-remote-controller") || respStr.contains("ready") || respStr.contains("status")) {
                    foundIp = recvPacket.address.hostAddress
                }
            }
        } catch (_: Exception) {}

        if (!foundIp.isNullOrBlank()) {
            p.edit().putString("pc_ip", foundIp).apply()
        }
        return foundIp
    }

    fun fetchOutboxOnceAsync(context: Context) {
        val appCtx = context.applicationContext
        if (getAuthToken(appCtx).isNullOrEmpty()) return
        if (!outboxFetching.compareAndSet(false, true)) return
        val req = Request.Builder().url("${getBaseUrl(appCtx)}/api/outbox").get().build()
        getControlClient(appCtx).newCall(req).enqueue(object : okhttp3.Callback {
            override fun onFailure(call: Call, e: IOException) {
                outboxFetching.set(false)
            }

            override fun onResponse(call: Call, response: okhttp3.Response) {
                val body = response.body?.string() ?: ""
                response.close()
                outboxFetching.set(false)
                try {
                    val json = JSONObject(body)
                    val items = json.optJSONArray("items") ?: return
                    processOutboxJsonArray(appCtx, items)
                } catch (_: Exception) {}
            }
        })
    }

    fun processOutboxJsonArray(context: Context, items: JSONArray) {
        val appCtx = context.applicationContext
        for (i in 0 until items.length()) {
            val obj = items.optJSONObject(i) ?: continue
            val outboxId = obj.optString("id", "")
            if (outboxId.isEmpty() || !handledOutboxIds.add(outboxId)) continue
            val name = obj.optString("name", "PC_Share")
            val path = obj.optString("path", "")
            val isFolder = obj.optBoolean("is_folder", false)
            val sizeStr = obj.optString("size_str", "")
            val sizeBytes = obj.optLong("size_bytes", 0L)
            if (path.isEmpty()) continue

            val pcItem = PcFileItem(
                name = name,
                path = path,
                isDirectory = isFolder,
                sizeStr = sizeStr,
                sizeBytes = sizeBytes,
                ext = name.substringAfterLast('.', "")
            )

            notifyToast("📥 Receiving from PC: $name")
            outboxExecutor.execute {
                val ok = if (isFolder) {
                    downloadFolderSync(appCtx, pcItem, "/sdcard/Download/", outboxId, showSystemNotification = true)
                } else {
                    downloadFileSync(appCtx, pcItem, outboxId, showSystemNotification = true)
                }

                if (ok) {
                    retryCounts.remove(outboxId)
                    ackOutboxItem(appCtx, outboxId, "delivered")
                } else if (consumeCancelled("cancelled_outbox_$outboxId")) {
                    retryCounts.remove(outboxId)
                    ackOutboxItem(appCtx, outboxId, "cancelled")
                } else {
                    val tries = (retryCounts[outboxId] ?: 0) + 1
                    retryCounts[outboxId] = tries
                    if (tries < 3) {
                        handledOutboxIds.remove(outboxId)
                    } else {
                        ackOutboxItem(appCtx, outboxId, "cancelled")
                    }
                }
            }
        }
    }

    fun enqueueManualFileDownload(context: Context, item: PcFileItem) {
        val appCtx = context.applicationContext
        manualExecutor.execute {
            downloadFileSync(appCtx, item, outboxId = null, showSystemNotification = false)
        }
    }

    fun enqueueManualFolderDownload(context: Context, item: PcFileItem, destHint: String) {
        val appCtx = context.applicationContext
        manualExecutor.execute {
            downloadFolderSync(appCtx, item, destHint, outboxId = null, showSystemNotification = false)
        }
    }

    private fun downloadFileSync(
        context: Context,
        item: PcFileItem,
        outboxId: String?,
        showSystemNotification: Boolean
    ): Boolean {
        val baseUrl = getBaseUrl(context)
        val encoded = URLEncoder.encode(item.path, "UTF-8")
        val url = "$baseUrl/api/download?path=$encoded"
        val ext = item.name.substringAfterLast('.', "").lowercase(Locale.US)
        val isImage = ext in listOf("jpg", "jpeg", "png", "gif", "webp", "bmp", "heic", "heif")
        val isVideo = ext in listOf("mp4", "mkv", "mov", "avi", "webm", "flv", "wmv", "3gp", "m4v", "ts")
        val relDir = when {
            isImage -> Environment.DIRECTORY_PICTURES
            isVideo -> Environment.DIRECTORY_MOVIES
            else -> Environment.DIRECTORY_DOWNLOADS
        }

        val cardId = UUID.randomUUID().toString()
        val timeText = SimpleDateFormat("hh:mm a", Locale.getDefault()).format(Date())
        val hooks = getUiHooks()
        if (hooks != null) {
            val card = ChatMessage(
                message = "",
                isUser = false,
                time = timeText,
                id = cardId,
                isTransferCard = true,
                transferJobId = cardId,
                transferTitle = "⬇️ Receiving ${item.name}",
                transferDetail = if (activeTransport == TRANSPORT_BLUETOOTH) "Connecting via Bluetooth..." else "Connecting via Wi-Fi...",
                transferProgress = 0,
                transferBadge = "0%",
                transferCanCancel = true,
                transferState = "running"
            )
            mainHandler.post { getUiHooks()?.onTransferCardAdded(card) }
        }

        val notifId = notifIdCounter.incrementAndGet()
        if (showSystemNotification) {
            showProgressNotification(context, notifId, "Receiving ${item.name}", "Connecting to PC...", 0, indeterminate = true)
        }

        val wakeLock = acquireWakeLock(context)
        val wifiLock = acquireWifiLock(context)
        val call = getTransferClient(context).newCall(Request.Builder().url(url).build())
        registerCall(cardId, call)

        try {
            val response = call.execute()
            response.use { resp ->
                if (!resp.isSuccessful || resp.body == null) {
                    val errMsg = "HTTP error ${resp.code}"
                    notifyCardUpdate(cardId, errMsg, 0, "Failed", false, "failed")
                    if (showSystemNotification) {
                        clearProgressAndShowDone(context, notifId, "Transfer Failed: ${item.name}", errMsg, isError = true)
                    }
                    return false
                }

                val totalBytes = resp.body!!.contentLength()
                val startMs = System.currentTimeMillis()
                var lastUiMs = 0L

                val savedLocation = saveStreamToDevice(context, item.name, relDir, null) { outStream ->
                    resp.body!!.byteStream().use { input ->
                        val buf = ByteArray(131072)
                        var bytesDone = 0L
                        var n: Int
                        while (input.read(buf).also { n = it } != -1) {
                            if (isCancelled(cardId)) throw IOException("Cancelled")
                            outStream.write(buf, 0, n)
                            bytesDone += n
                            val now = System.currentTimeMillis()
                            if (now - lastUiMs >= 200 || (totalBytes > 0 && bytesDone == totalBytes)) {
                                lastUiMs = now
                                val pct = if (totalBytes > 0) ((bytesDone * 100) / totalBytes).toInt().coerceIn(0, 100) else -1
                                val spd = formatFileSize((bytesDone / ((now - startMs) / 1000.0).coerceAtLeast(0.05)).toLong()) + "/s"
                                val totalStr = if (totalBytes > 0) formatFileSize(totalBytes) else item.sizeStr
                                val detail = "${formatFileSize(bytesDone)} / $totalStr • $spd"
                                notifyCardUpdate(cardId, detail, pct, if (pct >= 0) "$pct%" else "...", true, null)
                                if (showSystemNotification) {
                                    showProgressNotification(context, notifId, "Receiving ${item.name}", detail, pct.coerceAtLeast(0), pct < 0)
                                }
                            }
                        }
                    }
                }

                val doneDetail = "✅ Saved to $savedLocation"
                notifyCardUpdate(cardId, doneDetail, 100, "Saved ✅", false, "completed")
                notifyToast("✅ Saved ${item.name}")
                if (outboxId != null && getUiHooks() == null) {
                    appendHistoryEntry(context, "📥 Received from PC:\n📄 ${item.name}\n📁 $savedLocation", timeText, true)
                }
                if (showSystemNotification) {
                    clearProgressAndShowDone(context, notifId, "Received: ${item.name}", "Saved to $savedLocation", isError = false)
                }
                return true
            }
        } catch (e: Exception) {
            val wasCancelled = call.isCanceled() || consumeCancelled(cardId)
            if (wasCancelled && outboxId != null) {
                cancelledIds.add("cancelled_outbox_$outboxId")
            }
            val msg = if (wasCancelled) "Cancelled" else "Failed: ${e.message}"
            notifyCardUpdate(cardId, msg, 0, if (wasCancelled) "Cancelled" else "Failed", false, if (wasCancelled) "cancelled" else "failed")
            if (showSystemNotification) {
                clearProgressAndShowDone(context, notifId, if (wasCancelled) "Cancelled: ${item.name}" else "Failed: ${item.name}", msg, isError = true)
            }
            return false
        } finally {
            unregisterCall(cardId)
            releaseLocks(wakeLock, wifiLock)
        }
    }

    private fun downloadFolderSync(
        context: Context,
        item: PcFileItem,
        destHint: String,
        outboxId: String?,
        showSystemNotification: Boolean
    ): Boolean {
        val baseUrl = getBaseUrl(context)
        val encoded = URLEncoder.encode(item.path, "UTF-8")
        val cardId = UUID.randomUUID().toString()
        val timeText = SimpleDateFormat("hh:mm a", Locale.getDefault()).format(Date())

        if (getUiHooks() != null) {
            val card = ChatMessage(
                message = "",
                isUser = false,
                time = timeText,
                id = cardId,
                isTransferCard = true,
                transferJobId = cardId,
                transferTitle = "📁 Syncing Folder: ${item.name}",
                transferDetail = "Scanning folder manifest...",
                transferProgress = -1,
                transferBadge = "0%",
                transferCanCancel = true,
                transferState = "running"
            )
            mainHandler.post { getUiHooks()?.onTransferCardAdded(card) }
        }

        val rootBaseDir = when {
            destHint.contains("Pictures", ignoreCase = true) -> Environment.DIRECTORY_PICTURES
            destHint.contains("Documents", ignoreCase = true) -> Environment.DIRECTORY_DOCUMENTS
            destHint.contains("Movies", ignoreCase = true) -> Environment.DIRECTORY_MOVIES
            destHint.contains("Music", ignoreCase = true) -> Environment.DIRECTORY_MUSIC
            else -> Environment.DIRECTORY_DOWNLOADS
        }

        val notifId = notifIdCounter.incrementAndGet()
        if (showSystemNotification) {
            showProgressNotification(context, notifId, "Receiving Folder: ${item.name}", "Scanning files...", 0, indeterminate = true)
        }

        val wakeLock = acquireWakeLock(context)
        val wifiLock = acquireWifiLock(context)

        try {
            val manifestCall = getControlClient(context).newCall(Request.Builder().url("$baseUrl/api/files/manifest?path=$encoded").build())
            registerCall(cardId, manifestCall)
            val body = manifestCall.execute().use { resp ->
                if (!resp.isSuccessful || resp.body == null) {
                    throw IOException("Manifest HTTP ${resp.code}")
                }
                resp.body!!.string()
            }

            val json = JSONObject(body)
            if (json.optString("status") != "success") {
                val err = json.optString("message", "Manifest error")
                notifyCardUpdate(cardId, err, 0, "Failed", false, "failed")
                if (showSystemNotification) clearProgressAndShowDone(context, notifId, "Folder Failed: ${item.name}", err, isError = true)
                return false
            }

            val folderName = json.optString("folder_name", item.name)
            val filesArr = json.optJSONArray("files") ?: JSONArray()
            val totalBytes = json.optLong("total_bytes", 0L).coerceAtLeast(1L)
            val totalFiles = filesArr.length()

            if (totalFiles == 0) {
                notifyCardUpdate(cardId, "Folder is empty", 100, "Done", false, "completed")
                if (showSystemNotification) clearProgressAndShowDone(context, notifId, "Received: $folderName", "Empty folder", isError = false)
                return true
            }

            notifyPcHttpFolderProgress(context, cardId, "start", "Sending Folder: $folderName", "0 / $totalFiles files", 0)

            var doneBytes = 0L
            var lastPcNotifyMs = 0L
            var lastNotifMs = 0L
            val t0 = System.currentTimeMillis()

            for (i in 0 until totalFiles) {
                if (isCancelled(cardId)) throw IOException("Cancelled")
                val fObj = filesArr.getJSONObject(i)
                val relPath = fObj.getString("rel_path")
                val pcPath = fObj.getString("path")
                val fileName = relPath.substringAfterLast('/')
                val subRelDir = relPath.substringBeforeLast('/', "")
                val targetSubDir = if (subRelDir.isEmpty()) folderName else "$folderName/$subRelDir"

                val dlUrl = "$baseUrl/api/download?path=${URLEncoder.encode(pcPath, "UTF-8")}&toast=0"
                val dlCall = getTransferClient(context).newCall(Request.Builder().url(dlUrl).build())
                registerCall(cardId, dlCall)

                dlCall.execute().use { dlResp ->
                    if (dlResp.isSuccessful && dlResp.body != null) {
                        saveStreamToDevice(context, fileName, rootBaseDir, targetSubDir) { out ->
                            dlResp.body!!.byteStream().use { inp ->
                                val buf = ByteArray(131072)
                                var n: Int
                                while (inp.read(buf).also { n = it } != -1) {
                                    if (isCancelled(cardId)) throw IOException("Cancelled")
                                    out.write(buf, 0, n)
                                    doneBytes += n
                                }
                            }
                        }
                    }
                }

                val pct = ((doneBytes * 100) / totalBytes).toInt().coerceIn(0, 100)
                val now = System.currentTimeMillis()
                val spd = formatFileSize((doneBytes / ((now - t0) / 1000.0).coerceAtLeast(0.05)).toLong()) + "/s"
                val statusText = "(${i + 1}/$totalFiles) $fileName • $spd"
                notifyCardUpdate(cardId, statusText, pct, "$pct%", true, null)

                if (showSystemNotification && (now - lastNotifMs >= 250 || i == totalFiles - 1)) {
                    lastNotifMs = now
                    showProgressNotification(context, notifId, "Receiving Folder: $folderName", statusText, pct, indeterminate = false)
                }
                if (now - lastPcNotifyMs >= 250 || i == totalFiles - 1) {
                    lastPcNotifyMs = now
                    notifyPcHttpFolderProgress(context, cardId, "progress", "Sending Folder: $folderName", statusText, pct)
                }
            }

            notifyPcHttpFolderProgress(context, cardId, "done", "Folder Sent to Phone", "$folderName ($totalFiles files)", 100)
            val savedSummary = "✅ Saved $totalFiles files to $rootBaseDir/$folderName"
            notifyCardUpdate(cardId, savedSummary, 100, "100% ✅", false, "completed")
            if (outboxId != null && getUiHooks() == null) {
                appendHistoryEntry(context, "📥 Received Folder from PC:\n📁 $folderName ($totalFiles files)\n📍 $rootBaseDir/$folderName", timeText, true)
            }
            if (showSystemNotification) {
                clearProgressAndShowDone(context, notifId, "Received Folder: $folderName", "$totalFiles files saved to $rootBaseDir/$folderName", isError = false)
            }
            return true
        } catch (e: Exception) {
            val wasCancelled = consumeCancelled(cardId)
            if (wasCancelled && outboxId != null) {
                cancelledIds.add("cancelled_outbox_$outboxId")
            }
            notifyPcHttpFolderProgress(context, cardId, "error", if (wasCancelled) "Cancelled" else "Folder Sync Failed", item.name, 0)
            val err = if (wasCancelled) "Cancelled" else "Error: ${e.message}"
            notifyCardUpdate(cardId, err, 0, if (wasCancelled) "Cancelled" else "Failed", false, if (wasCancelled) "cancelled" else "failed")
            if (showSystemNotification) {
                clearProgressAndShowDone(context, notifId, if (wasCancelled) "Cancelled: ${item.name}" else "Failed: ${item.name}", err, isError = true)
            }
            return false
        } finally {
            unregisterCall(cardId)
            releaseLocks(wakeLock, wifiLock)
        }
    }

    fun saveStreamToDevice(
        context: Context,
        fileName: String,
        rootPublicDir: String,
        subFolder: String?,
        writer: (OutputStream) -> Unit
    ): String {
        val resolver = context.applicationContext.contentResolver
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val relPath = if (subFolder.isNullOrBlank()) "$rootPublicDir/" else "$rootPublicDir/$subFolder/"
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, fileName)
                put(MediaStore.MediaColumns.RELATIVE_PATH, relPath)
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
            val collection = when (rootPublicDir) {
                Environment.DIRECTORY_PICTURES -> MediaStore.Images.Media.EXTERNAL_CONTENT_URI
                Environment.DIRECTORY_MOVIES -> MediaStore.Video.Media.EXTERNAL_CONTENT_URI
                Environment.DIRECTORY_MUSIC -> MediaStore.Audio.Media.EXTERNAL_CONTENT_URI
                else -> MediaStore.Downloads.EXTERNAL_CONTENT_URI
            }
            val itemUri = resolver.insert(collection, values)
                ?: resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: throw IOException("Could not create MediaStore target")

            resolver.openOutputStream(itemUri)?.use { out -> writer(out) }
                ?: throw IOException("Could not open MediaStore stream")

            values.clear()
            values.put(MediaStore.MediaColumns.IS_PENDING, 0)
            resolver.update(itemUri, values, null, null)
            return "$relPath$fileName"
        } else {
            val baseDir = Environment.getExternalStoragePublicDirectory(rootPublicDir)
            val targetDir = if (subFolder.isNullOrBlank()) baseDir else File(baseDir, subFolder)
            if (!targetDir.exists()) targetDir.mkdirs()
            val targetFile = File(targetDir, fileName)
            FileOutputStream(targetFile).use { out -> writer(out) }
            return targetFile.absolutePath
        }
    }

    private fun ackOutboxItem(context: Context, outboxId: String, status: String) {
        val body = JSONObject()
            .put("id", outboxId)
            .put("status", status)
            .toString()
            .toRequestBody("application/json".toMediaType())
        getControlClient(context).newCall(
            Request.Builder().url("${getBaseUrl(context)}/api/outbox/ack").post(body).build()
        ).enqueue(object : okhttp3.Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: okhttp3.Response) { response.close() }
        })
    }

    private fun notifyPcHttpFolderProgress(
        context: Context,
        id: String,
        state: String,
        title: String,
        subtitle: String,
        progress: Int
    ) {
        val body = JSONObject().apply {
            put("id", id)
            put("state", state)
            put("title", title)
            put("subtitle", subtitle)
            put("progress", progress)
        }.toString().toRequestBody("application/json".toMediaType())
        getControlClient(context).newCall(
            Request.Builder().url("${getBaseUrl(context)}/api/transfers/http_notify").post(body).build()
        ).enqueue(object : okhttp3.Callback {
            override fun onFailure(call: Call, e: IOException) {}
            override fun onResponse(call: Call, response: okhttp3.Response) { response.close() }
        })
    }

    private fun notifyCardUpdate(
        cardId: String,
        detail: String,
        progress: Int,
        badge: String,
        canCancel: Boolean,
        state: String?
    ) {
        if (getUiHooks() == null) return
        mainHandler.post {
            getUiHooks()?.onTransferCardUpdated(cardId, detail, progress, badge, canCancel, state)
        }
    }

    private fun notifyToast(msg: String) {
        if (getUiHooks() == null) return
        mainHandler.post { getUiHooks()?.onShowToast(msg) }
    }

    private fun appendHistoryEntry(context: Context, text: String, timeStr: String, isSuccess: Boolean) {
        try {
            synchronized(historyLock) {
                val p = prefs(context)
                val raw = p.getString(CHAT_HISTORY_KEY, null)
                val arr = if (!raw.isNullOrEmpty()) JSONArray(raw) else JSONArray()
                val msg = ChatMessage(message = text, isUser = false, time = timeStr, isSuccess = isSuccess)
                msg.toJson()?.let { arr.put(it) }
                val trimmed = JSONArray()
                val startIdx = (arr.length() - 60).coerceAtLeast(0)
                for (i in startIdx until arr.length()) {
                    trimmed.put(arr.get(i))
                }
                p.edit().putString(CHAT_HISTORY_KEY, trimmed.toString()).apply()
                historyDirty.set(true)
            }
        } catch (_: Exception) {}
    }

    private fun ensureTransferChannels(nm: NotificationManager) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            if (nm.getNotificationChannel(CHANNEL_PROGRESS_ID) == null) {
                nm.createNotificationChannel(
                    NotificationChannel(CHANNEL_PROGRESS_ID, "PC File Transfer Progress", NotificationManager.IMPORTANCE_LOW).apply {
                        description = "Live progress while receiving files from Windows PC"
                        setShowBadge(false)
                    }
                )
            }
            if (nm.getNotificationChannel(CHANNEL_DONE_ID) == null) {
                nm.createNotificationChannel(
                    NotificationChannel(CHANNEL_DONE_ID, "Files Received from PC", NotificationManager.IMPORTANCE_DEFAULT).apply {
                        description = "Alerts when files shared from Windows arrive on your phone"
                    }
                )
            }
        }
    }

    private fun openAppPendingIntent(context: Context, reqCode: Int): PendingIntent {
        val i = Intent(context, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        return PendingIntent.getActivity(
            context, reqCode, i,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
    }

    private fun showProgressNotification(
        context: Context,
        notifId: Int,
        title: String,
        subtitle: String,
        progress: Int,
        indeterminate: Boolean
    ) {
        try {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            ensureTransferChannels(nm)
            val b = NotificationCompat.Builder(context, CHANNEL_PROGRESS_ID)
                .setSmallIcon(R.drawable.ic_download)
                .setContentTitle(title)
                .setContentText(subtitle)
                .setOnlyAlertOnce(true)
                .setOngoing(true)
                .setProgress(100, progress, indeterminate)
                .setContentIntent(openAppPendingIntent(context, notifId))
            nm.notify(notifId, b.build())
        } catch (_: Exception) {}
    }

    private fun clearProgressAndShowDone(
        context: Context,
        notifId: Int,
        title: String,
        subtitle: String,
        isError: Boolean
    ) {
        try {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            ensureTransferChannels(nm)
            nm.cancel(notifId)
            val doneId = notifId + 50000
            val b = NotificationCompat.Builder(context, CHANNEL_DONE_ID)
                .setSmallIcon(R.drawable.ic_download)
                .setContentTitle(title)
                .setContentText(subtitle)
                .setAutoCancel(true)
                .setContentIntent(openAppPendingIntent(context, doneId))
            nm.notify(doneId, b.build())
        } catch (_: Exception) {}
    }

    private fun acquireWakeLock(context: Context): PowerManager.WakeLock? {
        return try {
            val pm = context.applicationContext.getSystemService(Context.POWER_SERVICE) as? PowerManager
            pm?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PCRemote:OutboxTransfer")?.apply {
                setReferenceCounted(false)
                acquire(5 * 60 * 1000L)
            }
        } catch (_: Exception) {
            null
        }
    }

    private fun acquireWifiLock(context: Context): WifiManager.WifiLock? {
        // On Android 10+ (API 29+), active TCP handles throughput natively without deprecated high-power WifiLock drain
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) return null
        return try {
            val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            @Suppress("DEPRECATION")
            wm?.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "PCRemote:OutboxWifi")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {
            null
        }
    }

    private fun releaseLocks(wakeLock: PowerManager.WakeLock?, wifiLock: WifiManager.WifiLock?) {
        try { if (wakeLock?.isHeld == true) wakeLock.release() } catch (_: Exception) {}
        try { if (wifiLock?.isHeld == true) wifiLock.release() } catch (_: Exception) {}
    }
}
