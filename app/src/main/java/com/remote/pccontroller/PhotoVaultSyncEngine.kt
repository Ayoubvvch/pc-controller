package com.remote.pccontroller

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.MediaStore
import android.util.Base64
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
import java.io.IOException
import java.security.MessageDigest
import java.util.Collections
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

object PhotoVaultSyncEngine {

    private const val KEY_VAULT_AUTO_SYNC = "vault_auto_sync_enabled"
    private const val KEY_VAULT_SYNCED_KEYS = "vault_synced_keys_v1"
    private const val KEY_VAULT_LAST_COUNT = "vault_last_synced_count"
    private const val KEY_VAULT_LAST_TIME = "vault_last_sync_ts"
    private const val KEY_VAULT_DRIVE_LETTER = "vault_pc_drive_letter"
    private const val KEY_VAULT_LAST_STATUS = "vault_last_status_text"
    private const val MAX_ITEMS_PER_PASS = 80
    private const val MAX_TRACKED_KEYS = 4000
    private const val MIN_AUTO_SYNC_INTERVAL_MS = 120_000L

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

    private val syncExecutor = Executors.newSingleThreadExecutor()
    private val isSyncing = AtomicBoolean(false)
    @Volatile
    private var lastAttemptMs: Long = 0L

    fun isAutoSyncEnabled(context: Context): Boolean =
        PcOutboxSyncEngine.prefs(context).getBoolean(KEY_VAULT_AUTO_SYNC, false)

    fun setAutoSyncEnabled(context: Context, enabled: Boolean) {
        PcOutboxSyncEngine.prefs(context).edit().putBoolean(KEY_VAULT_AUTO_SYNC, enabled).apply()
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

    fun maybeTriggerAutoSync(context: Context, force: Boolean = false) {
        val appCtx = context.applicationContext
        if (!force && !isAutoSyncEnabled(appCtx)) return
        if (!hasMediaPermission(appCtx)) {
            if (force) saveStatus(appCtx, "Permission needed to read phone photos")
            return
        }
        if (PcOutboxSyncEngine.getAuthToken(appCtx).isNullOrEmpty()) return
        if (!PcOutboxSyncEngine.isLocalNetworkAvailable(appCtx)) return

        val now = System.currentTimeMillis()
        if (!force && (now - lastAttemptMs) < MIN_AUTO_SYNC_INTERVAL_MS) return
        if (!isSyncing.compareAndSet(false, true)) return

        lastAttemptMs = now
        syncExecutor.execute {
            try {
                runSyncPass(appCtx, force)
            } catch (e: Exception) {
                saveStatus(appCtx, "Sync paused: ${e.message ?: "error"}")
            } finally {
                isSyncing.set(false)
            }
        }
    }

    private fun runSyncPass(context: Context, manualTrigger: Boolean) {
        val ctrlClient = PcOutboxSyncEngine.buildAuthedClient(context, connectSec = 5, readSec = 12, writeSec = 15)
        val uploadClient = PcOutboxSyncEngine.buildAuthedClient(context, connectSec = 10, readSec = 60, writeSec = 0)
        val baseUrl = PcOutboxSyncEngine.getBaseUrl(context)

        // 1. Check PC vault status
        val statusReq = Request.Builder().url("$baseUrl/api/vault/status").get().build()
        val vaultStatus = try {
            ctrlClient.newCall(statusReq).execute().use { resp ->
                if (!resp.isSuccessful || resp.body == null) return
                JSONObject(resp.body!!.string())
            }
        } catch (_: Exception) {
            return
        }

        val driveLetter = vaultStatus.optString("drive_letter", "P").ifEmpty { "P" }
        val pcEnabled = vaultStatus.optBoolean("enabled", false)
        val syncVideos = vaultStatus.optBoolean("sync_videos", true)
        val pcTotal = vaultStatus.optInt("total_count", 0)
        PcOutboxSyncEngine.prefs(context).edit().putString(KEY_VAULT_DRIVE_LETTER, driveLetter).apply()

        if (!pcEnabled && !manualTrigger) {
            saveStatus(context, "Turn ON Drive $driveLetter: inside PC Controller first")
            return
        }

        // 2. Load tracked local keys
        val syncedKeys = loadSyncedKeys(context)
        val candidates = mutableListOf<LocalMediaItem>()
        collectMedia(context, isVideo = false, syncedKeys = syncedKeys, outList = candidates, limit = MAX_ITEMS_PER_PASS)
        if (syncVideos && candidates.size < MAX_ITEMS_PER_PASS) {
            val allowVideoPerm = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.checkSelfPermission(Manifest.permission.READ_MEDIA_VIDEO) == PackageManager.PERMISSION_GRANTED
            } else {
                hasMediaPermission(context)
            }
            if (allowVideoPerm) {
                collectMedia(context, isVideo = true, syncedKeys = syncedKeys, outList = candidates, limit = MAX_ITEMS_PER_PASS - candidates.size)
            }
        }

        if (candidates.isEmpty()) {
            saveStatus(context, "Up to date • $pcTotal item(s) in $driveLetter:\\")
            return
        }

        saveStatus(context, "Checking ${candidates.size} new item(s)...")

        // 3. Compute SHA-256 for candidate items and deduplicate against PC index in one batch
        val hashByItem = mutableListOf<Pair<LocalMediaItem, String>>()
        val hashArray = JSONArray()
        for (item in candidates) {
            val sha = computeUriSha256(context, item.uri) ?: continue
            hashByItem.add(Pair(item, sha))
            hashArray.put(sha)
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

            if (existingSet.contains(sha.lowercase())) {
                syncedKeys.add(item.localKey)
                skipped++
                continue
            }

            saveStatus(context, "Backing up ${uploaded + 1}/${hashByItem.size - skipped} -> $driveLetter:\\")
            val ok = uploadItemToVault(context, uploadClient, baseUrl, item, sha, deviceB64)
            if (ok) {
                syncedKeys.add(item.localKey)
                uploaded++
                if ((uploaded + skipped) % 10 == 0) {
                    saveSyncedKeys(context, syncedKeys)
                }
            }
        }

        saveSyncedKeys(context, syncedKeys)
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
        isVideo: Boolean,
        syncedKeys: Set<String>,
        outList: MutableList<LocalMediaItem>,
        limit: Int
    ) {
        if (limit <= 0) return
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

                    val modSec = if (idxMod >= 0) c.getLong(idxMod) else 0L
                    val localKey = "${if (isVideo) "v" else "i"}_${id}_${size}_$modSec"
                    if (syncedKeys.contains(localKey)) continue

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

    private fun loadSyncedKeys(context: Context): MutableSet<String> {
        val raw = PcOutboxSyncEngine.prefs(context).getString(KEY_VAULT_SYNCED_KEYS, "") ?: ""
        val set = Collections.synchronizedSet(LinkedHashSet<String>())
        if (raw.isNotEmpty()) {
            raw.split('\n').forEach { if (it.isNotBlank()) set.add(it) }
        }
        return set
    }

    private fun saveSyncedKeys(context: Context, keys: Set<String>) {
        val list = keys.toList()
        val trimmed = if (list.size > MAX_TRACKED_KEYS) list.subList(list.size - MAX_TRACKED_KEYS, list.size) else list
        PcOutboxSyncEngine.prefs(context).edit()
            .putString(KEY_VAULT_SYNCED_KEYS, trimmed.joinToString("\n"))
            .apply()
    }

    private fun saveStatus(context: Context, text: String) {
        PcOutboxSyncEngine.prefs(context).edit().putString(KEY_VAULT_LAST_STATUS, text).apply()
    }
}
