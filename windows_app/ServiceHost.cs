#if SERVICE_HOST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PCControllerApp
{
    internal class ToastPayload
    {
        public string id = "";
        public string kind = "info";
        public string title = "";
        public string subtitle = "";
        public string badge = "";
        public string meta = "";
        public int progress = -1;
        public bool can_cancel = false;
        public string file_path = "";
        public string folder_path = "";
        public int duration_ms = 4200;
        public string sound = "";
        public bool force_show = false;
        public Action onActionClick = null;
        public string actionLabel = "";
    }

    internal static class ToastManager
    {
        public static int SuppressedCount = 0;
        public static void ShowOrUpdate(ToastPayload payload)
        {
            if (payload == null) return;
            try
            {
                if (Program.Settings != null && Program.Settings.silent_mode && !payload.force_show)
                {
                    SuppressedCount++;
                    return;
                }
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> msg = new Dictionary<string, object>();
                msg["cmd"] = "toast";
                msg["id"] = payload.id ?? "";
                msg["kind"] = payload.kind ?? "info";
                msg["title"] = payload.title ?? "";
                msg["subtitle"] = payload.subtitle ?? "";
                msg["badge"] = payload.badge ?? "";
                msg["meta"] = payload.meta ?? "";
                msg["progress"] = payload.progress;
                msg["duration_ms"] = payload.duration_ms;
                msg["sound"] = payload.sound ?? "";
                msg["file_path"] = payload.file_path ?? "";
                msg["folder_path"] = payload.folder_path ?? "";
                ServiceIpcServer.BroadcastToAgents(ser.Serialize(msg));
            }
            catch { }
        }
        public static void DismissById(string id) { }
        public static void DismissAll() { }
        public static void ResetSuppressedCount() { SuppressedCount = 0; }
    }

    // Minimal headless PairingDialogForm stub — forwards prompt to interactive user agent via ServiceIpc
    internal class PairingDialogForm : Form
    {
        private readonly string _devId;
        private readonly string _devName;
        private readonly string _clientIp;

        public PairingDialogForm(string deviceId, string deviceName, string clientIp)
        {
            _devId = deviceId;
            _devName = deviceName;
            _clientIp = clientIp;
        }

        public new void Show()
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            Dictionary<string, object> msg = new Dictionary<string, object>();
            msg["cmd"] = "pair_prompt";
            msg["device_id"] = _devId;
            msg["device_name"] = _devName;
            msg["ip"] = _clientIp;
            ServiceIpcServer.BroadcastToAgents(ser.Serialize(msg));
        }
        public new void Activate() { }
    }

    // Lightweight hidden WinForms message pump so BeginInvoke works in ServiceHost if needed
    internal class HeadlessUiHost : Control
    {
        public HeadlessUiHost()
        {
            CreateHandle();
        }
    }

    internal static class ServiceIpcServer
    {
        private static volatile bool _running = false;
        private static readonly object ClientsLock = new object();
        private static readonly List<StreamWriter> Agents = new List<StreamWriter>();

        public static void Start()
        {
            if (_running) return;
            _running = true;
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Name = "ServiceIpcAccept";
            t.Start();
            AppLogger.Info("IPC", "Service IPC pipe started (\\\\.\\pipe\\" + MachinePaths.ServiceIpcPipeName + ").");
        }

        public static void Stop()
        {
            _running = false;
            lock (ClientsLock)
            {
                for (int i = 0; i < Agents.Count; i++)
                {
                    try { Agents[i].Dispose(); } catch { }
                }
                Agents.Clear();
            }
        }

        public static void BroadcastToAgents(string jsonLine)
        {
            lock (ClientsLock)
            {
                for (int i = Agents.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        Agents[i].WriteLine(jsonLine);
                        Agents[i].Flush();
                    }
                    catch
                    {
                        try { Agents[i].Dispose(); } catch { }
                        Agents.RemoveAt(i);
                    }
                }
            }
        }

        private static PipeSecurity BuildPipeSecurity()
        {
            PipeSecurity ps = new PipeSecurity();
            SecurityIdentifier sysSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            ps.AddAccessRule(new PipeAccessRule(sysSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(adminSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            return ps;
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    PipeSecurity ps = BuildPipeSecurity();
                    NamedPipeServerStream pipe = new NamedPipeServerStream(
                        MachinePaths.ServiceIpcPipeName,
                        PipeDirection.InOut,
                        16,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        16384,
                        16384,
                        ps);

                    pipe.WaitForConnection();
                    if (!_running) { pipe.Dispose(); break; }

                    ThreadPool.QueueUserWorkItem(delegate { HandleClient(pipe); });
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(300);
                }
            }
        }

        private static void HandleClient(NamedPipeServerStream pipe)
        {
            StreamWriter sw = null;
            bool registeredAgent = false;
            try
            {
                using (pipe)
                using (StreamReader sr = new StreamReader(pipe, Encoding.UTF8))
                {
                    sw = new StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true };
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    while (_running && pipe.IsConnected)
                    {
                        string line = sr.ReadLine();
                        if (line == null) break;
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        Dictionary<string, object> req = ser.Deserialize<Dictionary<string, object>>(line) ?? new Dictionary<string, object>();
                        string cmd = req.ContainsKey("cmd") && req["cmd"] != null ? req["cmd"].ToString() : "";

                        if (cmd == "subscribe_agent")
                        {
                            lock (ClientsLock) { Agents.Add(sw); registeredAgent = true; }
                            sw.WriteLine(ser.Serialize(new Dictionary<string, object> { { "status", "ok" }, { "service", true } }));
                            continue;
                        }

                        Dictionary<string, object> resp = ProcessIpcCommand(cmd, req);
                        if (resp != null)
                        {
                            sw.WriteLine(ser.Serialize(resp));
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (registeredAgent && sw != null)
                {
                    lock (ClientsLock) { Agents.Remove(sw); }
                }
            }
        }

        private static Dictionary<string, object> ProcessIpcCommand(string cmd, Dictionary<string, object> req)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            try
            {
                if (cmd == "ping" || cmd == "status")
                {
                    r["status"] = "success";
                    r["version"] = AppPaths.Version;
                    r["running_as_system"] = MachinePaths.IsRunningAsSystem();
                    r["http_running"] = HttpServerEngine.IsRunning;
                    r["port"] = Program.Settings != null ? Program.Settings.port : 5050;
                    r["discovery_port"] = Program.Settings != null ? Program.Settings.discovery_port : 5051;
                    r["bt_summary"] = BluetoothServerEngine.GetShortSummary();
                    r["session_state"] = SessionStateHelper.GetSessionLockState();
                    r["dnd"] = Program.Settings != null && Program.Settings.silent_mode;
                    r["unlock"] = UnlockPipeServer.GetStatusDict();
                }
                else if (cmd == "pair_decision")
                {
                    string devId = req.ContainsKey("device_id") && req["device_id"] != null ? req["device_id"].ToString() : "";
                    bool approved = req.ContainsKey("approved") && Convert.ToBoolean(req["approved"]);
                    AuthManager.ApplyPairDecision(devId, approved);
                    r["status"] = "success";
                }
                else if (cmd == "set_dnd")
                {
                    bool enabled = req.ContainsKey("enabled") && Convert.ToBoolean(req["enabled"]);
                    Program.SetDndMode(enabled, "Desktop Agent");
                    r["status"] = "success"; r["enabled"] = enabled;
                }
                else if (cmd == "restart_server")
                {
                    Program.RestartServer();
                    r["status"] = "success";
                }
                else if (cmd == "unlock_status")
                {
                    return UnlockPipeServer.GetStatusDict();
                }
                else if (cmd == "unlock_clear")
                {
                    bool ok = UnlockVault.ClearCredentials();
                    r["status"] = ok ? "success" : "error";
                }
                else if (cmd == "unlock_save")
                {
                    string domain = req.ContainsKey("domain") && req["domain"] != null ? req["domain"].ToString() : ".";
                    string user = req.ContainsKey("username") && req["username"] != null ? req["username"].ToString() : "";
                    string pass = req.ContainsKey("password") && req["password"] != null ? req["password"].ToString() : "";
                    bool autoEnable = req.ContainsKey("enable") && Convert.ToBoolean(req["enable"]);
                    string err;
                    bool ok = UnlockVault.SaveCredentials(domain, user, pass, out err);
                    if (ok && autoEnable)
                    {
                        string enErr;
                        ok = MachinePaths.EnableRemoteUnlock(out enErr);
                        if (!ok) err = enErr;
                    }
                    r["status"] = ok ? "success" : "error";
                    r["message"] = ok
                        ? (autoEnable ? "Password verified, saved (DPAPI), and Remote Unlock ENABLED!" : "Windows unlock credentials verified & saved securely (DPAPI SYSTEM-only)!")
                        : err;
                }
                else if (cmd == "unlock_enable")
                {
                    string err;
                    bool ok = MachinePaths.EnableRemoteUnlock(out err);
                    r["status"] = ok ? "success" : "error";
                    r["message"] = ok ? "Remote Unlock Credential Provider enabled!" : err;
                }
                else if (cmd == "unlock_disable")
                {
                    bool ok = MachinePaths.DisableRemoteUnlock(true);
                    r["status"] = ok ? "success" : "error";
                    r["message"] = ok ? "Remote Unlock disabled & unregistered safely." : "Failed to disable Remote Unlock.";
                }
                else if (cmd == "enqueue_paths")
                {
                    if (req.ContainsKey("paths") && req["paths"] is System.Collections.ArrayList)
                    {
                        System.Collections.ArrayList al = (System.Collections.ArrayList)req["paths"];
                        List<string> paths = new List<string>();
                        for (int i = 0; i < al.Count; i++) if (al[i] != null) paths.Add(al[i].ToString());
                        int n = OutboxManager.EnqueuePaths(paths.ToArray());
                        r["status"] = "success"; r["added"] = n;
                    }
                    else { r["status"] = "error"; r["message"] = "No paths"; }
                }
                else if (cmd == "reload_settings")
                {
                    Program.Settings = AppSettings.Load();
                    AuthManager.Load();
                    r["status"] = "success";
                }
                else
                {
                    r["status"] = "error";
                    r["message"] = "Unknown IPC command: " + cmd;
                }
            }
            catch (Exception ex)
            {
                r["status"] = "error";
                r["message"] = ex.Message;
            }
            return r;
        }
    }

    internal static class Program
    {
        public static AppSettings Settings;
        public static Control UiHost;
        private static readonly object RestartLock = new object();

        public static void SetDndMode(bool enabled, string source)
        {
            if (Settings == null) return;
            Settings.silent_mode = enabled;
            Settings.Save();
            AppLogger.Info("DND", (enabled ? "Focus Mode ON" : "Focus Mode OFF") + " (" + source + ")");
        }

        public static void RestartServer()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                lock (RestartLock)
                {
                    try
                    {
                        UdpDiscoveryEngine.Stop();
                        BluetoothServerEngine.Stop();
                        HttpServerEngine.Stop();
                        Thread.Sleep(250);
                        HttpServerEngine.Start(Settings.port);
                        UdpDiscoveryEngine.Start(Settings.discovery_port);
                        BluetoothServerEngine.Start();
                    }
                    catch { }
                }
            });
        }

        [STAThread]
        public static void Main(string[] args)
        {
            bool runConsole = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--console", StringComparison.OrdinalIgnoreCase))
                        runConsole = true;
                }
            }

            if (runConsole || Environment.UserInteractive)
            {
                PCControllerWindowsService svc = new PCControllerWindowsService();
                svc.StartCore();
                Console.WriteLine("PCControllerService running in console mode. Press Ctrl+C to stop.");
                ManualResetEvent quit = new ManualResetEvent(false);
                Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; quit.Set(); };
                quit.WaitOne();
                svc.StopCore();
                return;
            }

            ServiceBase.Run(new PCControllerWindowsService());
        }
    }

    internal class PCControllerWindowsService : ServiceBase
    {
        private Thread _uiThread;
        private Thread _agentWatchThread;
        private volatile bool _stopping = false;
        private uint _lastLaunchedSession = 0xFFFFFFFFu;
        private DateTime _lastLaunchAttemptUtc = DateTime.MinValue;

        public PCControllerWindowsService()
        {
            ServiceName = MachinePaths.ServiceName;
            CanStop = true;
            CanShutdown = true;
            CanPauseAndContinue = false;
            CanHandleSessionChangeEvent = true;
            CanHandlePowerEvent = true;
        }

        protected override void OnStart(string[] args)
        {
            StartCore();
        }

        protected override void OnStop()
        {
            StopCore();
        }

        protected override void OnShutdown()
        {
            StopCore();
        }

        protected override void OnSessionChange(SessionChangeDescription changeDescription)
        {
            try
            {
                AppLogger.Info("Session", "SessionChange: " + changeDescription.Reason + " (sid=" + changeDescription.SessionId + ")");
                if (changeDescription.Reason == SessionChangeReason.SessionLogon ||
                    changeDescription.Reason == SessionChangeReason.SessionUnlock ||
                    changeDescription.Reason == SessionChangeReason.ConsoleConnect)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(2500);
                        EnsureInteractiveAgentRunning();
                    });
                }
            }
            catch { }
        }

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            try
            {
                AppLogger.Info("Power", "PowerEvent: " + powerStatus);
                if (powerStatus == PowerBroadcastStatus.ResumeAutomatic ||
                    powerStatus == PowerBroadcastStatus.ResumeSuspend)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(2000);
                        Program.RestartServer();
                        EnsureInteractiveAgentRunning();
                    });
                }
            }
            catch { }
            return true;
        }

        public void StartCore()
        {
            _stopping = false;
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls | (SecurityProtocolType)768; } catch { }

            MachinePaths.MigrateUserDataIfNeeded();
            Program.Settings = AppSettings.Load();
            AuthManager.Load();
            PowerManager.InitOnStartup();
            PhotoVaultEngine.EnsureMountedOnStartup();

            // Create hidden STA message loop for Invoke/BeginInvoke compatibility
            ManualResetEvent uiReady = new ManualResetEvent(false);
            _uiThread = new Thread(delegate()
            {
                try
                {
                    HeadlessUiHost host = new HeadlessUiHost();
                    Program.UiHost = host;
                    uiReady.Set();
                    Application.Run();
                }
                catch { uiReady.Set(); }
            });
            _uiThread.IsBackground = true;
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Name = "ServiceUiHost";
            _uiThread.Start();
            uiReady.WaitOne(2000);

            TelemetryEngine.Start();
            UnlockPipeServer.Start();
            ServiceIpcServer.Start();
            HttpServerEngine.Start(Program.Settings.port);
            UdpDiscoveryEngine.Start(Program.Settings.discovery_port);
            BluetoothServerEngine.Start();

            AppLogger.Info("Service", string.Format(
                "PCControllerService v{0} started as {1} on TCP {2} / UDP {3} (CredProvider={4}, VaultConfigured={5})",
                AppPaths.Version,
                Environment.UserName,
                Program.Settings.port,
                Program.Settings.discovery_port,
                MachinePaths.IsCredentialProviderInstalled(),
                UnlockVault.GetMetadata()["configured"]));

            _agentWatchThread = new Thread(AgentWatchLoop);
            _agentWatchThread.IsBackground = true;
            _agentWatchThread.Name = "SessionAgentWatch";
            _agentWatchThread.Start();
        }

        public void StopCore()
        {
            _stopping = true;
            try { ServiceIpcServer.Stop(); } catch { }
            try { UnlockPipeServer.Stop(); } catch { }
            try { TelemetryEngine.Stop(); } catch { }
            try { UdpDiscoveryEngine.Stop(); } catch { }
            try { BluetoothSpeakerEngine.Shutdown(); } catch { }
            try { BluetoothServerEngine.Stop(); } catch { }
            try { HttpServerEngine.Stop(); } catch { }
            try
            {
                if (Program.UiHost != null && !Program.UiHost.IsDisposed && Program.UiHost.IsHandleCreated)
                {
                    Program.UiHost.BeginInvoke((MethodInvoker)delegate
                    {
                        try { Application.ExitThread(); } catch { }
                    });
                }
            }
            catch { }
            try { if (_uiThread != null && _uiThread.IsAlive) _uiThread.Join(1500); } catch { }
            AppLogger.Info("Service", "PCControllerService stopped cleanly.");
        }

        private void AgentWatchLoop()
        {
            // Short boot delay before first interactive agent check
            for (int i = 0; i < 6 && !_stopping; i++) Thread.Sleep(500);
            while (!_stopping)
            {
                try { EnsureInteractiveAgentRunning(); } catch { }
                for (int i = 0; i < 20 && !_stopping; i++) Thread.Sleep(500);
            }
        }

        private void EnsureInteractiveAgentRunning()
        {
            if (_stopping || !MachinePaths.IsRunningAsSystem()) return;
            uint sid = SessionStateHelper.WTSGetActiveConsoleSessionId();
            if (sid == 0xFFFFFFFFu) return;

            // Check if PCController.exe is already running in that user session
            bool found = false;
            try
            {
                Process[] procs = Process.GetProcessesByName("PCController");
                for (int i = 0; i < procs.Length; i++)
                {
                    try { if ((uint)procs[i].SessionId == sid) { found = true; break; } } catch { }
                }
            }
            catch { }

            if (found) return;

            // Avoid tight spawn loops if session is still on pre-logon Winlogon screen
            if (sid == _lastLaunchedSession && (DateTime.UtcNow - _lastLaunchAttemptUtc).TotalSeconds < 20)
                return;

            string lockState = SessionStateHelper.GetSessionLockState();
            if (lockState == "no_session") return;

            _lastLaunchedSession = sid;
            _lastLaunchAttemptUtc = DateTime.UtcNow;
            WinlogonHelper.LaunchUserAgentInSession(sid);
        }
    }
}
#endif
