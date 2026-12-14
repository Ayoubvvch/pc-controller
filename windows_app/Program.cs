using System;
using System.Drawing;
using System.Net;
using System.Runtime.InteropServices;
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

        private static DashboardWindow _mainWindow;
        private static Mutex _singleInstanceMutex;
        private static EventWaitHandle _showWindowEvent;
        private static volatile bool _shuttingDown = false;

        [STAThread]
        public static void Main(string[] args)
        {
            bool hasMinimizedArg = false;
            if (args != null)
            {
                foreach (string arg in args)
                {
                    if (string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "-m", StringComparison.OrdinalIgnoreCase))
                    {
                        hasMinimizedArg = true;
                    }
                }
            }

            bool createdNew;
            _singleInstanceMutex = new Mutex(true, "Local\\PCController_SingleInstance_v4", out createdNew);
            if (!createdNew)
            {
                if (!hasMinimizedArg)
                {
                    try
                    {
                        using (EventWaitHandle existingEvent = EventWaitHandle.OpenExisting("Local\\PCController_ShowWindow_v4"))
                        {
                            existingEvent.Set();
                        }
                    }
                    catch { }
                }
                return;
            }

            try { SetProcessDPIAware(); } catch { }
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls | (SecurityProtocolType)768; } catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Settings = AppSettings.Load();
            AppIcon = LoadExecutableIcon();
            AuthManager.Load();
            PowerManager.InitOnStartup();

            bool startHidden = hasMinimizedArg || Settings.start_minimized;
            _mainWindow = new DashboardWindow(startHidden);
            UiHost = _mainWindow;
            Tray = new TrayHub(_mainWindow);

            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\PCController_ShowWindow_v4");
            Thread showListener = new Thread(WaitForShowSignal);
            showListener.IsBackground = true;
            showListener.Start();

            SoundEngine.WarmUp();
            AudioEngine.WarmUp();
            ClipboardManagerService.Start();
            TelemetryEngine.Start();
            HttpServerEngine.Start(Settings.port);
            UdpDiscoveryEngine.Start(Settings.discovery_port);

            AppLogger.Info("Boot", string.Format("PC Controller v{0} started on {1}:{2} (hidden={3})",
                AppPaths.Version, NetworkUtils.GetPrimaryLanIp(), Settings.port, startHidden));

            if (Settings.auto_check_updates)
            {
                ScheduleStartupUpdateCheck();
            }

            Application.Run(_mainWindow);
            CleanupOnExit();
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

        private static void WaitForShowSignal()
        {
            while (!_shuttingDown && _showWindowEvent != null)
            {
                try
                {
                    if (_showWindowEvent.WaitOne(1000))
                    {
                        if (_shuttingDown) break;
                        if (_mainWindow != null && !_mainWindow.IsDisposed && _mainWindow.IsHandleCreated)
                        {
                            _mainWindow.BeginInvoke((MethodInvoker)delegate { _mainWindow.ShowAndFocus(); });
                        }
                    }
                }
                catch
                {
                    if (_shuttingDown) break;
                }
            }
        }

        private static void ScheduleStartupUpdateCheck()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(3500);
                if (_shuttingDown) return;
                UpdateManager.CheckForUpdatesAsync(delegate(UpdateCheckResult res)
                {
                    if (!_shuttingDown && res != null && res.Success && res.UpdateAvailable)
                    {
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
                });
            });
        }

        public static void RestartServer()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    UdpDiscoveryEngine.Stop();
                    HttpServerEngine.Stop();
                    Thread.Sleep(250);
                    HttpServerEngine.Start(Settings.port);
                    UdpDiscoveryEngine.Start(Settings.discovery_port);
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "server_restart",
                        kind = "success",
                        title = "Server Restarted",
                        subtitle = string.Format("Listening on TCP {0} / UDP {1}", Settings.port, Settings.discovery_port),
                        badge = "ONLINE",
                        duration_ms = 3200,
                        sound = "done"
                    });
                }
                catch (Exception ex)
                {
                    AppLogger.Info("Server", "Restart failed: " + ex.Message);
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
                            _mainWindow.ForceClose();
                            Application.Exit();
                        });
                    }
                    else
                    {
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
            _shuttingDown = true;
            try { ClipboardManagerService.Stop(); } catch { }
            try { TelemetryEngine.Stop(); } catch { }
            try { UdpDiscoveryEngine.Stop(); } catch { }
            try { HttpServerEngine.Stop(); } catch { }
            try { if (Tray != null) Tray.Dispose(); } catch { }
            try { if (_showWindowEvent != null) _showWindowEvent.Set(); } catch { }
            try { if (_singleInstanceMutex != null) _singleInstanceMutex.ReleaseMutex(); } catch { }
        }
    }
}
