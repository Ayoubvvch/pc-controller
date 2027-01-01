using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace PCControllerApp
{
    internal static class MachinePaths
    {
        public const string CredProviderClsid = "{E4B8A9C2-7F1D-4E63-9A5B-2C8D0F4E1B77}";
        public const string ServiceName = "PCControllerSvc";
        public const string UnlockPipeName = "PCControllerUnlock";
        public const string ServiceIpcPipeName = "PCControllerSvcIpc";
        public const string RegistryKeyPath = @"SOFTWARE\PCController";

        public static string ProgramDataDir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PCController");
                try
                {
                    if (!Directory.Exists(d))
                    {
                        Directory.CreateDirectory(d);
                        ApplyStrictAdminSystemAcl(d, true);
                    }
                }
                catch { }
                return d;
            }
        }

        public static string UnlockVaultFile
        {
            get { return Path.Combine(ProgramDataDir, "unlock_vault.bin"); }
        }

        public static void ApplyStrictAdminSystemAcl(string path, bool isDirectory)
        {
            try
            {
                SecurityIdentifier sysSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                SecurityIdentifier adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

                if (isDirectory)
                {
                    DirectorySecurity ds = new DirectorySecurity();
                    ds.SetAccessRuleProtection(true, false);
                    InheritanceFlags inh = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                    ds.AddAccessRule(new FileSystemAccessRule(sysSid, FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
                    ds.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
                    Directory.SetAccessControl(path, ds);
                }
                else
                {
                    FileSecurity fs = new FileSecurity();
                    fs.SetAccessRuleProtection(true, false);
                    fs.AddAccessRule(new FileSystemAccessRule(sysSid, FileSystemRights.FullControl, AccessControlType.Allow));
                    fs.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
                    File.SetAccessControl(path, fs);
                }
            }
            catch { }
        }

        public static bool IsServiceInstalled()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName, false))
                {
                    return k != null;
                }
            }
            catch { return false; }
        }

        public static bool IsServiceModeEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegistryKeyPath, false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("ServiceMode");
                        if (v != null && Convert.ToInt32(v) == 1) return true;
                    }
                }
            }
            catch { }
            return IsServiceInstalled();
        }

        public static bool IsRunningAsSystem()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    return id != null && id.IsSystem;
                }
            }
            catch { return false; }
        }

        public static bool IsRunningAsAdmin()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    if (id == null) return false;
                    WindowsPrincipal p = new WindowsPrincipal(id);
                    return p.IsInRole(WindowsBuiltInRole.Administrator) || id.IsSystem;
                }
            }
            catch { return false; }
        }

        public static bool IsCredentialProviderInstalled()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\" + CredProviderClsid, false))
                {
                    return k != null;
                }
            }
            catch { return false; }
        }

        public static bool IsCredentialProviderDisabled()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegistryKeyPath, false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("DisableCredentialProvider");
                        if (v == null) return true; // fail-closed opt-in default
                        return Convert.ToInt32(v) != 0;
                    }
                }
            }
            catch { }
            return true;
        }

        public static string GetCredProviderDllPath()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegistryKeyPath, false))
                {
                    if (k != null)
                    {
                        object dir = k.GetValue("InstallDir");
                        if (dir != null)
                        {
                            string p = Path.Combine(dir.ToString(), "PCControllerCredProvider.dll");
                            if (File.Exists(p)) return p;
                        }
                    }
                }
            }
            catch { }
            string fallback = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PCControllerCredProvider.dll");
            return File.Exists(fallback) ? fallback : "";
        }

        public static bool SetCredentialProviderDisabled(bool disabled)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(RegistryKeyPath))
                {
                    if (k != null)
                    {
                        k.SetValue("DisableCredentialProvider", disabled ? 1 : 0, RegistryValueKind.DWord);
                    }
                }
                return true;
            }
            catch { return false; }
        }

        public static bool EnableRemoteUnlock(out string error)
        {
            error = "";
            string dllPath = GetCredProviderDllPath();
            if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath))
            {
                error = "PCControllerCredProvider.dll not found in install folder.";
                return false;
            }
            if (!File.Exists(UnlockVaultFile))
            {
                error = "Verify and save your Microsoft/Windows password first.";
                return false;
            }
            try
            {
                // Register COM CLSID (64-bit view)
                using (RegistryKey hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    using (RegistryKey clsidKey = hklm64.CreateSubKey(@"SOFTWARE\Classes\CLSID\" + CredProviderClsid))
                    {
                        clsidKey.SetValue(null, "PC Controller Phone Unlock", RegistryValueKind.String);
                        using (RegistryKey inproc = clsidKey.CreateSubKey("InprocServer32"))
                        {
                            inproc.SetValue(null, dllPath, RegistryValueKind.String);
                            inproc.SetValue("ThreadingModel", "Apartment", RegistryValueKind.String);
                        }
                    }
                    using (RegistryKey cpKey = hklm64.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\" + CredProviderClsid))
                    {
                        cpKey.SetValue(null, "PC Controller Phone Unlock", RegistryValueKind.String);
                    }
                    using (RegistryKey appKey = hklm64.CreateSubKey(RegistryKeyPath))
                    {
                        appKey.SetValue("DisableCredentialProvider", 0, RegistryValueKind.DWord);
                    }
                }
                UnlockPipeServer.ResetFailureCounter();
                AppLogger.Info("Unlock", "Remote Unlock Credential Provider ENABLED (opt-in after verified vault).");
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed to enable Credential Provider: " + ex.Message;
                return false;
            }
        }

        public static bool DisableRemoteUnlock(bool unregisterKey)
        {
            try
            {
                using (RegistryKey hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    using (RegistryKey appKey = hklm64.CreateSubKey(RegistryKeyPath))
                    {
                        appKey.SetValue("DisableCredentialProvider", 1, RegistryValueKind.DWord);
                    }
                    if (unregisterKey)
                    {
                        try
                        {
                            hklm64.DeleteSubKeyTree(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\" + CredProviderClsid, false);
                        }
                        catch { }
                    }
                }
                AppLogger.Info("Unlock", "Remote Unlock Credential Provider DISABLED (unregister=" + unregisterKey + ").");
                return true;
            }
            catch { return false; }
        }

        public static void MigrateUserDataIfNeeded()
        {
            try
            {
                string dstAuth = Path.Combine(ProgramDataDir, "authorized_devices.json");
                string dstSettings = Path.Combine(ProgramDataDir, "app_settings.json");
                if (File.Exists(dstAuth) && File.Exists(dstSettings)) return;

                string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");
                if (!Directory.Exists(usersRoot)) return;

                string bestAuth = null;
                DateTime bestAuthTime = DateTime.MinValue;
                string bestSettings = null;
                DateTime bestSettingsTime = DateTime.MinValue;

                string[] dirs = Directory.GetDirectories(usersRoot);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string appDir = Path.Combine(dirs[i], @"AppData\Roaming\PCController");
                    if (!Directory.Exists(appDir)) continue;
                    string a = Path.Combine(appDir, "authorized_devices.json");
                    if (File.Exists(a))
                    {
                        DateTime mt = File.GetLastWriteTimeUtc(a);
                        if (mt > bestAuthTime) { bestAuthTime = mt; bestAuth = a; }
                    }
                    string s = Path.Combine(appDir, "app_settings.json");
                    if (File.Exists(s))
                    {
                        DateTime mt = File.GetLastWriteTimeUtc(s);
                        if (mt > bestSettingsTime) { bestSettingsTime = mt; bestSettings = s; }
                    }
                }

                if (!File.Exists(dstAuth) && bestAuth != null)
                {
                    File.Copy(bestAuth, dstAuth, false);
                    ApplyStrictAdminSystemAcl(dstAuth, false);
                    AppLogger.Info("Migrate", "Migrated authorized_devices.json to ProgramData from " + bestAuth);
                }
                if (!File.Exists(dstSettings) && bestSettings != null)
                {
                    File.Copy(bestSettings, dstSettings, false);
                    ApplyStrictAdminSystemAcl(dstSettings, false);
                    AppLogger.Info("Migrate", "Migrated app_settings.json to ProgramData from " + bestSettings);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Info("Migrate", "Data migration skipped: " + ex.Message);
            }
        }
    }

    internal static class SessionStateHelper
    {
        private const int WTS_CURRENT_SERVER_HANDLE = 0;
        private const int WTSSessionInfoEx = 25;
        private const int WTS_SESSIONSTATE_LOCK = 0;
        private const int WTS_SESSIONSTATE_UNLOCK = 1;
        private const int UOI_NAME = 2;

        [DllImport("kernel32.dll")]
        public static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQuerySessionInformationW(
            IntPtr hServer, uint sessionId, int infoClass, out IntPtr ppBuffer, out uint pBytesReturned);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, IntPtr pvInfo, uint nLength, out uint lpnLengthNeeded);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        public static string GetDesktopNameSafe()
        {
            IntPtr hDesk = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                hDesk = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS
                if (hDesk == IntPtr.Zero) return "";
                uint needed = 0;
                buf = Marshal.AllocHGlobal(256);
                if (GetUserObjectInformationW(hDesk, UOI_NAME, buf, 256, out needed))
                {
                    return Marshal.PtrToStringUni(buf) ?? "";
                }
            }
            catch { }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (hDesk != IntPtr.Zero) try { CloseDesktop(hDesk); } catch { }
            }
            return "";
        }

        public static string GetSessionLockState()
        {
            // Returns: "unlocked", "locked", "no_session", or "unknown"
            try
            {
                uint sid = WTSGetActiveConsoleSessionId();
                if (sid == 0xFFFFFFFFu) return "no_session";

                IntPtr pBuf = IntPtr.Zero;
                uint bytes = 0;
                if (WTSQuerySessionInformationW(IntPtr.Zero, sid, WTSSessionInfoEx, out pBuf, out bytes) && pBuf != IntPtr.Zero)
                {
                    try
                    {
                        // WTSINFOEXW: Level (DWORD @ 0), Data.WTSInfoExLevel1.SessionId (ULONG @ 8), SessionState (INT @ 12), SessionFlags (LONG @ 16)
                        if (bytes >= 24)
                        {
                            int level = Marshal.ReadInt32(pBuf, 0);
                            if (level == 1)
                            {
                                int state = Marshal.ReadInt32(pBuf, 12); // WTSActive=0, WTSConnected=1
                                int flags = Marshal.ReadInt32(pBuf, 16); // WTS_SESSIONSTATE_LOCK=0, UNLOCK=1
                                if (state != 0 && state != 1) return "no_session";
                                if (flags == WTS_SESSIONSTATE_LOCK) return "locked";
                                if (flags == WTS_SESSIONSTATE_UNLOCK) return "unlocked";
                            }
                        }
                    }
                    finally
                    {
                        WTSFreeMemory(pBuf);
                    }
                }
            }
            catch { }

            string desk = GetDesktopNameSafe();
            if (!string.IsNullOrEmpty(desk))
            {
                if (desk.Equals("Winlogon", StringComparison.OrdinalIgnoreCase)) return "locked";
                if (desk.Equals("Default", StringComparison.OrdinalIgnoreCase)) return "unlocked";
            }
            return "unknown";
        }

        public static bool IsLockedOrSignIn()
        {
            string s = GetSessionLockState();
            return s == "locked" || s == "no_session";
        }
    }

    internal static class UnlockVault
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PCController.UnlockVault.v5.LocalMachine");
        private static readonly object VaultLock = new object();

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LogonUserW(
            string lpszUsername, string lpszDomain, string lpszPassword,
            int dwLogonType, int dwLogonProvider, out IntPtr phToken);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private const int LOGON32_LOGON_INTERACTIVE = 2;
        private const int LOGON32_PROVIDER_DEFAULT = 0;

        public static bool VerifyWindowsCredentials(string domain, string username, string password, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(username) || password == null)
            {
                error = "Username and password are required.";
                return false;
            }
            string dom = string.IsNullOrWhiteSpace(domain) ? "." : domain.Trim();
            IntPtr hToken = IntPtr.Zero;
            try
            {
                bool ok = LogonUserW(username.Trim(), dom, password, LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out hToken);
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 1326) error = "Wrong Windows username or password (error 1326).";
                    else if (err == 1327) error = "Account restriction prevented sign-in (error 1327). Empty passwords may be restricted.";
                    else error = "Windows credential verification failed (Win32 error " + err + ").";
                    return false;
                }
                return true;
            }
            finally
            {
                if (hToken != IntPtr.Zero) CloseHandle(hToken);
            }
        }

        public static bool SaveCredentials(string domain, string username, string password, out string error)
        {
            error = "";
            string dom = string.IsNullOrWhiteSpace(domain) ? "." : domain.Trim();
            string usr = (username ?? "").Trim();
            if (!VerifyWindowsCredentials(dom, usr, password, out error))
                return false;

            byte[] pwdBytes = null;
            byte[] encBytes = null;
            try
            {
                pwdBytes = Encoding.Unicode.GetBytes(password);
                encBytes = ProtectedData.Protect(pwdBytes, Entropy, DataProtectionScope.LocalMachine);

                Dictionary<string, object> obj = new Dictionary<string, object>();
                obj["domain"] = dom;
                obj["username"] = usr;
                obj["password_dpapi"] = Convert.ToBase64String(encBytes);
                obj["updated_at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

                JavaScriptSerializer ser = new JavaScriptSerializer();
                string json = ser.Serialize(obj);

                lock (VaultLock)
                {
                    string path = MachinePaths.UnlockVaultFile;
                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, json, Encoding.UTF8);
                    MachinePaths.ApplyStrictAdminSystemAcl(tmp, false);
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                    MachinePaths.ApplyStrictAdminSystemAcl(path, false);
                }
                AppLogger.Info("Unlock", "Saved DPAPI-encrypted unlock credentials for " + dom + "\\" + usr);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (pwdBytes != null) Array.Clear(pwdBytes, 0, pwdBytes.Length);
                if (encBytes != null) Array.Clear(encBytes, 0, encBytes.Length);
            }
        }

        public static bool TryLoadCredentials(out string domain, out string username, out byte[] passwordUtf16Bytes)
        {
            domain = ".";
            username = "";
            passwordUtf16Bytes = null;
            lock (VaultLock)
            {
                try
                {
                    string path = MachinePaths.UnlockVaultFile;
                    if (!File.Exists(path)) return false;
                    string raw = File.ReadAllText(path, Encoding.UTF8);
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(raw);
                    if (d == null || !d.ContainsKey("username") || !d.ContainsKey("password_dpapi")) return false;
                    domain = d.ContainsKey("domain") && d["domain"] != null ? d["domain"].ToString() : ".";
                    username = d["username"] != null ? d["username"].ToString() : "";
                    string b64 = d["password_dpapi"] != null ? d["password_dpapi"].ToString() : "";
                    if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(b64)) return false;
                    byte[] enc = Convert.FromBase64String(b64);
                    passwordUtf16Bytes = ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.LocalMachine);
                    Array.Clear(enc, 0, enc.Length);
                    return passwordUtf16Bytes != null;
                }
                catch { return false; }
            }
        }

        public static bool ClearCredentials()
        {
            lock (VaultLock)
            {
                try
                {
                    string path = MachinePaths.UnlockVaultFile;
                    if (File.Exists(path))
                    {
                        byte[] zeros = new byte[Math.Min(4096, (int)new FileInfo(path).Length)];
                        File.WriteAllBytes(path, zeros);
                        File.Delete(path);
                    }
                    AppLogger.Info("Unlock", "Cleared saved unlock credentials.");
                    return true;
                }
                catch { return false; }
            }
        }

        public static Dictionary<string, object> GetMetadata()
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            r["configured"] = false;
            r["username"] = "";
            r["domain"] = ".";
            r["updated_at"] = "";
            lock (VaultLock)
            {
                try
                {
                    string path = MachinePaths.UnlockVaultFile;
                    if (File.Exists(path))
                    {
                        string raw = File.ReadAllText(path, Encoding.UTF8);
                        JavaScriptSerializer ser = new JavaScriptSerializer();
                        Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(raw);
                        if (d != null && d.ContainsKey("username") && d.ContainsKey("password_dpapi"))
                        {
                            r["configured"] = true;
                            r["username"] = d["username"] ?? "";
                            r["domain"] = d.ContainsKey("domain") && d["domain"] != null ? d["domain"] : ".";
                            r["updated_at"] = d.ContainsKey("updated_at") && d["updated_at"] != null ? d["updated_at"] : "";
                        }
                    }
                }
                catch { }
            }
            return r;
        }
    }

    internal static class UnlockPipeServer
    {
        private sealed class PipeClient
        {
            public readonly NamedPipeServerStream Pipe;
            public readonly object WriteLock = new object();
            public volatile string Scenario = "";
            public DateTime LastSeenUtc = DateTime.UtcNow;
            public volatile bool Closed = false;

            public PipeClient(NamedPipeServerStream pipe)
            {
                Pipe = pipe;
            }

            public bool WriteBytes(byte[] data)
            {
                lock (WriteLock)
                {
                    if (Closed || !Pipe.IsConnected) return false;
                    try
                    {
                        Pipe.Write(data, 0, data.Length);
                        Pipe.Flush();
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }

            public void SafeClose()
            {
                lock (WriteLock)
                {
                    if (Closed) return;
                    Closed = true;
                    try { Pipe.Dispose(); } catch { }
                }
            }
        }

        private static readonly object ClientsLock = new object();
        private static readonly List<PipeClient> Clients = new List<PipeClient>();
        private static readonly object NonceLock = new object();
        private static readonly Dictionary<string, DateTime> Nonces = new Dictionary<string, DateTime>();
        private static readonly List<DateTime> FailedAttempts = new List<DateTime>();
        private static int _consecutiveAuthFailures = 0;
        private static volatile bool _running = false;
        private static volatile bool _stopping = false;
        private static int _unlockInFlight = 0;
        private static readonly ManualResetEvent _providerConnectedEv = new ManualResetEvent(false);
        private static readonly ManualResetEvent _ackEv = new ManualResetEvent(false);
        private static readonly ManualResetEvent _submittedEv = new ManualResetEvent(false);
        private static readonly ManualResetEvent _resultEv = new ManualResetEvent(false);
        private static readonly object FeedbackLock = new object();
        private static string _activeTicketId = "";
        private static string _lastResultLine = "";
        private static Thread _acceptThread = null;

        public static void ResetFailureCounter()
        {
            Interlocked.Exchange(ref _consecutiveAuthFailures, 0);
        }

        public static bool IsProviderConnected
        {
            get
            {
                lock (ClientsLock)
                {
                    for (int i = Clients.Count - 1; i >= 0; i--)
                    {
                        if (Clients[i].Closed || !Clients[i].Pipe.IsConnected) Clients.RemoveAt(i);
                    }
                    return Clients.Count > 0;
                }
            }
        }

        public static string ProviderScenario
        {
            get
            {
                PipeClient best = PickBestClient();
                return best != null ? (best.Scenario ?? "") : "";
            }
        }

        private static PipeClient PickBestClient()
        {
            lock (ClientsLock)
            {
                for (int i = Clients.Count - 1; i >= 0; i--)
                {
                    if (Clients[i].Closed || !Clients[i].Pipe.IsConnected) Clients.RemoveAt(i);
                }
                if (Clients.Count == 0) return null;
                PipeClient best = null;
                foreach (PipeClient c in Clients)
                {
                    if (string.Equals(c.Scenario, "unlock", StringComparison.OrdinalIgnoreCase))
                    {
                        if (best == null || !string.Equals(best.Scenario, "unlock", StringComparison.OrdinalIgnoreCase) || c.LastSeenUtc > best.LastSeenUtc)
                            best = c;
                    }
                    else if (best == null || (!string.Equals(best.Scenario, "unlock", StringComparison.OrdinalIgnoreCase) && c.LastSeenUtc > best.LastSeenUtc))
                    {
                        best = c;
                    }
                }
                return best;
            }
        }

        public static void Start()
        {
            if (_running) return;
            _running = true;
            _stopping = false;
            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "UnlockPipeServer";
            _acceptThread.Start();
            AppLogger.Info("Unlock", "Multi-instance SYSTEM-only unlock broker pipe started (\\\\.\\pipe\\" + MachinePaths.UnlockPipeName + ").");
        }

        public static void Stop()
        {
            _stopping = true;
            _running = false;
            try { _providerConnectedEv.Set(); } catch { }
            try { _ackEv.Set(); } catch { }
            try { _submittedEv.Set(); } catch { }
            try { _resultEv.Set(); } catch { }

            List<PipeClient> toClose;
            lock (ClientsLock)
            {
                toClose = new List<PipeClient>(Clients);
                Clients.Clear();
            }
            for (int i = 0; i < toClose.Count; i++)
            {
                toClose[i].SafeClose();
            }
        }

        internal static PipeSecurity BuildSystemAdminPipeSecurity()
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
            while (_running && !_stopping)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    PipeSecurity ps = BuildSystemAdminPipeSecurity();
                    pipe = new NamedPipeServerStream(
                        MachinePaths.UnlockPipeName,
                        PipeDirection.InOut,
                        4,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        4096,
                        4096,
                        ps);

                    IAsyncResult ar = pipe.BeginWaitForConnection(null, null);
                    while (_running && !_stopping && !ar.AsyncWaitHandle.WaitOne(400)) { }
                    if (!_running || _stopping)
                    {
                        try { pipe.Dispose(); } catch { }
                        break;
                    }
                    pipe.EndWaitForConnection(ar);

                    PipeClient client = new PipeClient(pipe);
                    lock (ClientsLock)
                    {
                        Clients.Add(client);
                    }
                    AppLogger.Info("Unlock", "LogonUI Credential Provider pipe connected (active=" + Clients.Count + ").");

                    Thread reader = new Thread(delegate() { ClientReadLoop(client); });
                    reader.IsBackground = true;
                    reader.Name = "UnlockPipeClient";
                    reader.Start();
                }
                catch
                {
                    try { if (pipe != null) pipe.Dispose(); } catch { }
                    if (!_running || _stopping) break;
                    Thread.Sleep(350);
                }
            }
        }

        private static void ClientReadLoop(PipeClient client)
        {
            byte[] buf = new byte[512];
            StringBuilder lineBuf = new StringBuilder(256);
            try
            {
                while (_running && !_stopping && !client.Closed && client.Pipe.IsConnected)
                {
                    int got = client.Pipe.Read(buf, 0, buf.Length);
                    if (got <= 0) break;
                    client.LastSeenUtc = DateTime.UtcNow;
                    for (int i = 0; i < got; i++)
                    {
                        byte b = buf[i];
                        if (b == (byte)'\n')
                        {
                            string line = lineBuf.ToString().Trim();
                            lineBuf.Length = 0;
                            if (!string.IsNullOrEmpty(line)) HandleProviderLine(client, line);
                        }
                        else if (b != (byte)'\r' && lineBuf.Length < 512)
                        {
                            lineBuf.Append((char)b);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                lock (ClientsLock)
                {
                    Clients.Remove(client);
                    if (Clients.Count == 0) _providerConnectedEv.Reset();
                }
                client.SafeClose();
                AppLogger.Info("Unlock", "LogonUI Credential Provider pipe closed (scenario=" + (client.Scenario ?? "") + ").");
            }
        }

        private static void HandleProviderLine(PipeClient client, string line)
        {
            if (line.StartsWith("HELLO|"))
            {
                client.Scenario = line.Substring(6).Trim();
                _providerConnectedEv.Set();
                AppLogger.Info("Unlock", "Credential Provider ready (scenario=" + client.Scenario + ")");
            }
            else if (line.StartsWith("ACK"))
            {
                AppLogger.Info("Unlock", "Provider feedback: " + line);
                _ackEv.Set();
            }
            else if (line.StartsWith("SUBMITTED|"))
            {
                AppLogger.Info("Unlock", "Provider feedback: " + line);
                lock (FeedbackLock)
                {
                    if (string.IsNullOrEmpty(_activeTicketId) || line.EndsWith("|" + _activeTicketId))
                        _submittedEv.Set();
                }
            }
            else if (line.StartsWith("RESULT|"))
            {
                AppLogger.Info("Unlock", "Provider feedback: " + line);
                lock (FeedbackLock) { _lastResultLine = line; }
                _resultEv.Set();
            }
        }

        public static string IssueChallenge()
        {
            byte[] buf = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(buf);
            StringBuilder sb = new StringBuilder(32);
            for (int i = 0; i < buf.Length; i++) sb.Append(buf[i].ToString("x2"));
            string nonce = sb.ToString();
            lock (NonceLock)
            {
                DateTime now = DateTime.UtcNow;
                List<string> expired = new List<string>();
                foreach (KeyValuePair<string, DateTime> kv in Nonces)
                {
                    if ((now - kv.Value).TotalSeconds > 90) expired.Add(kv.Key);
                }
                for (int i = 0; i < expired.Count; i++) Nonces.Remove(expired[i]);
                if (Nonces.Count > 64) Nonces.Clear();
                Nonces[nonce] = now;
            }
            return nonce;
        }

        public static bool IsRateLimited()
        {
            lock (NonceLock)
            {
                DateTime cutoff = DateTime.UtcNow.AddSeconds(-60);
                FailedAttempts.RemoveAll(delegate(DateTime t) { return t < cutoff; });
                return FailedAttempts.Count >= 5;
            }
        }

        public static void RecordFailedAttempt()
        {
            lock (NonceLock) { FailedAttempts.Add(DateTime.UtcNow); }
        }

        public static bool VerifySignedChallenge(string token, string nonce, long timestampSec, string signatureHex, out string error)
        {
            error = "";
            if (IsRateLimited())
            {
                error = "Too many unlock attempts. Try again in 60 seconds.";
                return false;
            }
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(signatureHex))
            {
                RecordFailedAttempt();
                error = "Missing cryptographic unlock challenge fields.";
                return false;
            }
            long nowSec = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            if (Math.Abs(nowSec - timestampSec) > 120)
            {
                RecordFailedAttempt();
                error = "Unlock challenge expired (clock skew > 120s).";
                return false;
            }
            lock (NonceLock)
            {
                DateTime issued;
                if (!Nonces.TryGetValue(nonce, out issued) || (DateTime.UtcNow - issued).TotalSeconds > 90)
                {
                    FailedAttempts.Add(DateTime.UtcNow);
                    error = "Invalid or already-used unlock nonce.";
                    return false;
                }
                Nonces.Remove(nonce); // single-use!
            }
            string msg = nonce + ":" + timestampSec.ToString() + ":unlock";
            string expected;
            using (HMACSHA256 hmac = new HMACSHA256(Encoding.UTF8.GetBytes(token)))
            {
                byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(msg));
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                expected = sb.ToString();
            }
            if (!ConstantTimeEquals(expected, signatureHex.Trim().ToLowerInvariant()))
            {
                RecordFailedAttempt();
                error = "Invalid unlock HMAC signature.";
                return false;
            }
            return true;
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static Dictionary<string, object> GetStatusDict()
        {
            Dictionary<string, object> meta = UnlockVault.GetMetadata();
            string lockState = SessionStateHelper.GetSessionLockState();
            Dictionary<string, object> r = new Dictionary<string, object>();
            r["status"] = "success";
            r["service_mode"] = MachinePaths.IsServiceModeEnabled();
            r["running_as_system"] = MachinePaths.IsRunningAsSystem();
            r["provider_installed"] = MachinePaths.IsCredentialProviderInstalled();
            r["provider_disabled"] = MachinePaths.IsCredentialProviderDisabled();
            r["provider_connected"] = IsProviderConnected;
            r["provider_scenario"] = ProviderScenario;
            r["configured"] = meta["configured"];
            r["username"] = meta["username"];
            r["domain"] = meta["domain"];
            r["updated_at"] = meta["updated_at"];
            r["session_state"] = lockState;
            r["locked"] = (lockState == "locked" || lockState == "no_session");
            r["challenge"] = IssueChallenge();
            r["server_time"] = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            return r;
        }

        public static Dictionary<string, object> ExecuteUnlock(string optionalOneTimePassword, string optionalUser, string optionalDomain)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            if (Interlocked.CompareExchange(ref _unlockInFlight, 1, 0) != 0)
            {
                r["status"] = "warning";
                r["unlocked"] = false;
                r["message"] = "An unlock attempt is already in progress — please wait 2 seconds.";
                return r;
            }
            try
            {
                return ExecuteUnlockCore(optionalOneTimePassword, optionalUser, optionalDomain, r);
            }
            finally
            {
                Interlocked.Exchange(ref _unlockInFlight, 0);
            }
        }

        private static Dictionary<string, object> ExecuteUnlockCore(string optionalOneTimePassword, string optionalUser, string optionalDomain, Dictionary<string, object> r)
        {
            string lockState = SessionStateHelper.GetSessionLockState();
            if (lockState == "unlocked")
            {
                r["status"] = "success";
                r["unlocked"] = true;
                r["already_unlocked"] = true;
                r["message"] = "PC is already unlocked!";
                return r;
            }
            if (!MachinePaths.IsCredentialProviderInstalled())
            {
                r["status"] = "error";
                r["unlocked"] = false;
                r["message"] = "PC Controller Credential Provider DLL is not installed. Re-install via MSI.";
                return r;
            }
            if (MachinePaths.IsCredentialProviderDisabled())
            {
                r["status"] = "error";
                r["unlocked"] = false;
                r["message"] = "Remote Unlock Credential Provider is disabled in registry.";
                return r;
            }

            string domain = ".";
            string username = "";
            byte[] pwdBytes = null;

            try
            {
                if (!string.IsNullOrEmpty(optionalOneTimePassword))
                {
                    pwdBytes = Encoding.Unicode.GetBytes(optionalOneTimePassword);
                    Dictionary<string, object> meta = UnlockVault.GetMetadata();
                    domain = !string.IsNullOrWhiteSpace(optionalDomain) ? optionalDomain.Trim() : (meta["domain"].ToString());
                    username = !string.IsNullOrWhiteSpace(optionalUser) ? optionalUser.Trim() : (meta["username"].ToString());
                    if (string.IsNullOrWhiteSpace(username))
                    {
                        r["status"] = "error"; r["unlocked"] = false;
                        r["message"] = "Windows username missing for one-time unlock.";
                        return r;
                    }
                }
                else
                {
                    if (!UnlockVault.TryLoadCredentials(out domain, out username, out pwdBytes))
                    {
                        r["status"] = "error"; r["unlocked"] = false;
                        r["message"] = "Remote Unlock password not configured yet on PC (Settings -> Remote Unlock).";
                        return r;
                    }
                }

                // Wake monitor so LogonUI loads & connects if screen was asleep
                try { PowerManager.TurnMonitorsOn(); } catch { }
                if (!IsProviderConnected)
                {
                    _providerConnectedEv.Reset();
                    // Gentle wake pulse so Windows shows Lock Screen LogonUI
                    try { WinlogonHelper.SendWakeKeyPulse(); } catch { }
                    _providerConnectedEv.WaitOne(8500);
                }

                if (!IsProviderConnected)
                {
                    r["status"] = "error"; r["unlocked"] = false;
                    r["message"] = "Lock screen Credential Provider did not connect in time. Ensure monitor is awake or press Space once on PC.";
                    return r;
                }

                string ticketId = Guid.NewGuid().ToString("N").Substring(0, 12);
                byte[] domBytes = Encoding.Unicode.GetBytes(domain ?? ".");
                byte[] usrBytes = Encoding.Unicode.GetBytes(username ?? "");
                byte[] tidBytes = Encoding.UTF8.GetBytes(ticketId);

                PipeClient target = PickBestClient();
                if (target == null)
                {
                    r["status"] = "error"; r["unlocked"] = false;
                    r["message"] = "Credential Provider pipe disconnected.";
                    return r;
                }

                lock (FeedbackLock)
                {
                    _activeTicketId = ticketId;
                    _lastResultLine = "";
                }
                _ackEv.Reset();
                _submittedEv.Reset();
                _resultEv.Reset();

                byte[] frame;
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] magic = Encoding.ASCII.GetBytes("PCU1");
                    ms.Write(magic, 0, 4);
                    ms.Write(BitConverter.GetBytes(domBytes.Length), 0, 4);
                    ms.Write(BitConverter.GetBytes(usrBytes.Length), 0, 4);
                    ms.Write(BitConverter.GetBytes(pwdBytes.Length), 0, 4);
                    ms.Write(BitConverter.GetBytes(tidBytes.Length), 0, 4);
                    ms.Write(domBytes, 0, domBytes.Length);
                    ms.Write(usrBytes, 0, usrBytes.Length);
                    ms.Write(pwdBytes, 0, pwdBytes.Length);
                    ms.Write(tidBytes, 0, tidBytes.Length);
                    frame = ms.ToArray();
                }

                bool sent = target.WriteBytes(frame);
                Array.Clear(frame, 0, frame.Length);
                if (!sent)
                {
                    r["status"] = "error"; r["unlocked"] = false;
                    r["message"] = "Failed to send unlock ticket to LogonUI pipe.";
                    return r;
                }

                AppLogger.Info("Unlock", "Dispatched one-time unlock ticket " + ticketId + " to scenario=" + target.Scenario + " for " + domain + "\\" + username);

                // Smart curtain dismiss: wait for ACK first, then only if SUBMITTED hasn't fired within 700ms send ONE Space pulse
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        if (_ackEv.WaitOne(1500))
                        {
                            if (!_submittedEv.WaitOne(700) && SessionStateHelper.IsLockedOrSignIn())
                            {
                                AppLogger.Info("Unlock", "Lock curtain still covering LogonUI — sending single dismiss pulse for ticket " + ticketId);
                                WinlogonHelper.DismissLockCurtainPulse();
                            }
                        }
                    }
                    catch { }
                });

                // Wait for unlock transition (LogonUI may disconnect right as session unlocks!)
                DateTime deadline = DateTime.UtcNow.AddSeconds(12);
                while (DateTime.UtcNow < deadline)
                {
                    string st = SessionStateHelper.GetSessionLockState();
                    if (st == "unlocked")
                    {
                        ResetFailureCounter();
                        r["status"] = "success";
                        r["unlocked"] = true;
                        r["message"] = "PC unlocked remotely from phone!";
                        AppLogger.Info("Unlock", "PC unlocked successfully (ticket " + ticketId + ").");
                        return r;
                    }
                    string resLine;
                    lock (FeedbackLock) { resLine = _lastResultLine; }
                    if (!string.IsNullOrEmpty(resLine) && resLine.StartsWith("RESULT|"))
                    {
                        string[] parts = resLine.Split('|');
                        long ntStatus = -1;
                        long ntSub = 0;
                        if (parts.Length >= 2) long.TryParse(parts[1], out ntStatus);
                        if (parts.Length >= 3) long.TryParse(parts[2], out ntSub);
                        if (ntStatus == 0)
                        {
                            ResetFailureCounter();
                            r["status"] = "success"; r["unlocked"] = true;
                            r["message"] = "PC unlocked remotely from phone!";
                            return r;
                        }
                        RecordFailedAttempt();
                        int strikes = Interlocked.Increment(ref _consecutiveAuthFailures);
                        if (strikes >= 3)
                        {
                            MachinePaths.DisableRemoteUnlock(false);
                            r["status"] = "error"; r["unlocked"] = false;
                            r["message"] = "Auto-paused Remote Unlock after 3 rejected attempts (NTSTATUS=" + ntStatus + ") to protect your Windows account from lockout. Re-verify your Microsoft password in Remote Unlock Setup.";
                            AppLogger.Info("Unlock", "CIRCUIT BREAKER: Auto-disabled Remote Unlock after 3 failed auth results.");
                            return r;
                        }
                        r["status"] = "error"; r["unlocked"] = false;
                        r["message"] = string.Format("Windows rejected unlock credentials (NTSTATUS={0}, Sub={1}, strike {2}/3). Check your Microsoft password.", ntStatus, ntSub, strikes);
                        return r;
                    }
                    Thread.Sleep(160);
                }

                string finalState = SessionStateHelper.GetSessionLockState();
                bool okFinal = finalState == "unlocked";
                if (okFinal) ResetFailureCounter();
                r["status"] = okFinal ? "success" : "warning";
                r["unlocked"] = okFinal;
                r["message"] = okFinal
                    ? "PC unlocked remotely from phone!"
                    : "Unlock ticket delivered to Lock Screen — check credprov.log if it did not complete.";
                return r;
            }
            catch (Exception ex)
            {
                r["status"] = "error"; r["unlocked"] = false;
                r["message"] = "Unlock error: " + ex.Message;
                return r;
            }
            finally
            {
                if (pwdBytes != null) Array.Clear(pwdBytes, 0, pwdBytes.Length);
            }
        }
    }

    internal static class WinlogonHelper
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public int dwX; public int dwY; public int dwXSize; public int dwYSize;
            public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute;
            public int dwFlags; public short wShowWindow; public short cbReserved2;
            public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(IntPtr hExistingToken, uint dwDesiredAccess, ref SECURITY_ATTRIBUTES lpTokenAttributes, int ImpersonationLevel, int TokenType, out IntPtr phNewToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, ref uint TokenInformation, uint TokenInformationLength);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessAsUserW(
            IntPtr hToken, string lpApplicationName, StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
            uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQueryUserToken(uint SessionId, out IntPtr phToken);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        private const uint TOKEN_ALL_ACCESS = 0xF01FF;
        private const uint MAXIMUM_ALLOWED = 0x02000000;
        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const int TokenSessionId = 12;
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

        public static string GetCompanionExePath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string p = Path.Combine(baseDir, "PCController.exe");
            if (File.Exists(p)) return p;
            return "";
        }

        public static bool RunAsSystemOnDesktop(string desktop, string args, int timeoutMs)
        {
            if (!MachinePaths.IsRunningAsSystem()) return false;
            string exe = GetCompanionExePath();
            if (string.IsNullOrEmpty(exe)) return false;

            uint sessionId = SessionStateHelper.WTSGetActiveConsoleSessionId();
            if (sessionId == 0xFFFFFFFFu) return false;

            IntPtr hProcTok = IntPtr.Zero;
            IntPtr hDupTok = IntPtr.Zero;
            PROCESS_INFORMATION pi = new PROCESS_INFORMATION();
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, out hProcTok)) return false;
                SECURITY_ATTRIBUTES sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)) };
                if (!DuplicateTokenEx(hProcTok, MAXIMUM_ALLOWED, ref sa, SecurityImpersonation, TokenPrimary, out hDupTok)) return false;
                if (!SetTokenInformation(hDupTok, TokenSessionId, ref sessionId, sizeof(uint))) return false;

                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = string.IsNullOrEmpty(desktop) ? @"WinSta0\Default" : desktop;
                StringBuilder cmd = new StringBuilder("\"" + exe + "\" " + args);
                if (!CreateProcessAsUserW(hDupTok, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi))
                    return false;

                if (timeoutMs > 0) WaitForSingleObject(pi.hProcess, (uint)timeoutMs);
                return true;
            }
            catch { return false; }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (hDupTok != IntPtr.Zero) CloseHandle(hDupTok);
                if (hProcTok != IntPtr.Zero) CloseHandle(hProcTok);
            }
        }

        public static bool RunAsUserInActiveSession(string args, int timeoutMs)
        {
            if (!MachinePaths.IsRunningAsSystem()) return false;
            string exe = GetCompanionExePath();
            if (string.IsNullOrEmpty(exe)) return false;

            uint sessionId = SessionStateHelper.WTSGetActiveConsoleSessionId();
            if (sessionId == 0xFFFFFFFFu) return false;

            IntPtr hUserTok = IntPtr.Zero;
            IntPtr hEnv = IntPtr.Zero;
            PROCESS_INFORMATION pi = new PROCESS_INFORMATION();
            try
            {
                if (!WTSQueryUserToken(sessionId, out hUserTok)) return false;
                CreateEnvironmentBlock(out hEnv, hUserTok, false);

                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = @"WinSta0\Default";
                StringBuilder cmd = new StringBuilder("\"" + exe + "\" " + args);
                uint flags = CREATE_NO_WINDOW | (hEnv != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0u);
                if (!CreateProcessAsUserW(hUserTok, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, hEnv, Path.GetDirectoryName(exe), ref si, out pi))
                    return false;

                if (timeoutMs > 0) WaitForSingleObject(pi.hProcess, (uint)timeoutMs);
                return true;
            }
            catch { return false; }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (hEnv != IntPtr.Zero) DestroyEnvironmentBlock(hEnv);
                if (hUserTok != IntPtr.Zero) CloseHandle(hUserTok);
            }
        }

        public static string GetActiveSessionDesktop()
        {
            return SessionStateHelper.IsLockedOrSignIn() ? @"WinSta0\Winlogon" : @"WinSta0\Default";
        }

        public static bool RunAsSystemOnWinlogon(string args, int timeoutMs)
        {
            return RunAsSystemOnDesktop(GetActiveSessionDesktop(), args, timeoutMs);
        }

        public static bool RunInputActionOnActiveDesktop(string b64Payload, int timeoutMs)
        {
            return RunAsSystemOnDesktop(GetActiveSessionDesktop(), "--session-input \"" + b64Payload + "\"", timeoutMs);
        }

        public static void SendWakeKeyPulse()
        {
            if (MachinePaths.IsRunningAsSystem())
            {
                RunAsSystemOnDesktop(@"WinSta0\Winlogon", "--winlogon-wake", 2500);
            }
            else
            {
                InputEngine.HandleMouse("move", 1, 0, 0);
                Thread.Sleep(30);
                InputEngine.HandleMouse("move", -1, 0, 0);
            }
        }

        public static void DismissLockCurtainPulse()
        {
            if (MachinePaths.IsRunningAsSystem())
            {
                RunAsSystemOnDesktop(@"WinSta0\Winlogon", "--winlogon-dismiss", 2000);
            }
        }

        public static Process StartProcessAsSystemOnDesktop(string desktop, string args)
        {
            if (!MachinePaths.IsRunningAsSystem()) return null;
            string exe = GetCompanionExePath();
            if (string.IsNullOrEmpty(exe)) return null;

            uint sessionId = SessionStateHelper.WTSGetActiveConsoleSessionId();
            if (sessionId == 0xFFFFFFFFu) return null;

            IntPtr hProcTok = IntPtr.Zero;
            IntPtr hDupTok = IntPtr.Zero;
            PROCESS_INFORMATION pi = new PROCESS_INFORMATION();
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, out hProcTok)) return null;
                SECURITY_ATTRIBUTES sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)) };
                if (!DuplicateTokenEx(hProcTok, MAXIMUM_ALLOWED, ref sa, SecurityImpersonation, TokenPrimary, out hDupTok)) return null;
                if (!SetTokenInformation(hDupTok, TokenSessionId, ref sessionId, sizeof(uint))) return null;

                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = string.IsNullOrEmpty(desktop) ? @"WinSta0\Default" : desktop;
                StringBuilder cmd = new StringBuilder("\"" + exe + "\" " + args);
                if (!CreateProcessAsUserW(hDupTok, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi))
                    return null;

                try { return Process.GetProcessById(pi.dwProcessId); } catch { return null; }
            }
            catch { return null; }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (hDupTok != IntPtr.Zero) CloseHandle(hDupTok);
                if (hProcTok != IntPtr.Zero) CloseHandle(hProcTok);
            }
        }

        private static bool ReadExactPipe(Stream s, byte[] buf, int offset, int count)
        {
            int done = 0;
            while (done < count)
            {
                int n = s.Read(buf, offset + done, count - done);
                if (n <= 0) return false;
                done += n;
            }
            return true;
        }

        private static int ReadInt32LE(byte[] buf, int offset)
        {
            return (buf[offset]) | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24);
        }

        public static void StreamDesktopMjpeg(
            string screenTarget,
            int quality,
            int fps,
            int maxWidth,
            Func<bool> shouldContinue,
            Func<int[], int[], byte[], int, bool> onFrame)
        {
            int consecutiveFailures = 0;
            byte[] hdr = new byte[32];
            byte[] jpgBuf = new byte[262144];
            int[] bounds = new int[4];
            int[] cursor = new int[2];

            while (shouldContinue() && consecutiveFailures < 6)
            {
                string desktop = GetActiveSessionDesktop();
                string pipeName = "PCControllerCap_" + Guid.NewGuid().ToString("N");
                NamedPipeServerStream pipe = null;
                Process helper = null;
                bool receivedAny = false;

                try
                {
                    PipeSecurity ps = UnlockPipeServer.BuildSystemAdminPipeSecurity();
                    pipe = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        65536,
                        4096,
                        ps);

                    string args = string.Format("--screen-stream-pipe \"{0}\" \"{1}\" {2} {3} {4}",
                        pipeName, screenTarget ?? "all", quality, fps, maxWidth);
                    helper = StartProcessAsSystemOnDesktop(desktop, args);
                    if (helper == null)
                    {
                        consecutiveFailures++;
                        Thread.Sleep(350);
                        continue;
                    }

                    IAsyncResult ar = pipe.BeginWaitForConnection(null, null);
                    bool connected = false;
                    int waitedMs = 0;
                    while (shouldContinue() && waitedMs < 4500)
                    {
                        if (ar.AsyncWaitHandle.WaitOne(120))
                        {
                            connected = true;
                            break;
                        }
                        waitedMs += 120;
                        if (helper.HasExited) break;
                    }
                    if (!connected || !shouldContinue())
                    {
                        consecutiveFailures++;
                        continue;
                    }
                    pipe.EndWaitForConnection(ar);

                    long lastDesktopCheckMs = Environment.TickCount;
                    while (shouldContinue() && pipe.IsConnected)
                    {
                        if (!ReadExactPipe(pipe, hdr, 0, 32)) break;
                        int magic = ReadInt32LE(hdr, 0);
                        if (magic != 0x4D4A5047) break;

                        bounds[0] = ReadInt32LE(hdr, 4);
                        bounds[1] = ReadInt32LE(hdr, 8);
                        bounds[2] = ReadInt32LE(hdr, 12);
                        bounds[3] = ReadInt32LE(hdr, 16);
                        cursor[0] = ReadInt32LE(hdr, 20);
                        cursor[1] = ReadInt32LE(hdr, 24);
                        int jpgLen = ReadInt32LE(hdr, 28);
                        if (jpgLen <= 0 || jpgLen > 16 * 1024 * 1024) break;

                        if (jpgBuf.Length < jpgLen) jpgBuf = new byte[Math.Max(jpgLen, jpgBuf.Length * 2)];
                        if (!ReadExactPipe(pipe, jpgBuf, 0, jpgLen)) break;

                        receivedAny = true;
                        consecutiveFailures = 0;
                        ScreenCaptureEngine.UpdateCachedBounds(screenTarget, new int[] { bounds[0], bounds[1], bounds[2], bounds[3] });

                        if (!onFrame(bounds, cursor, jpgBuf, jpgLen))
                        {
                            return;
                        }

                        long nowMs = Environment.TickCount;
                        if (unchecked(nowMs - lastDesktopCheckMs) >= 400)
                        {
                            lastDesktopCheckMs = nowMs;
                            if (!string.Equals(desktop, GetActiveSessionDesktop(), StringComparison.OrdinalIgnoreCase))
                            {
                                break; // seamlessly respawn on switched desktop (lock/unlock)
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    if (pipe != null) try { pipe.Dispose(); } catch { }
                    if (helper != null)
                    {
                        try
                        {
                            if (!helper.HasExited && !helper.WaitForExit(300))
                            {
                                helper.Kill();
                            }
                        }
                        catch { }
                        try { helper.Dispose(); } catch { }
                    }
                }

                if (!receivedAny) consecutiveFailures++;
                if (shouldContinue()) Thread.Sleep(receivedAny ? 80 : 300);
            }
        }

        public static byte[] CaptureWinlogonJpeg(string screenTarget, int quality, out int[] bounds, out int[] cursor)
        {
            bounds = null; cursor = null;
            string tmpImg = Path.Combine(MachinePaths.ProgramDataDir, "wl_cap_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".jpg");
            string tmpMeta = tmpImg + ".meta";
            try
            {
                string args = string.Format("--winlogon-capture \"{0}\" \"{1}\" {2}", tmpImg, screenTarget ?? "all", quality);
                if (!RunAsSystemOnWinlogon(args, 5000)) return null;
                if (!File.Exists(tmpImg)) return null;
                byte[] bytes = File.ReadAllBytes(tmpImg);
                if (File.Exists(tmpMeta))
                {
                    string[] m = File.ReadAllText(tmpMeta, Encoding.ASCII).Trim().Split(',');
                    if (m.Length >= 6)
                    {
                        bounds = new int[] { int.Parse(m[0]), int.Parse(m[1]), int.Parse(m[2]), int.Parse(m[3]) };
                        cursor = new int[] { int.Parse(m[4]), int.Parse(m[5]) };
                    }
                }
                return bytes;
            }
            catch { return null; }
            finally
            {
                try { if (File.Exists(tmpImg)) File.Delete(tmpImg); } catch { }
                try { if (File.Exists(tmpMeta)) File.Delete(tmpMeta); } catch { }
            }
        }

        public static Process LaunchUserAgentInSession(uint sessionId)
        {
            if (!MachinePaths.IsRunningAsSystem() || sessionId == 0xFFFFFFFFu) return null;
            string exe = GetCompanionExePath();
            if (string.IsNullOrEmpty(exe)) return null;

            IntPtr hUserTok = IntPtr.Zero;
            IntPtr hEnv = IntPtr.Zero;
            PROCESS_INFORMATION pi = new PROCESS_INFORMATION();
            try
            {
                if (!WTSQueryUserToken(sessionId, out hUserTok)) return null;
                CreateEnvironmentBlock(out hEnv, hUserTok, false);

                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = @"WinSta0\Default";
                StringBuilder cmd = new StringBuilder("\"" + exe + "\" --agent --minimized");
                uint flags = CREATE_NO_WINDOW | (hEnv != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0u);
                if (!CreateProcessAsUserW(hUserTok, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, hEnv, Path.GetDirectoryName(exe), ref si, out pi))
                    return null;

                AppLogger.Info("Session", "Launched interactive PCController agent in session " + sessionId + " (PID=" + pi.dwProcessId + ")");
                try { return Process.GetProcessById(pi.dwProcessId); } catch { return null; }
            }
            catch (Exception ex)
            {
                AppLogger.Info("Session", "Agent launch skipped: " + ex.Message);
                return null;
            }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (hEnv != IntPtr.Zero) DestroyEnvironmentBlock(hEnv);
                if (hUserTok != IntPtr.Zero) CloseHandle(hUserTok);
            }
        }
    }
}
