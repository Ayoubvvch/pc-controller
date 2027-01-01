using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PCControllerApp
{
    internal static class BluetoothServerEngine
    {
        public const string ServiceUuidString = "e7b4c2d0-8f3a-4b1e-9a5d-0c6f2e8b4d71";
        public static readonly Guid ServiceUuid = new Guid(ServiceUuidString);

        private const int AF_BTH = 32;
        private const int SOCK_STREAM = 1;
        private const int BTHPROTO_RFCOMM = 3;
        private const int NS_BTH = 16;
        private const uint BT_PORT_ANY = 0xFFFFFFFFu;
        private const int RNRSERVICE_REGISTER = 0;
        private const int RNRSERVICE_DELETE = 2;
        private const int SD_BOTH = 2;
        private const int WSA_OK = 0;
        private static readonly IntPtr InvalidSocket = new IntPtr(-1);

        // Multiplexed stream framing protocol ("PCB\x01" handshake)
        private static readonly byte[] HandshakeMagic = new byte[] { 0x50, 0x43, 0x42, 0x01 };
        private const byte FRAME_OPEN = 1;
        private const byte FRAME_DATA = 2;
        private const byte FRAME_CLOSE = 3;
        private const byte FRAME_RESET = 4;
        private const byte FRAME_WINDOW = 5;
        private const byte FRAME_PING = 6;
        private const byte FRAME_PONG = 7;
        private const byte FRAME_BYE = 8;

        private const int INITIAL_WINDOW = 65536;
        private const int MAX_DATA_CHUNK = 8192;
        private const int WINDOW_UPDATE_THRESHOLD = 16384;
        private const int MAX_FRAME_LEN = 65536;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct SOCKADDR_BTH
        {
            public ushort addressFamily;
            public ulong btAddr;
            public Guid serviceClassId;
            public uint port;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SOCKET_ADDRESS
        {
            public IntPtr lpSockaddr;
            public int iSockaddrLength;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CSADDR_INFO
        {
            public SOCKET_ADDRESS LocalAddr;
            public SOCKET_ADDRESS RemoteAddr;
            public int iSocketType;
            public int iProtocol;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WSAQUERYSETW
        {
            public uint dwSize;
            public IntPtr lpszServiceInstanceName;
            public IntPtr lpServiceClassId;
            public IntPtr lpVersion;
            public IntPtr lpszComment;
            public uint dwNameSpace;
            public IntPtr lpNSProviderId;
            public IntPtr lpszContext;
            public uint dwNumberOfProtocols;
            public IntPtr lpafpProtocols;
            public IntPtr lpszQueryString;
            public uint dwNumberOfCsAddrs;
            public IntPtr lpcsaBuffer;
            public uint dwOutputFlags;
            public IntPtr lpBlob;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLUETOOTH_FIND_RADIO_PARAMS
        {
            public uint dwSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_RADIO_INFO
        {
            public uint dwSize;
            public ulong address;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
            public string szName;
            public uint ulClassofDevice;
            public ushort lmpSubversion;
            public ushort manufacturer;
        }

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int WSAStartup(ushort wVersionRequired, byte[] lpWSAData);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern IntPtr socket(int af, int type, int protocol);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int bind(IntPtr s, ref SOCKADDR_BTH addr, int namelen);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int getsockname(IntPtr s, ref SOCKADDR_BTH addr, ref int namelen);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int listen(IntPtr s, int backlog);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern IntPtr accept(IntPtr s, ref SOCKADDR_BTH addr, ref int addrlen);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int recv(IntPtr s, byte[] buf, int len, int flags);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int send(IntPtr s, byte[] buf, int len, int flags);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int shutdown(IntPtr s, int how);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int closesocket(IntPtr s);

        [DllImport("ws2_32.dll")]
        private static extern int WSAGetLastError();

        [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int WSASetServiceW(ref WSAQUERYSETW lpqsRegInfo, int essOperation, uint dwControlFlags);

        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

        [DllImport("bthprops.cpl", SetLastError = true)]
        private static extern bool BluetoothFindRadioClose(IntPtr hFind);

        [DllImport("bthprops.cpl", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint BluetoothGetRadioInfo(IntPtr hRadio, ref BLUETOOTH_RADIO_INFO pRadioInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static readonly object StateLock = new object();
        private static readonly object SessionsLock = new object();
        private static readonly List<BtMuxSession> Sessions = new List<BtMuxSession>();
        private static readonly ManualResetEvent WakeEvent = new ManualResetEvent(false);

        private static bool _wsaInitialized = false;
        private static volatile bool _running = false;
        private static volatile bool _listening = false;
        private static volatile string _state = "stopped";
        private static volatile string _statusDetail = "Stopped";
        private static volatile string _adapterName = "";
        private static volatile string _adapterAddress = "";
        private static volatile int _assignedChannel = 0;
        private static int _generation = 0;
        private static IntPtr _listenSocket = InvalidSocket;
        private static Thread _acceptThread;
        private static SdpRegistration _sdpReg;

        public static event Action OnStateChanged;

        public static bool IsListening { get { return _listening; } }
        public static string State { get { return _state; } }
        public static string StatusDetail { get { return _statusDetail; } }
        public static string AdapterName { get { return _adapterName; } }
        public static string AdapterAddress { get { return _adapterAddress; } }
        public static int AssignedChannel { get { return _assignedChannel; } }

        public static int ActiveClientCount
        {
            get
            {
                lock (SessionsLock)
                {
                    return Sessions.Count;
                }
            }
        }

        public static string GetConnectedClientNames()
        {
            lock (SessionsLock)
            {
                if (Sessions.Count == 0) return "";
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < Sessions.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(Sessions[i].RemoteMac);
                }
                return sb.ToString();
            }
        }

        public static string GetShortSummary()
        {
            if (Program.Settings == null || !Program.Settings.bluetooth_enabled) return "Off";
            int clients = ActiveClientCount;
            if (clients > 0) return string.Format("Connected ({0})", clients);
            if (_listening) return _assignedChannel > 0 ? string.Format("Ready (Ch {0})", _assignedChannel) : "Ready";
            if (_state == "unavailable") return "Unavailable";
            return "Starting...";
        }

        public static void Start()
        {
            if (Program.Settings != null && !Program.Settings.bluetooth_enabled)
            {
                Stop();
                SetState("stopped", "Disabled in Settings", false);
                return;
            }

            Thread oldThread;
            int myGen;
            Thread t;
            lock (StateLock)
            {
                oldThread = StopLocked(false);
            }
            if (oldThread != null && oldThread != Thread.CurrentThread)
            {
                try { oldThread.Join(1500); } catch { }
            }

            lock (StateLock)
            {
                if (Program.Settings != null && !Program.Settings.bluetooth_enabled)
                {
                    SetState("stopped", "Disabled in Settings", false);
                    return;
                }
                _running = true;
                _listening = false;
                _assignedChannel = 0;
                WakeEvent.Reset();
                myGen = Interlocked.Increment(ref _generation);
                t = new Thread(delegate() { ListenLoop(myGen); });
                t.IsBackground = true;
                t.Name = "BluetoothRfcommAccept";
                _acceptThread = t;
            }
            SetState("starting", "Starting Bluetooth RFCOMM listener...", false);
            t.Start();
        }

        public static void EnsureRadioAlive()
        {
            if (Program.Settings != null && !Program.Settings.bluetooth_enabled) return;
            if (ActiveClientCount > 0) return;

            string prevAddr = _adapterAddress;
            bool hasRadio = RefreshRadioInfo();
            if (!hasRadio)
            {
                return;
            }

            if (!_listening || string.IsNullOrEmpty(prevAddr) ||
                !string.Equals(prevAddr, _adapterAddress, StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Info("BT", "Bluetooth radio change/health restart (prev=" + (prevAddr ?? "") + ", now=" + (_adapterAddress ?? "") + ", listening=" + _listening + ")");
                Start();
                return;
            }

            // Re-register listener cleanly after late USB radio re-initialization even if MAC matches
            AppLogger.Info("BT", "Refreshing Bluetooth RFCOMM listener & SDP after resume (" + _adapterAddress + ")");
            Start();
        }

        public static void Stop()
        {
            Thread oldThread;
            lock (StateLock)
            {
                oldThread = StopLocked(true);
            }
            if (oldThread != null && oldThread != Thread.CurrentThread)
            {
                try { oldThread.Join(1500); } catch { }
            }
            SetState("stopped", (Program.Settings != null && !Program.Settings.bluetooth_enabled) ? "Disabled in Settings" : "Stopped", false);
        }

        private static Thread StopLocked(bool clearSessions)
        {
            _running = false;
            _listening = false;
            _assignedChannel = 0;
            Interlocked.Increment(ref _generation);
            try { WakeEvent.Set(); } catch { }

            UnregisterSdpLocked();

            IntPtr ls = _listenSocket;
            _listenSocket = InvalidSocket;
            if (ls != IntPtr.Zero && ls != InvalidSocket)
            {
                try { closesocket(ls); } catch { }
            }

            if (clearSessions)
            {
                CloseAllSessions();
            }

            Thread threadToJoin = _acceptThread;
            _acceptThread = null;
            return threadToJoin;
        }

        private static void CloseAllSessions()
        {
            List<BtMuxSession> copy;
            lock (SessionsLock)
            {
                copy = new List<BtMuxSession>(Sessions);
                Sessions.Clear();
            }
            for (int i = 0; i < copy.Count; i++)
            {
                try { copy[i].Dispose(); } catch { }
            }
        }

        private static void SetState(string state, string detail, bool listening)
        {
            bool changed = _state != state || _statusDetail != detail || _listening != listening;
            _state = state;
            _statusDetail = detail;
            _listening = listening;
            if (changed) RaiseState();
        }

        private static void RaiseState()
        {
            Action cb = OnStateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        private static bool EnsureWsaStarted()
        {
            lock (StateLock)
            {
                if (_wsaInitialized) return true;
                try
                {
                    byte[] wsaData = new byte[512];
                    int rc = WSAStartup(0x0202, wsaData);
                    if (rc == WSA_OK)
                    {
                        _wsaInitialized = true;
                        return true;
                    }
                    AppLogger.Info("BT", "WSAStartup failed: " + rc);
                }
                catch (Exception ex)
                {
                    AppLogger.Info("BT", "WSAStartup exception: " + ex.Message);
                }
                return false;
            }
        }

        private static bool RefreshRadioInfo()
        {
            IntPtr hFind = IntPtr.Zero;
            IntPtr hRadio = IntPtr.Zero;
            try
            {
                BLUETOOTH_FIND_RADIO_PARAMS p = new BLUETOOTH_FIND_RADIO_PARAMS();
                p.dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_FIND_RADIO_PARAMS));
                hFind = BluetoothFindFirstRadio(ref p, out hRadio);
                if (hFind == IntPtr.Zero || hRadio == IntPtr.Zero)
                {
                    _adapterName = "";
                    _adapterAddress = "";
                    return false;
                }

                BLUETOOTH_RADIO_INFO info = new BLUETOOTH_RADIO_INFO();
                info.dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_RADIO_INFO));
                uint rc = BluetoothGetRadioInfo(hRadio, ref info);
                if (rc == 0)
                {
                    _adapterName = info.szName ?? "Bluetooth Adapter";
                    _adapterAddress = FormatBtMac(info.address);
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hRadio != IntPtr.Zero) { try { CloseHandle(hRadio); } catch { } }
                if (hFind != IntPtr.Zero) { try { BluetoothFindRadioClose(hFind); } catch { } }
            }
        }

        public static string FormatBtMac(ulong addr)
        {
            byte[] b = new byte[6];
            for (int i = 0; i < 6; i++)
            {
                b[i] = (byte)((addr >> (8 * (5 - i))) & 0xFF);
            }
            return string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}", b[0], b[1], b[2], b[3], b[4], b[5]);
        }

        private sealed class SdpRegistration : IDisposable
        {
            private readonly int _sockAddrSize;
            private IntPtr _sockAddrPtr;
            private IntPtr _csAddrPtr;
            private IntPtr _uuidPtr;
            private IntPtr _namePtr;
            private IntPtr _commentPtr;
            private WSAQUERYSETW _qs;
            private bool _registered = false;

            public SdpRegistration(SOCKADDR_BTH localAddr)
            {
                _sockAddrSize = Marshal.SizeOf(typeof(SOCKADDR_BTH));
                _sockAddrPtr = Marshal.AllocHGlobal(_sockAddrSize);
                Marshal.StructureToPtr(localAddr, _sockAddrPtr, false);

                CSADDR_INFO cs = new CSADDR_INFO();
                cs.LocalAddr = new SOCKET_ADDRESS { lpSockaddr = _sockAddrPtr, iSockaddrLength = _sockAddrSize };
                cs.RemoteAddr = new SOCKET_ADDRESS { lpSockaddr = _sockAddrPtr, iSockaddrLength = _sockAddrSize };
                cs.iSocketType = SOCK_STREAM;
                cs.iProtocol = BTHPROTO_RFCOMM;

                _csAddrPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(CSADDR_INFO)));
                Marshal.StructureToPtr(cs, _csAddrPtr, false);

                byte[] guidBytes = ServiceUuid.ToByteArray();
                _uuidPtr = Marshal.AllocHGlobal(guidBytes.Length);
                Marshal.Copy(guidBytes, 0, _uuidPtr, guidBytes.Length);

                _namePtr = Marshal.StringToHGlobalUni("PC Controller Bluetooth Tunnel");
                _commentPtr = Marshal.StringToHGlobalUni("Router-free direct RFCOMM HTTP tunnel for PC Controller Android app");

                _qs = new WSAQUERYSETW();
                _qs.dwSize = (uint)Marshal.SizeOf(typeof(WSAQUERYSETW));
                _qs.lpszServiceInstanceName = _namePtr;
                _qs.lpServiceClassId = _uuidPtr;
                _qs.lpszComment = _commentPtr;
                _qs.dwNameSpace = NS_BTH;
                _qs.dwNumberOfCsAddrs = 1;
                _qs.lpcsaBuffer = _csAddrPtr;
            }

            public int Register()
            {
                int rc = WSASetServiceW(ref _qs, RNRSERVICE_REGISTER, 0);
                if (rc == 0) _registered = true;
                return rc;
            }

            private bool _disposed = false;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_registered)
                {
                    _registered = false;
                    try { WSASetServiceW(ref _qs, RNRSERVICE_DELETE, 0); } catch { }
                }
                if (_namePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_namePtr); _namePtr = IntPtr.Zero; }
                if (_commentPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_commentPtr); _commentPtr = IntPtr.Zero; }
                if (_uuidPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_uuidPtr); _uuidPtr = IntPtr.Zero; }
                if (_csAddrPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_csAddrPtr); _csAddrPtr = IntPtr.Zero; }
                if (_sockAddrPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_sockAddrPtr); _sockAddrPtr = IntPtr.Zero; }
            }
        }

        private static void UnregisterSdpLocked()
        {
            SdpRegistration reg = _sdpReg;
            _sdpReg = null;
            if (reg != null)
            {
                try { reg.Dispose(); } catch { }
            }
        }

        private static void ListenLoop(int myGen)
        {
            bool loggedUnavailable = false;
            while (_running && Thread.VolatileRead(ref _generation) == myGen)
            {
                IntPtr ls = InvalidSocket;
                SdpRegistration localSdp = null;
                try
                {
                    if (!EnsureWsaStarted())
                    {
                        SetState("unavailable", "Winsock initialization failed", false);
                        if (WakeEvent.WaitOne(8000)) continue;
                        continue;
                    }

                    bool hasRadio = RefreshRadioInfo();
                    ls = socket(AF_BTH, SOCK_STREAM, BTHPROTO_RFCOMM);
                    if (ls == IntPtr.Zero || ls == InvalidSocket)
                    {
                        int err = WSAGetLastError();
                        string reason = hasRadio
                            ? string.Format("Bluetooth socket unavailable (WSA {0})", err)
                            : "No active Bluetooth radio found (turn Bluetooth ON)";
                        SetState("unavailable", reason, false);
                        if (!loggedUnavailable)
                        {
                            loggedUnavailable = true;
                            AppLogger.Info("BT", reason);
                        }
                        WakeEvent.WaitOne(6000);
                        continue;
                    }

                    try { NativeHandleUtils.DisableHandleInheritance(ls); } catch { }

                    SOCKADDR_BTH localAddr = new SOCKADDR_BTH();
                    localAddr.addressFamily = AF_BTH;
                    localAddr.btAddr = 0;
                    localAddr.serviceClassId = Guid.Empty;
                    localAddr.port = BT_PORT_ANY;

                    int addrSize = Marshal.SizeOf(typeof(SOCKADDR_BTH));
                    if (bind(ls, ref localAddr, addrSize) != 0)
                    {
                        int err = WSAGetLastError();
                        string reason = err == 10050 || err == 10051
                            ? "Bluetooth adapter is turned off"
                            : string.Format("Bluetooth bind failed (WSA {0})", err);
                        SetState("unavailable", reason, false);
                        if (!loggedUnavailable)
                        {
                            loggedUnavailable = true;
                            AppLogger.Info("BT", reason);
                        }
                        try { closesocket(ls); } catch { }
                        ls = InvalidSocket;
                        WakeEvent.WaitOne(6000);
                        continue;
                    }

                    SOCKADDR_BTH boundAddr = new SOCKADDR_BTH();
                    int boundLen = addrSize;
                    if (getsockname(ls, ref boundAddr, ref boundLen) != 0)
                    {
                        int err = WSAGetLastError();
                        throw new IOException("getsockname failed (WSA " + err + ")");
                    }

                    if (listen(ls, 4) != 0)
                    {
                        int err = WSAGetLastError();
                        throw new IOException("listen failed (WSA " + err + ")");
                    }

                    localSdp = new SdpRegistration(boundAddr);
                    int sdpRc = localSdp.Register();
                    if (sdpRc != 0)
                    {
                        int err = WSAGetLastError();
                        throw new IOException("SDP WSASetServiceW failed (WSA " + err + ")");
                    }

                    lock (StateLock)
                    {
                        if (!_running || Thread.VolatileRead(ref _generation) != myGen)
                        {
                            try { localSdp.Dispose(); } catch { }
                            localSdp = null;
                            try { closesocket(ls); } catch { }
                            ls = InvalidSocket;
                            break;
                        }
                        _listenSocket = ls;
                        _sdpReg = localSdp;
                    }

                    loggedUnavailable = false;
                    _assignedChannel = (int)boundAddr.port;
                    string adapterLabel = string.IsNullOrEmpty(_adapterName) ? "Bluetooth Adapter" : _adapterName;
                    SetState("listening", string.Format("RFCOMM Ch {0} • {1}", _assignedChannel, adapterLabel), true);
                    AppLogger.Info("BT", string.Format("RFCOMM server listening on channel {0} ({1} {2})",
                        _assignedChannel, adapterLabel, _adapterAddress));

                    while (_running && Thread.VolatileRead(ref _generation) == myGen)
                    {
                        SOCKADDR_BTH remoteAddr = new SOCKADDR_BTH();
                        int remoteLen = addrSize;
                        IntPtr clientSock = accept(ls, ref remoteAddr, ref remoteLen);
                        if (clientSock == IntPtr.Zero || clientSock == InvalidSocket)
                        {
                            if (!_running || Thread.VolatileRead(ref _generation) != myGen) break;
                            int err = WSAGetLastError();
                            AppLogger.Info("BT", "RFCOMM accept stopped (WSA " + err + "), retrying...");
                            break;
                        }
                        try { NativeHandleUtils.DisableHandleInheritance(clientSock); } catch { }
                        string mac = FormatBtMac(remoteAddr.btAddr);
                        ulong rawAddr = remoteAddr.btAddr;
                        ThreadPool.QueueUserWorkItem(delegate { HandleAcceptedClient(clientSock, rawAddr, mac); });
                    }
                }
                catch (Exception ex)
                {
                    if (!_running || Thread.VolatileRead(ref _generation) != myGen) break;
                    SetState("unavailable", "Bluetooth error: " + ex.Message, false);
                    if (!loggedUnavailable)
                    {
                        loggedUnavailable = true;
                        AppLogger.Info("BT", "Listener error: " + ex.Message);
                    }
                    WakeEvent.WaitOne(5000);
                }
                finally
                {
                    lock (StateLock)
                    {
                        if (object.ReferenceEquals(_sdpReg, localSdp))
                        {
                            UnregisterSdpLocked();
                            localSdp = null;
                        }
                        if (_listenSocket == ls)
                        {
                            _listenSocket = InvalidSocket;
                        }
                    }
                    if (localSdp != null) { try { localSdp.Dispose(); } catch { } }
                    if (ls != IntPtr.Zero && ls != InvalidSocket) { try { closesocket(ls); } catch { } }
                    _listening = false;
                }

                if (_running && Thread.VolatileRead(ref _generation) == myGen)
                {
                    WakeEvent.WaitOne(1500);
                }
            }
        }

        private static bool RecvExact(IntPtr sock, byte[] buf, int offset, int count)
        {
            byte[] tmp = offset == 0 && count <= buf.Length ? null : new byte[Math.Min(count, 16384)];
            int got = 0;
            while (got < count)
            {
                int want = count - got;
                int n;
                if (offset == 0 && tmp == null)
                {
                    if (got == 0)
                    {
                        n = recv(sock, buf, want, 0);
                    }
                    else
                    {
                        byte[] piece = new byte[Math.Min(want, 16384)];
                        n = recv(sock, piece, piece.Length, 0);
                        if (n > 0) Buffer.BlockCopy(piece, 0, buf, got, n);
                    }
                }
                else
                {
                    int ask = Math.Min(want, tmp.Length);
                    n = recv(sock, tmp, ask, 0);
                    if (n > 0) Buffer.BlockCopy(tmp, 0, buf, offset + got, n);
                }
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        private static bool SendAll(IntPtr sock, byte[] buf, int len)
        {
            int sent = 0;
            while (sent < len)
            {
                int n;
                if (sent == 0)
                {
                    n = send(sock, buf, len, 0);
                }
                else
                {
                    int rem = len - sent;
                    byte[] tail = new byte[rem];
                    Buffer.BlockCopy(buf, sent, tail, 0, rem);
                    n = send(sock, tail, rem, 0);
                }
                if (n <= 0) return false;
                sent += n;
            }
            return true;
        }

        private static void HandleAcceptedClient(IntPtr clientSock, ulong rawAddr, string mac)
        {
            BtMuxSession session = null;
            try
            {
                byte[] hello = new byte[4];
                if (!RecvExact(clientSock, hello, 0, 4) ||
                    hello[0] != HandshakeMagic[0] || hello[1] != HandshakeMagic[1] ||
                    hello[2] != HandshakeMagic[2] || hello[3] != HandshakeMagic[3])
                {
                    try { closesocket(clientSock); } catch { }
                    return;
                }
                if (!SendAll(clientSock, HandshakeMagic, 4))
                {
                    try { closesocket(clientSock); } catch { }
                    return;
                }

                session = new BtMuxSession(clientSock, rawAddr, mac);

                // Replace any stale lingering session from the same Bluetooth device
                List<BtMuxSession> stale = new List<BtMuxSession>();
                lock (SessionsLock)
                {
                    for (int i = Sessions.Count - 1; i >= 0; i--)
                    {
                        if (Sessions[i].RawBtAddr == rawAddr)
                        {
                            stale.Add(Sessions[i]);
                            Sessions.RemoveAt(i);
                        }
                    }
                    Sessions.Add(session);
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    try { stale[i].Dispose(); } catch { }
                }

                AppLogger.Info("BT", "Client connected via Bluetooth: " + mac);
                SetState("connected", string.Format("Connected: {0} (Ch {1})", mac, _assignedChannel), true);
                RaiseState();

                session.RunReadLoop();
            }
            catch (Exception ex)
            {
                AppLogger.Info("BT", "Session error (" + mac + "): " + ex.Message);
            }
            finally
            {
                if (session != null)
                {
                    session.Dispose();
                    lock (SessionsLock)
                    {
                        Sessions.Remove(session);
                    }
                    AppLogger.Info("BT", "Client disconnected: " + mac);
                }
                else
                {
                    try { closesocket(clientSock); } catch { }
                }

                int remaining = ActiveClientCount;
                if (_listening)
                {
                    if (remaining > 0)
                        SetState("connected", string.Format("{0} client(s) connected (Ch {1})", remaining, _assignedChannel), true);
                    else
                        SetState("listening", string.Format("RFCOMM Ch {0} • {1}", _assignedChannel, string.IsNullOrEmpty(_adapterName) ? "Bluetooth Adapter" : _adapterName), true);
                }
                RaiseState();
            }
        }

        private sealed class BtMuxSession : IDisposable
        {
            private readonly IntPtr _sock;
            public readonly ulong RawBtAddr;
            public readonly string RemoteMac;
            private readonly object _writeLock = new object();
            private readonly object _streamsLock = new object();
            private readonly Dictionary<int, BtMuxStream> _streams = new Dictionary<int, BtMuxStream>();
            private int _disposed = 0;

            public BtMuxSession(IntPtr sock, ulong rawAddr, string mac)
            {
                _sock = sock;
                RawBtAddr = rawAddr;
                RemoteMac = mac;
            }

            public bool IsDisposed { get { return Thread.VolatileRead(ref _disposed) != 0; } }

            public bool SendFrame(byte type, int streamId, byte[] payload, int offset, int length)
            {
                if (IsDisposed) return false;
                byte[] packet = new byte[9 + length];
                packet[0] = type;
                WriteInt32BE(packet, 1, streamId);
                WriteInt32BE(packet, 5, length);
                if (length > 0 && payload != null)
                {
                    Buffer.BlockCopy(payload, offset, packet, 9, length);
                }
                lock (_writeLock)
                {
                    if (IsDisposed) return false;
                    return SendAll(_sock, packet, packet.Length);
                }
            }

            public bool SendWindowUpdate(int streamId, int delta)
            {
                if (delta <= 0) return true;
                byte[] b = new byte[4];
                WriteInt32BE(b, 0, delta);
                return SendFrame(FRAME_WINDOW, streamId, b, 0, 4);
            }

            public void RemoveStreamIfBothClosed(int streamId, BtMuxStream expected)
            {
                lock (_streamsLock)
                {
                    BtMuxStream cur;
                    if (_streams.TryGetValue(streamId, out cur) && object.ReferenceEquals(cur, expected))
                    {
                        _streams.Remove(streamId);
                    }
                }
            }

            public void RunReadLoop()
            {
                byte[] hdr = new byte[9];
                byte[] payloadBuf = new byte[MAX_FRAME_LEN];
                while (!IsDisposed)
                {
                    if (!RecvExact(_sock, hdr, 0, 9)) break;
                    byte type = hdr[0];
                    int streamId = ReadInt32BE(hdr, 1);
                    int len = ReadInt32BE(hdr, 5);
                    if (len < 0 || len > MAX_FRAME_LEN)
                    {
                        AppLogger.Info("BT", "Invalid frame length " + len + " from " + RemoteMac);
                        break;
                    }
                    if (len > 0)
                    {
                        if (!RecvExact(_sock, payloadBuf, 0, len)) break;
                    }

                    if (type == FRAME_PING)
                    {
                        if (!SendFrame(FRAME_PONG, 0, payloadBuf, 0, len)) break;
                    }
                    else if (type == FRAME_PONG)
                    {
                        continue;
                    }
                    else if (type == FRAME_BYE)
                    {
                        break;
                    }
                    else if (type == FRAME_OPEN)
                    {
                        if (streamId <= 0) continue;
                        BtMuxStream stream = new BtMuxStream(this, streamId);
                        BtMuxStream oldStream = null;
                        lock (_streamsLock)
                        {
                            if (_streams.TryGetValue(streamId, out oldStream))
                            {
                                _streams[streamId] = stream;
                            }
                            else
                            {
                                _streams.Add(streamId, stream);
                            }
                        }
                        if (oldStream != null) { try { oldStream.OnRemoteReset(); } catch { } }
                        string btIp = "bt://" + RemoteMac;
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                using (stream)
                                {
                                    HttpServerEngine.HandleClientStream(stream, btIp);
                                }
                            }
                            catch { }
                        });
                    }
                    else if (type == FRAME_DATA)
                    {
                        BtMuxStream st = GetStream(streamId);
                        if (st != null)
                        {
                            if (!st.OnDataReceived(payloadBuf, 0, len))
                            {
                                SendFrame(FRAME_RESET, streamId, null, 0, 0);
                                st.OnRemoteReset();
                                RemoveStreamIfBothClosed(streamId, st);
                            }
                        }
                        else
                        {
                            SendFrame(FRAME_RESET, streamId, null, 0, 0);
                        }
                    }
                    else if (type == FRAME_CLOSE)
                    {
                        BtMuxStream st = GetStream(streamId);
                        if (st != null)
                        {
                            st.OnRemoteClosed();
                            if (st.IsLocalClosed) RemoveStreamIfBothClosed(streamId, st);
                        }
                    }
                    else if (type == FRAME_RESET)
                    {
                        BtMuxStream st = GetStream(streamId);
                        if (st != null)
                        {
                            st.OnRemoteReset();
                            RemoveStreamIfBothClosed(streamId, st);
                        }
                    }
                    else if (type == FRAME_WINDOW)
                    {
                        if (len == 4)
                        {
                            int delta = ReadInt32BE(payloadBuf, 0);
                            BtMuxStream st = GetStream(streamId);
                            if (st != null && delta > 0) st.OnWindowCredit(delta);
                        }
                    }
                }
            }

            private BtMuxStream GetStream(int streamId)
            {
                lock (_streamsLock)
                {
                    BtMuxStream s;
                    return _streams.TryGetValue(streamId, out s) ? s : null;
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                try { shutdown(_sock, SD_BOTH); } catch { }
                try { closesocket(_sock); } catch { }

                List<BtMuxStream> all;
                lock (_streamsLock)
                {
                    all = new List<BtMuxStream>(_streams.Values);
                    _streams.Clear();
                }
                for (int i = 0; i < all.Count; i++)
                {
                    try { all[i].OnRemoteReset(); } catch { }
                }
            }
        }

        private sealed class BtMuxStream : Stream
        {
            private readonly BtMuxSession _session;
            private readonly int _streamId;

            private readonly object _readLock = new object();
            private readonly byte[] _ring = new byte[INITIAL_WINDOW];
            private int _head = 0;
            private int _tail = 0;
            private int _count = 0;
            private int _unackedRead = 0;
            private bool _remoteClosed = false;
            private bool _reset = false;

            private readonly object _writeCreditLock = new object();
            private long _sendCredit = INITIAL_WINDOW;
            private volatile bool _localClosed = false;

            private int _readTimeoutMs = 135000;
            private int _writeTimeoutMs = 135000;

            public BtMuxStream(BtMuxSession session, int streamId)
            {
                _session = session;
                _streamId = streamId;
            }

            public bool IsLocalClosed { get { return _localClosed; } }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override bool CanTimeout { get { return true; } }
            public override int ReadTimeout { get { return _readTimeoutMs; } set { _readTimeoutMs = value; } }
            public override int WriteTimeout { get { return _writeTimeoutMs; } set { _writeTimeoutMs = value; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }

            public bool OnDataReceived(byte[] src, int offset, int length)
            {
                if (length <= 0) return true;
                lock (_readLock)
                {
                    if (_reset || _remoteClosed || _localClosed) return true;
                    if (_count + length > _ring.Length) return false;
                    int first = Math.Min(length, _ring.Length - _tail);
                    Buffer.BlockCopy(src, offset, _ring, _tail, first);
                    int rem = length - first;
                    if (rem > 0) Buffer.BlockCopy(src, offset + first, _ring, 0, rem);
                    _tail = (_tail + length) % _ring.Length;
                    _count += length;
                    Monitor.PulseAll(_readLock);
                    return true;
                }
            }

            public void OnRemoteClosed()
            {
                lock (_readLock)
                {
                    _remoteClosed = true;
                    Monitor.PulseAll(_readLock);
                }
            }

            public void OnRemoteReset()
            {
                lock (_readLock)
                {
                    _reset = true;
                    _remoteClosed = true;
                    Monitor.PulseAll(_readLock);
                }
                lock (_writeCreditLock)
                {
                    Monitor.PulseAll(_writeCreditLock);
                }
            }

            public void OnWindowCredit(int delta)
            {
                lock (_writeCreditLock)
                {
                    _sendCredit += delta;
                    Monitor.PulseAll(_writeCreditLock);
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count <= 0) return 0;
                int copied = 0;
                int creditToSend = 0;
                lock (_readLock)
                {
                    long deadlineTicks = _readTimeoutMs > 0 ? (DateTime.UtcNow.Ticks + _readTimeoutMs * TimeSpan.TicksPerMillisecond) : 0;
                    while (_count == 0 && !_remoteClosed && !_reset && !_localClosed && !_session.IsDisposed)
                    {
                        if (_readTimeoutMs > 0)
                        {
                            long remMs = (deadlineTicks - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerMillisecond;
                            if (remMs <= 0) throw new IOException("Bluetooth stream read timeout");
                            Monitor.Wait(_readLock, (int)Math.Min(remMs, int.MaxValue));
                        }
                        else
                        {
                            Monitor.Wait(_readLock);
                        }
                    }

                    if (_count == 0)
                    {
                        if (_reset || _session.IsDisposed) throw new IOException("Bluetooth stream reset");
                        return 0;
                    }

                    copied = Math.Min(count, _count);
                    int first = Math.Min(copied, _ring.Length - _head);
                    Buffer.BlockCopy(_ring, _head, buffer, offset, first);
                    int rem = copied - first;
                    if (rem > 0) Buffer.BlockCopy(_ring, 0, buffer, offset + first, rem);
                    _head = (_head + copied) % _ring.Length;
                    _count -= copied;

                    if (!_remoteClosed && !_reset && !_localClosed)
                    {
                        _unackedRead += copied;
                        if (_unackedRead >= WINDOW_UPDATE_THRESHOLD)
                        {
                            creditToSend = _unackedRead;
                            _unackedRead = 0;
                        }
                    }
                }

                if (creditToSend > 0)
                {
                    _session.SendWindowUpdate(_streamId, creditToSend);
                }
                return copied;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (count <= 0) return;
                int pos = offset;
                int rem = count;
                while (rem > 0)
                {
                    int chunk;
                    lock (_writeCreditLock)
                    {
                        long deadlineTicks = _writeTimeoutMs > 0 ? (DateTime.UtcNow.Ticks + _writeTimeoutMs * TimeSpan.TicksPerMillisecond) : 0;
                        while (_sendCredit <= 0 && !_reset && !_localClosed && !_session.IsDisposed)
                        {
                            if (_writeTimeoutMs > 0)
                            {
                                long remMs = (deadlineTicks - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerMillisecond;
                                if (remMs <= 0) throw new IOException("Bluetooth stream write timeout");
                                Monitor.Wait(_writeCreditLock, (int)Math.Min(remMs, int.MaxValue));
                            }
                            else
                            {
                                Monitor.Wait(_writeCreditLock);
                            }
                        }
                        if (_reset || _localClosed || _session.IsDisposed)
                            throw new IOException("Bluetooth stream closed");

                        chunk = (int)Math.Min(Math.Min(rem, MAX_DATA_CHUNK), _sendCredit);
                        _sendCredit -= chunk;
                    }

                    if (!_session.SendFrame(FRAME_DATA, _streamId, buffer, pos, chunk))
                    {
                        _session.Dispose();
                        throw new IOException("Bluetooth tunnel send failed");
                    }
                    pos += chunk;
                    rem -= chunk;
                }
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }

            protected override void Dispose(bool disposing)
            {
                if (!_localClosed)
                {
                    _localClosed = true;
                    lock (_readLock) { Monitor.PulseAll(_readLock); }
                    lock (_writeCreditLock) { Monitor.PulseAll(_writeCreditLock); }
                    if (!_session.IsDisposed)
                    {
                        try { _session.SendFrame(FRAME_CLOSE, _streamId, null, 0, 0); } catch { }
                    }
                    _session.RemoveStreamIfBothClosed(_streamId, this);
                }
                base.Dispose(disposing);
            }
        }

        private static void WriteInt32BE(byte[] buf, int offset, int value)
        {
            buf[offset] = (byte)((value >> 24) & 0xFF);
            buf[offset + 1] = (byte)((value >> 16) & 0xFF);
            buf[offset + 2] = (byte)((value >> 8) & 0xFF);
            buf[offset + 3] = (byte)(value & 0xFF);
        }

        private static int ReadInt32BE(byte[] buf, int offset)
        {
            return (buf[offset] << 24) | (buf[offset + 1] << 16) | (buf[offset + 2] << 8) | buf[offset + 3];
        }
    }
}
