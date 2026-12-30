package com.remote.pccontroller

import android.app.AlertDialog
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.text.InputType
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.Toast
import androidx.biometric.BiometricManager
import androidx.biometric.BiometricPrompt
import androidx.core.content.ContextCompat
import androidx.fragment.app.FragmentActivity
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONObject
import java.io.IOException
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

object RemoteUnlockHelper {

    data class UnlockStatus(
        val ok: Boolean,
        val locked: Boolean,
        val sessionState: String,
        val configured: Boolean,
        val providerInstalled: Boolean,
        val providerConnected: Boolean,
        val serviceMode: Boolean,
        val username: String,
        val domain: String,
        val challenge: String,
        val serverTime: Long,
        val error: String = ""
    )

    private val mainHandler = Handler(Looper.getMainLooper())

    fun hmacSha256Hex(key: String, data: String): String {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        val digest = mac.doFinal(data.toByteArray(Charsets.UTF_8))
        val sb = StringBuilder(digest.size * 2)
        for (b in digest) sb.append(String.format("%02x", b))
        return sb.toString()
    }

    fun fetchStatus(
        client: OkHttpClient,
        baseUrl: String,
        callback: (UnlockStatus) -> Unit
    ) {
        val req = Request.Builder().url("$baseUrl/api/unlock/status").get().build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                mainHandler.post {
                    callback(
                        UnlockStatus(
                            ok = false, locked = false, sessionState = "unknown",
                            configured = false, providerInstalled = false, providerConnected = false,
                            serviceMode = false, username = "", domain = ".",
                            challenge = "", serverTime = 0L,
                            error = e.message ?: "Network error"
                        )
                    )
                }
            }

            override fun onResponse(call: Call, response: Response) {
                val body = response.body?.string() ?: ""
                val ok = response.isSuccessful
                response.close()
                if (!ok) {
                    mainHandler.post {
                        callback(
                            UnlockStatus(
                                ok = false, locked = false, sessionState = "unknown",
                                configured = false, providerInstalled = false, providerConnected = false,
                                serviceMode = false, username = "", domain = ".",
                                challenge = "", serverTime = 0L,
                                error = "Server returned HTTP ${response.code}"
                            )
                        )
                    }
                    return
                }
                try {
                    val j = JSONObject(body)
                    val st = UnlockStatus(
                        ok = true,
                        locked = j.optBoolean("locked", false),
                        sessionState = j.optString("session_state", "unknown"),
                        configured = j.optBoolean("configured", false),
                        providerInstalled = j.optBoolean("provider_installed", false),
                        providerConnected = j.optBoolean("provider_connected", false),
                        serviceMode = j.optBoolean("service_mode", false),
                        username = j.optString("username", ""),
                        domain = j.optString("domain", "."),
                        challenge = j.optString("challenge", ""),
                        serverTime = j.optLong("server_time", System.currentTimeMillis() / 1000L)
                    )
                    mainHandler.post { callback(st) }
                } catch (e: Exception) {
                    mainHandler.post {
                        callback(
                            UnlockStatus(
                                ok = false, locked = false, sessionState = "unknown",
                                configured = false, providerInstalled = false, providerConnected = false,
                                serviceMode = false, username = "", domain = ".",
                                challenge = "", serverTime = 0L,
                                error = "Invalid status response"
                            )
                        )
                    }
                }
            }
        })
    }

    fun startUnlockFlow(
        activity: FragmentActivity,
        client: OkHttpClient,
        baseUrl: String,
        authToken: String,
        onDone: (Boolean, String) -> Unit
    ) {
        if (authToken.isEmpty()) {
            onDone(false, "Pair your phone with the PC first.")
            return
        }
        Toast.makeText(activity, "Checking PC lock state...", Toast.LENGTH_SHORT).show()
        fetchStatus(client, baseUrl) { status ->
            if (!status.ok) {
                onDone(false, "Cannot reach PC unlock service: ${status.error}")
                return@fetchStatus
            }
            if (!status.locked && status.sessionState == "unlocked") {
                onDone(true, "PC is already unlocked!")
                return@fetchStatus
            }
            if (!status.providerInstalled) {
                onDone(false, "Windows Credential Provider DLL not installed (install PCController MSI v5.0).")
                return@fetchStatus
            }

            val prefs = activity.getSharedPreferences("pc_remote_prefs", Context.MODE_PRIVATE)
            val requireBiometric = prefs.getBoolean("unlock_require_biometric", false)

            val proceedWithUnlock = {
                if (status.configured) {
                    sendSignedUnlock(client, baseUrl, authToken, status, null, null, onDone)
                } else {
                    promptOneTimePassword(activity, status) { pwd, usr ->
                        if (pwd != null) {
                            sendSignedUnlock(client, baseUrl, authToken, status, pwd, usr, onDone)
                        }
                    }
                }
            }

            if (!requireBiometric) {
                // Instant 1-tap unlock from paired phone (no phone PIN/fingerprint prompt)
                proceedWithUnlock()
            } else {
                verifyBiometricOrFallback(activity, onSuccess = proceedWithUnlock, onCancel = { msg ->
                    onDone(false, msg)
                })
            }
        }
    }

    private fun verifyBiometricOrFallback(
        activity: FragmentActivity,
        onSuccess: () -> Unit,
        onCancel: (String) -> Unit
    ) {
        val manager = BiometricManager.from(activity)
        val authenticators = BiometricManager.Authenticators.BIOMETRIC_STRONG or
            BiometricManager.Authenticators.DEVICE_CREDENTIAL
        val canAuth = manager.canAuthenticate(authenticators)
        if (canAuth != BiometricManager.BIOMETRIC_SUCCESS) {
            // No lock/biometric enrolled on phone -> confirm explicitly via dialog
            AlertDialog.Builder(activity)
                .setTitle("Unlock PC")
                .setMessage("Send signed unlock command to your PC now?")
                .setPositiveButton("Unlock") { _, _ -> onSuccess() }
                .setNegativeButton("Cancel") { _, _ -> onCancel("Unlock cancelled.") }
                .show()
            return
        }

        val executor = ContextCompat.getMainExecutor(activity)
        val prompt = BiometricPrompt(activity, executor, object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult) {
                onSuccess()
            }

            override fun onAuthenticationError(errorCode: Int, errString: CharSequence) {
                onCancel(errString.toString())
            }

            override fun onAuthenticationFailed() {
                // System keeps prompt open for retry
            }
        })

        val info = BiometricPrompt.PromptInfo.Builder()
            .setTitle("Unlock PC")
            .setSubtitle("Verify identity to unlock your Windows PC")
            .setAllowedAuthenticators(authenticators)
            .build()
        prompt.authenticate(info)
    }

    private fun promptOneTimePassword(
        context: Context,
        status: UnlockStatus,
        callback: (String?, String?) -> Unit
    ) {
        val pad = (16 * context.resources.displayMetrics.density).toInt()
        val layout = LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad / 2, pad, 0)
        }
        val etUser = EditText(context).apply {
            hint = "Windows username"
            setText(if (status.username.isNotEmpty()) status.username else "chyad")
        }
        val etPass = EditText(context).apply {
            hint = "Windows password (one-time, never saved)"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
        }
        layout.addView(etUser)
        layout.addView(etPass)

        AlertDialog.Builder(context)
            .setTitle("One-Time PC Unlock")
            .setMessage("Tip: Save your password once in PC Tray -> 'Remote Unlock Setup' for instant 1-tap unlock.\n\nIf you use a Microsoft Account + Windows Hello PIN, enter your Microsoft Account PASSWORD (not the PIN):")
            .setView(layout)
            .setPositiveButton("Unlock") { _, _ ->
                callback(etPass.text.toString(), etUser.text.toString().trim())
            }
            .setNegativeButton("Cancel") { _, _ ->
                callback(null, null)
            }
            .show()
    }

    private fun sendSignedUnlock(
        client: OkHttpClient,
        baseUrl: String,
        authToken: String,
        status: UnlockStatus,
        oneTimePassword: String?,
        oneTimeUser: String?,
        onDone: (Boolean, String) -> Unit
    ) {
        val ts = if (status.serverTime > 0L) status.serverTime else (System.currentTimeMillis() / 1000L)
        val sig = hmacSha256Hex(authToken, "${status.challenge}:$ts:unlock")

        val json = JSONObject().apply {
            put("nonce", status.challenge)
            put("timestamp", ts)
            put("signature", sig)
            if (!oneTimePassword.isNullOrEmpty()) {
                put("password", oneTimePassword)
                if (!oneTimeUser.isNullOrEmpty()) put("username", oneTimeUser)
                put("domain", status.domain.ifEmpty { "." })
            }
        }
        val body = json.toString().toRequestBody("application/json".toMediaType())
        val req = Request.Builder().url("$baseUrl/api/unlock/request").post(body).build()
        client.newCall(req).enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                mainHandler.post { onDone(false, "Unlock request failed: ${e.message}") }
            }

            override fun onResponse(call: Call, response: Response) {
                val respText = response.body?.string() ?: ""
                response.close()
                try {
                    val j = JSONObject(respText)
                    val unlocked = j.optBoolean("unlocked", false)
                    val msg = j.optString("message", if (unlocked) "PC unlocked!" else "Unlock failed.")
                    mainHandler.post { onDone(unlocked, msg) }
                } catch (_: Exception) {
                    mainHandler.post { onDone(false, "Unexpected response (HTTP ${response.code})") }
                }
            }
        })
    }
}
