package com.remote.pccontroller

import android.Manifest
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothClass
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothSocket
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.Build
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

data class PairedBtDevice(
    val name: String,
    val address: String,
    val isComputer: Boolean,
    val typeLabel: String
)

object BluetoothTunnelManager {

    const val SERVICE_UUID_STR = "e7b4c2d0-8f3a-4b1e-9a5d-0c6f2e8b4d71"
    val SERVICE_UUID: UUID = UUID.fromString(SERVICE_UUID_STR)

    const val PREF_BT_MAC = "bt_pc_mac"
    const val PREF_BT_NAME = "bt_pc_name"
    const val PREF_BT_CHANNEL = "bt_pc_channel"

    private val HANDSHAKE_MAGIC = byteArrayOf(0x50, 0x43, 0x42, 0x01)
    private const val FRAME_OPEN: Byte = 1
    private const val FRAME_DATA: Byte = 2
    private const val FRAME_CLOSE: Byte = 3
    private const val FRAME_RESET: Byte = 4
    private const val FRAME_WINDOW: Byte = 5
    private const val FRAME_PING: Byte = 6
    private const val FRAME_PONG: Byte = 7
    private const val FRAME_BYE: Byte = 8

    private const val INITIAL_WINDOW = 65536
    private const val MAX_DATA_CHUNK = 8192
    private const val WINDOW_UPDATE_THRESHOLD = 16384
    private const val MAX_FRAME_LEN = 65536
    private const val CONNECT_TIMEOUT_MS = 10_000L
    private const val ATTEMPT_TIMEOUT_MS = 6_500L

    private val proxyLock = Any()
    private val connectLock = Any()
    private val proxyExecutor = Executors.newCachedThreadPool { r ->
        Thread(r, "BtHttpProxyWorker").apply { isDaemon = true }
    }

    @Volatile
    private var proxyServer: ServerSocket? = null
    @Volatile
    private var proxyPort: Int = 0
    @Volatile
    private var activeSession: BtMuxSession? = null
    @Volatile
    private var lastError: String = ""
    @Volatile
    private var stateReceiver: BroadcastReceiver? = null
    @Volatile
    private var stateReceiverCtx: Context? = null
    @Volatile
    private var lastConnectFailMs: Long = 0L

    fun getLastError(): String = lastError

    fun getSavedMac(context: Context): String =
        PcOutboxSyncEngine.prefs(context).getString(PREF_BT_MAC, "") ?: ""

    fun getSavedName(context: Context): String =
        PcOutboxSyncEngine.prefs(context).getString(PREF_BT_NAME, "") ?: ""

    fun getSavedChannel(context: Context): Int =
        PcOutboxSyncEngine.prefs(context).getInt(PREF_BT_CHANNEL, 0)

    fun saveLastChannel(context: Context, channel: Int) {
        if (channel in 1..30) {
            val prev = getSavedChannel(context)
            if (prev != channel) {
                PcOutboxSyncEngine.prefs(context).edit()
                    .putInt(PREF_BT_CHANNEL, channel)
                    .apply()
            }
        }
    }

    fun saveTargetDevice(context: Context, mac: String, name: String) {
        val prev = getSavedMac(context)
        PcOutboxSyncEngine.prefs(context).edit()
            .putString(PREF_BT_MAC, mac.trim())
            .putString(PREF_BT_NAME, name.trim())
            .apply()
        if (!prev.equals(mac.trim(), ignoreCase = true)) {
            disconnect()
        }
    }

    fun clearTargetDevice(context: Context) {
        PcOutboxSyncEngine.prefs(context).edit()
            .remove(PREF_BT_MAC)
            .remove(PREF_BT_NAME)
            .remove(PREF_BT_CHANNEL)
            .apply()
        disconnect()
    }

    fun hasConnectPermission(context: Context): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    private fun getAdapter(context: Context): BluetoothAdapter? {
        return try {
            val bm = context.applicationContext.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
            bm?.adapter
        } catch (_: Exception) {
            null
        }
    }

    fun isAdapterSupported(context: Context): Boolean = getAdapter(context) != null

    fun isAdapterEnabled(context: Context): Boolean {
        return try {
            getAdapter(context)?.isEnabled == true
        } catch (_: SecurityException) {
            false
        } catch (_: Exception) {
            false
        }
    }

    fun isConfigured(context: Context): Boolean = getSavedMac(context).isNotBlank()

    fun isReadyToAttempt(context: Context): Boolean {
        return isConfigured(context) && hasConnectPermission(context) && isAdapterEnabled(context)
    }

    fun isConnected(): Boolean {
        val s = activeSession
        return s != null && !s.isDisposed()
    }

    fun getPairedDevices(context: Context): List<PairedBtDevice> {
        if (!hasConnectPermission(context)) return emptyList()
        val adapter = getAdapter(context) ?: return emptyList()
        return try {
            val bonded = adapter.bondedDevices ?: return emptyList()
            bonded.map { dev ->
                val safeName = try { dev.name } catch (_: SecurityException) { null }
                val btClass = try { dev.bluetoothClass?.majorDeviceClass } catch (_: SecurityException) { null }
                val isPc = btClass == BluetoothClass.Device.Major.COMPUTER
                val typeLabel = when (btClass) {
                    BluetoothClass.Device.Major.COMPUTER -> "💻 PC"
                    BluetoothClass.Device.Major.PHONE -> "📱 Phone"
                    BluetoothClass.Device.Major.AUDIO_VIDEO -> "🎧 Audio"
                    BluetoothClass.Device.Major.PERIPHERAL -> "⌨️ Peripheral"
                    else -> "ᛒ Device"
                }
                PairedBtDevice(
                    name = if (!safeName.isNullOrBlank()) safeName else dev.address,
                    address = dev.address,
                    isComputer = isPc,
                    typeLabel = typeLabel
                )
            }.sortedWith(compareByDescending<PairedBtDevice> { it.isComputer }.thenBy { it.name.lowercase() })
        } catch (_: SecurityException) {
            emptyList()
        } catch (_: Exception) {
            emptyList()
        }
    }

    fun ensureProxyStarted(context: Context): Int {
        val existing = proxyPort
        val srv = proxyServer
        if (existing > 0 && srv != null && !srv.isClosed) return existing

        val appCtx = context.applicationContext
        synchronized(proxyLock) {
            if (proxyPort > 0 && proxyServer != null && proxyServer?.isClosed == false) {
                return proxyPort
            }
            val ss = ServerSocket(0, 50, InetAddress.getByName("127.0.0.1"))
            proxyServer = ss
            proxyPort = ss.localPort
            Thread({
                runProxyAcceptLoop(appCtx, ss)
            }, "BtHttpProxyAccept").apply {
                isDaemon = true
                start()
            }
            return proxyPort
        }
    }

    fun getProxyBaseUrl(context: Context): String {
        val port = ensureProxyStarted(context)
        return "http://127.0.0.1:$port"
    }

    fun registerStateReceiver(context: Context, onStateEvent: (Boolean) -> Unit) {
        val appCtx = context.applicationContext
        if (stateReceiver != null) return
        try {
            val rx = object : BroadcastReceiver() {
                override fun onReceive(ctx: Context, intent: Intent?) {
                    when (intent?.action) {
                        BluetoothAdapter.ACTION_STATE_CHANGED -> {
                            val st = intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, BluetoothAdapter.ERROR)
                            if (st == BluetoothAdapter.STATE_OFF || st == BluetoothAdapter.STATE_TURNING_OFF) {
                                disconnect()
                                onStateEvent(false)
                            } else if (st == BluetoothAdapter.STATE_ON) {
                                onStateEvent(true)
                            }
                        }
                        BluetoothDevice.ACTION_ACL_DISCONNECTED -> {
                            val dev = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                                intent.getParcelableExtra(BluetoothDevice.EXTRA_DEVICE, BluetoothDevice::class.java)
                            } else {
                                @Suppress("DEPRECATION")
                                intent.getParcelableExtra(BluetoothDevice.EXTRA_DEVICE)
                            }
                            val saved = getSavedMac(appCtx)
                            if (dev != null && saved.isNotEmpty() && dev.address.equals(saved, ignoreCase = true)) {
                                disconnect()
                                onStateEvent(false)
                            }
                        }
                        BluetoothDevice.ACTION_ACL_CONNECTED -> {
                            val dev = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                                intent.getParcelableExtra(BluetoothDevice.EXTRA_DEVICE, BluetoothDevice::class.java)
                            } else {
                                @Suppress("DEPRECATION")
                                intent.getParcelableExtra(BluetoothDevice.EXTRA_DEVICE)
                            }
                            val saved = getSavedMac(appCtx)
                            if (dev != null && saved.isNotEmpty() && dev.address.equals(saved, ignoreCase = true)) {
                                onStateEvent(true)
                            }
                        }
                    }
                }
            }
            val filter = IntentFilter().apply {
                addAction(BluetoothAdapter.ACTION_STATE_CHANGED)
                addAction(BluetoothDevice.ACTION_ACL_CONNECTED)
                addAction(BluetoothDevice.ACTION_ACL_DISCONNECTED)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                appCtx.registerReceiver(rx, filter, Context.RECEIVER_NOT_EXPORTED)
            } else {
                appCtx.registerReceiver(rx, filter)
            }
            stateReceiver = rx
            stateReceiverCtx = appCtx
        } catch (_: Exception) {}
    }

    fun unregisterStateReceiver() {
        try {
            val rx = stateReceiver ?: return
            stateReceiverCtx?.unregisterReceiver(rx)
        } catch (_: Exception) {
        } finally {
            stateReceiver = null
            stateReceiverCtx = null
        }
    }

    fun disconnect() {
        val s = activeSession
        activeSession = null
        if (s != null) {
            try { s.closeGracefully() } catch (_: Exception) {}
        }
    }

    fun ensureConnectedSync(context: Context, forceRetry: Boolean = false): BtMuxSession {
        val cur = activeSession
        if (cur != null && !cur.isDisposed()) return cur

        synchronized(connectLock) {
            val again = activeSession
            if (again != null && !again.isDisposed()) return again

            val appCtx = context.applicationContext
            val mac = getSavedMac(appCtx)
            if (mac.isBlank()) {
                lastError = "No paired PC selected"
                throw IOException(lastError)
            }
            if (!hasConnectPermission(appCtx)) {
                lastError = "Bluetooth permission required"
                throw IOException(lastError)
            }
            val adapter = getAdapter(appCtx)
            if (adapter == null) {
                lastError = "Bluetooth not supported on this phone"
                throw IOException(lastError)
            }
            if (!isAdapterEnabled(appCtx)) {
                lastError = "Phone Bluetooth is turned OFF"
                throw IOException(lastError)
            }

            if (!forceRetry) {
                val sinceFail = System.currentTimeMillis() - lastConnectFailMs
                if (lastConnectFailMs > 0L && sinceFail < 1500L) {
                    throw IOException(lastError.ifEmpty { "Bluetooth connect cooldown" })
                }
            }

            val device = try {
                adapter.getRemoteDevice(mac)
            } catch (e: Exception) {
                lastError = "Invalid Bluetooth MAC: $mac"
                lastConnectFailMs = System.currentTimeMillis()
                throw IOException(lastError, e)
            }

            try {
                adapter.cancelDiscovery()
            } catch (_: SecurityException) {
            } catch (_: Exception) {}

            val cachedChannel = getSavedChannel(appCtx)
            val attempts = mutableListOf<Pair<String, () -> BluetoothSocket>>()
            attempts.add("secure-uuid" to { device.createRfcommSocketToServiceRecord(SERVICE_UUID) })
            attempts.add("insecure-uuid" to { device.createInsecureRfcommSocketToServiceRecord(SERVICE_UUID) })
            if (cachedChannel in 1..30) {
                attempts.add("secure-ch$cachedChannel" to {
                    val m = device.javaClass.getMethod("createRfcommSocket", Int::class.javaPrimitiveType)
                    m.invoke(device, cachedChannel) as BluetoothSocket
                })
                attempts.add("insecure-ch$cachedChannel" to {
                    val m = device.javaClass.getMethod("createInsecureRfcommSocket", Int::class.javaPrimitiveType)
                    m.invoke(device, cachedChannel) as BluetoothSocket
                })
            }

            var lastEx: Exception? = null
            var handshakeMismatch = false
            var sawUnreachable = false
            for ((label, factory) in attempts) {
                var socket: BluetoothSocket? = null
                val connectDone = AtomicBoolean(false)
                var watchdog: Thread? = null
                try {
                    socket = factory()
                    val sockRef = socket
                    watchdog = Thread({
                        try {
                            Thread.sleep(ATTEMPT_TIMEOUT_MS)
                            if (!connectDone.get()) {
                                try { sockRef.close() } catch (_: Exception) {}
                            }
                        } catch (_: InterruptedException) {}
                    }, "BtConnectWatchdog-$label").apply {
                        isDaemon = true
                        start()
                    }

                    sockRef.connect()
                    connectDone.set(true)
                    watchdog.interrupt()

                    val out = sockRef.outputStream
                    val inp = sockRef.inputStream
                    out.write(HANDSHAKE_MAGIC)
                    out.flush()

                    val reply = ByteArray(4)
                    if (!readExact(inp, reply, 0, 4) ||
                        reply[0] != HANDSHAKE_MAGIC[0] || reply[1] != HANDSHAKE_MAGIC[1] ||
                        reply[2] != HANDSHAKE_MAGIC[2] || reply[3] != HANDSHAKE_MAGIC[3]
                    ) {
                        handshakeMismatch = true
                        throw IOException("PC did not answer with PC Controller BT handshake")
                    }

                    val session = BtMuxSession(sockRef, inp, out, mac) { dead ->
                        if (activeSession === dead) {
                            activeSession = null
                        }
                    }
                    activeSession = session
                    lastError = ""
                    lastConnectFailMs = 0L
                    session.startReader()
                    android.util.Log.i("BluetoothTunnel", "Connected to $mac via $label")
                    return session
                } catch (e: SecurityException) {
                    connectDone.set(true)
                    watchdog?.interrupt()
                    try { socket?.close() } catch (_: Exception) {}
                    lastError = "Bluetooth connect permission denied"
                    lastConnectFailMs = System.currentTimeMillis()
                    throw IOException(lastError, e)
                } catch (e: Exception) {
                    connectDone.set(true)
                    watchdog?.interrupt()
                    try { socket?.close() } catch (_: Exception) {}
                    lastEx = e
                    val msg = e.message ?: ""
                    if (msg.contains("read failed", ignoreCase = true) ||
                        msg.contains("Service discovery failed", ignoreCase = true) ||
                        msg.contains("socket closed", ignoreCase = true)
                    ) {
                        sawUnreachable = true
                    }
                    android.util.Log.w("BluetoothTunnel", "Attempt '$label' to $mac failed: $msg")
                }
            }

            if (sawUnreachable) {
                try { device.fetchUuidsWithSdp() } catch (_: SecurityException) {} catch (_: Exception) {}
            }

            val finalMsg = lastEx?.message ?: "Could not connect over Bluetooth"
            lastError = when {
                handshakeMismatch -> "PC did not answer with PC Controller BT handshake"
                sawUnreachable -> if (cachedChannel in 1..30) {
                    "PC Bluetooth unreachable (tried UUID + Ch $cachedChannel — verify PC BT is ON & paired)"
                } else {
                    "PC Bluetooth service unreachable (connect once on Wi-Fi to cache BT channel, or check PC BT)"
                }
                else -> finalMsg
            }
            lastConnectFailMs = System.currentTimeMillis()
            throw IOException(lastError, lastEx)
        }
    }

    private fun runProxyAcceptLoop(appCtx: Context, ss: ServerSocket) {
        while (!ss.isClosed) {
            val localSock = try {
                ss.accept()
            } catch (_: Exception) {
                break
            }
            proxyExecutor.execute {
                handleProxyClient(appCtx, localSock)
            }
        }
    }

    private fun handleProxyClient(appCtx: Context, localSock: Socket) {
        var muxStream: BtMuxStream? = null
        try {
            localSock.tcpNoDelay = true
            localSock.soTimeout = 0

            val session = try {
                ensureConnectedSync(appCtx)
            } catch (_: Exception) {
                try { localSock.close() } catch (_: Exception) {}
                return
            }

            val stream: BtMuxStream = try {
                session.openStream()
            } catch (_: Exception) {
                disconnect()
                val retrySession = ensureConnectedSync(appCtx, forceRetry = true)
                retrySession.openStream()
            }
            muxStream = stream
            val localIn = localSock.getInputStream()
            val localOut = localSock.getOutputStream()

            // Pump remote (PC) -> local (OkHttp) on a helper thread
            val downDone = AtomicBoolean(false)
            proxyExecutor.execute {
                val buf = ByteArray(16384)
                try {
                    while (true) {
                        val n = stream.read(buf, 0, buf.size)
                        if (n <= 0) break
                        localOut.write(buf, 0, n)
                        localOut.flush()
                    }
                    try { localSock.shutdownOutput() } catch (_: Exception) {}
                } catch (_: Exception) {
                    try { localSock.close() } catch (_: Exception) {}
                } finally {
                    downDone.set(true)
                    try { stream.closeRemoteDone() } catch (_: Exception) {}
                }
            }

            // Pump local (OkHttp) -> remote (PC) on current thread
            val upBuf = ByteArray(16384)
            try {
                while (true) {
                    val n = localIn.read(upBuf, 0, upBuf.size)
                    if (n <= 0) break
                    stream.write(upBuf, 0, n)
                }
                stream.closeWrite()
            } catch (_: Exception) {
                stream.reset()
                try { localSock.close() } catch (_: Exception) {}
            }

            // Wait briefly for download pump to finish if it is still delivering response
            if (!downDone.get()) {
                stream.awaitRemoteClosed(135_000L)
            }
        } catch (_: Exception) {
            try { muxStream?.reset() } catch (_: Exception) {}
        } finally {
            try { muxStream?.closeWrite() } catch (_: Exception) {}
            try { localSock.close() } catch (_: Exception) {}
        }
    }

    private fun readExact(inp: InputStream, buf: ByteArray, offset: Int, count: Int): Boolean {
        var got = 0
        while (got < count) {
            val n = inp.read(buf, offset + got, count - got)
            if (n <= 0) return false
            got += n
        }
        return true
    }

    private fun writeInt32BE(buf: ByteArray, offset: Int, value: Int) {
        buf[offset] = ((value ushr 24) and 0xFF).toByte()
        buf[offset + 1] = ((value ushr 16) and 0xFF).toByte()
        buf[offset + 2] = ((value ushr 8) and 0xFF).toByte()
        buf[offset + 3] = (value and 0xFF).toByte()
    }

    private fun readInt32BE(buf: ByteArray, offset: Int): Int {
        return ((buf[offset].toInt() and 0xFF) shl 24) or
            ((buf[offset + 1].toInt() and 0xFF) shl 16) or
            ((buf[offset + 2].toInt() and 0xFF) shl 8) or
            (buf[offset + 3].toInt() and 0xFF)
    }

    class BtMuxSession(
        private val socket: BluetoothSocket,
        private val inp: InputStream,
        private val out: OutputStream,
        val remoteMac: String,
        private val onDead: (BtMuxSession) -> Unit
    ) {
        private val writeLock = Any()
        private val disposed = AtomicBoolean(false)
        private val nextStreamId = AtomicInteger(1)
        private val streams = ConcurrentHashMap<Int, BtMuxStream>()

        fun isDisposed(): Boolean = disposed.get()

        fun startReader() {
            Thread({
                runReadLoop()
            }, "BtMuxReader-$remoteMac").apply {
                isDaemon = true
                start()
            }
        }

        fun openStream(): BtMuxStream {
            if (isDisposed()) throw IOException("Bluetooth session closed")
            val sid = nextStreamId.getAndIncrement() and 0x7FFFFFFF
            val id = if (sid == 0) nextStreamId.getAndIncrement() and 0x7FFFFFFF else sid
            val st = BtMuxStream(this, id)
            streams[id] = st
            if (!sendFrame(FRAME_OPEN, id, null, 0, 0)) {
                streams.remove(id)
                closeNow()
                throw IOException("Failed to open Bluetooth stream")
            }
            return st
        }

        fun sendFrame(type: Byte, streamId: Int, payload: ByteArray?, offset: Int, length: Int): Boolean {
            if (isDisposed()) return false
            val packet = ByteArray(9 + length)
            packet[0] = type
            writeInt32BE(packet, 1, streamId)
            writeInt32BE(packet, 5, length)
            if (length > 0 && payload != null) {
                System.arraycopy(payload, offset, packet, 9, length)
            }
            return try {
                synchronized(writeLock) {
                    if (isDisposed()) return false
                    out.write(packet)
                    out.flush()
                }
                true
            } catch (_: Exception) {
                closeNow()
                false
            }
        }

        fun sendWindowUpdate(streamId: Int, delta: Int) {
            if (delta <= 0) return
            val b = ByteArray(4)
            writeInt32BE(b, 0, delta)
            sendFrame(FRAME_WINDOW, streamId, b, 0, 4)
        }

        fun removeStreamIfBothClosed(streamId: Int, expected: BtMuxStream) {
            streams.remove(streamId, expected)
        }

        private fun runReadLoop() {
            val hdr = ByteArray(9)
            val payloadBuf = ByteArray(MAX_FRAME_LEN)
            try {
                while (!isDisposed()) {
                    if (!readExact(inp, hdr, 0, 9)) break
                    val type = hdr[0]
                    val streamId = readInt32BE(hdr, 1)
                    val len = readInt32BE(hdr, 5)
                    if (len < 0 || len > MAX_FRAME_LEN) break
                    if (len > 0 && !readExact(inp, payloadBuf, 0, len)) break

                    when (type) {
                        FRAME_PING -> {
                            if (!sendFrame(FRAME_PONG, 0, payloadBuf, 0, len)) break
                        }
                        FRAME_PONG -> Unit
                        FRAME_BYE -> break
                        FRAME_DATA -> {
                            val st = streams[streamId]
                            if (st != null) {
                                if (!st.onDataReceived(payloadBuf, 0, len)) {
                                    sendFrame(FRAME_RESET, streamId, null, 0, 0)
                                    st.onRemoteReset()
                                    removeStreamIfBothClosed(streamId, st)
                                }
                            } else {
                                sendFrame(FRAME_RESET, streamId, null, 0, 0)
                            }
                        }
                        FRAME_CLOSE -> {
                            val st = streams[streamId]
                            if (st != null) {
                                st.onRemoteClosed()
                                if (st.isLocalClosed()) removeStreamIfBothClosed(streamId, st)
                            }
                        }
                        FRAME_RESET -> {
                            val st = streams[streamId]
                            if (st != null) {
                                st.onRemoteReset()
                                removeStreamIfBothClosed(streamId, st)
                            }
                        }
                        FRAME_WINDOW -> {
                            if (len == 4) {
                                val delta = readInt32BE(payloadBuf, 0)
                                if (delta > 0) streams[streamId]?.onWindowCredit(delta)
                            }
                        }
                    }
                }
            } catch (_: Exception) {
            } finally {
                closeNow()
            }
        }

        fun closeGracefully() {
            if (!isDisposed()) {
                try { sendFrame(FRAME_BYE, 0, null, 0, 0) } catch (_: Exception) {}
            }
            closeNow()
        }

        fun closeNow() {
            if (!disposed.compareAndSet(false, true)) return
            try { socket.close() } catch (_: Exception) {}
            val all = ArrayList(streams.values)
            streams.clear()
            for (st in all) {
                try { st.onRemoteReset() } catch (_: Exception) {}
            }
            onDead(this)
        }
    }

    class BtMuxStream(
        private val session: BtMuxSession,
        private val streamId: Int
    ) {
        private val readLock = Object()
        private val ring = ByteArray(INITIAL_WINDOW)
        private var head = 0
        private var tail = 0
        private var count = 0
        private var unackedRead = 0
        @Volatile
        private var remoteClosed = false
        @Volatile
        private var resetFlag = false

        private val writeCreditLock = Object()
        private var sendCredit = INITIAL_WINDOW.toLong()
        @Volatile
        private var localClosed = false

        fun isLocalClosed(): Boolean = localClosed

        fun onDataReceived(src: ByteArray, offset: Int, length: Int): Boolean {
            if (length <= 0) return true
            synchronized(readLock) {
                if (resetFlag || remoteClosed) return true
                if (count + length > ring.size) return false
                val first = minOf(length, ring.size - tail)
                System.arraycopy(src, offset, ring, tail, first)
                val rem = length - first
                if (rem > 0) System.arraycopy(src, offset + first, ring, 0, rem)
                tail = (tail + length) % ring.size
                count += length
                readLock.notifyAll()
                return true
            }
        }

        fun onRemoteClosed() {
            synchronized(readLock) {
                remoteClosed = true
                readLock.notifyAll()
            }
        }

        fun onRemoteReset() {
            synchronized(readLock) {
                resetFlag = true
                remoteClosed = true
                readLock.notifyAll()
            }
            synchronized(writeCreditLock) {
                writeCreditLock.notifyAll()
            }
        }

        fun onWindowCredit(delta: Int) {
            synchronized(writeCreditLock) {
                sendCredit += delta.toLong()
                writeCreditLock.notifyAll()
            }
        }

        fun read(buffer: ByteArray, offset: Int, maxLen: Int): Int {
            if (maxLen <= 0) return 0
            var copied = 0
            var creditToSend = 0
            synchronized(readLock) {
                while (count == 0 && !remoteClosed && !resetFlag && !session.isDisposed()) {
                    try {
                        readLock.wait()
                    } catch (e: InterruptedException) {
                        throw IOException("Interrupted", e)
                    }
                }
                if (count == 0) {
                    if (resetFlag || session.isDisposed()) throw IOException("Bluetooth stream reset")
                    return -1
                }
                copied = minOf(maxLen, count)
                val first = minOf(copied, ring.size - head)
                System.arraycopy(ring, head, buffer, offset, first)
                val rem = copied - first
                if (rem > 0) System.arraycopy(ring, 0, buffer, offset + first, rem)
                head = (head + copied) % ring.size
                count -= copied

                if (!remoteClosed && !resetFlag) {
                    unackedRead += copied
                    if (unackedRead >= WINDOW_UPDATE_THRESHOLD) {
                        creditToSend = unackedRead
                        unackedRead = 0
                    }
                }
            }
            if (creditToSend > 0) {
                session.sendWindowUpdate(streamId, creditToSend)
            }
            return copied
        }

        fun write(buffer: ByteArray, offset: Int, length: Int) {
            var pos = offset
            var rem = length
            while (rem > 0) {
                val chunk: Int
                synchronized(writeCreditLock) {
                    while (sendCredit <= 0L && !resetFlag && !localClosed && !session.isDisposed()) {
                        try {
                            writeCreditLock.wait()
                        } catch (e: InterruptedException) {
                            throw IOException("Interrupted", e)
                        }
                    }
                    if (resetFlag || localClosed || session.isDisposed()) {
                        throw IOException("Bluetooth stream closed")
                    }
                    chunk = minOf(minOf(rem, MAX_DATA_CHUNK), sendCredit.toInt())
                    sendCredit -= chunk.toLong()
                }
                if (!session.sendFrame(FRAME_DATA, streamId, buffer, pos, chunk)) {
                    throw IOException("Bluetooth send failed")
                }
                pos += chunk
                rem -= chunk
            }
        }

        fun closeWrite() {
            if (localClosed) return
            synchronized(writeCreditLock) {
                if (localClosed) return
                localClosed = true
                writeCreditLock.notifyAll()
            }
            if (!session.isDisposed()) {
                session.sendFrame(FRAME_CLOSE, streamId, null, 0, 0)
            }
            if (remoteClosed) session.removeStreamIfBothClosed(streamId, this)
        }

        fun reset() {
            val shouldSend = !localClosed || !remoteClosed
            localClosed = true
            resetFlag = true
            remoteClosed = true
            synchronized(readLock) { readLock.notifyAll() }
            synchronized(writeCreditLock) { writeCreditLock.notifyAll() }
            if (shouldSend && !session.isDisposed()) {
                session.sendFrame(FRAME_RESET, streamId, null, 0, 0)
            }
            session.removeStreamIfBothClosed(streamId, this)
        }

        fun closeRemoteDone() {
            if (localClosed) session.removeStreamIfBothClosed(streamId, this)
        }

        fun awaitRemoteClosed(timeoutMs: Long) {
            val deadline = System.currentTimeMillis() + timeoutMs
            synchronized(readLock) {
                while (!remoteClosed && !resetFlag && !session.isDisposed()) {
                    val left = deadline - System.currentTimeMillis()
                    if (left <= 0L) break
                    try {
                        readLock.wait(left)
                    } catch (_: InterruptedException) {
                        break
                    }
                }
            }
        }
    }
}
