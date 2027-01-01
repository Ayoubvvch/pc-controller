using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PCControllerApp
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        public static AppSettings Settings;
        public static Control UiHost;
        public static TrayHub Tray;
        public static Icon AppIcon;
        public static event Action OnDndChanged;
        public static event Action OnAutoUpdateChanged;
        public static event Action OnBluetoothChanged;
        private static readonly AutoResetEvent _autoUpdateWake = new AutoResetEvent(false);

        public static void SetBluetoothEnabled(bool enabled, string source)
        {
            if (Settings == null) return;
            bool changed = Settings.bluetooth_enabled != enabled;
            Settings.bluetooth_enabled = enabled;
            Settings.Save();
            if (changed)
            {
                AppLogger.Info("BT", enabled
                    ? ("Bluetooth RFCOMM server enabled" + (string.IsNullOrEmpty(source) ? "" : " (" + source + ")"))
                    : ("Bluetooth RFCOMM server disabled" + (string.IsNullOrEmpty(source) ? "" : " (" + source + ")")));
            }
            if (enabled) BluetoothServerEngine.Start();
            else BluetoothServerEngine.Stop();
            Action cb = OnBluetoothChanged;
            if (cb != null) { try { cb(); } catch { } }
            if (Tray != null)
            {
                if (_mainWindow != null && !_mainWindow.IsDisposed && _mainWindow.IsHandleCreated && _mainWindow.InvokeRequired)
                {
                    try { _mainWindow.BeginInvoke((MethodInvoker)delegate { if (Tray != null) Tray.SyncChecks(); }); } catch { }
                }
                else
                {
                    Tray.SyncChecks();
                }
            }
        }

        public static void SetAutoUpdateMode(bool enabled, string source)
        {
            if (Settings == null) return;
            bool changed = Settings.auto_update != enabled;
            Settings.auto_update = enabled;
            if (enabled) Settings.auto_check_updates = true;
            Settings.Save();
            if (changed)
            {
                AppLogger.Info("Updater", enabled
                    ? ("100% Automatic Updates ON" + (string.IsNullOrEmpty(source) ? "" : " (" + source + ")"))
                    : ("100% Automatic Updates OFF — manual install only" + (string.IsNullOrEmpty(source) ? "" : " (" + source + ")")));
            }
            if (enabled)
            {
                UpdateManager.ResetAutoFailCooldown();
                TriggerAutoUpdateCheckNow();
            }
            Action cb = OnAutoUpdateChanged;
            if (cb != null) { try { cb(); } catch { } }
            if (Tray != null)
            {
                if (_mainWindow != null && !_mainWindow.IsDisposed && _mainWindow.IsHandleCreated && _mainWindow.InvokeRequired)
                {
                    try { _mainWindow.BeginInvoke((MethodInvoker)delegate { if (Tray != null) Tray.SyncChecks(); }); } catch { }
                }
                else
                {
                    Tray.SyncChecks();
                }
            }
        }

        public static void TriggerAutoUpdateCheckNow()
        {
            try { _autoUpdateWake.Set(); } catch { }
        }

        public static bool IsMainWindowVisible()
        {
            try
            {
                DashboardWindow w = _mainWindow;
                if (w == null || w.IsDisposed) return false;
                return w.Visible && w.WindowState != FormWindowState.Minimized;
            }
            catch { return false; }
        }

        public static void SetDndMode(bool enabled, string source)
        {
            if (Settings == null) return;
            bool changed = Settings.silent_mode != enabled;
            Settings.silent_mode = enabled;
            Settings.Save();
            if (AgentMode)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    ServiceAgentBridge.SendCommand(new Dictionary<string, object> { { "cmd", "set_dnd" }, { "enabled", enabled } }, 2500);
                });
            }
            if (enabled) ToastManager.DismissAll();
            else ToastManager.ResetSuppressedCount();
            if (changed)
            {
                AppLogger.Info("DND", enabled
                    ? ("Focus Mode (DND) ON — all sounds & popups silenced" + (string.IsNullOrEmpty(source) ? "" : " (" + source + ")"))
                    : ("Focus Mode (DND) OFF — notifications resumed" + (string.IsNullOrEmpty(source) ? "" : " (" + source + ")")));
            }
            Action cb = OnDndChanged;
            if (cb != null) { try { cb(); } catch { } }
            if (Tray != null)
            {
                if (_mainWindow != null && !_mainWindow.IsDisposed && _mainWindow.IsHandleCreated && _mainWindow.InvokeRequired)
                {
                    try { _mainWindow.BeginInvoke((MethodInvoker)delegate { if (Tray != null) Tray.SyncChecks(); }); } catch { }
                }
                else
                {
                    Tray.SyncChecks();
                }
            }
        }

        private const string PipeName = "PCController_CmdPipe_v4";
        private static DashboardWindow _mainWindow;
        private static Mutex _singleInstanceMutex;
        private static readonly object RestartLock = new object();
        private static volatile bool _shuttingDown = false;
        private static volatile bool _cleanedUp = false;
        public static volatile bool AgentMode = false;

        [STAThread]
        public static void Main(string[] args)
        {
            bool hasMinimizedArg = false;
            bool isUpdatedRestart = false;
            bool isAgentArg = false;
            bool isConfigureUnlock = false;
            List<string> sendPaths = new List<string>();
            if (args != null)
            {
                if (args.Length >= 1 && string.Equals(args[0], "--winlogon-wake", StringComparison.OrdinalIgnoreCase))
                {
                    try { InputEngine.SendCombo(0x10); } catch { } // VK_SHIFT wake pulse on Winlogon desktop
                    return;
                }
                if (args.Length >= 1 && string.Equals(args[0], "--winlogon-dismiss", StringComparison.OrdinalIgnoreCase))
                {
                    try { InputEngine.SendCombo(0x20); } catch { } // VK_SPACE dismisses Win11 lock screen curtain
                    return;
                }
                if (args.Length >= 1 && string.Equals(args[0], "--lock-workstation", StringComparison.OrdinalIgnoreCase))
                {
                    try { PowerManager.LockWorkStationDirect(); } catch { }
                    return;
                }
                if (args.Length >= 1 && string.Equals(args[0], "--monitor-off", StringComparison.OrdinalIgnoreCase))
                {
                    try { PowerManager.MonitorOffDirect(); } catch { }
                    return;
                }
                if (args.Length >= 1 && string.Equals(args[0], "--monitor-on", StringComparison.OrdinalIgnoreCase))
                {
                    try { PowerManager.MonitorOnDirect(); } catch { }
                    return;
                }
                if (args.Length >= 1 && (string.Equals(args[0], "--tiktok-launch", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(args[0], "--tiktok-open-chrome", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        try { SetProcessDPIAware(); } catch { }
                        TikTokEngine.OpenRealChromeInteractive();
                    }
                    catch { }
                    return;
                }
                if (args.Length >= 1 && string.Equals(args[0], "--tiktok-position", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        try { SetProcessDPIAware(); } catch { }
                        bool top = args.Length < 2 || args[1] != "0";
                        TikTokEngine.PositionTikTokWindowInteractive(top);
                    }
                    catch { }
                    return;
                }
                if (args.Length >= 2 && string.Equals(args[0], "--session-input", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        try { SetProcessDPIAware(); } catch { }
                        string raw = Encoding.UTF8.GetString(Convert.FromBase64String(args[1]));
                        if (raw.StartsWith("T|")) InputEngine.SendUnicodeText(raw.Substring(2));
                        else if (raw.StartsWith("S|")) InputEngine.SendShortcut(raw.Substring(2));
                        else if (raw.StartsWith("K|"))
                        {
                            string[] ps = raw.Substring(2).Split(',');
                            byte[] vks = new byte[ps.Length];
                            for (int k = 0; k < ps.Length; k++) vks[k] = byte.Parse(ps[k]);
                            InputEngine.SendCombo(vks);
                        }
                        else if (raw.StartsWith("M|"))
                        {
                            string[] ps = raw.Split('|');
                            if (ps.Length >= 5) InputEngine.HandleMouse(ps[1], int.Parse(ps[2]), int.Parse(ps[3]), int.Parse(ps[4]));
                        }
                        else if (raw.StartsWith("C|"))
                        {
                            string[] ps = raw.Split('|');
                            if (ps.Length >= 5)
                            {
                                int ax = int.Parse(ps[1]), ay = int.Parse(ps[2]), dlt = int.Parse(ps[4]);
                                string act = ps[3];
                                System.Windows.Forms.Cursor.Position = new System.Drawing.Point(ax, ay);
                                Thread.Sleep(18);
                                if (act != "move" && act != "hover")
                                {
                                    if (act == "scroll_up") InputEngine.HandleMouse("scroll", 0, 0, Math.Abs(dlt) > 0 ? Math.Abs(dlt) : 240);
                                    else if (act == "scroll_down") InputEngine.HandleMouse("scroll", 0, 0, -(Math.Abs(dlt) > 0 ? Math.Abs(dlt) : 240));
                                    else InputEngine.HandleMouse(act, 0, 0, dlt);
                                }
                            }
                        }
                    }
                    catch { }
                    return;
                }
                if (args.Length >= 6 && string.Equals(args[0], "--screen-stream-pipe", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        try { SetProcessDPIAware(); } catch { }
                        string pipeName = args[1];
                        string target = args[2];
                        int qual = 60; int.TryParse(args[3], out qual);
                        int fps = 18; int.TryParse(args[4], out fps);
                        int maxW = 1280; int.TryParse(args[5], out maxW);
                        ScreenCaptureEngine.RunPipeStreamLoop(pipeName, target, qual, fps, maxW);
                    }
                    catch { }
                    return;
                }
                if (args.Length >= 4 && string.Equals(args[0], "--winlogon-capture", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        SetProcessDPIAware();
                        string outImg = args[1];
                        string target = args[2];
                        int qual = 70; int.TryParse(args[3], out qual);
                        int[] b, c;
                        byte[] jpg = ScreenCaptureEngine.CaptureJpegBytes(target, qual, out b, out c);
                        if (jpg != null)
                        {
                            File.WriteAllBytes(outImg, jpg);
                            if (b != null && c != null && b.Length == 4 && c.Length == 2)
                            {
                                File.WriteAllText(outImg + ".meta", string.Format("{0},{1},{2},{3},{4},{5}", b[0], b[1], b[2], b[3], c[0], c[1]), Encoding.ASCII);
                            }
                        }
                    }
                    catch { }
                    return;
                }
                for (int i = 0; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (string.IsNullOrWhiteSpace(arg)) continue;
                    if (string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "-m", StringComparison.OrdinalIgnoreCase))
                    {
                        hasMinimizedArg = true;
                    }
                    else if (string.Equals(arg, "--agent", StringComparison.OrdinalIgnoreCase))
                    {
                        isAgentArg = true;
                    }
                    else if (string.Equals(arg, "--configure-unlock", StringComparison.OrdinalIgnoreCase))
                    {
                        isConfigureUnlock = true;
                    }
                    else if (string.Equals(arg, "--updated", StringComparison.OrdinalIgnoreCase))
                    {
                        isUpdatedRestart = true;
                    }
                    else if (string.Equals(arg, "--send", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "/send", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    else if (!arg.StartsWith("-") && (File.Exists(arg) || Directory.Exists(arg)))
                    {
                        sendPaths.Add(arg);
                    }
                }
            }

            if (isConfigureUnlock)
            {
                if (!MachinePaths.IsRunningAsAdmin())
                {
                    try
                    {
                        System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            Arguments = "--configure-unlock",
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        System.Diagnostics.Process.Start(psi);
                        return;
                    }
                    catch
                    {
                        MessageBox.Show("Remote Unlock Setup requires Administrator privileges (UAC) to encrypt the DPAPI vault and configure Credential Provider.", "PC Controller", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                UnlockSetupForm.ShowDialogStandalone();
                return;
            }

            AgentMode = isAgentArg || MachinePaths.IsServiceModeEnabled();

            bool createdNew;
            _singleInstanceMutex = new Mutex(true, "Local\\PCController_SingleInstance_v4", out createdNew);
            if (!createdNew && isUpdatedRestart)
            {
                try
                {
                    // Wait smoothly for the previous pre-update instance to finish closing
                    createdNew = _singleInstanceMutex.WaitOne(6000);
                }
                catch (AbandonedMutexException)
                {
                    createdNew = true;
                }
                catch { }
            }
            if (!createdNew)
            {
                if (sendPaths.Count > 0)
                {
                    StringBuilder sb = new StringBuilder("SEND");
                    for (int i = 0; i < sendPaths.Count; i++)
                    {
                        sb.Append("|").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(sendPaths[i])));
                    }
                    SendPipeCommand(sb.ToString());
                }
                else if (!hasMinimizedArg)
                {
                    SendPipeCommand("SHOW");
                }
                return;
            }

            try { SetProcessDPIAware(); } catch { }
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls | (SecurityProtocolType)768; } catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Settings = AppSettings.Load();
            StartupManager.RecordExecutablePath();
            AppIcon = LoadExecutableIcon();
            AuthManager.Load();
            PowerManager.InitOnStartup();
            PhotoVaultEngine.EnsureMountedOnStartup();

            bool startHidden = hasMinimizedArg || Settings.start_minimized || sendPaths.Count > 0;
            _mainWindow = new DashboardWindow(startHidden);
            UiHost = _mainWindow;
            Tray = new TrayHub(_mainWindow);

            Thread pipeThread = new Thread(ListenPipeLoop);
            pipeThread.IsBackground = true;
            pipeThread.Start();

            SoundEngine.WarmUp();
            AudioEngine.WarmUp();
            ClipboardManagerService.Start();
            TelemetryEngine.Start();
            if (AgentMode)
            {
                // Thin Agent Mode: SYSTEM Windows Service owns TCP 5050, UDP 5051, BT RFCOMM & Unlock Pipe
                ServiceAgentBridge.Start();
                AppLogger.Info("Boot", string.Format("PC Controller v{0} started in Thin Agent Mode (ServiceMode=true, hidden={1})",
                    AppPaths.Version, startHidden));
            }
            else
            {
                HttpServerEngine.Start(Settings.port);
                UdpDiscoveryEngine.Start(Settings.discovery_port);
                BluetoothServerEngine.Start();
                AppLogger.Info("Boot", string.Format("PC Controller v{0} started on {1}:{2} (BT={3}, hidden={4})",
                    AppPaths.Version, NetworkUtils.GetPrimaryLanIp(), Settings.port, Settings.bluetooth_enabled ? "on" : "off", startHidden));
            }

            if (sendPaths.Count > 0)
            {
                string[] queued = sendPaths.ToArray();
                ThreadPool.QueueUserWorkItem(delegate { OutboxManager.EnqueuePaths(queued); });
            }

            if (isUpdatedRestart)
            {
                AppLogger.Info("Updater", "Successfully restarted on v" + AppPaths.Version + " after update.");
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "update_completed",
                    kind = "success",
                    title = "Updated to v" + AppPaths.Version,
                    subtitle = "PC Controller updated automatically and is ready.",
                    badge = "UPDATED",
                    duration_ms = 5000,
                    sound = "done"
                });
            }

            StartAutoUpdateScheduler();

            Application.Run(_mainWindow);
            CleanupOnExit();
        }

        private static void SendPipeCommand(string line)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (NamedPipeClientStream cli = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                    {
                        cli.Connect(1200);
                        using (StreamWriter sw = new StreamWriter(cli, Encoding.UTF8))
                        {
                            sw.WriteLine(line);
                            sw.Flush();
                        }
                        return;
                    }
                }
                catch { Thread.Sleep(100); }
            }
        }

        private static Icon LoadExecutableIcon()
        {
            try
            {
                Icon ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ico != null) return ico;
            }
            catch { }

            try
            {
                using (Bitmap bmp = new Bitmap(32, 32))
                using (Graphics g = Graphics.FromImage(bmp))
                using (SolidBrush br = new SolidBrush(Color.FromArgb(59, 130, 246)))
                {
                    g.Clear(Color.Transparent);
                    g.FillEllipse(br, 2, 2, 28, 28);
                    return Icon.FromHandle(bmp.GetHicon());
                }
            }
            catch
            {
                return SystemIcons.Application;
            }
        }

        private static void ListenPipeLoop()
        {
            while (!_shuttingDown)
            {
                try
                {
                    using (NamedPipeServerStream srv = new NamedPipeServerStream(PipeName, PipeDirection.In, 8))
                    {
                        srv.WaitForConnection();
                        if (_shuttingDown) break;
                        string line;
                        using (StreamReader sr = new StreamReader(srv, Encoding.UTF8))
                        {
                            line = sr.ReadLine();
                        }
                        if (!string.IsNullOrEmpty(line))
                        {
                            HandlePipeMessage(line);
                        }
                    }
                }
                catch
                {
                    if (_shuttingDown) break;
                    Thread.Sleep(50);
                }
            }
        }

        private static void HandlePipeMessage(string line)
        {
            if (line == "SHOW")
            {
                if (_mainWindow != null && !_mainWindow.IsDisposed && _mainWindow.IsHandleCreated)
                {
                    _mainWindow.BeginInvoke((MethodInvoker)delegate { _mainWindow.ShowAndFocus(); });
                }
            }
            else if (line.StartsWith("SEND|"))
            {
                string[] parts = line.Substring(5).Split('|');
                List<string> paths = new List<string>();
                for (int i = 0; i < parts.Length; i++)
                {
                    if (string.IsNullOrEmpty(parts[i])) continue;
                    try { paths.Add(Encoding.UTF8.GetString(Convert.FromBase64String(parts[i]))); } catch { }
                }
                if (paths.Count > 0)
                {
                    OutboxManager.EnqueuePaths(paths.ToArray());
                }
            }
            else if (line.StartsWith("CLIP|"))
            {
                try
                {
                    string txt = Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(5)));
                    if (!string.IsNullOrEmpty(txt))
                    {
                        ClipboardManagerService.SetWindowsClipboard(txt);
                        string prev = txt.Length > 52 ? txt.Substring(0, 52).Replace("\n", " ").Replace("\r", "") : txt.Replace("\n", " ").Replace("\r", "");
                        ToastManager.ShowOrUpdate(new ToastPayload
                        {
                            id = "win11_share_clip_" + DateTime.UtcNow.Ticks,
                            kind = "clipboard",
                            title = "Shared Link / Text Copied",
                            subtitle = prev,
                            meta = "Synced to PC & Phone Win+V Clipboard",
                            badge = "WIN11 SHARE",
                            duration_ms = 4200,
                            sound = "clip"
                        });
                    }
                }
                catch { }
            }
        }

        private static void StartAutoUpdateScheduler()
        {
            Thread t = new Thread((ThreadStart)delegate
            {
                try
                {
                    bool didNotifyOnlyCheck = false;
                    // Short initial grace period after boot so UI/server finish warming up first
                    if (_autoUpdateWake.WaitOne(4000))
                    {
                        // Early manual signal (e.g. user clicked toggle immediately)
                    }

                    while (!_shuttingDown)
                    {
                        bool autoInstall = Settings != null && Settings.auto_update;
                        bool autoCheck = Settings != null && Settings.auto_check_updates;

                        if (!autoInstall && (!autoCheck || didNotifyOnlyCheck))
                        {
                            // True zero-CPU park when Auto-Update is OFF and launch check is done
                            _autoUpdateWake.WaitOne();
                            continue;
                        }

                        if (!UpdateManager.IsBusy)
                        {
                            UpdateCheckResult res = UpdateManager.CheckForUpdatesSync();
                            if (_shuttingDown) break;

                            if (res != null && res.Success && res.UpdateAvailable)
                            {
                                if (Settings != null && Settings.auto_update)
                                {
                                    if (!UpdateManager.IsAutoRetryCoolingDown(res.LatestVersion))
                                    {
                                        AppLogger.Info("Updater", "Auto-Update found v" + res.LatestVersion + " — preparing automatic install...");
                                        // Never interrupt an active file transfer mid-stream
                                        int waitLoops = 0;
                                        while (!_shuttingDown && Settings != null && Settings.auto_update &&
                                               TransferRegistry.GetActiveCount() > 0 && waitLoops < 15)
                                        {
                                            if (waitLoops == 0)
                                            {
                                                AppLogger.Info("Updater", "Deferring auto-update v" + res.LatestVersion + " until active transfer(s) finish.");
                                            }
                                            waitLoops++;
                                            _autoUpdateWake.WaitOne(60 * 1000);
                                        }

                                        if (!_shuttingDown && Settings != null && Settings.auto_update &&
                                            !UpdateManager.IsBusy && TransferRegistry.GetActiveCount() == 0)
                                        {
                                            bool startMin = !IsMainWindowVisible();
                                            UpdateManager.DownloadAndInstallUpdateAsync(res, null, null, true, startMin);
                                        }
                                    }
                                }
                                else if (!didNotifyOnlyCheck)
                                {
                                    didNotifyOnlyCheck = true;
                                    AppLogger.Info("Updater", "Update available: v" + res.LatestVersion);
                                    ToastManager.ShowOrUpdate(new ToastPayload
                                    {
                                        id = "update_available",
                                        kind = "info",
                                        title = "Update v" + res.LatestVersion + " Ready",
                                        subtitle = "1-click upgrade available for PC Controller",
                                        badge = "NEW",
                                        duration_ms = 8000,
                                        sound = "clip",
                                        actionLabel = "Update Now",
                                        onActionClick = delegate
                                        {
                                            if (_mainWindow != null && !_mainWindow.IsDisposed)
                                            {
                                                _mainWindow.ShowAndFocus();
                                                _mainWindow.NavigateToSettingsAndCheckUpdate();
                                            }
                                        }
                                    });
                                }
                            }
                            else if (!autoInstall)
                            {
                                didNotifyOnlyCheck = true;
                            }
                        }

                        // Re-check GitHub Releases every 30 minutes when Auto-Update is ON (0% idle CPU)
                        _autoUpdateWake.WaitOne(30 * 60 * 1000);
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Name = "PCControllerAutoUpdater";
            t.Start();
        }

        public static void RestartServer()
        {
            if (AgentMode)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    ServiceAgentBridge.SendCommand(new Dictionary<string, object> { { "cmd", "restart_server" } }, 4000);
                });
                return;
            }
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
                        if (_shuttingDown) return;
                        HttpServerEngine.Start(Settings.port);
                        UdpDiscoveryEngine.Start(Settings.discovery_port);
                        BluetoothServerEngine.Start();
                        ToastManager.ShowOrUpdate(new ToastPayload
                        {
                            id = "server_restart",
                            kind = "success",
                            title = "Server Restarted",
                            subtitle = string.Format("TCP {0} / UDP {1}  •  BT: {2}", Settings.port, Settings.discovery_port, BluetoothServerEngine.GetShortSummary()),
                            badge = "ONLINE",
                            duration_ms = 3200,
                            sound = "done"
                        });
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Info("Server", "Restart failed: " + ex.Message);
                    }
                }
            });
        }

        public static void QuitApplication()
        {
            _shuttingDown = true;
            try
            {
                if (_mainWindow != null && !_mainWindow.IsDisposed)
                {
                    if (_mainWindow.InvokeRequired)
                    {
                        _mainWindow.BeginInvoke((MethodInvoker)delegate
                        {
                            ToastManager.DismissAll();
                            _mainWindow.ForceClose();
                            Application.Exit();
                        });
                    }
                    else
                    {
                        ToastManager.DismissAll();
                        _mainWindow.ForceClose();
                        Application.Exit();
                    }
                }
                else
                {
                    Application.Exit();
                }
            }
            catch
            {
                Environment.Exit(0);
            }
        }

        private static void CleanupOnExit()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            _shuttingDown = true;
            try { _autoUpdateWake.Set(); } catch { }
            try { ServiceAgentBridge.Stop(); } catch { }
            try { ClipboardManagerService.Stop(); } catch { }
            try { TelemetryEngine.Stop(); } catch { }
            try { UdpDiscoveryEngine.Stop(); } catch { }
            try { BluetoothSpeakerEngine.Shutdown(); } catch { }
            try { BluetoothServerEngine.Stop(); } catch { }
            try { HttpServerEngine.Stop(); } catch { }
            try { if (Tray != null) Tray.Dispose(); } catch { }
            try { using (NamedPipeClientStream cli = new NamedPipeClientStream(".", PipeName, PipeDirection.Out)) cli.Connect(40); } catch { }
            try { if (_singleInstanceMutex != null) _singleInstanceMutex.ReleaseMutex(); } catch { }
        }
    }
}
