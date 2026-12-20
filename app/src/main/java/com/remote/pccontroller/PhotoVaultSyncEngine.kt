package com.remote.pccontroller

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.RecoverableSecurityException
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.database.ContentObserver
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import android.media.MediaScannerConnection
import android.net.Uri
import android.os.BatteryManager
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.provider.MediaStore
import android.util.Base64
import androidx.core.app.NotificationCompat
import okhttp3.MediaType
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okio.BufferedSink
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.lang.ref.WeakReference
import java.net.URLEncoder
import java.security.MessageDigest
import java.util.Collections
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

object PhotoVaultSyncEngine {

    private const val KEY_VAULT_AUTO_SYNC = "vault_auto_sync_enabled"
    private const val KEY_VAULT_SYNCED_KEYS = "vault_synced_keys_v1"
    private const val KEY_VAULT_MIGRATED_DB = "vault_migrated_sqlite_v1"
    private const val KEY_VAULT_LAST_COUNT = "vault_last_synced_count"
    private const val KEY_VAULT_LAST_TIME = "vault_last_sync_ts"
    private const val KEY_VAULT_DRIVE_LETTER = "vault_pc_drive_letter"
    private const val KEY_VAULT_LAST_STATUS = "vault_last_status_text"
    private const val KEY_PENDING_PHONE_DELETES = "vault_pending_phone_deletes_v1"
    const val EXTRA_PROMPT_VAULT_DELETES = "extra_prompt_vault_deletes"
    private const val DELETE_CONSENT_NOTIF_ID = 2055

    private const val MAX_ITEMS_PER_PASS = 60
    private const val MIN_AUTO_SYNC_INTERVAL_MS = 30 * 60 * 1000L // 30 min fallback (new photos wake via ContentObserver!)
    private const val MEDIA_OBSERVER_DEBOUNCE_MS = 15_000L
    private const val LARGE_VIDEO_UNPLUGGED_LIMIT_BYTES = 100L * 1024L * 1024L // 100 MB
    private const val MIN_UNPLUGGED_BATTERY_PCT = 20

    private class VaultSyncDbHelper(context: Context) :
        SQLiteOpenHelper(context.applicationContext, "vault_sync_tracker.db", null, 1) {

        override fun onCreate(db: SQLiteDatabase) {
            db.execSQL(
                "CREATE TABLE IF NOT EXISTS synced_media (" +
                    "local_key TEXT PRIMARY KEY, " +
                    "sha256 TEXT, " +
                    "synced_at INTEGER)"
            )
            db.execSQL(
                "CREATE TABLE IF NOT EXISTS hash_cache (" +
                    "local_key TEXT PRIMARY KEY, " +
                    "sha256 TEXT)"
            )
        }

        override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) {
            onCreate(db)
        }

        fun ensureMigratedFromPrefs(context: Context) {
            val prefs = PcOutboxSyncEngine.prefs(context)
            if (prefs.getBoolean(KEY_VAULT_MIGRATED_DB, false)) return
            val raw = prefs.getString(KEY_VAULT_SYNCED_KEYS, "") ?: ""
            if (raw.isNotEmpty()) {
                val db = writableDatabase
                db.beginTransaction()
                try {
                    val now = System.currentTimeMillis()
                    for (line in raw.split('\n')) {
                        val key = line.trim()
                        if (key.isNotEmpty()) {
                            val cv = ContentValues().apply {
                                put("local_key", key)
                                put("sha256", "")
                                put("synced_at", now)
                            }
                            db.insertWithOnConflict("synced_media", null, cv, SQLiteDatabase.CONFLICT_IGNORE)
                        }
                    }
                    db.setTransactionSuccessful()
                } catch (_: Exception) {
                } finally {
                    try { db.endTransaction() } catch (_: Exception) {}
                }
            }
            prefs.edit()
                .putBoolean(KEY_VAULT_MIGRATED_DB, true)
                .remove(KEY_VAULT_SYNCED_KEYS)
                .apply()
        }

        fun isSynced(localKey: String): Boolean {
            return try {
                readableDatabase.rawQuery(
                    "SELECT 1 FROM synced_media WHERE local_key = ? LIMIT 1",
                    arrayOf(localKey)
                ).use { it.moveToFirst() }
            } catch (_: Exception) {
                false
            }
        }

        fun markSynced(localKey: String, sha256: String) {
            try {
                val cv = ContentValues().apply {
                    put("local_key", localKey)
                    put("sha256", sha256.lowercase(Locale.US))
                    put("synced_at", System.currentTimeMillis())
                }
                writableDatabase.insertWithOnConflict("synced_media", null, cv, SQLiteDatabase.CONFLICT_REPLACE)
                writableDatabase.delete("hash_cache", "local_key = ?", arrayOf(localKey))
            } catch (_: Exception) {}
        }

        fun hasSha256(sha256: String): Boolean {
            val s = sha256.trim().lowercase(Locale.US)
            if (s.isEmpty()) return false
            return try {
                readableDatabase.rawQuery(
                    "SELECT 1 FROM synced_media WHERE LOWER(sha256) = ? LIMIT 1",
                    arrayOf(s)
                ).use { it.moveToFirst() }
            } catch (_: Exception) {
                false
            }
        }

        fun findLocalKeysBySha256(sha256: String): List<String> {
            val s = sha256.trim().lowercase(Locale.US)
            if (s.isEmpty()) return emptyList()
            val out = mutableListOf<String>()
            try {
                readableDatabase.rawQuery(
                    "SELECT local_key FROM synced_media WHERE LOWER(sha256) = ?",
                    arrayOf(s)
                ).use { c ->
                    while (c.moveToNext()) {
                        val k = c.getString(0)
                        if (!k.isNullOrEmpty()) out.add(k)
                    }
                }
            } catch (_: Exception) {}
            return out
        }

        fun deleteByLocalKey(localKey: String) {
            if (localKey.isEmpty()) return
            try {
                writableDatabase.delete("synced_media", "local_key = ?", arrayOf(localKey))
                writableDatabase.delete("hash_cache", "local_key = ?", arrayOf(localKey))
            } catch (_: Exception) {}
        }

        fun deleteBySha256(sha256: String) {
            val s = sha256.trim().lowercase(Locale.US)
            if (s.isEmpty()) return
            try {
                writableDatabase.delete("synced_media", "LOWER(sha256) = ?", arrayOf(s))
            } catch (_: Exception) {}
        }

        fun getCachedHash(localKey: String): String? {
            return try {
                readableDatabase.rawQuery(
                    "SELECT sha256 FROM hash_cache WHERE local_key = ? LIMIT 1",
                    arrayOf(localKey)
                ).use { c -> if (c.moveToFirst()) c.getString(0) else null }
            } catch (_: Exception) {
                null
            }
        }

        fun putCachedHash(localKey: String, sha256: String) {
            try {
                val cv = ContentValues().apply {
                    put("local_key", localKey)
                    put("sha256", sha256)
                }
                writableDatabase.insertWithOnConflict("hash_cache", null, cv, SQLiteDatabase.CONFLICT_REPLACE)
            } catch (_: Exception) {}
        }
    }

    data class LocalMediaItem(
        val id: Long,
        val uri: Uri,
        val displayName: String,
        val album: String,
        val sizeBytes: Long,
        val dateTakenMs: Long,
        val width: Int,
        val height: Int,
        val mimeType: String,
        val isVideo: Boolean,
        val localKey: String
    )

    data class PendingDeleteItem(
        val opId: String,
        val uriStr: String,
        val sha256: String,
        val displayName: String,
        val localKeys: List<String>,
        val recoverableSender: Boolean = false
    )

    private val syncExecutor = Executors.newSingleThreadExecutor()
    private val opsExecutor = Executors.newSingleThreadExecutor()
    private val mainHandler = Handler(Looper.getMainLooper())
    private val isSyncing = AtomicBoolean(false)
    private val isProcessingOps = AtomicBoolean(false)
    private val recheckOpsRequested = AtomicBoolean(false)
    private val inFlightIncomingShas = Collections.synchronizedSet(mutableSetOf<String>())
    private val pendingDeletesLock = Any()
    private val lastAttemptMs = AtomicLong(0L)
    private val nextAllowedAutoMs = AtomicLong(0L)
    private val pcDisabledBackoffStep = AtomicInteger(0)
    private val failedCounts = ConcurrentHashMap<String, Int>()
    private val failedRetryAfter = ConcurrentHashMap<String, Long>()

    @Volatile
    private var pendingDeletesHookRef: WeakReference<() -> Unit>? = null

    fun setPendingDeletesHook(hook: (() -> Unit)?) {
        pendingDeletesHookRef = if (hook != null) WeakReference(hook) else null
    }

    @Volatile
    private var dbHelper: VaultSyncDbHelper? = null
    @Volatile
    private var mediaObserver: ContentObserver? = null
    @Volatile
    private var observerAppCtx: Context? = null
    private var pendingObserverRunnable: Runnable? = null

    private fun getDb(context: Context): VaultSyncDbHelper {
        dbHelper?.let { return it }
        return synchronized(this) {
            dbHelper ?: VaultSyncDbHelper(context).also {
                it.ensureMigratedFromPrefs(context)
                dbHelper = it
            }
        }
    }

    fun isAutoSyncEnabled(context: Context): Boolean =
        PcOutboxSyncEngine.prefs(context).getBoolean(KEY_VAULT_AUTO_SYNC, false)

    fun setAutoSyncEnabled(context: Context, enabled: Boolean) {
        PcOutboxSyncEngine.prefs(context).edit().putBoolean(KEY_VAULT_AUTO_SYNC, enabled).apply()
        if (enabled) {
            nextAllowedAutoMs.set(0L)
            pcDisabledBackoffStep.set(0)
            registerMediaObserver(context)
        }
    }

    fun getLastStatusText(context: Context): String =
        PcOutboxSyncEngine.prefs(context).getString(KEY_VAULT_LAST_STATUS, "Off • Enable to auto-backup photos to PC") ?: ""

    fun getCachedDriveLetter(context: Context): String =
        PcOutboxSyncEngine.prefs(context).getString(KEY_VAULT_DRIVE_LETTER, "P") ?: "P"

    fun hasMediaPermission(context: Context): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            context.checkSelfPermission(Manifest.permission.READ_MEDIA_IMAGES) == PackageManager.PERMISSION_GRANTED
        } else {
            context.checkSelfPermission(Manifest.permission.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED
        }
    }

    fun requiredMediaPermissions(): Array<String> {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            arrayOf(Manifest.permission.READ_MEDIA_IMAGES, Manifest.permission.READ_MEDIA_VIDEO)
        } else {
            arrayOf(Manifest.permission.READ_EXTERNAL_STORAGE)
        }
    }

    fun registerMediaObserver(context: Context) {
        val appCtx = context.applicationContext
        if (mediaObserver != null) return
        try {
            val obs = object : ContentObserver(mainHandler) {
                override fun onChange(selfChange: Boolean, uri: Uri?) {
                    if (!isAutoSyncEnabled(appCtx)) return
                    if (!PcOutboxSyncEngine.isLocalNetworkAvailable(appCtx)) return
                    // Debounce burst camera shots into ONE single background check
                    pendingObserverRunnable?.let { mainHandler.removeCallbacks(it) }
                    val r = Runnable {
                        maybeTriggerAutoSync(appCtx, force = false, fromMediaObserver = true)
                    }
                    pendingObserverRunnable = r
                    mainHandler.postDelayed(r, MEDIA_OBSERVER_DEBOUNCE_MS)
                }
            }
            val resolver = appCtx.contentResolver
            resolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, obs)
            resolver.registerContentObserver(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, obs)
            mediaObserver = obs
            observerAppCtx = appCtx
        } catch (_: Exception) {}
    }

    fun unregisterMediaObserver(context: Context) {
        try {
            pendingObserverRunnable?.let { mainHandler.removeCallbacks(it) }
            pendingObserverRunnable = null
            val obs = mediaObserver ?: return
            (observerAppCtx ?: context.applicationContext).contentResolver.unregisterContentObserver(obs)
        } catch (_: Exception) {
        } finally {
            mediaObserver = null
            observerAppCtx = null
        }
    }

    private fun isCharging(context: Context): Boolean {
        return try {
            val sticky = context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
                ?: return false
            val status = sticky.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
            status == BatteryManager.BATTERY_STATUS_CHARGING || status == BatteryManager.BATTERY_STATUS_FULL
        } catch (_: Exception) {
            false
        }
    }

    private fun getBatteryPercent(context: Context): Int {
        return try {
            val sticky = context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
                ?: return 100
            val level = sticky.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
            val scale = sticky.getIntExtra(BatteryManager.EXTRA_SCALE, -1)
            if (level >= 0 && scale > 0) (level * 100) / scale else 100
        } catch (_: Exception) {
            100
        }
    }

    private fun isPowerSaveMode(context: Context): Boolean {
        return try {
            val pm = context.getSystemService(Context.POWER_SERVICE) as? PowerManager ?: return false
            pm.isPowerSaveMode
        } catch (_: Exception) {
            false
        }
    }

    fun maybeTriggerAutoSync(context: Context, force: Boolean = false, fromMediaObserver: Boolean = false) {
        val appCtx = context.applicationContext
        if (!force && !isAutoSyncEnabled(appCtx)) return
        if (!hasMediaPermission(appCtx)) {
            if (force) saveStatus(appCtx, "Permission needed to read phone photos")
            return
        }
        if (PcOutboxSyncEngine.getAuthToken(appCtx).isNullOrEmpty()) return
        if (!PcOutboxSyncEngine.isLocalNetworkAvailable(appCtx)) return

        val now = System.currentTimeMillis()
        if (!force) {
            if (isPowerSaveMode(appCtx)) {
                saveStatus(appCtx, "Paused • Android Battery Saver active")
                return
            }
            val charging = isCharging(appCtx)
            if (!charging && getBatteryPercent(appCtx) < MIN_UNPLUGGED_BATTERY_PCT) {
                saveStatus(appCtx, "Paused • Battery below $MIN_UNPLUGGED_BATTERY_PCT% (plug in to resume)")
                return
            }
            if (!fromMediaObserver && now < nextAllowedAutoMs.get()) return
            if (!fromMediaObserver && (now - lastAttemptMs.get()) < MIN_AUTO_SYNC_INTERVAL_MS) return
            if (fromMediaObserver && now < nextAllowedAutoMs.get()) return
        }

        if (!isSyncing.compareAndSet(false, true)) return
        lastAttemptMs.set(now)

        syncExecutor.execute {
            try {
                runSyncPass(appCtx, force)
            } catch (e: Exception) {
                applyUnavailableBackoff()
                saveStatus(appCtx, "Sync paused: ${e.message ?: "error"}")
            } finally {
                isSyncing.set(false)
            }
        }
    }

    private fun applyUnavailableBackoff() {
        val step = pcDisabledBackoffStep.getAndIncrement().coerceAtMost(2)
        val delays = longArrayOf(15 * 60_000L, 30 * 60_000L, 60 * 60_000L)
        nextAllowedAutoMs.set(System.currentTimeMillis() + delays[step])
    }

    private fun runSyncPass(context: Context, manualTrigger: Boolean) {
        // Reuse shared OkHttpClient pools (zero leaked Dispatcher/ConnectionPool threads!)
        val ctrlClient = PcOutboxSyncEngine.getSharedControlClient(context)
        val uploadClient = PcOutboxSyncEngine.getSharedUploadClient(context)
        val baseUrl = PcOutboxSyncEngine.getBaseUrl(context)
        val db = getDb(context)

        // 1. Check PC vault status
        val statusReq = Request.Builder().url("$baseUrl/api/vault/status").get().build()
        val vaultStatus = try {
            ctrlClient.newCall(statusReq).execute().use { resp ->
                if (!resp.isSuccessful || resp.body == null) {
                    applyUnavailableBackoff()
                    return
                }
                JSONObject(resp.body!!.string())
            }
        } catch (_: Exception) {
            applyUnavailableBackoff()
            return
        }

        val driveLetter = vaultStatus.optString("drive_letter", "P").ifEmpty { "P" }
        val pcEnabled = vaultStatus.optBoolean("enabled", false)
        val syncVideos = vaultStatus.optBoolean("sync_videos", true)
        val pcTotal = vaultStatus.optInt("total_count", 0)
        val pendingPcOps = vaultStatus.optInt("pending_ops", 0)
        PcOutboxSyncEngine.prefs(context).edit().putString(KEY_VAULT_DRIVE_LETTER, driveLetter).apply()

        if (pendingPcOps > 0 || manualTrigger) {
            processPendingPcOpsAsync(context)
        }

        if (!pcEnabled && !manualTrigger) {
            applyUnavailableBackoff()
            saveStatus(context, "Turn ON Drive $driveLetter: inside PC Controller first")
            return
        }

        pcDisabledBackoffStep.set(0)
        nextAllowedAutoMs.set(0L)

        // 2. Collect unsynced media using indexed SQLite table (zero 4000-item eviction!)
        val chargingNow = isCharging(context)
        val candidates = mutableListOf<LocalMediaItem>()
        collectMedia(context, db, isVideo = false, charging = chargingNow, manual = manualTrigger, outList = candidates, limit = MAX_ITEMS_PER_PASS)
        if (syncVideos && candidates.size < MAX_ITEMS_PER_PASS) {
            val allowVideoPerm = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.checkSelfPermission(Manifest.permission.READ_MEDIA_VIDEO) == PackageManager.PERMISSION_GRANTED
            } else {
                hasMediaPermission(context)
            }
            if (allowVideoPerm) {
                collectMedia(context, db, isVideo = true, charging = chargingNow, manual = manualTrigger, outList = candidates, limit = MAX_ITEMS_PER_PASS - candidates.size)
            }
        }

        if (candidates.isEmpty()) {
            saveStatus(context, "Up to date • $pcTotal item(s) in $driveLetter:\\")
            return
        }

        saveStatus(context, "Checking ${candidates.size} new item(s)...")

        // 3. Reuse cached SHA-256 in SQLite so each file is hashed at most ONCE on NAND
        val hashByItem = mutableListOf<Pair<LocalMediaItem, String>>()
        val hashArray = JSONArray()
        for (item in candidates) {
            val sha = db.getCachedHash(item.localKey) ?: computeUriSha256(context, item.uri)?.also {
                db.putCachedHash(item.localKey, it)
            } ?: continue
            val shaLower = sha.lowercase(Locale.US)
            // Echo-loop guard: never re-upload bytes already synced from PC or currently streaming in
            if (inFlightIncomingShas.contains(shaLower) || db.hasSha256(shaLower)) {
                db.markSynced(item.localKey, shaLower)
                continue
            }
            hashByItem.add(Pair(item, shaLower))
            hashArray.put(shaLower)
        }

        if (hashByItem.isEmpty()) {
            saveStatus(context, "Up to date • $pcTotal item(s) in $driveLetter:\\")
            return
        }

        val existingSet = mutableSetOf<String>()
        try {
            val checkBody = JSONObject().put("hashes", hashArray).toString()
                .toRequestBody("application/json".toMediaType())
            ctrlClient.newCall(Request.Builder().url("$baseUrl/api/vault/check_hashes").post(checkBody).build())
                .execute().use { resp ->
                    if (resp.isSuccessful && resp.body != null) {
                        val j = JSONObject(resp.body!!.string())
                        val arr = j.optJSONArray("existing")
                        if (arr != null) {
                            for (i in 0 until arr.length()) {
                                existingSet.add(arr.getString(i).lowercase())
                            }
                        }
                    }
                }
        } catch (_: Exception) {}

        var uploaded = 0
        var skipped = 0
        val deviceB64 = Base64.encodeToString(
            ("${Build.MANUFACTURER} ${Build.MODEL}").trim().toByteArray(Charsets.UTF_8),
            Base64.NO_WRAP
        )

        for ((item, sha) in hashByItem) {
            if (!PcOutboxSyncEngine.isLocalNetworkAvailable(context)) break
            if (!manualTrigger && !isAutoSyncEnabled(context)) break
            if (!manualTrigger && isPowerSaveMode(context)) break

            if (existingSet.contains(sha.lowercase())) {
                db.markSynced(item.localKey, sha)
                failedCounts.remove(item.localKey)
                failedRetryAfter.remove(item.localKey)
                skipped++
                continue
            }

            saveStatus(context, "Backing up ${uploaded + 1}/${hashByItem.size - skipped} -> $driveLetter:\\")
            val ok = uploadItemToVault(context, uploadClient, baseUrl, item, sha, deviceB64)
            if (ok) {
                db.markSynced(item.localKey, sha)
                failedCounts.remove(item.localKey)
                failedRetryAfter.remove(item.localKey)
                uploaded++
            } else {
                val tries = (failedCounts[item.localKey] ?: 0) + 1
                failedCounts[item.localKey] = tries
                val backoffMs = when {
                    tries == 1 -> 10 * 60_000L
                    tries == 2 -> 30 * 60_000L
                    tries == 3 -> 2 * 60 * 60_000L
                    else -> 6 * 60 * 60_000L
                }
                failedRetryAfter[item.localKey] = System.currentTimeMillis() + backoffMs
            }
        }

        val totalNow = pcTotal + uploaded
        PcOutboxSyncEngine.prefs(context).edit()
            .putInt(KEY_VAULT_LAST_COUNT, totalNow)
            .putLong(KEY_VAULT_LAST_TIME, System.currentTimeMillis())
            .apply()

        val msg = when {
            uploaded > 0 && skipped > 0 -> "Synced $uploaded new ($skipped already on $driveLetter:\\)"
            uploaded > 0 -> "Synced $uploaded new item(s) to $driveLetter:\\"
            else -> "All caught up • $totalNow item(s) in $driveLetter:\\"
        }
        saveStatus(context, msg)
    }

    private fun uploadItemToVault(
        context: Context,
        client: OkHttpClient,
        baseUrl: String,
        item: LocalMediaItem,
        sha256: String,
        deviceB64: String
    ): Boolean {
        return try {
            val resolver = context.contentResolver
            val nameB64 = Base64.encodeToString(item.displayName.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)
            val albumB64 = Base64.encodeToString(item.album.toByteArray(Charsets.UTF_8), Base64.NO_WRAP)
            val mediaType = (item.mimeType.ifEmpty { if (item.isVideo) "video/mp4" else "image/jpeg" }).toMediaTypeOrNull()

            val body = object : RequestBody() {
                override fun contentType(): MediaType? = mediaType
                override fun contentLength(): Long = if (item.sizeBytes > 0) item.sizeBytes else -1L
                override fun writeTo(sink: BufferedSink) {
                    resolver.openInputStream(item.uri)?.use { inp ->
                        val buf = ByteArray(131072)
                        var n: Int
                        while (inp.read(buf).also { n = it } != -1) {
                            sink.write(buf, 0, n)
                        }
                    } ?: throw IOException("Cannot open media stream")
                }
            }

            val req = Request.Builder()
                .url("$baseUrl/api/vault/upload")
                .header("X-Filename-B64", nameB64)
                .header("X-Vault-Sha256", sha256)
                .header("X-Vault-Album-B64", albumB64)
                .header("X-Vault-Date-Taken", item.dateTakenMs.toString())
                .header("X-Vault-Device-B64", deviceB64)
                .header("X-Vault-Media-Type", if (item.isVideo) "video" else "image")
                .header("X-Vault-Width", item.width.toString())
                .header("X-Vault-Height", item.height.toString())
                .post(body)
                .build()

            client.newCall(req).execute().use { resp ->
                resp.isSuccessful
            }
        } catch (_: Exception) {
            false
        }
    }

    private fun collectMedia(
        context: Context,
        db: VaultSyncDbHelper,
        isVideo: Boolean,
        charging: Boolean,
        manual: Boolean,
        outList: MutableList<LocalMediaItem>,
        limit: Int
    ) {
        if (limit <= 0) return
        val now = System.currentTimeMillis()
        val uri = if (isVideo) MediaStore.Video.Media.EXTERNAL_CONTENT_URI else MediaStore.Images.Media.EXTERNAL_CONTENT_URI
        val projection = mutableListOf(
            MediaStore.MediaColumns._ID,
            MediaStore.MediaColumns.DISPLAY_NAME,
            MediaStore.MediaColumns.SIZE,
            MediaStore.MediaColumns.DATE_ADDED,
            MediaStore.MediaColumns.DATE_MODIFIED,
            MediaStore.MediaColumns.MIME_TYPE,
            MediaStore.MediaColumns.WIDTH,
            MediaStore.MediaColumns.HEIGHT,
            MediaStore.MediaColumns.BUCKET_DISPLAY_NAME
        )
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            projection.add(MediaStore.MediaColumns.DATE_TAKEN)
        }

        val sortOrder = "${MediaStore.MediaColumns.DATE_ADDED} DESC"
        try {
            context.contentResolver.query(uri, projection.toTypedArray(), null, null, sortOrder)?.use { c ->
                val idxId = c.getColumnIndex(MediaStore.MediaColumns._ID)
                val idxName = c.getColumnIndex(MediaStore.MediaColumns.DISPLAY_NAME)
                val idxSize = c.getColumnIndex(MediaStore.MediaColumns.SIZE)
                val idxAdded = c.getColumnIndex(MediaStore.MediaColumns.DATE_ADDED)
                val idxMod = c.getColumnIndex(MediaStore.MediaColumns.DATE_MODIFIED)
                val idxMime = c.getColumnIndex(MediaStore.MediaColumns.MIME_TYPE)
                val idxW = c.getColumnIndex(MediaStore.MediaColumns.WIDTH)
                val idxH = c.getColumnIndex(MediaStore.MediaColumns.HEIGHT)
                val idxBucket = c.getColumnIndex(MediaStore.MediaColumns.BUCKET_DISPLAY_NAME)
                val idxTaken = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    c.getColumnIndex(MediaStore.MediaColumns.DATE_TAKEN)
                } else -1

                while (c.moveToNext() && outList.size < limit) {
                    val id = if (idxId >= 0) c.getLong(idxId) else continue
                    val size = if (idxSize >= 0) c.getLong(idxSize) else 0L
                    if (size <= 0L) continue
                    // Skip giant single videos (> 2 GB) during automatic background sync
                    if (isVideo && size > 2L * 1024L * 1024L * 1024L) continue
                    // Defer > 100 MB videos when unplugged during auto-sync
                    if (isVideo && !manual && !charging && size > LARGE_VIDEO_UNPLUGGED_LIMIT_BYTES) continue

                    val modSec = if (idxMod >= 0) c.getLong(idxMod) else 0L
                    val localKey = "${if (isVideo) "v" else "i"}_${id}_${size}_$modSec"
                    if (db.isSynced(localKey)) continue
                    val retryAfter = failedRetryAfter[localKey]
                    if (!manual && retryAfter != null && now < retryAfter) continue

                    val name = if (idxName >= 0) (c.getString(idxName) ?: "media_${id}") else "media_${id}"
                    val album = if (idxBucket >= 0) (c.getString(idxBucket) ?: "Camera") else "Camera"
                    val mime = if (idxMime >= 0) (c.getString(idxMime) ?: "") else ""
                    val w = if (idxW >= 0) c.getInt(idxW) else 0
                    val h = if (idxH >= 0) c.getInt(idxH) else 0
                    val addedSec = if (idxAdded >= 0) c.getLong(idxAdded) else 0L
                    var takenMs = if (idxTaken >= 0) c.getLong(idxTaken) else 0L
                    if (takenMs <= 946684800000L) {
                        takenMs = if (modSec > 0L) modSec * 1000L else if (addedSec > 0L) addedSec * 1000L else System.currentTimeMillis()
                    }
                    val itemUri = Uri.withAppendedPath(uri, id.toString())
                    outList.add(
                        LocalMediaItem(
                            id = id,
                            uri = itemUri,
                            displayName = name,
                            album = album.ifBlank { "Camera" },
                            sizeBytes = size,
                            dateTakenMs = takenMs,
                            width = w,
                            height = h,
                            mimeType = mime,
                            isVideo = isVideo,
                            localKey = localKey
                        )
                    )
                }
            }
        } catch (_: Exception) {}
    }

    private fun computeUriSha256(context: Context, uri: Uri): String? {
        return try {
            val md = MessageDigest.getInstance("SHA-256")
            context.contentResolver.openInputStream(uri)?.use { inp ->
                val buf = ByteArray(131072)
                var n: Int
                while (inp.read(buf).also { n = it } != -1) {
                    md.update(buf, 0, n)
                }
            } ?: return null
            val digest = md.digest()
            val sb = StringBuilder(digest.size * 2)
            for (b in digest) {
                sb.append(String.format("%02x", b))
            }
            sb.toString()
        } catch (_: Exception) {
            null
        }
    }

    private fun saveStatus(context: Context, text: String) {
        PcOutboxSyncEngine.prefs(context).edit().putString(KEY_VAULT_LAST_STATUS, text).apply()
    }

    // =========================================================================
    // 2-Way PC Gallery.html -> Phone Sync Engine (add + delete piggybacked on
    // existing /api/outbox/wait long-poll — ZERO extra idle battery wakeups!)
    // =========================================================================

    fun processPendingPcOpsAsync(context: Context) {
        val appCtx = context.applicationContext
        if (PcOutboxSyncEngine.getAuthToken(appCtx).isNullOrEmpty()) return
        if (!PcOutboxSyncEngine.isLocalNetworkAvailable(appCtx)) return
        recheckOpsRequested.set(true)
        if (!isProcessingOps.compareAndSet(false, true)) return
        opsExecutor.execute {
            try {
                while (recheckOpsRequested.getAndSet(false)) {
                    if (!PcOutboxSyncEngine.isLocalNetworkAvailable(appCtx)) break
                    processPendingPcOpsSync(appCtx)
                }
            } catch (_: Exception) {
            } finally {
                isProcessingOps.set(false)
            }
        }
    }

    private fun processPendingPcOpsSync(context: Context) {
        val ctrlClient = PcOutboxSyncEngine.getSharedControlClient(context)
        val dlClient = PcOutboxSyncEngine.getSharedTransferClient(context)
        val baseUrl = PcOutboxSyncEngine.getBaseUrl(context)
        val db = getDb(context)

        val opsArr = try {
            ctrlClient.newCall(Request.Builder().url("$baseUrl/api/vault/ops").get().build())
                .execute().use { resp ->
                    if (!resp.isSuccessful || resp.body == null) return
                    val j = JSONObject(resp.body!!.string())
                    j.optJSONArray("ops") ?: return
                }
        } catch (_: Exception) {
            return
        }
        if (opsArr.length() == 0) return

        val existingPendingIds = getPendingPhoneDeletes(context).map { it.opId }.toSet()
        val newlyQueuedDeletes = mutableListOf<PendingDeleteItem>()
        var addedCount = 0
        var deletedCount = 0

        for (i in 0 until opsArr.length()) {
            val op = opsArr.optJSONObject(i) ?: continue
            val opId = op.optString("op_id", "")
            val type = op.optString("type", "").lowercase(Locale.US)
            val sha = op.optString("sha256", "").trim().lowercase(Locale.US)
            val origName = sanitizeFileName(op.optString("orig_name", "photo.jpg"))
            val album = sanitizeAlbumName(op.optString("album", "From PC"))
            val isVideo = op.optBoolean("is_video", false) || isVideoFileName(origName)
            val expectedSize = op.optLong("size_bytes", 0L)
            if (opId.isEmpty() || sha.isEmpty()) continue

            if (type == "add") {
                if (db.hasSha256(sha)) {
                    ackPcOp(ctrlClient, baseUrl, opId, "done")
                    continue
                }
                val ok = downloadPcVaultItemToPhone(context, dlClient, baseUrl, db, sha, origName, album, isVideo, expectedSize)
                if (ok) {
                    addedCount++
                    ackPcOp(ctrlClient, baseUrl, opId, "done")
                }
            } else if (type == "delete") {
                if (existingPendingIds.contains(opId)) continue
                val res = handlePcDeleteOp(context, db, opId, sha, origName, isVideo, expectedSize)
                if (res.isEmpty()) {
                    deletedCount++
                    db.deleteBySha256(sha)
                    ackPcOp(ctrlClient, baseUrl, opId, "done")
                } else {
                    newlyQueuedDeletes.addAll(res)
                }
            }
        }

        if (newlyQueuedDeletes.isNotEmpty()) {
            appendPendingPhoneDeletes(context, newlyQueuedDeletes)
            val hook = pendingDeletesHookRef?.get()
            if (hook != null) {
                mainHandler.post { hook.invoke() }
            } else {
                showPendingDeleteNotification(context, getPendingPhoneDeletes(context).size)
            }
        }

        if (addedCount > 0 || deletedCount > 0) {
            val parts = mutableListOf<String>()
            if (addedCount > 0) parts.add("+$addedCount added")
            if (deletedCount > 0) parts.add("-$deletedCount deleted")
            saveStatus(context, "PC Gallery synced: ${parts.joinToString(", ")}")
        }
    }

    private fun downloadPcVaultItemToPhone(
        context: Context,
        client: OkHttpClient,
        baseUrl: String,
        db: VaultSyncDbHelper,
        shaLower: String,
        origName: String,
        album: String,
        isVideo: Boolean,
        expectedSize: Long
    ): Boolean {
        val encodedSha = URLEncoder.encode(shaLower, "UTF-8")
        val url = "$baseUrl/api/vault/file?sha256=$encodedSha"
        val resolver = context.contentResolver
        val rootDir = if (isVideo) Environment.DIRECTORY_MOVIES else Environment.DIRECTORY_PICTURES
        val targetAlbum = if (album.equals("PC Gallery", true) || album.isBlank()) "From PC" else album
        val mime = guessMimeType(origName, isVideo)

        // Mark in-flight BEFORE inserting into MediaStore so ContentObserver never echo-uploads
        inFlightIncomingShas.add(shaLower)
        var wakeLock: PowerManager.WakeLock? = null
        var createdUri: Uri? = null
        try {
            val pm = context.getSystemService(Context.POWER_SERVICE) as? PowerManager
            wakeLock = pm?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PCRemote:VaultDown")?.apply {
                setReferenceCounted(false)
                acquire(5 * 60 * 1000L)
            }

            client.newCall(Request.Builder().url(url).get().build()).execute().use { resp ->
                if (!resp.isSuccessful || resp.body == null) return false
                val contentLen = resp.body!!.contentLength()
                val minExpected = if (expectedSize > 0L) expectedSize else contentLen

                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    val relPath = "$rootDir/$targetAlbum/"
                    val collection = if (isVideo) MediaStore.Video.Media.EXTERNAL_CONTENT_URI else MediaStore.Images.Media.EXTERNAL_CONTENT_URI
                    val cv = ContentValues().apply {
                        put(MediaStore.MediaColumns.DISPLAY_NAME, origName)
                        put(MediaStore.MediaColumns.MIME_TYPE, mime)
                        put(MediaStore.MediaColumns.RELATIVE_PATH, relPath)
                        put(MediaStore.MediaColumns.IS_PENDING, 1)
                    }
                    createdUri = resolver.insert(collection, cv) ?: return false
                    var written = 0L
                    resolver.openOutputStream(createdUri!!)?.use { out ->
                        resp.body!!.byteStream().use { inp ->
                            val buf = ByteArray(131072)
                            var n: Int
                            while (inp.read(buf).also { n = it } != -1) {
                                out.write(buf, 0, n)
                                written += n
                            }
                            out.flush()
                        }
                    } ?: throw IOException("Cannot open MediaStore output stream")

                    if (minExpected > 0L && written < minExpected) {
                        try { resolver.delete(createdUri!!, null, null) } catch (_: Exception) {}
                        return false
                    }

                    val doneCv = ContentValues().apply {
                        put(MediaStore.MediaColumns.IS_PENDING, 0)
                    }
                    resolver.update(createdUri!!, doneCv, null, null)

                    // Query back exact MediaStore identity so ContentObserver recognizes it as already synced
                    var rowId = try { ContentUris.parseId(createdUri!!) } catch (_: Exception) { -1L }
                    var rowSize = written
                    var rowModSec = System.currentTimeMillis() / 1000L
                    try {
                        resolver.query(
                            createdUri!!,
                            arrayOf(MediaStore.MediaColumns._ID, MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DATE_MODIFIED),
                            null, null, null
                        )?.use { c ->
                            if (c.moveToFirst()) {
                                val iId = c.getColumnIndex(MediaStore.MediaColumns._ID)
                                val iSz = c.getColumnIndex(MediaStore.MediaColumns.SIZE)
                                val iMod = c.getColumnIndex(MediaStore.MediaColumns.DATE_MODIFIED)
                                if (iId >= 0) rowId = c.getLong(iId)
                                if (iSz >= 0 && c.getLong(iSz) > 0L) rowSize = c.getLong(iSz)
                                if (iMod >= 0 && c.getLong(iMod) > 0L) rowModSec = c.getLong(iMod)
                            }
                        }
                    } catch (_: Exception) {}

                    if (rowId > 0L) {
                        val localKey = "${if (isVideo) "v" else "i"}_${rowId}_${rowSize}_$rowModSec"
                        db.markSynced(localKey, shaLower)
                    } else {
                        db.markSynced("pc_${shaLower.take(16)}_${written}_0", shaLower)
                    }
                    createdUri = null
                    return true
                } else {
                    val baseDir = Environment.getExternalStoragePublicDirectory(rootDir)
                    val targetDir = File(baseDir, targetAlbum)
                    if (!targetDir.exists()) targetDir.mkdirs()
                    var targetFile = File(targetDir, origName)
                    if (targetFile.exists() && expectedSize > 0L && targetFile.length() != expectedSize) {
                        val dot = origName.lastIndexOf('.')
                        val newName = if (dot > 0) {
                            "${origName.substring(0, dot)}_${shaLower.take(6)}${origName.substring(dot)}"
                        } else {
                            "${origName}_${shaLower.take(6)}"
                        }
                        targetFile = File(targetDir, newName)
                    }
                    var written = 0L
                    FileOutputStream(targetFile).use { out ->
                        resp.body!!.byteStream().use { inp ->
                            val buf = ByteArray(131072)
                            var n: Int
                            while (inp.read(buf).also { n = it } != -1) {
                                out.write(buf, 0, n)
                                written += n
                            }
                            out.flush()
                        }
                    }
                    if (minExpected > 0L && written < minExpected) {
                        try { targetFile.delete() } catch (_: Exception) {}
                        return false
                    }
                    val modSec = targetFile.lastModified() / 1000L
                    db.markSynced("pc_${shaLower.take(16)}_${written}_$modSec", shaLower)
                    try {
                        MediaScannerConnection.scanFile(
                            context,
                            arrayOf(targetFile.absolutePath),
                            arrayOf(mime)
                        ) { _, scannedUri ->
                            if (scannedUri != null) {
                                try {
                                    resolver.query(
                                        scannedUri,
                                        arrayOf(MediaStore.MediaColumns._ID, MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DATE_MODIFIED),
                                        null, null, null
                                    )?.use { c ->
                                        if (c.moveToFirst()) {
                                            val id = c.getLong(0)
                                            val sz = c.getLong(1)
                                            val ms = c.getLong(2)
                                            db.markSynced("${if (isVideo) "v" else "i"}_${id}_${sz}_$ms", shaLower)
                                        }
                                    }
                                } catch (_: Exception) {}
                            }
                        }
                    } catch (_: Exception) {}
                    return true
                }
            }
        } catch (_: Exception) {
            createdUri?.let { u -> try { resolver.delete(u, null, null) } catch (_: Exception) {} }
            return false
        } finally {
            inFlightIncomingShas.remove(shaLower)
            try { if (wakeLock?.isHeld == true) wakeLock.release() } catch (_: Exception) {}
        }
    }

    private fun handlePcDeleteOp(
        context: Context,
        db: VaultSyncDbHelper,
        opId: String,
        shaLower: String,
        origName: String,
        isVideo: Boolean,
        sizeBytes: Long
    ): List<PendingDeleteItem> {
        val resolver = context.contentResolver
        val targetMap = linkedMapOf<String, Pair<Uri, MutableList<String>>>()

        // 1. Primary exact match via SQLite synced_media SHA-256 index
        val keys = db.findLocalKeysBySha256(shaLower)
        for (k in keys) {
            val parts = k.split('_')
            if (parts.size < 4) continue
            val prefix = parts[0]
            if (prefix != "i" && prefix != "v") continue
            val id = parts[1].toLongOrNull() ?: continue
            val coll = if (prefix == "v") MediaStore.Video.Media.EXTERNAL_CONTENT_URI else MediaStore.Images.Media.EXTERNAL_CONTENT_URI
            val uri = ContentUris.withAppendedId(coll, id)
            if (doesMediaUriExist(context, uri)) {
                val us = uri.toString()
                val existing = targetMap[us]
                if (existing != null) existing.second.add(k)
                else targetMap[us] = Pair(uri, mutableListOf(k))
            } else {
                db.deleteByLocalKey(k)
            }
        }

        // 2. Fallback for legacy pre-SQLite entries (sha256 == ""): strict DISPLAY_NAME + SIZE exact match
        if (targetMap.isEmpty() && origName.isNotEmpty() && sizeBytes > 0L && hasMediaPermission(context)) {
            val coll = if (isVideo) MediaStore.Video.Media.EXTERNAL_CONTENT_URI else MediaStore.Images.Media.EXTERNAL_CONTENT_URI
            val sel = "${MediaStore.MediaColumns.DISPLAY_NAME} = ? AND ${MediaStore.MediaColumns.SIZE} = ?"
            try {
                resolver.query(
                    coll,
                    arrayOf(MediaStore.MediaColumns._ID, MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DATE_MODIFIED),
                    sel,
                    arrayOf(origName, sizeBytes.toString()),
                    null
                )?.use { c ->
                    while (c.moveToNext()) {
                        val id = c.getLong(0)
                        val sz = c.getLong(1)
                        val mod = c.getLong(2)
                        val uri = ContentUris.withAppendedId(coll, id)
                        val lk = "${if (isVideo) "v" else "i"}_${id}_${sz}_$mod"
                        targetMap[uri.toString()] = Pair(uri, mutableListOf(lk))
                    }
                }
            } catch (_: Exception) {}
        }

        val needConsent = mutableListOf<PendingDeleteItem>()
        for ((uriStr, pair) in targetMap) {
            val (uri, lkList) = pair
            try {
                val rows = resolver.delete(uri, null, null)
                if (rows > 0 || !doesMediaUriExist(context, uri)) {
                    for (lk in lkList) db.deleteByLocalKey(lk)
                }
            } catch (e: SecurityException) {
                needConsent.add(
                    PendingDeleteItem(
                        opId = opId,
                        uriStr = uriStr,
                        sha256 = shaLower,
                        displayName = origName,
                        localKeys = lkList,
                        recoverableSender = Build.VERSION.SDK_INT == Build.VERSION_CODES.Q && e is RecoverableSecurityException
                    )
                )
            } catch (_: Exception) {}
        }
        return needConsent
    }

    fun doesMediaUriExist(context: Context, uri: Uri): Boolean {
        return try {
            context.contentResolver.query(uri, arrayOf(MediaStore.MediaColumns._ID), null, null, null)
                ?.use { it.moveToFirst() } ?: false
        } catch (_: Exception) {
            false
        }
    }

    fun getPendingPhoneDeletes(context: Context): List<PendingDeleteItem> {
        synchronized(pendingDeletesLock) {
            val raw = PcOutboxSyncEngine.prefs(context).getString(KEY_PENDING_PHONE_DELETES, "[]") ?: "[]"
            val list = mutableListOf<PendingDeleteItem>()
            try {
                val arr = JSONArray(raw)
                for (i in 0 until arr.length()) {
                    val o = arr.optJSONObject(i) ?: continue
                    val lkArr = o.optJSONArray("local_keys")
                    val lks = mutableListOf<String>()
                    if (lkArr != null) {
                        for (j in 0 until lkArr.length()) lks.add(lkArr.optString(j, ""))
                    }
                    val opId = o.optString("op_id", "")
                    val uriStr = o.optString("uri", "")
                    if (opId.isNotEmpty() && uriStr.isNotEmpty()) {
                        list.add(
                            PendingDeleteItem(
                                opId = opId,
                                uriStr = uriStr,
                                sha256 = o.optString("sha256", ""),
                                displayName = o.optString("display_name", "item"),
                                localKeys = lks.filter { it.isNotEmpty() },
                                recoverableSender = o.optBoolean("recoverable", false)
                            )
                        )
                    }
                }
            } catch (_: Exception) {}
            return list
        }
    }

    private fun savePendingPhoneDeletes(context: Context, list: List<PendingDeleteItem>) {
        synchronized(pendingDeletesLock) {
            val arr = JSONArray()
            for (item in list) {
                val lkArr = JSONArray()
                item.localKeys.forEach { lkArr.put(it) }
                arr.put(
                    JSONObject()
                        .put("op_id", item.opId)
                        .put("uri", item.uriStr)
                        .put("sha256", item.sha256)
                        .put("display_name", item.displayName)
                        .put("local_keys", lkArr)
                        .put("recoverable", item.recoverableSender)
                )
            }
            PcOutboxSyncEngine.prefs(context).edit().putString(KEY_PENDING_PHONE_DELETES, arr.toString()).apply()
        }
    }

    private fun appendPendingPhoneDeletes(context: Context, items: List<PendingDeleteItem>) {
        val current = getPendingPhoneDeletes(context).toMutableList()
        val seenUris = current.map { "${it.opId}|${it.uriStr}" }.toMutableSet()
        for (it in items) {
            if (seenUris.add("${it.opId}|${it.uriStr}")) {
                current.add(it)
            }
        }
        savePendingPhoneDeletes(context, current)
    }

    fun filterExistingPendingDeletes(context: Context): List<PendingDeleteItem> {
        val all = getPendingPhoneDeletes(context)
        if (all.isEmpty()) return emptyList()
        val alive = mutableListOf<PendingDeleteItem>()
        val deadOps = mutableListOf<PendingDeleteItem>()
        for (it in all) {
            val u = try { Uri.parse(it.uriStr) } catch (_: Exception) { null }
            if (u != null && doesMediaUriExist(context, u)) alive.add(it)
            else deadOps.add(it)
        }
        if (deadOps.isNotEmpty()) {
            savePendingPhoneDeletes(context, alive)
            val aliveOpIds = alive.map { it.opId }.toSet()
            val doneOpIds = deadOps.map { it.opId }.distinct().filter { !aliveOpIds.contains(it) }
            if (doneOpIds.isNotEmpty()) {
                opsExecutor.execute {
                    val db = getDb(context)
                    deadOps.forEach { d ->
                        d.localKeys.forEach { db.deleteByLocalKey(it) }
                        if (d.sha256.isNotEmpty()) db.deleteBySha256(d.sha256)
                    }
                    val ctrl = PcOutboxSyncEngine.getSharedControlClient(context)
                    val base = PcOutboxSyncEngine.getBaseUrl(context)
                    doneOpIds.forEach { ackPcOp(ctrl, base, it, "done") }
                }
            }
        }
        return alive
    }

    fun onPendingDeletesConfirmed(context: Context, items: List<PendingDeleteItem>) {
        val appCtx = context.applicationContext
        val doneKeys = items.map { "${it.opId}|${it.uriStr}" }.toSet()
        val remaining = getPendingPhoneDeletes(appCtx).filterNot { doneKeys.contains("${it.opId}|${it.uriStr}") }
        savePendingPhoneDeletes(appCtx, remaining)
        cancelPendingDeleteNotification(appCtx)
        opsExecutor.execute {
            val db = getDb(appCtx)
            val remOpIds = remaining.map { it.opId }.toSet()
            val opIdsToAck = linkedSetOf<String>()
            for (it in items) {
                it.localKeys.forEach { lk -> db.deleteByLocalKey(lk) }
                if (it.sha256.isNotEmpty()) db.deleteBySha256(it.sha256)
                if (!remOpIds.contains(it.opId)) opIdsToAck.add(it.opId)
            }
            val ctrl = PcOutboxSyncEngine.getSharedControlClient(appCtx)
            val base = PcOutboxSyncEngine.getBaseUrl(appCtx)
            opIdsToAck.forEach { ackPcOp(ctrl, base, it, "done") }
            if (items.isNotEmpty()) saveStatus(appCtx, "Deleted ${items.size} item(s) from phone (synced with PC)")
        }
    }

    fun onPendingDeletesDeclined(context: Context, items: List<PendingDeleteItem>) {
        val appCtx = context.applicationContext
        val keys = items.map { "${it.opId}|${it.uriStr}" }.toSet()
        val remaining = getPendingPhoneDeletes(appCtx).filterNot { keys.contains("${it.opId}|${it.uriStr}") }
        savePendingPhoneDeletes(appCtx, remaining)
        cancelPendingDeleteNotification(appCtx)
        opsExecutor.execute {
            val remOpIds = remaining.map { it.opId }.toSet()
            val opIdsToAck = items.map { it.opId }.distinct().filterNot { remOpIds.contains(it) }
            val ctrl = PcOutboxSyncEngine.getSharedControlClient(appCtx)
            val base = PcOutboxSyncEngine.getBaseUrl(appCtx)
            opIdsToAck.forEach { ackPcOp(ctrl, base, it, "skipped") }
        }
    }

    private fun ackPcOp(client: OkHttpClient, baseUrl: String, opId: String, status: String) {
        try {
            val body = JSONObject()
                .put("op_id", opId)
                .put("status", status)
                .toString()
                .toRequestBody("application/json".toMediaType())
            client.newCall(Request.Builder().url("$baseUrl/api/vault/ops/ack").post(body).build())
                .execute().close()
        } catch (_: Exception) {}
    }

    private fun showPendingDeleteNotification(context: Context, count: Int) {
        try {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && nm.getNotificationChannel(PcOutboxSyncEngine.CHANNEL_DONE_ID) == null) {
                nm.createNotificationChannel(
                    NotificationChannel(
                        PcOutboxSyncEngine.CHANNEL_DONE_ID,
                        "Files Received from PC",
                        NotificationManager.IMPORTANCE_DEFAULT
                    )
                )
            }
            val i = Intent(context, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
                putExtra(EXTRA_PROMPT_VAULT_DELETES, true)
            }
            val pi = PendingIntent.getActivity(
                context, DELETE_CONSENT_NOTIF_ID, i,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val notif = NotificationCompat.Builder(context, PcOutboxSyncEngine.CHANNEL_DONE_ID)
                .setSmallIcon(R.drawable.ic_download)
                .setContentTitle("PC Gallery deleted $count item(s)")
                .setContentText("Tap to confirm removing them from your phone")
                .setAutoCancel(true)
                .setContentIntent(pi)
                .build()
            nm.notify(DELETE_CONSENT_NOTIF_ID, notif)
        } catch (_: Exception) {}
    }

    private fun cancelPendingDeleteNotification(context: Context) {
        try {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
            nm?.cancel(DELETE_CONSENT_NOTIF_ID)
        } catch (_: Exception) {}
    }

    private fun sanitizeFileName(raw: String): String {
        val base = raw.substringAfterLast('/').substringAfterLast('\\')
            .replace(Regex("[<>:\"/\\\\|?*\\u0000-\\u001F]"), "_")
            .trim()
        return if (base.isEmpty() || base == "." || base == "..") "vault_${System.currentTimeMillis()}.jpg" else base
    }

    private fun sanitizeAlbumName(raw: String): String {
        val clean = raw.replace(Regex("[<>:\"/\\\\|?*\\u0000-\\u001F]"), " ")
            .replace("..", "")
            .trim()
            .take(40)
        return if (clean.isEmpty()) "From PC" else clean
    }

    private fun isVideoFileName(name: String): Boolean {
        val ext = name.substringAfterLast('.', "").lowercase(Locale.US)
        return ext in setOf("mp4", "mkv", "mov", "avi", "webm", "flv", "wmv", "3gp", "m4v", "ts", "mts")
    }

    private fun guessMimeType(name: String, isVideo: Boolean): String {
        return when (name.substringAfterLast('.', "").lowercase(Locale.US)) {
            "jpg", "jpeg" -> "image/jpeg"
            "png" -> "image/png"
            "webp" -> "image/webp"
            "gif" -> "image/gif"
            "bmp" -> "image/bmp"
            "heic" -> "image/heic"
            "heif" -> "image/heif"
            "avif" -> "image/avif"
            "mp4", "m4v" -> "video/mp4"
            "mov" -> "video/quicktime"
            "mkv" -> "video/x-matroska"
            "webm" -> "video/webm"
            "avi" -> "video/x-msvideo"
            "3gp" -> "video/3gpp"
            else -> if (isVideo) "video/mp4" else "image/jpeg"
        }
    }
}
