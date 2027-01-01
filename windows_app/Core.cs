using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PCControllerApp
{
    internal static class AppPaths
    {
        public const string Version = "6.1.1";
        public const string RepoOwner = "Ayoubvvch";
        public const string RepoName = "pc-controller";

        public static string DataDir
        {
            get
            {
                string d;
                if (MachinePaths.IsRunningAsSystem() || MachinePaths.IsServiceModeEnabled())
                {
                    d = MachinePaths.ProgramDataDir;
                }
                else
                {
                    d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCController");
                }
                if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string ScreenshotsDir
        {
            get
            {
                string d = Path.Combine(DataDir, "screenshots");
                if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string DefaultDownloadsDir
        {
            get
            {
                string dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (MachinePaths.IsRunningAsSystem())
                {
                    try
                    {
                        string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");
                        if (Directory.Exists(usersRoot))
                        {
                            string best = null;
                            DateTime bestTime = DateTime.MinValue;
                            string[] dirs = Directory.GetDirectories(usersRoot);
                            for (int i = 0; i < dirs.Length; i++)
                            {
                                string n = Path.GetFileName(dirs[i]);
                                if (string.Equals(n, "Public", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(n, "Default", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(n, "Default User", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(n, "All Users", StringComparison.OrdinalIgnoreCase)) continue;
                                string cand = Path.Combine(dirs[i], "Downloads");
                                if (Directory.Exists(cand))
                                {
                                    DateTime mt = Directory.GetLastWriteTimeUtc(cand);
                                    if (mt > bestTime) { bestTime = mt; best = cand; }
                                }
                            }
                            if (best != null) return best;
                        }
                    }
                    catch { }
                }
                return dl;
            }
        }

        public static string SettingsFile { get { return Path.Combine(DataDir, "app_settings.json"); } }
        public static string AuthDevicesFile { get { return Path.Combine(DataDir, "authorized_devices.json"); } }
        public static string ClipboardHistoryFile { get { return Path.Combine(DataDir, "clipboard_history.json"); } }
        public static string PowerTimerFile { get { return Path.Combine(DataDir, "power_timer.json"); } }
        public static string LastLoopFile { get { return Path.Combine(DataDir, "last_loop_video.txt"); } }
        public static string LogFile { get { return Path.Combine(DataDir, "app.log"); } }
    }

    internal class AppSettings
    {
        public int port = 5050;
        public int discovery_port = 5051;
        public bool sounds_enabled = true;
        public bool silent_mode = false;
        public bool dnd_allow_errors = false;
        public bool start_minimized = false;
        public bool auto_check_updates = true;
        public bool auto_update = true;
        public bool bluetooth_enabled = true;
        public string upload_dir = "";
        public bool vault_enabled = false;
        public string vault_drive_letter = "P";
        public string vault_path = "";
        public bool vault_sync_videos = true;
        public bool vault_persist_on_boot = true;
        public int vault_duplicates_skipped = 0;
        public string vault_last_sync = "";
        public string vault_local_key = "";

        private static readonly object FileLock = new object();

        public string GetEffectiveUploadDir()
        {
            if (!string.IsNullOrEmpty(upload_dir) && Directory.Exists(upload_dir)) return upload_dir;
            string dl = AppPaths.DefaultDownloadsDir;
            try { if (!Directory.Exists(dl)) Directory.CreateDirectory(dl); } catch { }
            return dl;
        }

        public static AppSettings Load()
        {
            AppSettings s = new AppSettings();
            lock (FileLock)
            {
                try
                {
                    if (File.Exists(AppPaths.SettingsFile))
                    {
                        string raw = File.ReadAllText(AppPaths.SettingsFile, Encoding.UTF8);
                        JavaScriptSerializer ser = new JavaScriptSerializer();
                        Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(raw);
                        if (d != null)
                        {
                            if (d.ContainsKey("port")) s.port = Convert.ToInt32(d["port"]);
                            if (d.ContainsKey("discovery_port")) s.discovery_port = Convert.ToInt32(d["discovery_port"]);
                            if (d.ContainsKey("sounds_enabled")) s.sounds_enabled = Convert.ToBoolean(d["sounds_enabled"]);
                            if (d.ContainsKey("silent_mode")) s.silent_mode = Convert.ToBoolean(d["silent_mode"]);
                            if (d.ContainsKey("dnd_allow_errors")) s.dnd_allow_errors = Convert.ToBoolean(d["dnd_allow_errors"]);
                            if (d.ContainsKey("start_minimized")) s.start_minimized = Convert.ToBoolean(d["start_minimized"]);
                            if (d.ContainsKey("auto_check_updates")) s.auto_check_updates = Convert.ToBoolean(d["auto_check_updates"]);
                            if (d.ContainsKey("auto_update")) s.auto_update = Convert.ToBoolean(d["auto_update"]);
                            if (d.ContainsKey("bluetooth_enabled")) s.bluetooth_enabled = Convert.ToBoolean(d["bluetooth_enabled"]);
                            if (d.ContainsKey("upload_dir") && d["upload_dir"] != null) s.upload_dir = d["upload_dir"].ToString();
                            if (d.ContainsKey("vault_enabled")) s.vault_enabled = Convert.ToBoolean(d["vault_enabled"]);
                            if (d.ContainsKey("vault_drive_letter") && d["vault_drive_letter"] != null) s.vault_drive_letter = d["vault_drive_letter"].ToString();
                            if (d.ContainsKey("vault_path") && d["vault_path"] != null) s.vault_path = d["vault_path"].ToString();
                            if (d.ContainsKey("vault_sync_videos")) s.vault_sync_videos = Convert.ToBoolean(d["vault_sync_videos"]);
                            if (d.ContainsKey("vault_persist_on_boot")) s.vault_persist_on_boot = Convert.ToBoolean(d["vault_persist_on_boot"]);
                            if (d.ContainsKey("vault_duplicates_skipped")) s.vault_duplicates_skipped = Convert.ToInt32(d["vault_duplicates_skipped"]);
                            if (d.ContainsKey("vault_last_sync") && d["vault_last_sync"] != null) s.vault_last_sync = d["vault_last_sync"].ToString();
                            if (d.ContainsKey("vault_local_key") && d["vault_local_key"] != null) s.vault_local_key = d["vault_local_key"].ToString();
                        }
                    }
                }
                catch { }
            }
            if (s.port <= 0 || s.port > 65535) s.port = 5050;
            if (s.discovery_port <= 0 || s.discovery_port > 65535) s.discovery_port = 5051;
            if (string.IsNullOrEmpty(s.vault_local_key))
            {
                s.vault_local_key = GenerateLocalKey();
                s.Save();
            }
            return s;
        }

        private static string GenerateLocalKey()
        {
            byte[] buf = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) { rng.GetBytes(buf); }
            StringBuilder sb = new StringBuilder(32);
            for (int i = 0; i < buf.Length; i++) sb.Append(buf[i].ToString("x2"));
            return sb.ToString();
        }

        public string GetOrCreateVaultLocalKey()
        {
            if (string.IsNullOrEmpty(vault_local_key))
            {
                vault_local_key = GenerateLocalKey();
                Save();
            }
            return vault_local_key;
        }

        public void Save()
        {
            lock (FileLock)
            {
                try
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["port"] = port;
                    d["discovery_port"] = discovery_port;
                    d["sounds_enabled"] = sounds_enabled;
                    d["silent_mode"] = silent_mode;
                    d["dnd_allow_errors"] = dnd_allow_errors;
                    d["start_minimized"] = start_minimized;
                    d["auto_check_updates"] = auto_check_updates;
                    d["auto_update"] = auto_update;
                    d["bluetooth_enabled"] = bluetooth_enabled;
                    d["upload_dir"] = upload_dir ?? "";
                    d["vault_enabled"] = vault_enabled;
                    d["vault_drive_letter"] = string.IsNullOrEmpty(vault_drive_letter) ? "P" : vault_drive_letter.Substring(0, 1).ToUpperInvariant();
                    d["vault_path"] = vault_path ?? "";
                    d["vault_sync_videos"] = vault_sync_videos;
                    d["vault_persist_on_boot"] = vault_persist_on_boot;
                    d["vault_duplicates_skipped"] = vault_duplicates_skipped;
                    d["vault_last_sync"] = vault_last_sync ?? "";
                    d["vault_local_key"] = vault_local_key ?? "";
                    File.WriteAllText(AppPaths.SettingsFile, ser.Serialize(d), Encoding.UTF8);
                }
                catch { }
            }
        }
    }

    internal static class NativeHandleUtils
    {
        private const uint HANDLE_FLAG_INHERIT = 0x00000001;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        public static void DisableHandleInheritance(IntPtr handle)
        {
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return;
            try { SetHandleInformation(handle, HANDLE_FLAG_INHERIT, 0); } catch { }
        }
    }

    internal static class AppLogger
    {
        private static readonly object LogLock = new object();
        private static readonly List<string> Ring = new List<string>();
        public static event Action<string> OnLogAdded;

        public static void Info(string tag, string message)
        {
            string line = string.Format("[{0}] [{1}] {2}", DateTime.Now.ToString("HH:mm:ss"), tag, message);
            lock (LogLock)
            {
                Ring.Add(line);
                if (Ring.Count > 150) Ring.RemoveAt(0);
                try
                {
                    string logPath = AppPaths.LogFile;
                    try
                    {
                        FileInfo fi = new FileInfo(logPath);
                        if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                        {
                            string backup = logPath + ".old";
                            try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                            File.Move(logPath, backup);
                        }
                        File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine, Encoding.UTF8);
                    }
                    catch
                    {
                        string fbDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCController");
                        if (!Directory.Exists(fbDir)) Directory.CreateDirectory(fbDir);
                        string fbLog = Path.Combine(fbDir, "agent.log");
                        File.AppendAllText(fbLog, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine, Encoding.UTF8);
                    }
                }
                catch { }
            }
            Action<string> cb = OnLogAdded;
            if (cb != null)
            {
                try { cb(line); } catch { }
            }
        }

        public static void ClearLogs()
        {
            lock (LogLock)
            {
                Ring.Clear();
                try { File.WriteAllText(AppPaths.LogFile, "", Encoding.UTF8); } catch { }
            }
        }

        public static string[] GetRecentLogs()
        {
            lock (LogLock)
            {
                return Ring.ToArray();
            }
        }
    }

    internal static class NetworkUtils
    {
        public static string GetPrimaryLanIp()
        {
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    s.Connect("8.8.8.8", 65530);
                    IPEndPoint ep = s.LocalEndPoint as IPEndPoint;
                    if (ep != null)
                    {
                        string ip = ep.Address.ToString();
                        if (!ip.StartsWith("127.")) return ip;
                    }
                }
            }
            catch { }

            List<string> all = GetLocalIps();
            return all.Count > 0 ? all[0] : "127.0.0.1";
        }

        public static List<string> GetLocalIps()
        {
            List<string> ips = new List<string>();
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    s.Connect("8.8.8.8", 65530);
                    IPEndPoint ep = s.LocalEndPoint as IPEndPoint;
                    if (ep != null && !ep.Address.ToString().StartsWith("127."))
                    {
                        ips.Add(ep.Address.ToString());
                    }
                }
            }
            catch { }

            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = ua.Address.ToString();
                            if (!ip.StartsWith("127.") && !ip.StartsWith("169.254.") && !ips.Contains(ip))
                            {
                                ips.Add(ip);
                            }
                        }
                    }
                }
            }
            catch { }
            return ips;
        }
    }

    internal static class StartupManager
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppValueName = "PCControllerApp";

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AppValueName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch { return false; }
        }

        public static bool SetAutoStart(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return false;
                    if (enabled)
                    {
                        string exe = Application.ExecutablePath;
                        key.SetValue(AppValueName, "\"" + exe + "\" --minimized", RegistryValueKind.String);
                    }
                    else
                    {
                        try { key.DeleteValue(AppValueName, false); } catch { }
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool ConfigureWindowsFirewall(int tcpPort, int udpPort)
        {
            try
            {
                string exe = Application.ExecutablePath;
                string cmd = string.Format(
                    "netsh advfirewall firewall delete rule name=\"PC Controller App\" >nul 2>&1 & " +
                    "netsh advfirewall firewall delete rule name=\"PC Controller Ports\" >nul 2>&1 & " +
                    "netsh advfirewall firewall delete rule name=\"PC Controller TCP\" >nul 2>&1 & " +
                    "netsh advfirewall firewall delete rule name=\"PC Controller UDP\" >nul 2>&1 & " +
                    "netsh advfirewall firewall add rule name=\"PC Controller App\" dir=in action=allow program=\"{0}\" enable=yes profile=any & " +
                    "netsh advfirewall firewall add rule name=\"PC Controller TCP\" dir=in action=allow protocol=TCP localport={1} enable=yes profile=any & " +
                    "netsh advfirewall firewall add rule name=\"PC Controller UDP\" dir=in action=allow protocol=UDP localport={2} enable=yes profile=any",
                    exe, tcpPort, udpPort);

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c " + cmd;
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        p.WaitForExit(10000);
                        return p.ExitCode == 0;
                    }
                }
            }
            catch { }
            return false;
        }

        private const string SendToShortcutName = "Send to Phone (PC Controller).lnk";
        private const string ShellFileKeyPath = @"Software\Classes\*\shell\PCControllerSend";
        private const string ShellDirKeyPath = @"Software\Classes\Directory\shell\PCControllerSend";

        public static bool IsExplorerShareIntegrationEnabled()
        {
            try
            {
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), SendToShortcutName);
                if (File.Exists(lnk)) return true;
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ShellFileKeyPath, false))
                {
                    if (k != null) return true;
                }
            }
            catch { }
            return false;
        }

        public static bool SetExplorerShareIntegration(bool enabled)
        {
            try
            {
                string exe = Application.ExecutablePath;
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), SendToShortcutName);
                if (enabled)
                {
                    // 1. Explorer Context Menu for files & folders (Shift+Right Click / Show more options in Win11)
                    string[] keyPaths = new string[] { ShellFileKeyPath, ShellDirKeyPath };
                    for (int i = 0; i < keyPaths.Length; i++)
                    {
                        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPaths[i]))
                        {
                            if (key != null)
                            {
                                key.SetValue("", "Send to Phone (PC Controller)", RegistryValueKind.String);
                                key.SetValue("Icon", "\"" + exe + "\",0", RegistryValueKind.String);
                                using (RegistryKey cmd = key.CreateSubKey("command"))
                                {
                                    if (cmd != null) cmd.SetValue("", "\"" + exe + "\" --send \"%1\"", RegistryValueKind.String);
                                }
                            }
                        }
                    }

                    // 2. Windows Send-To shortcut (supports multi-file + folder selection at once)
                    try
                    {
                        Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                        if (shellType != null)
                        {
                            object shell = Activator.CreateInstance(shellType);
                            object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                            Type scType = shortcut.GetType();
                            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exe });
                            scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { "--send" });
                            scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { exe + ",0" });
                            scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "Send directly to your phone via PC Controller" });
                            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                        }
                    }
                    catch { }
                }
                else
                {
                    try { if (File.Exists(lnk)) File.Delete(lnk); } catch { }
                    try { Registry.CurrentUser.DeleteSubKeyTree(ShellFileKeyPath, false); } catch { }
                    try { Registry.CurrentUser.DeleteSubKeyTree(ShellDirKeyPath, false); } catch { }
                }
                return true;
            }
            catch { return false; }
        }

        public static void RecordExecutablePath()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\PCController"))
                {
                    if (key != null)
                    {
                        key.SetValue("ExePath", Application.ExecutablePath, RegistryValueKind.String);
                    }
                }
            }
            catch { }
        }

        public static bool IsWin11ShareInstalled()
        {
            try
            {
                const string pkgKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(pkgKey, false))
                {
                    if (key != null)
                    {
                        string[] names = key.GetSubKeyNames();
                        for (int i = 0; i < names.Length; i++)
                        {
                            if (names[i].StartsWith("Ayoubvvch.PCControllerShare_", StringComparison.OrdinalIgnoreCase))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static string FindWin11SharePackageDir()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] candidates = new string[]
                {
                    Path.Combine(baseDir, "win11_share"),
                    Path.Combine(baseDir, "Win11-Share"),
                    baseDir
                };
                for (int i = 0; i < candidates.Length; i++)
                {
                    string d = candidates[i];
                    if (File.Exists(Path.Combine(d, "PCControllerShare.msix")) &&
                        File.Exists(Path.Combine(d, "PCControllerShare.cer")))
                    {
                        return d;
                    }
                }
            }
            catch { }
            return null;
        }

        public static bool InstallWin11Share(out string errorMessage)
        {
            errorMessage = "";
            string dir = FindWin11SharePackageDir();
            if (string.IsNullOrEmpty(dir))
            {
                errorMessage = "PCControllerShare.msix / .cer not found alongside application.";
                return false;
            }

            string cer = Path.Combine(dir, "PCControllerShare.cer");
            string msix = Path.Combine(dir, "PCControllerShare.msix");

            try
            {
                string adminCmd = string.Format(
                    "-NoProfile -ExecutionPolicy Bypass -Command \"Import-Certificate -FilePath '{0}' -CertStoreLocation 'Cert:\\LocalMachine\\TrustedPeople' | Out-Null\"",
                    cer.Replace("'", "''"));
                ProcessStartInfo psiAdmin = new ProcessStartInfo("powershell.exe", adminCmd);
                psiAdmin.Verb = "runas";
                psiAdmin.UseShellExecute = true;
                psiAdmin.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process pAdmin = Process.Start(psiAdmin))
                {
                    if (pAdmin == null)
                    {
                        errorMessage = "Certificate elevation failed to launch.";
                        return false;
                    }
                    pAdmin.WaitForExit(20000);
                    if (pAdmin.ExitCode != 0)
                    {
                        errorMessage = "TrustedPeople certificate import returned code " + pAdmin.ExitCode;
                        return false;
                    }
                }

                string userCmd = string.Format(
                    "-NoProfile -ExecutionPolicy Bypass -Command \"$ErrorActionPreference='Stop'; Get-AppxPackage -Name 'Ayoubvvch.PCControllerShare' | Remove-AppxPackage -ErrorAction SilentlyContinue; Add-AppxPackage -Path '{0}' -ForceApplicationShutdown\"",
                    msix.Replace("'", "''"));
                ProcessStartInfo psiUser = new ProcessStartInfo("powershell.exe", userCmd);
                psiUser.UseShellExecute = false;
                psiUser.CreateNoWindow = true;
                psiUser.RedirectStandardError = true;
                psiUser.RedirectStandardOutput = true;
                using (Process pUser = Process.Start(psiUser))
                {
                    string stderr = pUser != null ? pUser.StandardError.ReadToEnd() : "";
                    if (pUser != null) pUser.WaitForExit(30000);
                    if (pUser == null || pUser.ExitCode != 0)
                    {
                        errorMessage = !string.IsNullOrWhiteSpace(stderr)
                            ? stderr.Trim()
                            : "Add-AppxPackage failed.";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }
    }

    internal class PairedDeviceInfo
    {
        public string device_id = "";
        public string device_name = "";
        public string ip = "";
        public string auth_token = "";
        public string paired_at = "";
    }

    internal static class AuthManager
    {
        private static readonly object AuthLock = new object();
        private static Dictionary<string, Dictionary<string, object>> _devices = new Dictionary<string, Dictionary<string, object>>();
        private static readonly Dictionary<string, Dictionary<string, object>> _pending = new Dictionary<string, Dictionary<string, object>>();
        private static readonly Dictionary<string, string> _pendingNonces = new Dictionary<string, string>();
        private static readonly Dictionary<string, ManualResetEvent> _pendingEvents = new Dictionary<string, ManualResetEvent>();
        private static readonly HashSet<string> _activePrompts = new HashSet<string>();

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static AuthManager()
        {
            Load();
        }

        public static void Load()
        {
            lock (AuthLock)
            {
                try
                {
                    if (File.Exists(AppPaths.AuthDevicesFile))
                    {
                        string raw = File.ReadAllText(AppPaths.AuthDevicesFile, Encoding.UTF8);
                        JavaScriptSerializer ser = new JavaScriptSerializer();
                        Dictionary<string, Dictionary<string, object>> data =
                            ser.Deserialize<Dictionary<string, Dictionary<string, object>>>(raw);
                        if (data != null) _devices = data;
                    }
                }
                catch { _devices = new Dictionary<string, Dictionary<string, object>>(); }
            }
        }

        public static void Save()
        {
            lock (AuthLock)
            {
                try
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    File.WriteAllText(AppPaths.AuthDevicesFile, ser.Serialize(_devices), Encoding.UTF8);
                }
                catch { }
            }
        }

        public static List<PairedDeviceInfo> GetAllDevices()
        {
            List<PairedDeviceInfo> list = new List<PairedDeviceInfo>();
            lock (AuthLock)
            {
                foreach (KeyValuePair<string, Dictionary<string, object>> kv in _devices)
                {
                    PairedDeviceInfo info = new PairedDeviceInfo();
                    info.device_id = kv.Key;
                    if (kv.Value.ContainsKey("device_name") && kv.Value["device_name"] != null) info.device_name = kv.Value["device_name"].ToString();
                    if (kv.Value.ContainsKey("ip") && kv.Value["ip"] != null) info.ip = kv.Value["ip"].ToString();
                    if (kv.Value.ContainsKey("auth_token") && kv.Value["auth_token"] != null) info.auth_token = kv.Value["auth_token"].ToString();
                    if (kv.Value.ContainsKey("paired_at") && kv.Value["paired_at"] != null) info.paired_at = kv.Value["paired_at"].ToString();
                    list.Add(info);
                }
            }
            return list;
        }

        public static bool IsTokenAuthorized(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            lock (AuthLock)
            {
                foreach (Dictionary<string, object> dev in _devices.Values)
                {
                    if (dev.ContainsKey("auth_token") && dev["auth_token"] != null && FixedTimeEquals(dev["auth_token"].ToString(), token))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public static Dictionary<string, object> GetById(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return null;
            lock (AuthLock)
            {
                Dictionary<string, object> d;
                if (_devices.TryGetValue(deviceId, out d)) return d;
            }
            return null;
        }

        private static string GenerateToken()
        {
            byte[] buf = new byte[24];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(buf);
            }
            StringBuilder sb = new StringBuilder(48);
            for (int i = 0; i < buf.Length; i++) sb.Append(buf[i].ToString("x2"));
            return sb.ToString();
        }

        public static string AuthorizeDevice(string deviceId, string deviceName, string clientIp)
        {
            string token = GenerateToken();
            lock (AuthLock)
            {
                Dictionary<string, object> entry = new Dictionary<string, object>();
                entry["device_name"] = deviceName;
                entry["ip"] = clientIp;
                entry["auth_token"] = token;
                entry["paired_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                _devices[deviceId] = entry;
                Save();
            }
            AppLogger.Info("AUTH", string.Format("Authorized device '{0}' ({1})", deviceName, clientIp));
            return token;
        }

        public static void RevokeDevice(string deviceId, string token)
        {
            bool changed = false;
            lock (AuthLock)
            {
                List<string> del = new List<string>();
                foreach (KeyValuePair<string, Dictionary<string, object>> kv in _devices)
                {
                    string tok = kv.Value.ContainsKey("auth_token") && kv.Value["auth_token"] != null ? kv.Value["auth_token"].ToString() : "";
                    if ((!string.IsNullOrEmpty(deviceId) && kv.Key == deviceId) ||
                        (!string.IsNullOrEmpty(token) && tok == token))
                    {
                        del.Add(kv.Key);
                    }
                }
                for (int i = 0; i < del.Count; i++)
                {
                    _devices.Remove(del[i]);
                    changed = true;
                }
                if (changed) Save();
            }
            if (changed) AppLogger.Info("AUTH", "Revoked paired device.");
        }

        public static Dictionary<string, object> GetPairStatus(string deviceId, string pairNonce)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            if (string.IsNullOrEmpty(deviceId))
            {
                r["status"] = "not_found";
                return r;
            }
            lock (AuthLock)
            {
                string expectedNonce;
                Dictionary<string, object> p;
                if (_pending.TryGetValue(deviceId, out p))
                {
                    if (!_pendingNonces.TryGetValue(deviceId, out expectedNonce) ||
                        string.IsNullOrEmpty(pairNonce) ||
                        !FixedTimeEquals(expectedNonce, pairNonce))
                    {
                        r["status"] = "unauthorized";
                        return r;
                    }
                    string st = p.ContainsKey("status") && p["status"] != null ? p["status"].ToString() : "pending";
                    if (st == "approved" || st == "rejected")
                    {
                        // One-time delivery: consume pending entry and nonce immediately
                        _pending.Remove(deviceId);
                        _pendingNonces.Remove(deviceId);
                        _pendingEvents.Remove(deviceId);
                    }
                    return p;
                }
            }
            Dictionary<string, object> existing = GetById(deviceId);
            if (existing != null && existing.ContainsKey("auth_token"))
            {
                // Never return auth_token for an already-paired device without a live approved nonce
                r["status"] = "already_paired";
                return r;
            }
            r["status"] = "not_found";
            return r;
        }

        public static bool RequestPairing(string deviceId, string deviceName, string clientIp, out string pairNonce)
        {
            pairNonce = "";
            if (string.IsNullOrEmpty(deviceId)) return false;
            lock (AuthLock)
            {
                if (_activePrompts.Contains(deviceId)) return false;
                _activePrompts.Add(deviceId);
                pairNonce = GenerateToken();

                Dictionary<string, object> p = new Dictionary<string, object>();
                p["status"] = "pending";
                p["device_name"] = deviceName;
                p["ip"] = clientIp;
                _pending[deviceId] = p;
                _pendingNonces[deviceId] = pairNonce;
                _pendingEvents[deviceId] = new ManualResetEvent(false);
            }

            if (Program.UiHost != null && !Program.UiHost.IsDisposed)
            {
                Program.UiHost.BeginInvoke((MethodInvoker)delegate
                {
                    PairingDialogForm dlg = new PairingDialogForm(deviceId, deviceName, clientIp);
                    dlg.Show();
                    dlg.Activate();
                });
            }
            return true;
        }

        public static void ApplyPairDecision(string deviceId, bool approved)
        {
#if !SERVICE_HOST
            if (Program.AgentMode)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    ServiceAgentBridge.SendCommand(new Dictionary<string, object>
                    {
                        { "cmd", "pair_decision" },
                        { "device_id", deviceId },
                        { "approved", approved }
                    }, 4000);
                });
                return;
            }
#endif
            string devName = "Mobile Device";
            string clientIp = "";
            lock (AuthLock)
            {
                Dictionary<string, object> req;
                if (_pending.TryGetValue(deviceId, out req))
                {
                    if (req.ContainsKey("device_name") && req["device_name"] != null) devName = req["device_name"].ToString();
                    if (req.ContainsKey("ip") && req["ip"] != null) clientIp = req["ip"].ToString();
                }

                if (approved)
                {
                    string token = AuthorizeDevice(deviceId, devName, clientIp);
                    Dictionary<string, object> res = new Dictionary<string, object>();
                    res["status"] = "approved";
                    res["auth_token"] = token;
                    _pending[deviceId] = res;
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "pair_" + deviceId,
                        kind = "success",
                        title = "Device Paired",
                        subtitle = string.Format("{0} ({1}) authorized", devName, clientIp),
                        badge = "Paired",
                        duration_ms = 3600,
                        sound = "done"
                    });
                }
                else
                {
                    Dictionary<string, object> res = new Dictionary<string, object>();
                    res["status"] = "rejected";
                    res["message"] = "Pairing declined on PC.";
                    _pending[deviceId] = res;
                }
                _activePrompts.Remove(deviceId);
                ManualResetEvent ev;
                if (_pendingEvents.TryGetValue(deviceId, out ev)) ev.Set();
            }
        }
    }

    internal static class ClipboardManagerService
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool AddClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        public static readonly object CondLock = new object();
        private static readonly List<Dictionary<string, object>> History = new List<Dictionary<string, object>>();
        private static string _currentText = "";
        private static int _version = 1;
        private static volatile bool _running = false;
        private static volatile bool _nativeHookActive = false;
        private static IntPtr _hookHwnd = IntPtr.Zero;

        public static bool RegisterWindowHook(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                if (AddClipboardFormatListener(hwnd))
                {
                    _hookHwnd = hwnd;
                    _nativeHookActive = true;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static void UnregisterWindowHook()
        {
            if (_nativeHookActive && _hookHwnd != IntPtr.Zero)
            {
                try { RemoveClipboardFormatListener(_hookHwnd); } catch { }
            }
            _nativeHookActive = false;
            _hookHwnd = IntPtr.Zero;
        }

        public static void OnClipboardUpdatedFromUi()
        {
            try
            {
                string txt = Clipboard.ContainsText() ? Clipboard.GetText() : null;
                if (txt != null)
                {
                    lock (CondLock)
                    {
                        if (txt != _currentText)
                        {
                            _currentText = txt;
                            _version++;
                            Monitor.PulseAll(CondLock);
                            if (!string.IsNullOrWhiteSpace(txt)) AddHistoryItem(txt);
                        }
                    }
#if !SERVICE_HOST
                    if (Program.AgentMode)
                    {
                        string syncedText = txt;
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                Dictionary<string, object> req = new Dictionary<string, object>();
                                req["cmd"] = "clipboard_update";
                                req["text"] = syncedText;
                                ServiceAgentBridge.SendCommand(req, 2000);
                            }
                            catch { }
                        });
                    }
#endif
                }
            }
            catch { }
        }

        public static void UpdateFromAgent(string text)
        {
            if (text == null) return;
            lock (CondLock)
            {
                if (text != _currentText)
                {
                    _currentText = text;
                    _version++;
                    Monitor.PulseAll(CondLock);
                    if (!string.IsNullOrWhiteSpace(text)) AddHistoryItem(text);
                }
            }
        }

        public static void Start()
        {
            LoadHistory();
            _running = true;
            if (_nativeHookActive)
            {
                // Seed initial clipboard text once without 24/7 polling loop
                if (Program.UiHost != null && !Program.UiHost.IsDisposed && Program.UiHost.IsHandleCreated)
                {
                    try { Program.UiHost.BeginInvoke((MethodInvoker)delegate { OnClipboardUpdatedFromUi(); }); } catch { }
                }
                AppLogger.Info("Clipboard", "Using zero-CPU native OS clipboard listener (WM_CLIPBOARDUPDATE).");
                return;
            }
            Thread t = new Thread(WatcherLoop);
            t.IsBackground = true;
            t.Name = "ClipboardWatcher";
            t.Start();
        }

        public static void Stop()
        {
            _running = false;
            UnregisterWindowHook();
        }

        public static string GetCurrentTextDirect()
        {
            if (Program.UiHost == null || Program.UiHost.IsDisposed) return _currentText;
            string res = null;
            ManualResetEvent done = new ManualResetEvent(false);
            try
            {
                Program.UiHost.BeginInvoke((MethodInvoker)delegate
                {
                    try
                    {
                        if (Clipboard.ContainsText()) res = Clipboard.GetText();
                    }
                    catch { }
                    finally { done.Set(); }
                });
                done.WaitOne(800);
            }
            catch { }
            return res ?? _currentText;
        }

        public static bool SetWindowsClipboard(string text)
        {
            if (text == null) text = "";
            if (Program.UiHost == null || Program.UiHost.IsDisposed) return false;
            bool ok = false;
            ManualResetEvent done = new ManualResetEvent(false);
            try
            {
                Program.UiHost.BeginInvoke((MethodInvoker)delegate
                {
                    try
                    {
                        if (string.IsNullOrEmpty(text)) Clipboard.Clear();
                        else Clipboard.SetText(text);
                        ok = true;
                    }
                    catch { }
                    finally { done.Set(); }
                });
                done.WaitOne(1200);
            }
            catch { }

            if (ok)
            {
                lock (CondLock)
                {
                    if (text != _currentText)
                    {
                        _currentText = text;
                        _version++;
                        Monitor.PulseAll(CondLock);
                    }
                    if (!string.IsNullOrWhiteSpace(text)) AddHistoryItem(text);
                }
            }
            return ok;
        }

        public static bool HasImage()
        {
            if (Program.UiHost == null || Program.UiHost.IsDisposed) return false;
            bool has = false;
            ManualResetEvent done = new ManualResetEvent(false);
            try
            {
                Program.UiHost.BeginInvoke((MethodInvoker)delegate
                {
                    try { has = Clipboard.ContainsImage(); } catch { }
                    finally { done.Set(); }
                });
                done.WaitOne(600);
            }
            catch { }
            return has;
        }

        public static byte[] GetImagePng()
        {
            if (Program.UiHost == null || Program.UiHost.IsDisposed) return null;
            byte[] bytes = null;
            ManualResetEvent done = new ManualResetEvent(false);
            try
            {
                Program.UiHost.BeginInvoke((MethodInvoker)delegate
                {
                    try
                    {
                        if (Clipboard.ContainsImage())
                        {
                            using (Image img = Clipboard.GetImage())
                            using (MemoryStream ms = new MemoryStream())
                            {
                                if (img != null)
                                {
                                    img.Save(ms, ImageFormat.Png);
                                    bytes = ms.ToArray();
                                }
                            }
                        }
                    }
                    catch { }
                    finally { done.Set(); }
                });
                done.WaitOne(1500);
            }
            catch { }
            return bytes;
        }

        public static Dictionary<string, object> WaitAndGetState(int clientVersion, int waitSec)
        {
            int ver;
            string txt;
            lock (CondLock)
            {
                if (clientVersion >= _version && waitSec > 0)
                {
                    Monitor.Wait(CondLock, Math.Min(30, waitSec) * 1000);
                }
                ver = _version;
                txt = _currentText;
            }
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["version"] = ver;
            d["text"] = txt;
            d["has_image"] = HasImage();
            return d;
        }

        public static List<Dictionary<string, object>> GetHistoryCopy()
        {
            lock (CondLock)
            {
                return new List<Dictionary<string, object>>(History);
            }
        }

        public static bool TogglePin(string id, string text)
        {
            bool newState = false;
            lock (CondLock)
            {
                for (int i = 0; i < History.Count; i++)
                {
                    Dictionary<string, object> it = History[i];
                    string itId = it.ContainsKey("id") && it["id"] != null ? it["id"].ToString() : "";
                    string itTxt = it.ContainsKey("text") && it["text"] != null ? it["text"].ToString() : "";
                    if ((!string.IsNullOrEmpty(id) && itId == id) || (!string.IsNullOrEmpty(text) && itTxt == text))
                    {
                        bool cur = it.ContainsKey("pinned") && Convert.ToBoolean(it["pinned"]);
                        newState = !cur;
                        it["pinned"] = newState;
                        break;
                    }
                }
                SortAndTrim();
                SaveHistory();
            }
            return newState;
        }

        public static void DeleteItem(string id, string text)
        {
            lock (CondLock)
            {
                History.RemoveAll(delegate(Dictionary<string, object> it)
                {
                    string itId = it.ContainsKey("id") && it["id"] != null ? it["id"].ToString() : "";
                    string itTxt = it.ContainsKey("text") && it["text"] != null ? it["text"].ToString() : "";
                    return (!string.IsNullOrEmpty(id) && itId == id) || (!string.IsNullOrEmpty(text) && itTxt == text);
                });
                SaveHistory();
            }
        }

        public static void ClearHistory(bool includePinned)
        {
            lock (CondLock)
            {
                if (includePinned) History.Clear();
                else History.RemoveAll(delegate(Dictionary<string, object> it) { return !(it.ContainsKey("pinned") && Convert.ToBoolean(it["pinned"])); });
                SaveHistory();
            }
        }

        private static void WatcherLoop()
        {
            while (_running)
            {
                try
                {
                    Thread.Sleep(450);
                    string txt = GetCurrentTextDirect();
                    if (txt != null)
                    {
                        lock (CondLock)
                        {
                            if (txt != _currentText)
                            {
                                _currentText = txt;
                                _version++;
                                Monitor.PulseAll(CondLock);
                                if (!string.IsNullOrWhiteSpace(txt)) AddHistoryItem(txt);
                            }
                        }
                    }
                }
                catch { }
            }
        }

        private static void AddHistoryItem(string text)
        {
            bool wasPinned = false;
            string itemId = Guid.NewGuid().ToString("N").Substring(0, 10);
            for (int i = History.Count - 1; i >= 0; i--)
            {
                Dictionary<string, object> existing = History[i];
                if (existing.ContainsKey("text") && existing["text"] != null && existing["text"].ToString() == text)
                {
                    if (existing.ContainsKey("pinned")) wasPinned = Convert.ToBoolean(existing["pinned"]);
                    if (existing.ContainsKey("id") && existing["id"] != null) itemId = existing["id"].ToString();
                    History.RemoveAt(i);
                }
            }
            Dictionary<string, object> item = new Dictionary<string, object>();
            item["id"] = itemId;
            item["text"] = text;
            item["time"] = DateTime.Now.ToString("hh:mm tt");
            item["timestamp"] = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            item["len"] = text.Length;
            item["pinned"] = wasPinned;
            History.Insert(0, item);
            SortAndTrim();
            SaveHistory();
        }

        private static void SortAndTrim()
        {
            List<Dictionary<string, object>> pinned = new List<Dictionary<string, object>>();
            List<Dictionary<string, object>> normal = new List<Dictionary<string, object>>();
            for (int i = 0; i < History.Count; i++)
            {
                if (History[i].ContainsKey("pinned") && Convert.ToBoolean(History[i]["pinned"])) pinned.Add(History[i]);
                else normal.Add(History[i]);
            }
            History.Clear();
            History.AddRange(pinned);
            History.AddRange(normal);
            if (History.Count > 60) History.RemoveRange(60, History.Count - 60);
        }

        private static void LoadHistory()
        {
            lock (CondLock)
            {
                try
                {
                    if (File.Exists(AppPaths.ClipboardHistoryFile))
                    {
                        string raw = File.ReadAllText(AppPaths.ClipboardHistoryFile, Encoding.UTF8);
                        JavaScriptSerializer ser = new JavaScriptSerializer();
                        List<Dictionary<string, object>> items = ser.Deserialize<List<Dictionary<string, object>>>(raw);
                        if (items != null)
                        {
                            History.Clear();
                            History.AddRange(items);
                        }
                    }
                }
                catch { }
            }
        }

        private static void SaveHistory()
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                File.WriteAllText(AppPaths.ClipboardHistoryFile, ser.Serialize(History), Encoding.UTF8);
            }
            catch { }
        }
    }

    internal static class PowerManager
    {
        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        [DllImport("user32.dll")]
        private static extern bool LockWorkStation();

        [DllImport("user32.dll")]
        private static extern IntPtr PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint esFlags);

        private static readonly object PowerLock = new object();
        private static Dictionary<string, object> _activeDetails = null;
        private static ManualResetEvent _cancelEvent = new ManualResetEvent(false);
        public static string PendingAction = "";
        public static DateTime PendingAt = DateTime.MinValue;

        public static void LockWorkStationDirect()
        {
            try { LockWorkStation(); } catch { }
        }

        public static void MonitorOffDirect()
        {
            try { PostMessageW((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)2); } catch { }
        }

        public static void MonitorOnDirect()
        {
            try { SetThreadExecutionState(0x00000003u); } catch { }
            try { PostMessageW((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)(-1)); } catch { }
            try
            {
                InputEngine.HandleMouse("move", 1, 0, 0);
                Thread.Sleep(25);
                InputEngine.HandleMouse("move", -1, 0, 0);
            }
            catch { }
        }

        public static void LockScreen()
        {
            if (MachinePaths.IsRunningAsSystem())
            {
                if (!WinlogonHelper.RunAsUserInActiveSession("--lock-workstation", 3000))
                {
                    WinlogonHelper.RunAsSystemOnDesktop(@"WinSta0\Default", "--lock-workstation", 3000);
                }
                return;
            }
            LockWorkStationDirect();
        }

        public static void TurnMonitorsOff()
        {
            if (MachinePaths.IsRunningAsSystem())
            {
                WinlogonHelper.RunAsSystemOnDesktop(WinlogonHelper.GetActiveSessionDesktop(), "--monitor-off", 2500);
                return;
            }
            MonitorOffDirect();
        }

        public static void TurnMonitorsOn()
        {
            if (MachinePaths.IsRunningAsSystem())
            {
                try { SetThreadExecutionState(0x00000003u); } catch { }
                WinlogonHelper.RunAsSystemOnDesktop(WinlogonHelper.GetActiveSessionDesktop(), "--monitor-on", 2500);
                return;
            }
            MonitorOnDirect();
        }

        public static void InitOnStartup()
        {
            lock (PowerLock)
            {
                if (!File.Exists(AppPaths.PowerTimerFile)) return;
                try
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    Dictionary<string, object> state = ser.Deserialize<Dictionary<string, object>>(
                        File.ReadAllText(AppPaths.PowerTimerFile, Encoding.UTF8));
                    if (state == null) return;

                    double targetEpoch = Convert.ToDouble(state["target_epoch"]);
                    double createdEpoch = state.ContainsKey("created_epoch") ? Convert.ToDouble(state["created_epoch"]) : 0;
                    string action = state["action"].ToString();
                    double nowEpoch = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                    double remaining = targetEpoch - nowEpoch;
                    double bootEpoch = nowEpoch - (GetTickCount64() / 1000.0);

                    if (remaining <= 0 || ((action == "shutdown" || action == "restart" || action == "hibernate") && createdEpoch > 0 && createdEpoch < bootEpoch))
                    {
                        try { File.Delete(AppPaths.PowerTimerFile); } catch { }
                        _activeDetails = null;
                        return;
                    }

                    _activeDetails = state;
                    _cancelEvent.Reset();
                    StartWorker(action, targetEpoch);
                }
                catch { }
            }
        }

        public static void Schedule(string action, int seconds, string humanText)
        {
            Cancel();
            double nowEpoch = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            double targetEpoch = nowEpoch + seconds;

            Dictionary<string, object> state = new Dictionary<string, object>();
            state["action"] = action;
            state["seconds"] = seconds;
            state["target_epoch"] = targetEpoch;
            state["created_epoch"] = nowEpoch;
            state["human_text"] = humanText;
            state["created_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            lock (PowerLock)
            {
                _activeDetails = state;
                _cancelEvent.Reset();
                try
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    File.WriteAllText(AppPaths.PowerTimerFile, ser.Serialize(state), Encoding.UTF8);
                }
                catch { }
            }

            if (action == "shutdown") RunHidden("shutdown", string.Format("/s /f /t {0} /c \"PC Controller Scheduled Shutdown\"", seconds));
            else if (action == "restart") RunHidden("shutdown", string.Format("/r /f /t {0} /c \"PC Controller Scheduled Restart\"", seconds));

            StartWorker(action, targetEpoch);
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = "power_" + action,
                kind = "warning",
                title = char.ToUpper(action[0]) + action.Substring(1) + " Scheduled",
                subtitle = "PC will " + action + " in " + humanText,
                badge = humanText,
                duration_ms = 4000,
                sound = "clip"
            });
        }

        private static void StartWorker(string action, double targetEpoch)
        {
            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    double nowEpoch = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                    double rem = targetEpoch - nowEpoch;
                    if (rem <= 0)
                    {
                        ExecuteNow(action);
                        break;
                    }
                    if (_cancelEvent.WaitOne((int)Math.Min(1000, Math.Max(100, rem * 1000)))) break;
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public static bool Cancel()
        {
            bool had = false;
            lock (PowerLock)
            {
                _cancelEvent.Set();
                had = _activeDetails != null;
                _activeDetails = null;
                try { if (File.Exists(AppPaths.PowerTimerFile)) File.Delete(AppPaths.PowerTimerFile); } catch { }
            }
            RunHidden("shutdown", "/a");
            VideoLooperEngine.KillMpv();
            return had;
        }

        public static Dictionary<string, object> GetActiveStatus()
        {
            lock (PowerLock)
            {
                if (_activeDetails == null && File.Exists(AppPaths.PowerTimerFile))
                {
                    try
                    {
                        JavaScriptSerializer ser = new JavaScriptSerializer();
                        _activeDetails = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(AppPaths.PowerTimerFile, Encoding.UTF8));
                    }
                    catch { }
                }
                if (_activeDetails == null) return null;
                double nowEpoch = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                int rem = (int)(Convert.ToDouble(_activeDetails["target_epoch"]) - nowEpoch);
                if (rem <= 0) return null;
                Dictionary<string, object> copy = new Dictionary<string, object>(_activeDetails);
                copy["active"] = true;
                copy["remaining_seconds"] = rem;
                copy["remaining_human"] = FormatDuration(rem);
                copy["target_time"] = DateTime.Now.AddSeconds(rem).ToString("hh:mm tt");
                return copy;
            }
        }

        public static void ExecuteNow(string action)
        {
            VideoLooperEngine.KillMpv();
            lock (PowerLock)
            {
                _activeDetails = null;
                try { if (File.Exists(AppPaths.PowerTimerFile)) File.Delete(AppPaths.PowerTimerFile); } catch { }
            }
            try { keybd_event(0xB3, 0, 0, 0); keybd_event(0xB3, 0, 2, 0); } catch { }

            if (action == "shutdown") RunHidden("shutdown", "/s /f /t 0 /c \"PC Controller Shutdown\"");
            else if (action == "restart") RunHidden("shutdown", "/r /f /t 0 /c \"PC Controller Restart\"");
            else if (action == "hibernate") RunHidden("shutdown", "/h");
            else if (action == "sleep")
            {
                bool ok = false;
                try { ok = SetSuspendState(false, false, false); } catch { }
                if (!ok)
                {
                    try { Application.SetSuspendState(PowerState.Suspend, false, false); } catch { }
                }
            }
        }

        public static int ParseDurationSeconds(string s, int defaultSec)
        {
            string str = (s ?? "").Trim().ToLower();
            string[] prefixes = new string[] { "after ", "in ", "بعد ", "خلال ", "في " };
            for (int i = 0; i < prefixes.Length; i++)
            {
                if (str.StartsWith(prefixes[i])) { str = str.Substring(prefixes[i].Length).Trim(); break; }
            }
            if (string.IsNullOrEmpty(str)) return defaultSec;
            if (str == "ساعة" || str == "1 ساعة" || str == "hour" || str == "1 hour" || str == "1h") return 3600;
            if (str == "ساعتين" || str == "2 hours" || str == "2h") return 7200;
            if (str == "نصف ساعة" || str == "نص ساعة" || str == "half hour" || str == "30min" || str == "30m") return 1800;
            if (str == "ربع ساعة" || str == "15min" || str == "15m") return 900;

            Match m = Regex.Match(str, @"^([\d\.]+)\s*(h|hr|hours?|m|min|minutes?|s|sec|seconds?|دقيقة|دقائق|ساعة|ساعات|ثانية|ثواني)?$");
            if (m.Success)
            {
                double val = 15;
                double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out val);
                string u = m.Groups[2].Value.ToLower();
                if (u.StartsWith("h") || u.StartsWith("س")) return Math.Max(1, (int)(val * 3600));
                if (u.StartsWith("s") || u.StartsWith("ث")) return Math.Max(1, (int)val);
                return Math.Max(1, (int)(val * 60));
            }
            return defaultSec;
        }

        public static string FormatDuration(int seconds)
        {
            if (seconds >= 3600)
            {
                int hrs = seconds / 3600;
                int mins = (seconds % 3600) / 60;
                return mins > 0 ? string.Format("{0}h {1}m", hrs, mins) : (hrs == 1 ? "1 hour" : hrs + " hours");
            }
            if (seconds >= 60)
            {
                int mins = seconds / 60;
                int rem = seconds % 60;
                return rem > 0 ? string.Format("{0} min {1} sec", mins, rem) : (mins == 1 ? "1 minute" : mins + " minutes");
            }
            return seconds + " seconds";
        }

        private static void RunHidden(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process p = Process.Start(psi)) { if (p != null) p.WaitForExit(3000); }
            }
            catch { }
        }
    }
}
