using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PCControllerApp
{
    internal sealed class ReleaseAssetInfo
    {
        public string Name = "";
        public string DownloadUrl = "";
        public long SizeBytes = 0;
    }

    internal sealed class UpdateCheckResult
    {
        public bool Success = false;
        public string ErrorMessage = "";
        public string LatestVersion = "";
        public bool UpdateAvailable = false;
        public string ReleaseNotes = "";
        public string ReleaseHtmlUrl = "";
        public ReleaseAssetInfo MsiInstallerAsset = null;
        public ReleaseAssetInfo PreferredInstallerAsset = null;
        public ReleaseAssetInfo PortableZipAsset = null;
        public ReleaseAssetInfo PortableExeAsset = null;
        public ReleaseAssetInfo AndroidApkAsset = null;
    }

    internal static class UpdateManager
    {
        private static readonly object _sync = new object();
        private static bool _busy = false;
        private static string _lastAutoFailedVersion = "";
        private static DateTime _lastAutoFailedUtc = DateTime.MinValue;
        public static event Action<int, string, bool> OnLiveStatus;

        public static bool IsBusy
        {
            get { lock (_sync) { return _busy; } }
        }

        public static void ResetAutoFailCooldown()
        {
            lock (_sync)
            {
                _lastAutoFailedVersion = "";
                _lastAutoFailedUtc = DateTime.MinValue;
            }
        }

        public static bool IsAutoRetryCoolingDown(string version)
        {
            if (string.IsNullOrEmpty(version)) return false;
            lock (_sync)
            {
                return string.Equals(_lastAutoFailedVersion, version, StringComparison.OrdinalIgnoreCase)
                    && (DateTime.UtcNow - _lastAutoFailedUtc).TotalMinutes < 30.0;
            }
        }

        private static void RaiseLiveStatus(int pct, string msg, bool isError)
        {
            Action<int, string, bool> cb = OnLiveStatus;
            if (cb != null)
            {
                DispatchToUi(delegate { try { cb(pct, msg, isError); } catch { } });
            }
        }

        private static bool VerifyBinaryMagic(string filePath, string updateMode)
        {
            try
            {
                byte[] hdr = new byte[4];
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int n = fs.Read(hdr, 0, 4);
                    if (n < 2) return false;
                    if (updateMode == "Msi") return n >= 4 && hdr[0] == 0xD0 && hdr[1] == 0xCF && hdr[2] == 0x11 && hdr[3] == 0xE0;
                }
                if (updateMode == "PortableZip") return hdr[0] == 0x50 && hdr[1] == 0x4B; // PK
                return hdr[0] == 0x4D && hdr[1] == 0x5A; // MZ
            }
            catch { return false; }
        }

        public static bool IsInstalledViaMsi()
        {
            try
            {
                return MachinePaths.IsServiceModeEnabled();
            }
            catch
            {
                return false;
            }
        }

        public static bool IsInstalledViaSetup()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                return File.Exists(Path.Combine(baseDir, "unins000.exe"));
            }
            catch
            {
                return false;
            }
        }

        public static int CompareSemVer(string remote, string local)
        {
            int[] r = ParseSemVer(remote);
            int[] l = ParseSemVer(local);
            for (int i = 0; i < 3; i++)
            {
                if (r[i] > l[i]) return 1;
                if (r[i] < l[i]) return -1;
            }
            return 0;
        }

        private static int[] ParseSemVer(string ver)
        {
            int[] parts = new int[3];
            if (string.IsNullOrWhiteSpace(ver)) return parts;
            string clean = ver.Trim();
            if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean.Substring(1);
            }
            int dash = clean.IndexOf('-');
            if (dash >= 0) clean = clean.Substring(0, dash);
            string[] split = clean.Split('.');
            for (int i = 0; i < 3 && i < split.Length; i++)
            {
                int val;
                if (int.TryParse(split[i].Trim(), out val))
                {
                    parts[i] = val;
                }
            }
            return parts;
        }

        public static void CheckForUpdatesAsync(Action<UpdateCheckResult> callback)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                UpdateCheckResult res = CheckForUpdatesSync();
                if (callback != null)
                {
                    DispatchToUi(delegate { callback(res); });
                }
            });
        }

        public static UpdateCheckResult CheckForUpdatesSync()
        {
            UpdateCheckResult res = new UpdateCheckResult();
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls | (SecurityProtocolType)768;
                string apiUrl = string.Format("https://api.github.com/repos/{0}/{1}/releases/latest", AppPaths.RepoOwner, AppPaths.RepoName);
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(apiUrl);
                req.Method = "GET";
                req.UserAgent = "PCController-Desktop/" + AppPaths.Version;
                req.Accept = "application/vnd.github+json";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;

                string json;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    json = sr.ReadToEnd();
                }

                JavaScriptSerializer jss = new JavaScriptSerializer();
                jss.MaxJsonLength = 1024 * 1024 * 4;
                Dictionary<string, object> root = jss.Deserialize<Dictionary<string, object>>(json);
                if (root == null)
                {
                    res.ErrorMessage = "Empty response from GitHub API.";
                    return res;
                }

                string tag = root.ContainsKey("tag_name") && root["tag_name"] != null ? root["tag_name"].ToString().Trim() : "";
                if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag.Substring(1);
                res.LatestVersion = tag;
                res.ReleaseNotes = root.ContainsKey("body") && root["body"] != null ? root["body"].ToString() : "";
                res.ReleaseHtmlUrl = root.ContainsKey("html_url") && root["html_url"] != null ? root["html_url"].ToString() : "";

                object assetsObj;
                if (root.TryGetValue("assets", out assetsObj) && assetsObj is System.Collections.ArrayList)
                {
                    System.Collections.ArrayList arr = (System.Collections.ArrayList)assetsObj;
                    foreach (object itemObj in arr)
                    {
                        Dictionary<string, object> item = itemObj as Dictionary<string, object>;
                        if (item == null) continue;
                        ReleaseAssetInfo asset = new ReleaseAssetInfo();
                        asset.Name = item.ContainsKey("name") && item["name"] != null ? item["name"].ToString() : "";
                        asset.DownloadUrl = item.ContainsKey("browser_download_url") && item["browser_download_url"] != null ? item["browser_download_url"].ToString() : "";
                        if (item.ContainsKey("size") && item["size"] != null)
                        {
                            long sz;
                            if (long.TryParse(item["size"].ToString(), out sz)) asset.SizeBytes = sz;
                        }

                        if (asset.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                        {
                            res.MsiInstallerAsset = asset;
                        }
                        else if (asset.Name.Equals("PCControllerSetup.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            res.PreferredInstallerAsset = asset;
                        }
                        else if (asset.Name.Equals("PCController-Portable.zip", StringComparison.OrdinalIgnoreCase))
                        {
                            res.PortableZipAsset = asset;
                        }
                        else if (asset.Name.Equals("PCController.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            res.PortableExeAsset = asset;
                        }
                        else if (asset.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                        {
                            res.AndroidApkAsset = asset;
                        }
                    }
                }

                res.UpdateAvailable = !string.IsNullOrEmpty(res.LatestVersion) && CompareSemVer(res.LatestVersion, AppPaths.Version) > 0;
                res.Success = true;
            }
            catch (Exception ex)
            {
                res.ErrorMessage = ex.Message;
            }
            return res;
        }

        public static void DownloadAndInstallUpdateAsync(
            UpdateCheckResult release,
            Action<int, string> onProgress,
            Action<string> onError)
        {
            DownloadAndInstallUpdateAsync(release, onProgress, onError, false, false);
        }

        public static void DownloadAndInstallUpdateAsync(
            UpdateCheckResult release,
            Action<int, string> onProgress,
            Action<string> onError,
            bool isAuto,
            bool restartMinimized)
        {
            lock (_sync)
            {
                if (_busy)
                {
                    if (onError != null) DispatchToUi(delegate { onError("An update download is already in progress."); });
                    return;
                }
                _busy = true;
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                string partPath = "";
                try
                {
                    if (release == null || !release.Success)
                    {
                        throw new InvalidOperationException("No valid release metadata found.");
                    }

                    bool isMsi = IsInstalledViaMsi();
                    bool isInstalled = IsInstalledViaSetup();
                    ReleaseAssetInfo targetAsset = null;
                    string updateMode = "";

                    if (isMsi)
                    {
                        if (release.MsiInstallerAsset == null || string.IsNullOrEmpty(release.MsiInstallerAsset.DownloadUrl))
                        {
                            throw new InvalidOperationException("No Windows MSI installer asset found for Service Mode update.");
                        }
                        if (Program.AgentMode)
                        {
                            RaiseLiveStatus(10, string.Format("{0}Upgrading PC Controller Service to v{1}...", isAuto ? "Auto-updating: " : "", release.LatestVersion), false);
                            Dictionary<string, object> reqIpc = new Dictionary<string, object>();
                            reqIpc["cmd"] = "install_msi_update";
                            Dictionary<string, object> ipcResp = ServiceAgentBridge.SendCommand(reqIpc, 8000);
                            if (ipcResp != null && ipcResp.ContainsKey("status") &&
                                (string.Equals(Convert.ToString(ipcResp["status"]), "started", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(Convert.ToString(ipcResp["status"]), "success", StringComparison.OrdinalIgnoreCase)))
                            {
                                lock (_sync)
                                {
                                    _lastAutoFailedVersion = release.LatestVersion;
                                    _lastAutoFailedUtc = DateTime.UtcNow;
                                }
                                ToastManager.ShowOrUpdate(new ToastPayload
                                {
                                    id = "app_update",
                                    kind = "info",
                                    title = "Upgrading to v" + release.LatestVersion,
                                    subtitle = "Service is downloading & installing MSI silently...",
                                    badge = "MSI",
                                    progress = -2,
                                    duration_ms = 6000,
                                    sound = "start"
                                });
                                RaiseLiveStatus(50, "Service is downloading & installing v" + release.LatestVersion + " MSI...", false);
                                if (onProgress != null)
                                {
                                    DispatchToUi(delegate { onProgress(50, "Service is downloading & installing MSI..."); });
                                }
                                return;
                            }
                            throw new InvalidOperationException("Could not reach PC Controller Service to run MSI upgrade.");
                        }
                        targetAsset = release.MsiInstallerAsset;
                        updateMode = "Msi";
                    }
                    else if (isInstalled && release.PreferredInstallerAsset != null)
                    {
                        targetAsset = release.PreferredInstallerAsset;
                        updateMode = "SetupExe";
                    }
                    else if (!isInstalled && release.PortableZipAsset != null)
                    {
                        targetAsset = release.PortableZipAsset;
                        updateMode = "PortableZip";
                    }
                    else if (!isInstalled && release.PortableExeAsset != null)
                    {
                        targetAsset = release.PortableExeAsset;
                        updateMode = "PortableExe";
                    }
                    else if (release.PreferredInstallerAsset != null)
                    {
                        targetAsset = release.PreferredInstallerAsset;
                        updateMode = "SetupExe";
                    }
                    else if (release.PortableZipAsset != null)
                    {
                        targetAsset = release.PortableZipAsset;
                        updateMode = "PortableZip";
                    }
                    else if (release.PortableExeAsset != null)
                    {
                        targetAsset = release.PortableExeAsset;
                        updateMode = "PortableExe";
                    }

                    if (targetAsset == null || string.IsNullOrEmpty(targetAsset.DownloadUrl))
                    {
                        throw new InvalidOperationException("No Windows executable asset was found in the release.");
                    }

                    string tempDir = Path.Combine(Path.GetTempPath(), "PCControllerUpdate");
                    Directory.CreateDirectory(tempDir);
                    string downloadPath = Path.Combine(tempDir, targetAsset.Name);
                    partPath = downloadPath + ".part";
                    if (File.Exists(partPath)) File.Delete(partPath);
                    if (File.Exists(downloadPath)) File.Delete(downloadPath);

                    AppLogger.Info("Updater", string.Format("{0}Downloading v{1}: {2}",
                        isAuto ? "[Auto] " : "", release.LatestVersion, targetAsset.DownloadUrl));
                    RaiseLiveStatus(0, string.Format("{0}Downloading v{1}...", isAuto ? "Auto-updating: " : "", release.LatestVersion), false);
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "app_update",
                        kind = "info",
                        title = (isAuto ? "Auto-Updating to v" : "Downloading v") + release.LatestVersion,
                        subtitle = targetAsset.Name,
                        badge = isAuto ? "AUTO" : "UPDATE",
                        progress = 0,
                        duration_ms = 0,
                        sound = "start"
                    });

                    ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls | (SecurityProtocolType)768;
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(targetAsset.DownloadUrl);
                    req.Method = "GET";
                    req.UserAgent = "PCController-Desktop/" + AppPaths.Version;
                    req.AllowAutoRedirect = true;
                    req.Timeout = 30000;

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (Stream inStream = resp.GetResponseStream())
                    using (FileStream outStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        long total = resp.ContentLength > 0 ? resp.ContentLength : targetAsset.SizeBytes;
                        byte[] buf = new byte[65536];
                        long readTotal = 0;
                        int read;
                        DateTime lastUi = DateTime.UtcNow;
                        DateTime lastRate = DateTime.UtcNow;
                        long bytesSinceRate = 0;
                        double mbPerSec = 0;

                        while ((read = inStream.Read(buf, 0, buf.Length)) > 0)
                        {
                            outStream.Write(buf, 0, read);
                            readTotal += read;
                            bytesSinceRate += read;

                            DateTime now = DateTime.UtcNow;
                            double dtRate = (now - lastRate).TotalSeconds;
                            if (dtRate >= 0.4)
                            {
                                mbPerSec = (bytesSinceRate / (1024.0 * 1024.0)) / dtRate;
                                bytesSinceRate = 0;
                                lastRate = now;
                            }

                            if ((now - lastUi).TotalMilliseconds >= 160 || (total > 0 && readTotal >= total))
                            {
                                lastUi = now;
                                int pct = total > 0 ? Math.Max(0, Math.Min(100, (int)((readTotal * 100L) / total))) : 50;
                                string detail = total > 0
                                    ? string.Format("{0:0.0} / {1:0.0} MB  •  {2:0.0} MB/s",
                                        readTotal / (1024.0 * 1024.0), total / (1024.0 * 1024.0), mbPerSec)
                                    : string.Format("{0:0.0} MB  •  {1:0.0} MB/s",
                                        readTotal / (1024.0 * 1024.0), mbPerSec);

                                RaiseLiveStatus(pct, string.Format("{0}v{1}: {2}%  •  {3}", isAuto ? "Auto-updating to " : "Updating to ", release.LatestVersion, pct, detail), false);
                                if (onProgress != null)
                                {
                                    int capturedPct = pct;
                                    string capturedDetail = detail;
                                    DispatchToUi(delegate { onProgress(capturedPct, capturedDetail); });
                                }

                                ToastManager.ShowOrUpdate(new ToastPayload
                                {
                                    id = "app_update",
                                    kind = "info",
                                    title = (isAuto ? "Auto-Updating to v" : "Downloading v") + release.LatestVersion,
                                    subtitle = targetAsset.Name,
                                    meta = detail,
                                    badge = pct + "%",
                                    progress = pct,
                                    duration_ms = 0
                                });
                            }
                        }
                    }

                    FileInfo fi = new FileInfo(partPath);
                    if (!fi.Exists || fi.Length < 100 * 1024)
                    {
                        throw new InvalidOperationException("Downloaded update binary failed size verification.");
                    }
                    if (!VerifyBinaryMagic(partPath, updateMode))
                    {
                        throw new InvalidOperationException("Downloaded update file failed header integrity verification.");
                    }
                    if (File.Exists(downloadPath)) File.Delete(downloadPath);
                    File.Move(partPath, downloadPath);
                    partPath = "";

                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "app_update",
                        kind = "success",
                        title = "Installing v" + release.LatestVersion,
                        subtitle = "PC Controller will restart automatically...",
                        badge = "INSTALLING",
                        progress = 100,
                        duration_ms = 3500,
                        sound = "done"
                    });

                    RaiseLiveStatus(100, "Installing v" + release.LatestVersion + " — restarting automatically...", false);
                    if (onProgress != null)
                    {
                        DispatchToUi(delegate { onProgress(100, "Launching seamless installer..."); });
                    }

                    // Release TCP 5050 & UDP 5051 sockets BEFORE spawning updater script
                    // so neither the dying process nor any child process can keep them bound.
                    try { UdpDiscoveryEngine.Stop(); } catch { }
                    try { HttpServerEngine.Stop(); } catch { }
                    Thread.Sleep(250);

                    LaunchSelfUpdaterScript(downloadPath, updateMode, restartMinimized);
                    Thread.Sleep(250);
                    DispatchToUi(delegate { Program.QuitApplication(); });
                }
                catch (Exception ex)
                {
                    if (!string.IsNullOrEmpty(partPath)) { try { if (File.Exists(partPath)) File.Delete(partPath); } catch { } }
                    if (isAuto && release != null && !string.IsNullOrEmpty(release.LatestVersion))
                    {
                        lock (_sync)
                        {
                            _lastAutoFailedVersion = release.LatestVersion;
                            _lastAutoFailedUtc = DateTime.UtcNow;
                        }
                    }
                    AppLogger.Info("Updater", "Update failed: " + ex.Message);
                    RaiseLiveStatus(0, "Update error: " + ex.Message, true);
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "app_update",
                        kind = "error",
                        title = "Update Failed",
                        subtitle = ex.Message,
                        badge = "ERROR",
                        progress = -1,
                        duration_ms = 6000,
                        sound = "error"
                    });
                    if (onError != null)
                    {
                        string msg = ex.Message;
                        DispatchToUi(delegate { onError(msg); });
                    }
                }
                finally
                {
                    lock (_sync) { _busy = false; }
                }
            });
        }

        private static void LaunchSelfUpdaterScript(string downloadedFile, string updateMode, bool restartMinimized)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "PCControllerUpdate");
            Directory.CreateDirectory(tempDir);
            string cmdPath = Path.Combine(tempDir, "apply_update.cmd");
            string currentExe = Application.ExecutablePath;
            string currentDir = Path.GetDirectoryName(currentExe) ?? tempDir;
            int myPid = Process.GetCurrentProcess().Id;
            string restartArgs = restartMinimized ? "--updated --minimized" : "--updated";

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal");
            sb.AppendLine("set PID=" + myPid);
            sb.AppendLine("set /a TRIES=0");
            sb.AppendLine(":waitloop");
            // Locale-independent CSV PID match avoids substring collisions & localized tasklist text
            sb.AppendLine("tasklist /FI \"PID eq %PID%\" /FO CSV /NH 2>NUL | findstr /C:\",\\\"%PID%\\\",\" >NUL");
            sb.AppendLine("if %ERRORLEVEL%==0 (");
            sb.AppendLine("  set /a TRIES+=1");
            sb.AppendLine("  if %TRIES% GEQ 10 (");
            sb.AppendLine("    taskkill /F /T /PID %PID% >NUL 2>&1");
            sb.AppendLine("    goto afterwait");
            sb.AppendLine("  )");
            sb.AppendLine("  timeout /t 1 /nobreak >NUL");
            sb.AppendLine("  goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine(":afterwait");
            sb.AppendLine("timeout /t 1 /nobreak >NUL");

            if (updateMode == "Msi")
            {
                string logPath = Path.Combine(tempDir, "msi_update.log");
                sb.AppendLine(string.Format("start /wait \"\" msiexec.exe /i \"{0}\" /qn /norestart /l*v \"{1}\"", downloadedFile, logPath));
                sb.AppendLine("timeout /t 1 /nobreak >NUL");
                sb.AppendLine(string.Format("if exist \"{0}\" start \"\" \"{0}\" {1}", currentExe, restartArgs));
            }
            else if (updateMode == "SetupExe")
            {
                string installedExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "PCController", "PCController.exe");
                sb.AppendLine(string.Format("start /wait \"\" \"{0}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART", downloadedFile));
                sb.AppendLine("timeout /t 1 /nobreak >NUL");
                sb.AppendLine(string.Format("if exist \"{0}\" (start \"\" \"{0}\" {2}) else (if exist \"{1}\" start \"\" \"{1}\" {2})", installedExe, currentExe, restartArgs));
            }
            else if (updateMode == "PortableZip")
            {
                string extractDir = Path.Combine(tempDir, "extracted");
                sb.AppendLine(string.Format("powershell -NoProfile -ExecutionPolicy Bypass -Command \"Remove-Item -LiteralPath '{0}' -Recurse -Force -ErrorAction SilentlyContinue; Expand-Archive -LiteralPath '{1}' -DestinationPath '{0}' -Force\"",
                    extractDir.Replace("'", "''"), downloadedFile.Replace("'", "''")));
                sb.AppendLine("set /a CTRY=0");
                sb.AppendLine(":copyloop");
                sb.AppendLine(string.Format("if exist \"{0}\\PCController.exe\" copy /Y \"{0}\\PCController.exe\" \"{1}\" >NUL 2>&1", extractDir, currentExe));
                sb.AppendLine("if errorlevel 1 (");
                sb.AppendLine("  set /a CTRY+=1");
                sb.AppendLine("  if %CTRY% LSS 6 (");
                sb.AppendLine("    timeout /t 1 /nobreak >NUL");
                sb.AppendLine("    goto copyloop");
                sb.AppendLine("  )");
                sb.AppendLine(")");
                sb.AppendLine(string.Format("if exist \"{0}\\Win11-Share\" xcopy /E /I /Y \"{0}\\Win11-Share\" \"{1}\\Win11-Share\" >NUL 2>&1", extractDir, currentDir));
                sb.AppendLine(string.Format("rmdir /S /Q \"{0}\" >NUL 2>&1", extractDir));
                sb.AppendLine("timeout /t 1 /nobreak >NUL");
                sb.AppendLine(string.Format("start \"\" \"{0}\" {1}", currentExe, restartArgs));
            }
            else
            {
                sb.AppendLine("set /a CTRY=0");
                sb.AppendLine(":copyloop");
                sb.AppendLine(string.Format("copy /Y \"{0}\" \"{1}\" >NUL 2>&1", downloadedFile, currentExe));
                sb.AppendLine("if errorlevel 1 (");
                sb.AppendLine("  set /a CTRY+=1");
                sb.AppendLine("  if %CTRY% LSS 6 (");
                sb.AppendLine("    timeout /t 1 /nobreak >NUL");
                sb.AppendLine("    goto copyloop");
                sb.AppendLine("  )");
                sb.AppendLine(")");
                sb.AppendLine("timeout /t 1 /nobreak >NUL");
                sb.AppendLine(string.Format("start \"\" \"{0}\" {1}", currentExe, restartArgs));
            }

            sb.AppendLine("del /f /q \"%~f0\" >NUL 2>&1");
            File.WriteAllText(cmdPath, sb.ToString(), Encoding.Default);

            // UseShellExecute = true launches via ShellExecuteEx so ZERO socket/pipe handles are inherited!
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + cmdPath + "\"");
            psi.UseShellExecute = true;
            if (updateMode == "Msi") psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }

        private static void DispatchToUi(Action act)
        {
            if (Program.UiHost != null && !Program.UiHost.IsDisposed && Program.UiHost.IsHandleCreated)
            {
                try { Program.UiHost.BeginInvoke((MethodInvoker)delegate { act(); }); }
                catch { }
            }
        }
    }

    internal static class ThemeColors
    {
        public static readonly Color WindowBg = Color.FromArgb(10, 14, 23);
        public static readonly Color SidebarBg = Color.FromArgb(13, 18, 30);
        public static readonly Color HeaderBg = Color.FromArgb(11, 16, 26);
        public static readonly Color CardBg = Color.FromArgb(18, 25, 40);
        public static readonly Color CardBgAlt = Color.FromArgb(22, 31, 49);
        public static readonly Color CardBgHover = Color.FromArgb(26, 37, 58);
        public static readonly Color InputBg = Color.FromArgb(11, 16, 27);
        public static readonly Color Border = Color.FromArgb(31, 45, 69);
        public static readonly Color BorderLight = Color.FromArgb(46, 65, 98);
        public static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
        public static readonly Color TextSecondary = Color.FromArgb(148, 163, 184);
        public static readonly Color TextMuted = Color.FromArgb(100, 116, 139);
        public static readonly Color Blue = Color.FromArgb(59, 130, 246);
        public static readonly Color BlueHover = Color.FromArgb(37, 99, 235);
        public static readonly Color Cyan = Color.FromArgb(34, 211, 238);
        public static readonly Color Emerald = Color.FromArgb(16, 185, 129);
        public static readonly Color EmeraldHover = Color.FromArgb(5, 150, 105);
        public static readonly Color Violet = Color.FromArgb(139, 92, 246);
        public static readonly Color VioletHover = Color.FromArgb(124, 58, 237);
        public static readonly Color Amber = Color.FromArgb(245, 158, 11);
        public static readonly Color Red = Color.FromArgb(244, 63, 94);
        public static readonly Color RedHover = Color.FromArgb(225, 29, 72);
        public static readonly Color SurfaceButton = Color.FromArgb(25, 36, 56);
        public static readonly Color SurfaceButtonHover = Color.FromArgb(35, 50, 77);
        public static readonly Color DndBg = Color.FromArgb(30, 22, 54);
        public static readonly Color DndBorder = Color.FromArgb(109, 74, 204);
    }

    internal static class NativeUi
    {
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string pszSubIdList);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static void ApplyDarkScrollbars(Control ctrl)
        {
            if (ctrl == null || ctrl.IsDisposed) return;
            try
            {
                if (ctrl.IsHandleCreated) SetWindowTheme(ctrl.Handle, "DarkMode_Explorer", null);
                else ctrl.HandleCreated += delegate { try { SetWindowTheme(ctrl.Handle, "DarkMode_Explorer", null); } catch { } };
            }
            catch { }
        }

        public static int ToColorRef(Color c)
        {
            return c.R | (c.G << 8) | (c.B << 16);
        }

        public static void ApplyDarkWindowChrome(IntPtr hwnd)
        {
            try
            {
                int dark = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
                }
            }
            catch { }
            try
            {
                int caption = ToColorRef(ThemeColors.HeaderBg);
                DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
                int border = ToColorRef(ThemeColors.Border);
                DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
                int text = ToColorRef(ThemeColors.TextPrimary);
                DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
            }
            catch { }
        }
    }

    internal enum IconKind
    {
        None,
        Grid,
        Phone,
        Transfers,
        Terminal,
        Settings,
        Moon,
        Bell,
        Copy,
        Shield,
        Upload,
        Folder,
        Refresh,
        Sparkle,
        Download,
        Share,
        Trash,
        EyeOff,
        Link,
        Volume,
        VolumeMuted,
        Image
    }

    internal static class VectorIcons
    {
        public static void DrawLogoMark(Graphics g, Rectangle r)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath bg = GdiHelpers.CreateRoundedRect(r, Math.Max(4, r.Width / 4)))
            using (LinearGradientBrush br = new LinearGradientBrush(r, ThemeColors.Blue, ThemeColors.Cyan, 135f))
            {
                g.FillPath(br, bg);
            }
            int m = Math.Max(4, r.Width / 4);
            float lw = Math.Max(1.6f, r.Width / 18f);
            using (Pen p = new Pen(Color.White, lw))
            {
                p.LineJoin = LineJoin.Round;
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                // Monitor silhouette
                Rectangle mon = new Rectangle(r.X + m, r.Y + m + 1, r.Width - m * 2, r.Height - m * 2 - Math.Max(4, r.Height / 7));
                using (GraphicsPath mp = GdiHelpers.CreateRoundedRect(mon, 2))
                    g.DrawPath(p, mp);
                int cx = r.X + r.Width / 2;
                int baseY = r.Bottom - m;
                g.DrawLine(p, cx - r.Width / 6, baseY, cx + r.Width / 6, baseY);
                g.DrawLine(p, cx, mon.Bottom, cx, baseY);
                // Pulse link dot inside screen
                int dot = Math.Max(3, r.Width / 9);
                using (SolidBrush db = new SolidBrush(Color.White))
                    g.FillEllipse(db, cx - dot / 2, mon.Y + (mon.Height - dot) / 2, dot, dot);
            }
        }

        public static void DrawShield(Graphics g, Rectangle r, Color c)
        {
            Draw(g, IconKind.Shield, r, c);
        }

        public static void Draw(Graphics g, IconKind kind, Rectangle r, Color c)
        {
            if (kind == IconKind.None) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Math.Min(r.Width, r.Height) / 16.0f;
            float x = r.X + (r.Width - 16f * s) / 2f;
            float y = r.Y + (r.Height - 16f * s) / 2f;
            float lw = Math.Max(1.35f, 1.5f * s);

            using (Pen p = new Pen(c, lw))
            using (SolidBrush b = new SolidBrush(c))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;

                switch (kind)
                {
                    case IconKind.Grid:
                        DrawRoundBox(g, p, x + 2 * s, y + 2 * s, 4.8f * s, 4.8f * s, 1.2f * s);
                        DrawRoundBox(g, p, x + 9.2f * s, y + 2 * s, 4.8f * s, 4.8f * s, 1.2f * s);
                        DrawRoundBox(g, p, x + 2 * s, y + 9.2f * s, 4.8f * s, 4.8f * s, 1.2f * s);
                        DrawRoundBox(g, p, x + 9.2f * s, y + 9.2f * s, 4.8f * s, 4.8f * s, 1.2f * s);
                        break;

                    case IconKind.Phone:
                        DrawRoundBox(g, p, x + 4.2f * s, y + 1.5f * s, 7.6f * s, 13 * s, 1.6f * s);
                        g.DrawLine(p, x + 6.8f * s, y + 12.1f * s, x + 9.2f * s, y + 12.1f * s);
                        break;

                    case IconKind.Transfers:
                        g.DrawLine(p, x + 3 * s, y + 5.2f * s, x + 13 * s, y + 5.2f * s);
                        g.DrawLine(p, x + 10.2f * s, y + 2.5f * s, x + 13 * s, y + 5.2f * s);
                        g.DrawLine(p, x + 10.2f * s, y + 7.9f * s, x + 13 * s, y + 5.2f * s);
                        g.DrawLine(p, x + 13 * s, y + 10.8f * s, x + 3 * s, y + 10.8f * s);
                        g.DrawLine(p, x + 5.8f * s, y + 8.1f * s, x + 3 * s, y + 10.8f * s);
                        g.DrawLine(p, x + 5.8f * s, y + 13.5f * s, x + 3 * s, y + 10.8f * s);
                        break;

                    case IconKind.Terminal:
                        DrawRoundBox(g, p, x + 1.8f * s, y + 2.5f * s, 12.4f * s, 11 * s, 1.8f * s);
                        g.DrawLine(p, x + 4.8f * s, y + 6.2f * s, x + 7.1f * s, y + 8 * s);
                        g.DrawLine(p, x + 4.8f * s, y + 9.8f * s, x + 7.1f * s, y + 8 * s);
                        g.DrawLine(p, x + 8.6f * s, y + 9.8f * s, x + 11.4f * s, y + 9.8f * s);
                        break;

                    case IconKind.Settings:
                        g.DrawLine(p, x + 2.5f * s, y + 4 * s, x + 13.5f * s, y + 4 * s);
                        g.DrawLine(p, x + 2.5f * s, y + 8 * s, x + 13.5f * s, y + 8 * s);
                        g.DrawLine(p, x + 2.5f * s, y + 12 * s, x + 13.5f * s, y + 12 * s);
                        DrawKnob(g, b, ThemeColors.SidebarBg, x + 6 * s, y + 4 * s, 2.0f * s, p);
                        DrawKnob(g, b, ThemeColors.SidebarBg, x + 10.5f * s, y + 8 * s, 2.0f * s, p);
                        DrawKnob(g, b, ThemeColors.SidebarBg, x + 5 * s, y + 12 * s, 2.0f * s, p);
                        break;

                    case IconKind.Moon:
                        using (GraphicsPath mp = new GraphicsPath())
                        {
                            mp.AddArc(x + 2.5f * s, y + 2 * s, 11.5f * s, 11.5f * s, 30, 240);
                            mp.AddArc(x + 6.0f * s, y + 1.5f * s, 8.8f * s, 8.8f * s, 260, -210);
                            mp.CloseFigure();
                            g.DrawPath(p, mp);
                        }
                        break;

                    case IconKind.Bell:
                        g.DrawArc(p, x + 4 * s, y + 2.2f * s, 8 * s, 8 * s, 180, 180);
                        g.DrawLine(p, x + 4 * s, y + 6.2f * s, x + 3 * s, y + 11.2f * s);
                        g.DrawLine(p, x + 12 * s, y + 6.2f * s, x + 13 * s, y + 11.2f * s);
                        g.DrawLine(p, x + 2.2f * s, y + 11.2f * s, x + 13.8f * s, y + 11.2f * s);
                        g.DrawArc(p, x + 6.5f * s, y + 11.6f * s, 3 * s, 2.2f * s, 0, 180);
                        break;

                    case IconKind.Copy:
                        DrawRoundBox(g, p, x + 5.5f * s, y + 5.5f * s, 8 * s, 8 * s, 1.4f * s);
                        g.DrawLine(p, x + 10.5f * s, y + 3.2f * s, x + 3.2f * s, y + 3.2f * s);
                        g.DrawLine(p, x + 3.2f * s, y + 3.2f * s, x + 3.2f * s, y + 10.5f * s);
                        break;

                    case IconKind.Shield:
                        using (GraphicsPath sp = new GraphicsPath())
                        {
                            sp.AddLines(new PointF[] {
                                new PointF(x + 8 * s, y + 1.8f * s),
                                new PointF(x + 13.2f * s, y + 4 * s),
                                new PointF(x + 12.8f * s, y + 8.6f * s),
                                new PointF(x + 8 * s, y + 14.2f * s),
                                new PointF(x + 3.2f * s, y + 8.6f * s),
                                new PointF(x + 2.8f * s, y + 4 * s)
                            });
                            sp.CloseFigure();
                            g.DrawPath(p, sp);
                        }
                        break;

                    case IconKind.Upload:
                        g.DrawLine(p, x + 8 * s, y + 10.2f * s, x + 8 * s, y + 2.8f * s);
                        g.DrawLine(p, x + 4.8f * s, y + 6 * s, x + 8 * s, y + 2.8f * s);
                        g.DrawLine(p, x + 11.2f * s, y + 6 * s, x + 8 * s, y + 2.8f * s);
                        g.DrawLine(p, x + 2.6f * s, y + 10.6f * s, x + 2.6f * s, y + 13 * s);
                        g.DrawLine(p, x + 2.6f * s, y + 13 * s, x + 13.4f * s, y + 13 * s);
                        g.DrawLine(p, x + 13.4f * s, y + 13 * s, x + 13.4f * s, y + 10.6f * s);
                        break;

                    case IconKind.Download:
                        g.DrawLine(p, x + 8 * s, y + 2.5f * s, x + 8 * s, y + 10.2f * s);
                        g.DrawLine(p, x + 4.8f * s, y + 7 * s, x + 8 * s, y + 10.2f * s);
                        g.DrawLine(p, x + 11.2f * s, y + 7 * s, x + 8 * s, y + 10.2f * s);
                        g.DrawLine(p, x + 2.6f * s, y + 10.8f * s, x + 2.6f * s, y + 13.2f * s);
                        g.DrawLine(p, x + 2.6f * s, y + 13.2f * s, x + 13.4f * s, y + 13.2f * s);
                        g.DrawLine(p, x + 13.4f * s, y + 13.2f * s, x + 13.4f * s, y + 10.8f * s);
                        break;

                    case IconKind.Folder:
                        using (GraphicsPath fp = new GraphicsPath())
                        {
                            fp.AddLines(new PointF[] {
                                new PointF(x + 2 * s, y + 4 * s),
                                new PointF(x + 6.2f * s, y + 4 * s),
                                new PointF(x + 7.6f * s, y + 5.6f * s),
                                new PointF(x + 14 * s, y + 5.6f * s),
                                new PointF(x + 14 * s, y + 12.6f * s),
                                new PointF(x + 2 * s, y + 12.6f * s)
                            });
                            fp.CloseFigure();
                            g.DrawPath(p, fp);
                        }
                        break;

                    case IconKind.Refresh:
                        g.DrawArc(p, x + 2.6f * s, y + 2.6f * s, 10.8f * s, 10.8f * s, -45, 290);
                        g.DrawLine(p, x + 11.8f * s, y + 2.5f * s, x + 12.4f * s, y + 6.0f * s);
                        g.DrawLine(p, x + 12.4f * s, y + 6.0f * s, x + 9.0f * s, y + 5.8f * s);
                        break;

                    case IconKind.Sparkle:
                        using (GraphicsPath sk = new GraphicsPath())
                        {
                            sk.AddLines(new PointF[] {
                                new PointF(x + 8 * s, y + 1.8f * s),
                                new PointF(x + 9.7f * s, y + 6.3f * s),
                                new PointF(x + 14.2f * s, y + 8 * s),
                                new PointF(x + 9.7f * s, y + 9.7f * s),
                                new PointF(x + 8 * s, y + 14.2f * s),
                                new PointF(x + 6.3f * s, y + 9.7f * s),
                                new PointF(x + 1.8f * s, y + 8 * s),
                                new PointF(x + 6.3f * s, y + 6.3f * s)
                            });
                            sk.CloseFigure();
                            g.DrawPath(p, sk);
                        }
                        break;

                    case IconKind.Share:
                        g.DrawEllipse(p, x + 10.5f * s, y + 2 * s, 3 * s, 3 * s);
                        g.DrawEllipse(p, x + 2.5f * s, y + 6.5f * s, 3 * s, 3 * s);
                        g.DrawEllipse(p, x + 10.5f * s, y + 11 * s, 3 * s, 3 * s);
                        g.DrawLine(p, x + 5.2f * s, y + 7.2f * s, x + 10.6f * s, y + 4.3f * s);
                        g.DrawLine(p, x + 5.2f * s, y + 8.8f * s, x + 10.6f * s, y + 11.7f * s);
                        break;

                    case IconKind.Trash:
                        g.DrawLine(p, x + 2.8f * s, y + 4.5f * s, x + 13.2f * s, y + 4.5f * s);
                        g.DrawLine(p, x + 6 * s, y + 2.5f * s, x + 10 * s, y + 2.5f * s);
                        DrawRoundBox(g, p, x + 4.2f * s, y + 4.5f * s, 7.6f * s, 9 * s, 1.2f * s);
                        g.DrawLine(p, x + 6.8f * s, y + 7.2f * s, x + 6.8f * s, y + 11.2f * s);
                        g.DrawLine(p, x + 9.2f * s, y + 7.2f * s, x + 9.2f * s, y + 11.2f * s);
                        break;

                    case IconKind.EyeOff:
                        g.DrawArc(p, x + 2 * s, y + 3.8f * s, 12 * s, 8.4f * s, 0, 180);
                        g.DrawLine(p, x + 2.8f * s, y + 12.8f * s, x + 13.2f * s, y + 2.8f * s);
                        break;

                    case IconKind.Link:
                        g.DrawArc(p, x + 2 * s, y + 4.8f * s, 6.4f * s, 6.4f * s, 90, 180);
                        g.DrawArc(p, x + 7.6f * s, y + 4.8f * s, 6.4f * s, 6.4f * s, -90, 180);
                        g.DrawLine(p, x + 5.6f * s, y + 8 * s, x + 10.4f * s, y + 8 * s);
                        break;

                    case IconKind.Volume:
                        using (GraphicsPath vp = new GraphicsPath())
                        {
                            vp.AddLines(new PointF[] {
                                new PointF(x + 2.6f * s, y + 6 * s),
                                new PointF(x + 5.4f * s, y + 6 * s),
                                new PointF(x + 8.6f * s, y + 3.2f * s),
                                new PointF(x + 8.6f * s, y + 12.8f * s),
                                new PointF(x + 5.4f * s, y + 10 * s),
                                new PointF(x + 2.6f * s, y + 10 * s)
                            });
                            vp.CloseFigure();
                            g.DrawPath(p, vp);
                        }
                        g.DrawArc(p, x + 8.6f * s, y + 5.5f * s, 3.6f * s, 5 * s, -65, 130);
                        g.DrawArc(p, x + 9.2f * s, y + 3.6f * s, 5.2f * s, 8.8f * s, -60, 120);
                        break;

                    case IconKind.VolumeMuted:
                        using (GraphicsPath vmp = new GraphicsPath())
                        {
                            vmp.AddLines(new PointF[] {
                                new PointF(x + 2.6f * s, y + 6 * s),
                                new PointF(x + 5.4f * s, y + 6 * s),
                                new PointF(x + 8.6f * s, y + 3.2f * s),
                                new PointF(x + 8.6f * s, y + 12.8f * s),
                                new PointF(x + 5.4f * s, y + 10 * s),
                                new PointF(x + 2.6f * s, y + 10 * s)
                            });
                            vmp.CloseFigure();
                            g.DrawPath(p, vmp);
                        }
                        g.DrawLine(p, x + 10.6f * s, y + 6 * s, x + 14.0f * s, y + 10 * s);
                        g.DrawLine(p, x + 14.0f * s, y + 6 * s, x + 10.6f * s, y + 10 * s);
                        break;

                    case IconKind.Image:
                        DrawRoundBox(g, p, x + 1.8f * s, y + 2.6f * s, 12.4f * s, 10.8f * s, 1.8f * s);
                        g.FillEllipse(b, x + 4.4f * s, y + 5.0f * s, 2.2f * s, 2.2f * s);
                        g.DrawLine(p, x + 2.8f * s, y + 11.8f * s, x + 6.4f * s, y + 8.4f * s);
                        g.DrawLine(p, x + 6.4f * s, y + 8.4f * s, x + 9.2f * s, y + 10.6f * s);
                        g.DrawLine(p, x + 9.2f * s, y + 10.6f * s, x + 11.2f * s, y + 8.8f * s);
                        g.DrawLine(p, x + 11.2f * s, y + 8.8f * s, x + 13.4f * s, y + 11.4f * s);
                        break;
                }
            }
        }

        private static void DrawRoundBox(Graphics g, Pen p, float x, float y, float w, float h, float r)
        {
            using (GraphicsPath gp = GdiHelpers.CreateRoundedRectF(new RectangleF(x, y, w, h), r))
                g.DrawPath(p, gp);
        }

        private static void DrawKnob(Graphics g, Brush fill, Color hole, float cx, float cy, float rad, Pen p)
        {
            using (SolidBrush hb = new SolidBrush(hole))
                g.FillEllipse(hb, cx - rad, cy - rad, rad * 2, rad * 2);
            g.DrawEllipse(p, cx - rad, cy - rad, rad * 2, rad * 2);
        }
    }

    internal static class GdiHelpers
    {
        public static GraphicsPath CreateRoundedRect(Rectangle rect, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int r = Math.Max(1, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
            int d = r * 2;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static GraphicsPath CreateRoundedRectF(RectangleF rect, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float r = Math.Max(0.5f, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f));
            float d = r * 2f;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class ObsidianCard : Panel
    {
        public Color CardFill { get; set; }
        public Color BorderColor { get; set; }
        public int CornerRadius { get; set; }
        public bool TopHighlight { get; set; }

        public ObsidianCard()
        {
            this.DoubleBuffered = true;
            this.ResizeRedraw = true;
            this.BackColor = ThemeColors.CardBg;
            this.CardFill = ThemeColors.CardBg;
            this.BorderColor = ThemeColors.Border;
            this.CornerRadius = (int)Math.Round(12 * ToastManager.GetDpiScale());
            this.TopHighlight = false;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color parentBg = this.Parent != null ? this.Parent.BackColor : ThemeColors.WindowBg;
            using (SolidBrush br = new SolidBrush(parentBg))
            {
                e.Graphics.FillRectangle(br, this.ClientRectangle);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = new Rectangle(0, 0, Math.Max(1, this.Width - 1), Math.Max(1, this.Height - 1));
            using (GraphicsPath path = GdiHelpers.CreateRoundedRect(rect, this.CornerRadius))
            using (SolidBrush fill = new SolidBrush(this.CardFill))
            using (Pen pen = new Pen(this.BorderColor, 1f))
            {
                e.Graphics.FillPath(fill, path);
                if (this.TopHighlight)
                {
                    e.Graphics.SetClip(path);
                    Rectangle hl = new Rectangle(0, 0, this.Width, Math.Max(2, (int)(2 * ToastManager.GetDpiScale())));
                    using (LinearGradientBrush hb = new LinearGradientBrush(hl, ThemeColors.Blue, ThemeColors.Cyan, 0f))
                        e.Graphics.FillRectangle(hb, hl);
                    e.Graphics.ResetClip();
                }
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    internal sealed class StatusBadge : Control
    {
        public Color TintColor { get; set; }
        public Color TextColor { get; set; }

        public StatusBadge()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            this.TintColor = ThemeColors.Emerald;
            this.TextColor = ThemeColors.Emerald;
            this.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            this.BackColor = Color.Transparent;
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
            using (GraphicsPath p = GdiHelpers.CreateRoundedRect(r, r.Height / 2))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(34, TintColor.R, TintColor.G, TintColor.B)))
            using (Pen border = new Pen(Color.FromArgb(95, TintColor.R, TintColor.G, TintColor.B), 1f))
            {
                e.Graphics.FillPath(bg, p);
                e.Graphics.DrawPath(border, p);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, TextColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }

    internal sealed class AccentButton : Control
    {
        private bool _hover = false;
        private bool _pressed = false;
        public Color NormalColor { get; set; }
        public Color HoverColor { get; set; }
        public Color BorderColor { get; set; }
        public Color TextColor { get; set; }
        public int CornerRadius { get; set; }
        public IconKind Icon { get; set; }
        public Color IconColor { get; set; }
        public ContentAlignment TextAlign { get; set; }

        public AccentButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            this.NormalColor = ThemeColors.Blue;
            this.HoverColor = ThemeColors.BlueHover;
            this.BorderColor = Color.Transparent;
            this.TextColor = Color.White;
            this.CornerRadius = (int)Math.Round(8 * ToastManager.GetDpiScale());
            this.Icon = IconKind.None;
            this.IconColor = Color.Empty;
            this.TextAlign = ContentAlignment.MiddleCenter;
            this.Cursor = Cursors.Hand;
            this.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float s = ToastManager.GetDpiScale();
            Rectangle rect = new Rectangle(0, 0, Math.Max(1, this.Width - 1), Math.Max(1, this.Height - 1));
            Color bg = !this.Enabled
                ? Color.FromArgb(20, 29, 45)
                : (_pressed ? ControlPaint.Dark(this.HoverColor, 0.1f) : (_hover ? this.HoverColor : this.NormalColor));
            Color fg = this.Enabled ? this.TextColor : ThemeColors.TextMuted;
            Color ic = !this.Enabled ? ThemeColors.TextMuted : (this.IconColor.IsEmpty ? fg : this.IconColor);

            using (GraphicsPath path = GdiHelpers.CreateRoundedRect(rect, this.CornerRadius))
            using (SolidBrush br = new SolidBrush(bg))
            {
                e.Graphics.FillPath(br, path);
                if (this.BorderColor != Color.Transparent)
                {
                    using (Pen pen = new Pen(this.BorderColor, 1f))
                        e.Graphics.DrawPath(pen, path);
                }
            }

            if (this.Icon != IconKind.None)
            {
                int icoSz = (int)Math.Round(15 * s);
                int gap = (int)Math.Round(7 * s);
                Size txtSz = TextRenderer.MeasureText(e.Graphics, this.Text, this.Font, new Size(Width, Height), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                int totalW = string.IsNullOrEmpty(this.Text) ? icoSz : (icoSz + gap + txtSz.Width);
                int startX = this.TextAlign == ContentAlignment.MiddleLeft
                    ? (int)Math.Round(14 * s)
                    : Math.Max((int)Math.Round(8 * s), (this.Width - totalW) / 2);

                Rectangle icoRect = new Rectangle(startX, (this.Height - icoSz) / 2, icoSz, icoSz);
                VectorIcons.Draw(e.Graphics, this.Icon, icoRect, ic);

                if (!string.IsNullOrEmpty(this.Text))
                {
                    Rectangle txtRect = new Rectangle(icoRect.Right + gap, 0, Math.Max(10, this.Width - icoRect.Right - gap - (int)Math.Round(8 * s)), this.Height);
                    TextRenderer.DrawText(e.Graphics, this.Text, this.Font, txtRect, fg,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                }
            }
            else
            {
                TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
                flags |= (this.TextAlign == ContentAlignment.MiddleLeft) ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter;
                Rectangle tr = this.TextAlign == ContentAlignment.MiddleLeft
                    ? new Rectangle((int)Math.Round(14 * s), 0, Math.Max(10, this.Width - (int)Math.Round(20 * s)), this.Height)
                    : this.ClientRectangle;
                TextRenderer.DrawText(e.Graphics, this.Text, this.Font, tr, fg, flags);
            }
        }
    }

    internal sealed class SidebarNavButton : Control
    {
        private bool _hover = false;
        public bool IsActive { get; set; }
        public IconKind Icon { get; set; }
        public string BadgeText { get; set; }
        public Color BadgeColor { get; set; }

        public SidebarNavButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
            this.Cursor = Cursors.Hand;
            this.BadgeColor = ThemeColors.Blue;
            this.BadgeText = "";
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float s = ToastManager.GetDpiScale();
            using (SolidBrush pbg = new SolidBrush(ThemeColors.SidebarBg))
                e.Graphics.FillRectangle(pbg, ClientRectangle);

            Rectangle rect = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
            if (IsActive || _hover)
            {
                Color bg = IsActive ? Color.FromArgb(26, 40, 68) : Color.FromArgb(20, 29, 46);
                using (GraphicsPath p = GdiHelpers.CreateRoundedRect(rect, (int)Math.Round(9 * s)))
                using (SolidBrush br = new SolidBrush(bg))
                {
                    e.Graphics.FillPath(br, p);
                    if (IsActive)
                    {
                        using (Pen bp = new Pen(Color.FromArgb(70, 59, 130, 246), 1f))
                            e.Graphics.DrawPath(bp, p);
                    }
                }
            }

            if (IsActive)
            {
                int barW = Math.Max(3, (int)Math.Round(3.5f * s));
                int barPad = (int)Math.Round(9 * s);
                Rectangle ind = new Rectangle(0, barPad, barW, Math.Max(8, Height - barPad * 2));
                using (GraphicsPath ip = GdiHelpers.CreateRoundedRect(ind, barW / 2))
                using (SolidBrush ib = new SolidBrush(ThemeColors.Cyan))
                    e.Graphics.FillPath(ib, ip);
            }

            Color fg = IsActive ? ThemeColors.TextPrimary : (_hover ? Color.FromArgb(220, 228, 240) : ThemeColors.TextSecondary);
            Color ic = IsActive ? ThemeColors.Cyan : fg;

            int icoSz = (int)Math.Round(16 * s);
            int padL = (int)Math.Round(14 * s);
            Rectangle icoR = new Rectangle(padL, (Height - icoSz) / 2, icoSz, icoSz);
            VectorIcons.Draw(e.Graphics, Icon, icoR, ic);

            int rightReserve = (int)Math.Round(10 * s);
            if (!string.IsNullOrEmpty(BadgeText))
            {
                using (Font bf = new Font("Segoe UI", 7.6f, FontStyle.Bold))
                {
                    Size bsz = TextRenderer.MeasureText(e.Graphics, BadgeText, bf, new Size(60, 24), TextFormatFlags.SingleLine);
                    int bw = Math.Max((int)Math.Round(20 * s), bsz.Width + (int)Math.Round(8 * s));
                    int bh = (int)Math.Round(18 * s);
                    Rectangle br = new Rectangle(Width - bw - (int)Math.Round(10 * s), (Height - bh) / 2, bw, bh);
                    using (GraphicsPath bp = GdiHelpers.CreateRoundedRect(br, bh / 2))
                    using (SolidBrush bfill = new SolidBrush(Color.FromArgb(40, BadgeColor.R, BadgeColor.G, BadgeColor.B)))
                    using (Pen bpen = new Pen(Color.FromArgb(100, BadgeColor.R, BadgeColor.G, BadgeColor.B), 1f))
                    {
                        e.Graphics.FillPath(bfill, bp);
                        e.Graphics.DrawPath(bpen, bp);
                    }
                    TextRenderer.DrawText(e.Graphics, BadgeText, bf, br, BadgeColor,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    rightReserve = bw + (int)Math.Round(16 * s);
                }
            }

            Rectangle txtR = new Rectangle(icoR.Right + (int)Math.Round(11 * s), 0, Math.Max(20, Width - icoR.Right - (int)Math.Round(11 * s) - rightReserve), Height);
            TextRenderer.DrawText(e.Graphics, Text, Font, txtR, fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
    }

    internal sealed class ToggleSwitch : Control
    {
        private bool _checked = false;
        private bool _hover = false;

        public Color OnColor { get; set; }
        public Color OnHoverColor { get; set; }
        public event EventHandler CheckedChanged;

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked != value)
                {
                    _checked = value;
                    Invalidate();
                    if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
                }
            }
        }

        public void SetCheckedSilent(bool value)
        {
            _checked = value;
            Invalidate();
        }

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            float s = ToastManager.GetDpiScale();
            this.Size = new Size((int)Math.Round(46 * s), (int)Math.Round(24 * s));
            this.Cursor = Cursors.Hand;
            this.OnColor = ThemeColors.Emerald;
            this.OnHoverColor = ThemeColors.EmeraldHover;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnClick(EventArgs e)
        {
            this.Checked = !this.Checked;
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle track = new Rectangle(1, 1, Math.Max(4, this.Width - 3), Math.Max(4, this.Height - 3));
            Color trackColor = _checked
                ? (_hover ? this.OnHoverColor : this.OnColor)
                : (_hover ? Color.FromArgb(46, 63, 92) : Color.FromArgb(30, 41, 59));
            Color borderColor = _checked
                ? Color.FromArgb(120, this.OnColor.R, this.OnColor.G, this.OnColor.B)
                : ThemeColors.BorderLight;

            using (GraphicsPath path = GdiHelpers.CreateRoundedRect(track, track.Height / 2))
            using (SolidBrush br = new SolidBrush(trackColor))
            using (Pen pen = new Pen(borderColor, 1f))
            {
                e.Graphics.FillPath(br, path);
                e.Graphics.DrawPath(pen, path);
            }

            int pad = Math.Max(3, track.Height / 7);
            int knobSize = Math.Max(8, track.Height - pad * 2);
            int knobX = _checked ? (track.Right - knobSize - pad) : (track.Left + pad);
            int knobY = track.Top + pad;
            using (SolidBrush knob = new SolidBrush(Color.White))
            {
                e.Graphics.FillEllipse(knob, knobX, knobY, knobSize, knobSize);
            }
        }
    }

    internal sealed class ProgressStrip : Control
    {
        private int _value = 0;
        public Color FillColor { get; set; }
        public Color TrackColor { get; set; }

        public int Value
        {
            get { return _value; }
            set
            {
                int clamped = Math.Max(0, Math.Min(100, value));
                if (_value != clamped)
                {
                    _value = clamped;
                    Invalidate();
                }
            }
        }

        public ProgressStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.FillColor = ThemeColors.Blue;
            this.TrackColor = Color.FromArgb(26, 37, 58);
            this.Height = (int)Math.Round(7 * ToastManager.GetDpiScale());
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle bg = new Rectangle(0, 0, Math.Max(2, this.Width - 1), Math.Max(2, this.Height - 1));
            using (GraphicsPath bgPath = GdiHelpers.CreateRoundedRect(bg, bg.Height / 2))
            using (SolidBrush bgBrush = new SolidBrush(this.TrackColor))
            {
                e.Graphics.FillPath(bgBrush, bgPath);
            }

            if (_value > 0)
            {
                int fillW = Math.Max(bg.Height, (bg.Width * _value) / 100);
                Rectangle fg = new Rectangle(0, 0, Math.Min(bg.Width, fillW), bg.Height);
                using (GraphicsPath fgPath = GdiHelpers.CreateRoundedRect(fg, fg.Height / 2))
                using (SolidBrush fgBrush = new SolidBrush(this.FillColor))
                {
                    e.Graphics.FillPath(fgBrush, fgPath);
                }
            }
        }
    }

    internal sealed class VolumeSlider : Control
    {
        private int _value = 50;
        private bool _dragging = false;

        public event EventHandler ValuePreview;
        public event EventHandler ValueCommitted;

        public bool IsDragging { get { return _dragging; } }

        public int Value
        {
            get { return _value; }
            set
            {
                int clamped = Math.Max(0, Math.Min(100, value));
                if (_value != clamped)
                {
                    _value = clamped;
                    Invalidate();
                }
            }
        }

        public VolumeSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.Height = (int)Math.Round(26 * ToastManager.GetDpiScale());
            this.Cursor = Cursors.Hand;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Focus();
                _dragging = true;
                UpdateFromX(e.X, true);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging) UpdateFromX(e.X, true);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_dragging)
            {
                _dragging = false;
                UpdateFromX(e.X, true);
                if (ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int delta = e.Delta > 0 ? 4 : -4;
            int nv = Math.Max(0, Math.Min(100, _value + delta));
            if (nv != _value)
            {
                _value = nv;
                Invalidate();
                if (ValuePreview != null) ValuePreview(this, EventArgs.Empty);
                if (ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
            }
            base.OnMouseWheel(e);
        }

        private void UpdateFromX(int x, bool firePreview)
        {
            float s = ToastManager.GetDpiScale();
            int pad = (int)Math.Round(9 * s);
            int span = Math.Max(1, this.Width - pad * 2);
            double ratio = Math.Max(0.0, Math.Min(1.0, (x - pad) / (double)span));
            int val = (int)Math.Round(ratio * 100.0);
            if (val != _value)
            {
                _value = val;
                Invalidate();
                if (firePreview && ValuePreview != null) ValuePreview(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float s = ToastManager.GetDpiScale();
            int pad = (int)Math.Round(9 * s);
            int trackH = Math.Max(5, (int)Math.Round(6 * s));
            int trackY = (this.Height - trackH) / 2;
            int trackW = Math.Max(10, this.Width - pad * 2);
            Rectangle trackRect = new Rectangle(pad, trackY, trackW, trackH);

            using (GraphicsPath bg = GdiHelpers.CreateRoundedRect(trackRect, trackH / 2))
            using (SolidBrush br = new SolidBrush(Color.FromArgb(28, 40, 62)))
            {
                e.Graphics.FillPath(br, bg);
            }

            int fillW = (trackW * _value) / 100;
            if (fillW > 2)
            {
                Rectangle fillRect = new Rectangle(pad, trackY, fillW, trackH);
                using (GraphicsPath fg = GdiHelpers.CreateRoundedRect(fillRect, trackH / 2))
                using (LinearGradientBrush br = new LinearGradientBrush(fillRect, ThemeColors.Blue, ThemeColors.Cyan, 0f))
                {
                    e.Graphics.FillPath(br, fg);
                }
            }

            int thumbSz = (int)Math.Round(14 * s);
            int thumbX = pad + fillW - thumbSz / 2;
            int thumbY = (this.Height - thumbSz) / 2;
            using (SolidBrush outer = new SolidBrush(Color.White))
            using (Pen border = new Pen(ThemeColors.Cyan, Math.Max(2f, 2f * s)))
            {
                e.Graphics.FillEllipse(outer, thumbX, thumbY, thumbSz, thumbSz);
                e.Graphics.DrawEllipse(border, thumbX, thumbY, thumbSz, thumbSz);
            }
        }
    }

    internal sealed class SparklineChart : Control
    {
        private float[] _cpu = new float[0];
        private float[] _ram = new float[0];

        public SparklineChart()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            this.BackColor = ThemeColors.InputBg;
        }

        public void SetData(float[] cpu, float[] ram)
        {
            _cpu = cpu ?? new float[0];
            _ram = ram ?? new float[0];
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = ToastManager.GetDpiScale();
            int r = (int)Math.Round(8 * s);
            Rectangle box = new Rectangle(0, 0, Math.Max(4, Width - 1), Math.Max(4, Height - 1));

            using (GraphicsPath bp = GdiHelpers.CreateRoundedRect(box, r))
            using (SolidBrush bg = new SolidBrush(ThemeColors.InputBg))
            using (Pen border = new Pen(ThemeColors.Border, 1f))
            {
                g.FillPath(bg, bp);
                g.SetClip(bp);

                // Subtle horizontal guide lines (25%, 50%, 75%)
                using (Pen grid = new Pen(Color.FromArgb(40, 100, 116, 139), 1f))
                {
                    grid.DashStyle = DashStyle.Dot;
                    for (int i = 1; i <= 3; i++)
                    {
                        float gy = box.Y + (box.Height * i) / 4f;
                        g.DrawLine(grid, box.X + 4, gy, box.Right - 4, gy);
                    }
                }

                DrawSeries(g, box, _ram, ThemeColors.Cyan, 24);
                DrawSeries(g, box, _cpu, ThemeColors.Blue, 46);

                g.ResetClip();
                g.DrawPath(border, bp);
            }

            // Tiny legend inside top-left
            using (Font lf = new Font("Segoe UI", 7.3f, FontStyle.Bold))
            {
                int lx = (int)Math.Round(10 * s);
                int ly = (int)Math.Round(5 * s);
                using (SolidBrush cb = new SolidBrush(ThemeColors.Blue))
                using (SolidBrush rb = new SolidBrush(ThemeColors.Cyan))
                {
                    int dot = (int)Math.Round(6 * s);
                    g.FillEllipse(cb, lx, ly + (int)Math.Round(3 * s), dot, dot);
                    TextRenderer.DrawText(g, "CPU", lf, new Point(lx + dot + 3, ly), ThemeColors.TextSecondary);
                    int rx = lx + (int)Math.Round(40 * s);
                    g.FillEllipse(rb, rx, ly + (int)Math.Round(3 * s), dot, dot);
                    TextRenderer.DrawText(g, "RAM", lf, new Point(rx + dot + 3, ly), ThemeColors.TextSecondary);
                }
            }
        }

        private void DrawSeries(Graphics g, Rectangle box, float[] data, Color color, int fillAlpha)
        {
            if (data == null || data.Length < 2) return;
            float padTop = 10f;
            float padBot = 4f;
            float usableH = Math.Max(4f, box.Height - padTop - padBot);
            PointF[] pts = new PointF[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                float x = box.X + (box.Width * i) / (float)(data.Length - 1);
                float v = Math.Max(0f, Math.Min(100f, data[i]));
                float y = box.Y + padTop + usableH * (1f - v / 100f);
                pts[i] = new PointF(x, y);
            }

            using (GraphicsPath area = new GraphicsPath())
            {
                area.AddLines(pts);
                area.AddLine(pts[pts.Length - 1].X, box.Bottom, pts[0].X, box.Bottom);
                area.CloseFigure();
                using (LinearGradientBrush fill = new LinearGradientBrush(
                    new RectangleF(box.X, box.Y, box.Width, box.Height),
                    Color.FromArgb(fillAlpha, color.R, color.G, color.B),
                    Color.FromArgb(2, color.R, color.G, color.B),
                    90f))
                {
                    g.FillPath(fill, area);
                }
            }

            using (Pen line = new Pen(color, Math.Max(1.5f, 1.6f * ToastManager.GetDpiScale())))
            {
                line.LineJoin = LineJoin.Round;
                g.DrawLines(line, pts);
            }
        }
    }

    internal sealed class DropZoneCard : Panel
    {
        public bool IsDragHot { get; set; }

        public DropZoneCard()
        {
            this.DoubleBuffered = true;
            this.ResizeRedraw = true;
            this.BackColor = ThemeColors.CardBg;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Color parentBg = this.Parent != null ? this.Parent.BackColor : ThemeColors.WindowBg;
            using (SolidBrush br = new SolidBrush(parentBg))
                e.Graphics.FillRectangle(br, this.ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float s = ToastManager.GetDpiScale();
            Rectangle r = new Rectangle(1, 1, Math.Max(4, Width - 3), Math.Max(4, Height - 3));
            Color bg = IsDragHot ? Color.FromArgb(18, 42, 68) : Color.FromArgb(15, 22, 36);
            Color stroke = IsDragHot ? ThemeColors.Cyan : ThemeColors.BorderLight;

            using (GraphicsPath p = GdiHelpers.CreateRoundedRect(r, (int)Math.Round(12 * s)))
            using (SolidBrush br = new SolidBrush(bg))
            using (Pen pen = new Pen(stroke, IsDragHot ? 2f : 1.3f))
            {
                pen.DashStyle = DashStyle.Dash;
                e.Graphics.FillPath(br, p);
                e.Graphics.DrawPath(pen, p);
            }

            int icoSz = (int)Math.Round(24 * s);
            int ix = (int)Math.Round(22 * s);
            int iy = (Height - icoSz) / 2;
            Rectangle box = new Rectangle(ix, iy, (int)Math.Round(46 * s), (int)Math.Round(46 * s));
            box.Y = (Height - box.Height) / 2;
            using (GraphicsPath ip = GdiHelpers.CreateRoundedRect(box, (int)Math.Round(12 * s)))
            using (SolidBrush ib = new SolidBrush(Color.FromArgb(30, ThemeColors.Cyan.R, ThemeColors.Cyan.G, ThemeColors.Cyan.B)))
                e.Graphics.FillPath(ib, ip);
            VectorIcons.Draw(e.Graphics, IconKind.Upload,
                new Rectangle(box.X + (box.Width - icoSz) / 2, box.Y + (box.Height - icoSz) / 2, icoSz, icoSz),
                IsDragHot ? ThemeColors.Cyan : ThemeColors.Blue);
        }
    }

    internal sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color MenuStripGradientBegin { get { return ThemeColors.SidebarBg; } }
        public override Color MenuStripGradientEnd { get { return ThemeColors.SidebarBg; } }
        public override Color ToolStripDropDownBackground { get { return ThemeColors.CardBg; } }
        public override Color MenuBorder { get { return ThemeColors.BorderLight; } }
        public override Color MenuItemBorder { get { return Color.FromArgb(52, 74, 110); } }
        public override Color MenuItemSelected { get { return Color.FromArgb(30, 45, 72); } }
        public override Color MenuItemSelectedGradientBegin { get { return Color.FromArgb(30, 45, 72); } }
        public override Color MenuItemSelectedGradientEnd { get { return Color.FromArgb(30, 45, 72); } }
        public override Color SeparatorDark { get { return ThemeColors.Border; } }
        public override Color SeparatorLight { get { return ThemeColors.Border; } }
        public override Color ImageMarginGradientBegin { get { return ThemeColors.CardBg; } }
        public override Color ImageMarginGradientMiddle { get { return ThemeColors.CardBg; } }
        public override Color ImageMarginGradientEnd { get { return ThemeColors.CardBg; } }
        public override Color CheckBackground { get { return Color.FromArgb(30, 58, 96); } }
        public override Color CheckSelectedBackground { get { return ThemeColors.Blue; } }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = ThemeColors.TextPrimary;
            base.OnRenderItemText(e);
        }
    }

    internal sealed class TrayHub : IDisposable
    {
        private NotifyIcon _tray;
        private ContextMenuStrip _menu;
        private ToolStripMenuItem _miSounds;
        private ToolStripMenuItem _miDnd;
        private ToolStripMenuItem _miAutoUpdate;
        private ToolStripMenuItem _miBluetooth;
        private ToolStripMenuItem _miBtSpeaker;
        private ToolStripMenuItem _miDismiss;
        private DashboardWindow _dashboard;

        public TrayHub(DashboardWindow dashboard)
        {
            _dashboard = dashboard;
            _menu = new ContextMenuStrip();
            _menu.Renderer = new DarkMenuRenderer();
            _menu.ShowImageMargin = true;
            _menu.ForeColor = ThemeColors.TextPrimary;
            _menu.BackColor = ThemeColors.CardBg;
            _menu.Font = new Font("Segoe UI", 9.2f);

            ToolStripMenuItem miOpen = new ToolStripMenuItem("Open Control Center");
            miOpen.Font = new Font(_menu.Font, FontStyle.Bold);
            miOpen.Click += delegate { _dashboard.ShowAndFocus(); };

            ToolStripMenuItem miSendFiles = new ToolStripMenuItem("Send File(s) to Phone...");
            miSendFiles.Click += delegate { _dashboard.ShowSendFilesPicker(); };

            ToolStripMenuItem miDownloads = new ToolStripMenuItem("Open Downloads Folder");
            miDownloads.Click += delegate
            {
                try { Process.Start("explorer.exe", Program.Settings.GetEffectiveUploadDir()); } catch { }
            };

            ToolStripMenuItem miOpenVault = new ToolStripMenuItem("Open Phone Photos (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)");
            miOpenVault.Click += delegate { PhotoVaultEngine.OpenDriveInExplorer(); };

            ToolStripMenuItem miOpenGallery = new ToolStripMenuItem("Open Live Photo Gallery (2-Way)");
            miOpenGallery.Click += delegate { PhotoVaultEngine.OpenSmartGallery(); };

            _miDnd = new ToolStripMenuItem("Focus Mode / DND (Zero Popups)");
            _miDnd.CheckOnClick = false;
            _miDnd.Click += delegate
            {
                Program.SetDndMode(!Program.Settings.silent_mode, "Tray menu");
            };

            _miSounds = new ToolStripMenuItem("Notification Sounds");
            _miSounds.CheckOnClick = false;
            _miSounds.Click += delegate
            {
                Program.Settings.sounds_enabled = !Program.Settings.sounds_enabled;
                Program.Settings.Save();
                SyncChecks();
                _dashboard.SyncSettingsControls();
            };

            _miDismiss = new ToolStripMenuItem("Dismiss Active Popups");
            _miDismiss.Click += delegate { ToastManager.DismissAll(); };

            ToolStripMenuItem miStatus = new ToolStripMenuItem("Show Status Toast");
            miStatus.Click += delegate { ShowStatusToast(); };

            ToolStripMenuItem miTestToast = new ToolStripMenuItem("Preview Glass Toast & Sound");
            miTestToast.Click += delegate
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "tray_test_" + DateTime.UtcNow.Ticks,
                    kind = "success",
                    title = "PC Controller v" + AppPaths.Version,
                    subtitle = string.Format("Active on {0}:{1}", NetworkUtils.GetPrimaryLanIp(), Program.Settings.port),
                    meta = "Manual preview (respects DND for background alerts)",
                    badge = "ONLINE",
                    progress = 100,
                    duration_ms = 4200,
                    sound = "done",
                    force_show = true
                });
            };

            ToolStripMenuItem miRestart = new ToolStripMenuItem("Restart Server");
            miRestart.Click += delegate { Program.RestartServer(); };

            ToolStripMenuItem miUnlockSetup = new ToolStripMenuItem("Remote Unlock Setup (Phone)...");
            miUnlockSetup.Click += delegate
            {
                if (!MachinePaths.IsRunningAsAdmin())
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = Application.ExecutablePath,
                            Arguments = "--configure-unlock",
                            UseShellExecute = true,
                            Verb = "runas"
                        });
                    }
                    catch { }
                    return;
                }
                using (UnlockSetupForm f = new UnlockSetupForm())
                {
                    f.ShowDialog(_dashboard);
                }
            };

            _miBluetooth = new ToolStripMenuItem("Bluetooth Direct Server (No Wi-Fi)");
            _miBluetooth.CheckOnClick = false;
            _miBluetooth.Click += delegate
            {
                Program.SetBluetoothEnabled(!Program.Settings.bluetooth_enabled, "Tray menu");
            };

            _miBtSpeaker = new ToolStripMenuItem("Phone BT Speaker (OFF)");
            _miBtSpeaker.CheckOnClick = false;
            _miBtSpeaker.Click += delegate
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    BluetoothSpeakerEngine.Toggle("", "");
                });
            };

            _miAutoUpdate = new ToolStripMenuItem("Auto-Update (100% Automatic)");
            _miAutoUpdate.CheckOnClick = false;
            _miAutoUpdate.Click += delegate
            {
                Program.SetAutoUpdateMode(!Program.Settings.auto_update, "Tray menu");
            };

            ToolStripMenuItem miUpdate = new ToolStripMenuItem("Check for Updates...");
            miUpdate.Click += delegate
            {
                _dashboard.ShowAndFocus();
                _dashboard.NavigateToSettingsAndCheckUpdate();
            };

            ToolStripMenuItem miQuit = new ToolStripMenuItem("Quit PC Controller");
            miQuit.Click += delegate { Program.QuitApplication(); };

            _menu.Items.Add(miOpen);
            _menu.Items.Add(miSendFiles);
            _menu.Items.Add(miDownloads);
            _menu.Items.Add(miOpenVault);
            _menu.Items.Add(miOpenGallery);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_miDnd);
            _menu.Items.Add(_miSounds);
            _menu.Items.Add(_miDismiss);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miStatus);
            _menu.Items.Add(miTestToast);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miRestart);
            _menu.Items.Add(miUnlockSetup);
            _menu.Items.Add(_miBluetooth);
            _menu.Items.Add(_miBtSpeaker);
            _menu.Items.Add(_miAutoUpdate);
            _menu.Items.Add(miUpdate);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miQuit);

            _tray = new NotifyIcon();
            _tray.Icon = Program.AppIcon;
            _tray.Text = "PC Controller v" + AppPaths.Version;
            _tray.ContextMenuStrip = _menu;
            _tray.Visible = true;
            _tray.DoubleClick += delegate { _dashboard.ShowAndFocus(); };

            SyncChecks();
        }

        public void SyncChecks()
        {
            if (_miSounds != null) _miSounds.Checked = Program.Settings.sounds_enabled;
            if (_miBluetooth != null)
            {
                _miBluetooth.Checked = Program.Settings.bluetooth_enabled;
                _miBluetooth.Text = "Bluetooth Direct (" + BluetoothServerEngine.GetShortSummary() + ")";
            }
            if (_miBtSpeaker != null)
            {
                bool spk = BluetoothSpeakerEngine.IsActive;
                _miBtSpeaker.Checked = spk;
                _miBtSpeaker.Text = "Phone BT Speaker (" + BluetoothSpeakerEngine.GetShortSummary() + ")";
            }
            if (_miAutoUpdate != null) _miAutoUpdate.Checked = Program.Settings.auto_update;
            if (_miDnd != null)
            {
                _miDnd.Checked = Program.Settings.silent_mode;
                int muted = ToastManager.SuppressedCount;
                _miDnd.Text = Program.Settings.silent_mode && muted > 0
                    ? string.Format("Focus Mode / DND ({0} muted)", muted)
                    : "Focus Mode / DND (Zero Popups)";
            }
            if (_tray != null)
            {
                string state = HttpServerEngine.IsRunning ? "Online" : "Stopped";
                if (Program.Settings.silent_mode) state += " • DND";
                string text = string.Format("PC Controller v{0} ({1})", AppPaths.Version, state);
                if (text.Length > 63) text = text.Substring(0, 63);
                _tray.Text = text;
            }
        }

        private void ShowStatusToast()
        {
            string ip = NetworkUtils.GetPrimaryLanIp();
            int count = AuthManager.GetAllDevices().Count;
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = "tray_status",
                kind = HttpServerEngine.IsRunning ? "info" : "warning",
                title = HttpServerEngine.IsRunning ? "PC Controller Active" : "Server Stopped",
                subtitle = string.Format("{0}  •  {1}:{2}", Environment.MachineName, ip, Program.Settings.port),
                meta = string.Format("{0} paired  •  UDP {1}  •  BT: {2}{3}", count, Program.Settings.discovery_port, BluetoothServerEngine.GetShortSummary(), Program.Settings.silent_mode ? "  •  DND ON" : ""),
                badge = HttpServerEngine.IsRunning ? "ONLINE" : "OFFLINE",
                duration_ms = 4200,
                sound = "clip",
                force_show = true
            });
        }

        public void Dispose()
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            if (_menu != null)
            {
                _menu.Dispose();
                _menu = null;
            }
        }
    }

    internal sealed class DashboardWindow : Form
    {
        private sealed class TransferCardView
        {
            public ObsidianCard Card;
            public StatusBadge BadgeDir;
            public Label Title;
            public Label Meta;
            public ProgressStrip Bar;
            public AccentButton ActionBtn;
            public string LastMode = "";
            public string FilePath = "";
        }

        private sealed class ToggleRowRef
        {
            public Label Title;
            public Label Desc;
            public ToggleSwitch Switch;
        }

        private readonly float _s;
        private int S(int px) { return (int)Math.Round(px * _s); }

        private bool _allowShow;
        private bool _realExit = false;
        private int _activeTabIndex = 0;
        private System.Windows.Forms.Timer _refreshTimer;
        private UpdateCheckResult _lastRelease;
        private string _logFilter = "ALL";

        // Sidebar & Header
        private Panel _sidebar;
        private SidebarNavButton[] _navButtons;
        private Label _lblSidebarStatusDot;
        private Label _lblSidebarStatusText;
        private Label _lblSidebarHost;
        private Label _lblHeaderTitle;
        private Label _lblHeaderSubtitle;
        private AccentButton _btnHeaderDnd;
        private AccentButton _btnRestartServer;
        private Panel _contentHost;
        private Panel[] _pages;

        // Overview Controls
        private ObsidianCard _cardPowerBanner;
        private Panel _powerSpacer;
        private Label _lblPowerBannerText;
        private AccentButton _btnCancelPower;
        private ObsidianCard _cardDndBanner;
        private Label _lblDndBannerText;
        private AccentButton _btnDisableDndBanner;

        private StatusBadge _badgeConnState;
        private Label _lblLanIpValue;
        private Label _lblOtherIpsValue;
        private Label _lblConnMeta;
        private Label _lblKpiCpuVal;
        private Label _lblKpiRamVal;
        private Label _lblKpiDiskVal;
        private Label _lblKpiPowerVal;
        private ProgressStrip _barCpu;
        private ProgressStrip _barRam;
        private ProgressStrip _barDisk;
        private SparklineChart _sparkline;
        private Label _lblActiveWinValue;
        private Label _lblVolumeValue;
        private VolumeSlider _sliderVolume;
        private AccentButton _btnMute;
        private RichTextBox _txtOverviewLogs;

        // Devices Controls
        private Panel _devicesListPanel;
        private Label _lblDevicesCount;
        private StatusBadge _badgeDevices;
        private int _lastDevicesCount = -1;

        // Transfers Controls
        private DropZoneCard _dropZone;
        private Panel _uploadDirBox;
        private TextBox _txtUploadDir;
        private Panel _transfersListPanel;
        private Label _lblTransfersHeader;
        private readonly Dictionary<string, TransferCardView> _transferCards = new Dictionary<string, TransferCardView>();
        private string _lastTransfersOrderKey = "";

        // Activity Console Controls
        private RichTextBox _txtLogs;
        private AccentButton[] _logFilterButtons;

        // Photo Vault Controls
        private Panel _vaultScroll;
        private ObsidianCard _cardVaultHero;
        private ObsidianCard _cardVaultStats;
        private ObsidianCard _cardVaultOpts;
        private Label _lblVaultBadge;
        private Label _lblVaultTitle;
        private Label _lblVaultSub;
        private StatusBadge _badgeVaultState;
        private ToggleSwitch _swVaultEnabled;
        private Label _lblVaultLetterCap;
        private ComboBox _cbVaultLetter;
        private Label _lblVaultPathCap;
        private Panel _vaultPathBox;
        private TextBox _txtVaultPath;
        private AccentButton _btnVaultBrowse;
        private AccentButton _btnVaultOpenDrive;
        private AccentButton _btnVaultOpenGallery;
        private AccentButton _btnVaultImport;
        private AccentButton _btnVaultRebuild;
        private Label _lblVaultOpStatus;
        private TableLayoutPanel _vaultKpiGrid;
        private Label _lblVaultKpiPhotos;
        private Label _lblVaultKpiVideos;
        private Label _lblVaultKpiStorage;
        private Label _lblVaultKpiDups;
        private Label _lblVaultMeta;
        private readonly List<ToggleRowRef> _vaultRows = new List<ToggleRowRef>();
        private ToggleSwitch _swVaultPersist;
        private ToggleSwitch _swVaultVideos;
        private Label _lblVaultDosTitle;
        private Label _lblVaultDosDesc;
        private StatusBadge _badgeVaultDos;
        private AccentButton _btnVaultDos;
        private bool _vaultBusy = false;

        // Settings Controls
        private Panel _settingsScroll;
        private ObsidianCard _cardUpdate;
        private ObsidianCard _cardFocus;
        private ObsidianCard _cardIntegration;
        private ObsidianCard _cardNetwork;
        private Label _lblUpdateStatus;
        private Label _lblUpdateNotes;
        private StatusBadge _badgeUpdateMode;
        private StatusBadge _badgeAutoUpdate;
        private ProgressStrip _barUpdate;
        private AccentButton _btnAutoUpdateToggle;
        private AccentButton _btnCheckUpdate;
        private AccentButton _btnInstallUpdate;
        private ToggleSwitch _swAutoUpdate;
        private readonly List<ToggleRowRef> _updateRows = new List<ToggleRowRef>();
        private ToggleSwitch _swDnd;
        private ToggleSwitch _swDndAllowErrors;
        private ToggleSwitch _swSounds;
        private ToggleSwitch _swAutostart;
        private ToggleSwitch _swStartMinimized;
        private ToggleSwitch _swExplorerShare;
        private ToggleSwitch _swAutoCheckUpdates;
        private ToggleSwitch _swBluetooth;
        private StatusBadge _badgeWin11Share;
        private StatusBadge _badgeBluetooth;
        private TextBox _txtPort;
        private TextBox _txtDiscoveryPort;
        private readonly List<ToggleRowRef> _focusRows = new List<ToggleRowRef>();
        private readonly List<ToggleRowRef> _integrationRows = new List<ToggleRowRef>();
        private readonly List<ToggleRowRef> _networkRows = new List<ToggleRowRef>();
        private Label _lblBtDetail;
        private AccentButton _btnDismissToasts;
        private AccentButton _btnPreviewToast;
        private AccentButton _btnWin11Share;
        private AccentButton _btnSavePorts;
        private AccentButton _btnFw;
        private AccentButton _btnOpenData;
        private Panel _portBox;
        private Panel _udpBox;
        private Label _lblPortsTitle;
        private Label _lblTcpSub;
        private Label _lblUdpSub;
        private Label _lblWin11RowTitle;
        private Label _lblWin11RowDesc;

        public DashboardWindow(bool startHidden)
        {
            _s = ToastManager.GetDpiScale();
            _allowShow = !startHidden;

            InitializeLayout();
            this.CreateHandle();
            NativeUi.ApplyDarkWindowChrome(this.Handle);
            ClipboardManagerService.RegisterWindowHook(this.Handle);

            AppLogger.OnLogAdded += HandleLogAdded;
            TransferRegistry.OnChanged += HandleTransfersChanged;
            HttpServerEngine.OnServerStateChanged += HandleServerStateChanged;
            BluetoothServerEngine.OnStateChanged += HandleBluetoothStateChanged;
            BluetoothSpeakerEngine.OnStateChanged += HandleBluetoothStateChanged;
            PhotoVaultEngine.OnVaultChanged += HandleVaultChanged;
            Program.OnDndChanged += HandleDndStateChanged;
            Program.OnAutoUpdateChanged += HandleAutoUpdateStateChanged;
            Program.OnBluetoothChanged += HandleBluetoothStateChanged;
            UpdateManager.OnLiveStatus += HandleLiveUpdateStatus;
            ToastManager.OnSuppressedCountChanged += HandleDndStateChanged;

            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = 1500;
            _refreshTimer.Tick += delegate { RefreshLiveData(); };

            SyncSettingsControls();
            SyncDndUi();
            LoadInitialLogs();
            RefreshDevicesList();
            RefreshTransfersList();
            if (!startHidden)
            {
                _refreshTimer.Start();
                RefreshLiveData();
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x031D)
            {
                ClipboardManagerService.OnClipboardUpdatedFromUi();
            }
            base.WndProc(ref m);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            UpdateRefreshTimerState();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateRefreshTimerState();
            if (_activeTabIndex == 5) LayoutSettingsPage();
            else if (_activeTabIndex == 3) LayoutVaultPage();
            else if (_activeTabIndex == 2) LayoutTransferCardWidths();
            else if (_activeTabIndex == 1) LayoutDevicesCardWidths();
        }

        private void UpdateRefreshTimerState()
        {
            if (_refreshTimer == null || _realExit) return;
            bool shouldPoll = this.Visible && this.WindowState != FormWindowState.Minimized;
            if (shouldPoll && !_refreshTimer.Enabled) _refreshTimer.Start();
            else if (!shouldPoll && _refreshTimer.Enabled) _refreshTimer.Stop();
        }

        protected override void SetVisibleCore(bool value)
        {
            if (!_allowShow && value)
            {
                value = false;
                if (!IsHandleCreated) CreateHandle();
            }
            base.SetVisibleCore(value);
        }

        public void ShowAndFocus()
        {
            _allowShow = true;
            if (!this.Visible) this.Show();
            if (this.WindowState == FormWindowState.Minimized) this.WindowState = FormWindowState.Normal;
            this.Activate();
            this.BringToFront();
            UpdateRefreshTimerState();
            SyncDndUi();
            RefreshLiveData();
            RefreshDevicesList();
            RefreshTransfersList();
            if (_activeTabIndex == 3) RefreshVaultUi();
            if (_activeTabIndex == 5) LayoutSettingsPage();
        }

        public void ForceClose()
        {
            _realExit = true;
            if (_refreshTimer != null) _refreshTimer.Stop();
            ClipboardManagerService.UnregisterWindowHook();
            AppLogger.OnLogAdded -= HandleLogAdded;
            TransferRegistry.OnChanged -= HandleTransfersChanged;
            HttpServerEngine.OnServerStateChanged -= HandleServerStateChanged;
            BluetoothServerEngine.OnStateChanged -= HandleBluetoothStateChanged;
            BluetoothSpeakerEngine.OnStateChanged -= HandleBluetoothStateChanged;
            PhotoVaultEngine.OnVaultChanged -= HandleVaultChanged;
            Program.OnDndChanged -= HandleDndStateChanged;
            Program.OnAutoUpdateChanged -= HandleAutoUpdateStateChanged;
            Program.OnBluetoothChanged -= HandleBluetoothStateChanged;
            UpdateManager.OnLiveStatus -= HandleLiveUpdateStatus;
            ToastManager.OnSuppressedCountChanged -= HandleDndStateChanged;
            this.Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_realExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                this.Hide();
                UpdateRefreshTimerState();
                // Respects DND automatically (force_show = false)
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "minimized_hint",
                    kind = "info",
                    title = "Minimized to System Tray",
                    subtitle = "PC Controller stays active silently in background.",
                    badge = "TRAY",
                    duration_ms = 2600
                });
                return;
            }
            base.OnFormClosing(e);
        }

        private void WireFileDrop(Control ctrl)
        {
            ctrl.AllowDrop = true;
            ctrl.DragEnter += delegate(object s, DragEventArgs e)
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    e.Effect = DragDropEffects.Copy;
                    if (_dropZone != null) { _dropZone.IsDragHot = true; _dropZone.Invalidate(); }
                }
                else
                {
                    e.Effect = DragDropEffects.None;
                }
            };
            ctrl.DragLeave += delegate
            {
                if (_dropZone != null && _dropZone.IsDragHot) { _dropZone.IsDragHot = false; _dropZone.Invalidate(); }
            };
            ctrl.DragDrop += delegate(object s, DragEventArgs e)
            {
                if (_dropZone != null) { _dropZone.IsDragHot = false; _dropZone.Invalidate(); }
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (paths != null && paths.Length > 0)
                    {
                        ThreadPool.QueueUserWorkItem(delegate { OutboxManager.EnqueuePaths(paths); });
                    }
                }
            };
        }

        private void InitializeLayout()
        {
            this.Text = "PC Controller v" + AppPaths.Version;
            this.Icon = Program.AppIcon;
            this.Size = new Size(S(1120), S(740));
            this.MinimumSize = new Size(S(960), S(640));
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = ThemeColors.WindowBg;
            this.ForeColor = ThemeColors.TextPrimary;
            this.Font = new Font("Segoe UI", 9.0f);
            this.AutoScaleMode = AutoScaleMode.None;
            this.DoubleBuffered = true;
            WireFileDrop(this);

            // Clamp window inside screen working area on smaller laptops
            Screen scr = Screen.PrimaryScreen;
            if (scr != null)
            {
                Rectangle wa = scr.WorkingArea;
                if (Width > wa.Width - S(40)) Width = Math.Max(S(880), wa.Width - S(40));
                if (Height > wa.Height - S(40)) Height = Math.Max(S(580), wa.Height - S(40));
            }

            // Left Sidebar
            _sidebar = new Panel();
            _sidebar.Dock = DockStyle.Left;
            _sidebar.Width = S(244);
            _sidebar.BackColor = ThemeColors.SidebarBg;

            // Brand header
            Panel brandPanel = new Panel();
            brandPanel.Dock = DockStyle.Top;
            brandPanel.Height = S(84);
            brandPanel.BackColor = ThemeColors.SidebarBg;
            brandPanel.Paint += delegate(object s, PaintEventArgs e)
            {
                VectorIcons.DrawLogoMark(e.Graphics, new Rectangle(S(20), S(20), S(38), S(38)));
            };

            Label lblBrand = new Label();
            lblBrand.Text = "PC Controller";
            lblBrand.Font = new Font("Segoe UI", 12.2f, FontStyle.Bold);
            lblBrand.ForeColor = ThemeColors.TextPrimary;
            lblBrand.Location = new Point(S(68), S(19));
            lblBrand.Size = new Size(S(160), S(24));

            Label lblEdition = new Label();
            lblEdition.Text = "v" + AppPaths.Version + "  •  Desktop";
            lblEdition.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            lblEdition.ForeColor = ThemeColors.Cyan;
            lblEdition.Location = new Point(S(69), S(43));
            lblEdition.Size = new Size(S(160), S(18));

            brandPanel.Controls.Add(lblBrand);
            brandPanel.Controls.Add(lblEdition);

            // Nav Stack
            Panel navStack = new Panel();
            navStack.Size = new Size(S(244), S(400));
            navStack.Dock = DockStyle.Fill;
            navStack.BackColor = ThemeColors.SidebarBg;

            string[] titles = new string[] {
                "Overview",
                "Paired Devices",
                "Transfers",
                "Photo Vault (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)",
                "Activity Log",
                "Settings"
            };
            IconKind[] icons = new IconKind[] {
                IconKind.Grid,
                IconKind.Phone,
                IconKind.Transfers,
                IconKind.Image,
                IconKind.Terminal,
                IconKind.Settings
            };
            _navButtons = new SidebarNavButton[titles.Length];
            for (int i = 0; i < titles.Length; i++)
            {
                int idx = i;
                SidebarNavButton btn = new SidebarNavButton();
                btn.Text = titles[i];
                btn.Icon = icons[i];
                btn.Size = new Size(S(216), S(42));
                btn.Location = new Point(S(14), S(10) + i * S(48));
                btn.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                btn.Click += delegate { SelectTab(idx); };
                _navButtons[i] = btn;
                navStack.Controls.Add(btn);
            }

            // Sidebar Footer
            Panel sideFooter = new Panel();
            sideFooter.Dock = DockStyle.Bottom;
            sideFooter.Height = S(118);
            sideFooter.BackColor = ThemeColors.SidebarBg;

            ObsidianCard statusBox = new ObsidianCard();
            statusBox.CardFill = Color.FromArgb(16, 23, 38);
            statusBox.BorderColor = ThemeColors.Border;
            statusBox.CornerRadius = S(10);
            statusBox.Location = new Point(S(14), S(8));
            statusBox.Size = new Size(S(216), S(54));

            _lblSidebarStatusDot = new Label();
            _lblSidebarStatusDot.Text = "●";
            _lblSidebarStatusDot.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _lblSidebarStatusDot.ForeColor = ThemeColors.Emerald;
            _lblSidebarStatusDot.Location = new Point(S(12), S(10));
            _lblSidebarStatusDot.Size = new Size(S(18), S(18));

            _lblSidebarStatusText = new Label();
            _lblSidebarStatusText.Text = "Online :" + Program.Settings.port;
            _lblSidebarStatusText.Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
            _lblSidebarStatusText.ForeColor = ThemeColors.TextPrimary;
            _lblSidebarStatusText.Location = new Point(S(31), S(10));
            _lblSidebarStatusText.Size = new Size(S(172), S(18));
            _lblSidebarStatusText.AutoEllipsis = true;

            _lblSidebarHost = new Label();
            _lblSidebarHost.Text = Environment.MachineName;
            _lblSidebarHost.Font = new Font("Consolas", 7.8f);
            _lblSidebarHost.ForeColor = ThemeColors.TextMuted;
            _lblSidebarHost.Location = new Point(S(31), S(29));
            _lblSidebarHost.Size = new Size(S(172), S(16));
            _lblSidebarHost.AutoEllipsis = true;

            statusBox.Controls.Add(_lblSidebarStatusDot);
            statusBox.Controls.Add(_lblSidebarStatusText);
            statusBox.Controls.Add(_lblSidebarHost);

            AccentButton btnHideTray = new AccentButton();
            btnHideTray.Text = "Minimize to Tray";
            btnHideTray.Icon = IconKind.EyeOff;
            btnHideTray.NormalColor = ThemeColors.SurfaceButton;
            btnHideTray.HoverColor = ThemeColors.SurfaceButtonHover;
            btnHideTray.BorderColor = ThemeColors.Border;
            btnHideTray.TextColor = ThemeColors.TextSecondary;
            btnHideTray.CornerRadius = S(9);
            btnHideTray.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            btnHideTray.Location = new Point(S(14), S(70));
            btnHideTray.Size = new Size(S(216), S(34));
            btnHideTray.Click += delegate { this.Hide(); };

            sideFooter.Controls.Add(statusBox);
            sideFooter.Controls.Add(btnHideTray);

            _sidebar.Controls.Add(navStack);
            _sidebar.Controls.Add(brandPanel);
            _sidebar.Controls.Add(sideFooter);

            Panel divider = new Panel();
            divider.Dock = DockStyle.Left;
            divider.Width = 1;
            divider.BackColor = ThemeColors.Border;

            // Main Area
            Panel mainArea = new Panel();
            mainArea.Dock = DockStyle.Fill;
            mainArea.BackColor = ThemeColors.WindowBg;

            // Top Header
            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = S(74);
            header.BackColor = ThemeColors.HeaderBg;

            TableLayoutPanel headerGrid = new TableLayoutPanel();
            headerGrid.Dock = DockStyle.Fill;
            headerGrid.ColumnCount = 3;
            headerGrid.RowCount = 1;
            headerGrid.Padding = new Padding(S(24), S(12), S(24), S(10));
            headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            headerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            headerGrid.BackColor = ThemeColors.HeaderBg;

            Panel titleStack = new Panel();
            titleStack.Size = new Size(S(500), S(52));
            titleStack.Dock = DockStyle.Fill;
            titleStack.BackColor = ThemeColors.HeaderBg;

            _lblHeaderTitle = new Label();
            _lblHeaderTitle.Text = "Overview";
            _lblHeaderTitle.Font = new Font("Segoe UI", 14.5f, FontStyle.Bold);
            _lblHeaderTitle.ForeColor = ThemeColors.TextPrimary;
            _lblHeaderTitle.Location = new Point(0, S(2));
            _lblHeaderTitle.Size = new Size(S(460), S(28));
            _lblHeaderTitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _lblHeaderSubtitle = new Label();
            _lblHeaderSubtitle.Text = "Connected desktop hub • Auto-discovery enabled";
            _lblHeaderSubtitle.Font = new Font("Segoe UI", 8.5f);
            _lblHeaderSubtitle.ForeColor = ThemeColors.TextSecondary;
            _lblHeaderSubtitle.Location = new Point(S(1), S(30));
            _lblHeaderSubtitle.Size = new Size(S(460), S(18));
            _lblHeaderSubtitle.AutoEllipsis = true;
            _lblHeaderSubtitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            titleStack.Controls.Add(_lblHeaderTitle);
            titleStack.Controls.Add(_lblHeaderSubtitle);

            _btnHeaderDnd = new AccentButton();
            _btnHeaderDnd.Text = "Focus (DND): OFF";
            _btnHeaderDnd.Icon = IconKind.Moon;
            _btnHeaderDnd.NormalColor = ThemeColors.SurfaceButton;
            _btnHeaderDnd.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnHeaderDnd.BorderColor = ThemeColors.Border;
            _btnHeaderDnd.TextColor = ThemeColors.TextSecondary;
            _btnHeaderDnd.CornerRadius = S(17);
            _btnHeaderDnd.Size = new Size(S(178), S(34));
            _btnHeaderDnd.Margin = new Padding(S(8), S(9), S(8), 0);
            _btnHeaderDnd.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            _btnHeaderDnd.Click += delegate
            {
                Program.SetDndMode(!Program.Settings.silent_mode, "Control Center header");
            };

            _btnRestartServer = new AccentButton();
            _btnRestartServer.Text = "Restart";
            _btnRestartServer.Icon = IconKind.Refresh;
            _btnRestartServer.NormalColor = ThemeColors.SurfaceButton;
            _btnRestartServer.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnRestartServer.BorderColor = ThemeColors.Border;
            _btnRestartServer.CornerRadius = S(17);
            _btnRestartServer.Size = new Size(S(102), S(34));
            _btnRestartServer.Margin = new Padding(0, S(9), 0, 0);
            _btnRestartServer.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            _btnRestartServer.Click += delegate { Program.RestartServer(); };

            headerGrid.Controls.Add(titleStack, 0, 0);
            headerGrid.Controls.Add(_btnHeaderDnd, 1, 0);
            headerGrid.Controls.Add(_btnRestartServer, 2, 0);
            header.Controls.Add(headerGrid);

            Panel headerLine = new Panel();
            headerLine.Dock = DockStyle.Top;
            headerLine.Height = 1;
            headerLine.BackColor = ThemeColors.Border;

            _contentHost = new Panel();
            _contentHost.Dock = DockStyle.Fill;
            _contentHost.BackColor = ThemeColors.WindowBg;
            _contentHost.Padding = new Padding(S(24), S(18), S(24), S(18));

            _pages = new Panel[6];
            _pages[0] = BuildOverviewPage();
            _pages[1] = BuildDevicesPage();
            _pages[2] = BuildTransfersPage();
            _pages[3] = BuildPhotoVaultPage();
            _pages[4] = BuildActivityPage();
            _pages[5] = BuildSettingsPage();

            foreach (Panel p in _pages)
            {
                p.Dock = DockStyle.Fill;
                p.Visible = false;
                _contentHost.Controls.Add(p);
            }

            mainArea.Controls.Add(_contentHost);
            mainArea.Controls.Add(headerLine);
            mainArea.Controls.Add(header);

            this.Controls.Add(mainArea);
            this.Controls.Add(divider);
            this.Controls.Add(_sidebar);

            SelectTab(0);
        }

        // ==================== PAGE 0: OVERVIEW ====================
        private Panel BuildOverviewPage()
        {
            Panel page = new Panel();
            page.BackColor = ThemeColors.WindowBg;
            page.AutoScroll = true;
            NativeUi.ApplyDarkScrollbars(page);

            // Power timer banner (shown when scheduled)
            _cardPowerBanner = new ObsidianCard();
            _cardPowerBanner.Dock = DockStyle.Top;
            _cardPowerBanner.Height = S(50);
            _cardPowerBanner.CardFill = Color.FromArgb(46, 28, 12);
            _cardPowerBanner.BorderColor = ThemeColors.Amber;
            _cardPowerBanner.Margin = new Padding(0, 0, 0, S(12));
            _cardPowerBanner.Visible = false;

            TableLayoutPanel pbGrid = new TableLayoutPanel();
            pbGrid.Dock = DockStyle.Fill;
            pbGrid.ColumnCount = 2;
            pbGrid.Padding = new Padding(S(16), 0, S(12), 0);
            pbGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pbGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _lblPowerBannerText = new Label();
            _lblPowerBannerText.Text = "Scheduled power action active";
            _lblPowerBannerText.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            _lblPowerBannerText.ForeColor = Color.FromArgb(253, 224, 71);
            _lblPowerBannerText.Dock = DockStyle.Fill;
            _lblPowerBannerText.TextAlign = ContentAlignment.MiddleLeft;

            _btnCancelPower = new AccentButton();
            _btnCancelPower.Text = "Cancel Timer";
            _btnCancelPower.NormalColor = ThemeColors.Red;
            _btnCancelPower.HoverColor = ThemeColors.RedHover;
            _btnCancelPower.Size = new Size(S(112), S(30));
            _btnCancelPower.Margin = new Padding(S(8), S(9), 0, 0);
            _btnCancelPower.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            _btnCancelPower.Click += delegate
            {
                PowerManager.Cancel();
                RefreshLiveData();
            };

            pbGrid.Controls.Add(_lblPowerBannerText, 0, 0);
            pbGrid.Controls.Add(_btnCancelPower, 1, 0);
            _cardPowerBanner.Controls.Add(pbGrid);

            _powerSpacer = new Panel { Dock = DockStyle.Top, Height = S(10), BackColor = ThemeColors.WindowBg, Visible = false };

            // DND Focus Banner (shown when silent_mode == true)
            _cardDndBanner = new ObsidianCard();
            _cardDndBanner.Dock = DockStyle.Top;
            _cardDndBanner.Height = S(48);
            _cardDndBanner.CardFill = ThemeColors.DndBg;
            _cardDndBanner.BorderColor = ThemeColors.DndBorder;
            _cardDndBanner.Visible = false;

            TableLayoutPanel dndGrid = new TableLayoutPanel();
            dndGrid.Dock = DockStyle.Fill;
            dndGrid.ColumnCount = 2;
            dndGrid.Padding = new Padding(S(16), 0, S(12), 0);
            dndGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            dndGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _lblDndBannerText = new Label();
            _lblDndBannerText.Text = "Focus Mode (DND) active — all sounds & bottom sync popups are completely hidden.";
            _lblDndBannerText.Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
            _lblDndBannerText.ForeColor = Color.FromArgb(221, 214, 254);
            _lblDndBannerText.Dock = DockStyle.Fill;
            _lblDndBannerText.TextAlign = ContentAlignment.MiddleLeft;
            _lblDndBannerText.AutoEllipsis = true;

            _btnDisableDndBanner = new AccentButton();
            _btnDisableDndBanner.Text = "Turn Off DND";
            _btnDisableDndBanner.NormalColor = ThemeColors.Violet;
            _btnDisableDndBanner.HoverColor = ThemeColors.VioletHover;
            _btnDisableDndBanner.Size = new Size(S(112), S(28));
            _btnDisableDndBanner.Margin = new Padding(S(8), S(9), 0, 0);
            _btnDisableDndBanner.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _btnDisableDndBanner.Click += delegate { Program.SetDndMode(false, "Overview banner"); };

            dndGrid.Controls.Add(_lblDndBannerText, 0, 0);
            dndGrid.Controls.Add(_btnDisableDndBanner, 1, 0);
            _cardDndBanner.Controls.Add(dndGrid);

            // Top Bento Grid: 2 Columns
            TableLayoutPanel topGrid = new TableLayoutPanel();
            topGrid.Dock = DockStyle.Top;
            topGrid.Height = S(312);
            topGrid.ColumnCount = 2;
            topGrid.RowCount = 1;
            topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));
            topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54f));
            topGrid.Padding = new Padding(0, S(12), 0, S(14));

            // LEFT: Quick Connect Card
            ObsidianCard cardConnect = new ObsidianCard();
            cardConnect.Dock = DockStyle.Fill;
            cardConnect.Margin = new Padding(0, 0, S(7), 0);
            cardConnect.TopHighlight = true;

            TableLayoutPanel connLayout = new TableLayoutPanel();
            connLayout.Dock = DockStyle.Fill;
            connLayout.ColumnCount = 1;
            connLayout.RowCount = 5;
            connLayout.Padding = new Padding(S(18), S(16), S(18), S(16));
            connLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(26)));  // Header row
            connLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(60)));  // IP box
            connLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(48)));  // Host/meta
            connLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // 2x2 actions
            connLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(22)));  // Hint

            TableLayoutPanel connHdrRow = new TableLayoutPanel();
            connHdrRow.Dock = DockStyle.Fill;
            connHdrRow.ColumnCount = 2;
            connHdrRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            connHdrRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(86)));

            Label lblConnHdr = MakeCardTitle("QUICK CONNECT");
            lblConnHdr.Dock = DockStyle.Fill;
            lblConnHdr.TextAlign = ContentAlignment.MiddleLeft;

            _badgeConnState = new StatusBadge();
            _badgeConnState.Text = "ONLINE";
            _badgeConnState.TintColor = ThemeColors.Emerald;
            _badgeConnState.TextColor = ThemeColors.Emerald;
            _badgeConnState.Dock = DockStyle.Fill;
            _badgeConnState.Margin = new Padding(0, S(2), 0, S(3));

            connHdrRow.Controls.Add(lblConnHdr, 0, 0);
            connHdrRow.Controls.Add(_badgeConnState, 1, 0);

            // Recessed IP Address Box with Copy button
            ObsidianCard ipBox = new ObsidianCard();
            ipBox.Dock = DockStyle.Fill;
            ipBox.CardFill = ThemeColors.InputBg;
            ipBox.BorderColor = ThemeColors.Border;
            ipBox.CornerRadius = S(10);
            ipBox.Margin = new Padding(0, S(6), 0, S(6));

            TableLayoutPanel ipBoxGrid = new TableLayoutPanel();
            ipBoxGrid.Dock = DockStyle.Fill;
            ipBoxGrid.ColumnCount = 2;
            ipBoxGrid.Padding = new Padding(S(14), 0, S(8), 0);
            ipBoxGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            ipBoxGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(94)));

            _lblLanIpValue = new Label();
            _lblLanIpValue.Text = "192.168.x.x:5050";
            _lblLanIpValue.Font = new Font("Consolas", 13.5f, FontStyle.Bold);
            _lblLanIpValue.ForeColor = ThemeColors.Emerald;
            _lblLanIpValue.Dock = DockStyle.Fill;
            _lblLanIpValue.TextAlign = ContentAlignment.MiddleLeft;
            _lblLanIpValue.AutoEllipsis = true;

            AccentButton btnCopyIp = new AccentButton();
            btnCopyIp.Text = "Copy";
            btnCopyIp.Icon = IconKind.Copy;
            btnCopyIp.NormalColor = ThemeColors.Blue;
            btnCopyIp.HoverColor = ThemeColors.BlueHover;
            btnCopyIp.CornerRadius = S(7);
            btnCopyIp.Dock = DockStyle.Fill;
            btnCopyIp.Margin = new Padding(S(4), S(8), 0, S(8));
            btnCopyIp.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            btnCopyIp.Click += delegate
            {
                string addr = string.Format("{0}:{1}", NetworkUtils.GetPrimaryLanIp(), Program.Settings.port);
                ClipboardManagerService.SetWindowsClipboard(addr);
                btnCopyIp.Text = "Copied";
                System.Windows.Forms.Timer resetT = new System.Windows.Forms.Timer();
                resetT.Interval = 1400;
                resetT.Tick += delegate { resetT.Stop(); resetT.Dispose(); if (!btnCopyIp.IsDisposed) btnCopyIp.Text = "Copy"; };
                resetT.Start();
            };

            ipBoxGrid.Controls.Add(_lblLanIpValue, 0, 0);
            ipBoxGrid.Controls.Add(btnCopyIp, 1, 0);
            ipBox.Controls.Add(ipBoxGrid);

            // Meta details
            Panel metaStack = new Panel();
            metaStack.Size = new Size(S(360), S(44));
            metaStack.Dock = DockStyle.Fill;

            _lblOtherIpsValue = new Label();
            _lblOtherIpsValue.Text = "Host: " + Environment.MachineName;
            _lblOtherIpsValue.Font = new Font("Segoe UI", 8.4f);
            _lblOtherIpsValue.ForeColor = ThemeColors.TextSecondary;
            _lblOtherIpsValue.Location = new Point(S(2), S(2));
            _lblOtherIpsValue.Size = new Size(S(320), S(19));
            _lblOtherIpsValue.AutoEllipsis = true;
            _lblOtherIpsValue.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _lblConnMeta = new Label();
            _lblConnMeta.Text = "UDP Discovery :5051  •  0 paired devices";
            _lblConnMeta.Font = new Font("Segoe UI", 8.2f);
            _lblConnMeta.ForeColor = ThemeColors.TextMuted;
            _lblConnMeta.Location = new Point(S(2), S(22));
            _lblConnMeta.Size = new Size(S(320), S(18));
            _lblConnMeta.AutoEllipsis = true;
            _lblConnMeta.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            metaStack.Controls.Add(_lblOtherIpsValue);
            metaStack.Controls.Add(_lblConnMeta);

            // Clean 2x2 Action Grid
            TableLayoutPanel actionsGrid = new TableLayoutPanel();
            actionsGrid.Dock = DockStyle.Fill;
            actionsGrid.ColumnCount = 2;
            actionsGrid.RowCount = 2;
            actionsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            actionsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            actionsGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            actionsGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            actionsGrid.Margin = new Padding(0, S(4), 0, S(6));

            AccentButton btnSendQuick = MakeTileAction("Send Files", IconKind.Upload, ThemeColors.Blue, ThemeColors.SurfaceButton, ThemeColors.Border);
            btnSendQuick.Margin = new Padding(0, 0, S(5), S(5));
            btnSendQuick.Click += delegate { ShowSendFilesPicker(); };

            AccentButton btnFirewall = MakeTileAction("Allow Firewall", IconKind.Shield, ThemeColors.Emerald, ThemeColors.SurfaceButton, ThemeColors.Border);
            btnFirewall.Margin = new Padding(S(5), 0, 0, S(5));
            btnFirewall.Click += delegate { RunFirewallHelper(); };

            AccentButton btnPreviewHud = MakeTileAction("Preview Toast", IconKind.Sparkle, ThemeColors.Cyan, ThemeColors.SurfaceButton, ThemeColors.Border);
            btnPreviewHud.Margin = new Padding(0, S(5), S(5), 0);
            btnPreviewHud.Click += delegate
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "hud_test_" + DateTime.UtcNow.Ticks,
                    kind = "transfer_in",
                    title = "Glassmorphic HUD Ready",
                    subtitle = "Manual preview — DND hides all background sync popups.",
                    meta = "PC Controller v" + AppPaths.Version,
                    badge = "PREVIEW",
                    progress = 72,
                    duration_ms = 4200,
                    sound = "done",
                    force_show = true
                });
            };

            AccentButton btnReleases = MakeTileAction("Android APK", IconKind.Download, ThemeColors.Violet, ThemeColors.SurfaceButton, ThemeColors.Border);
            btnReleases.Margin = new Padding(S(5), S(5), 0, 0);
            btnReleases.Click += delegate
            {
                try { Process.Start("https://github.com/Ayoubvvch/pc-controller/releases/latest"); } catch { }
            };

            actionsGrid.Controls.Add(btnSendQuick, 0, 0);
            actionsGrid.Controls.Add(btnFirewall, 1, 0);
            actionsGrid.Controls.Add(btnPreviewHud, 0, 1);
            actionsGrid.Controls.Add(btnReleases, 1, 1);

            Label lblTip = new Label();
            lblTip.Text = "Drop any file or folder onto this window to send it to your phone.";
            lblTip.Font = new Font("Segoe UI", 8.0f);
            lblTip.ForeColor = ThemeColors.TextMuted;
            lblTip.Dock = DockStyle.Fill;
            lblTip.TextAlign = ContentAlignment.BottomLeft;
            lblTip.AutoEllipsis = true;

            connLayout.Controls.Add(connHdrRow, 0, 0);
            connLayout.Controls.Add(ipBox, 0, 1);
            connLayout.Controls.Add(metaStack, 0, 2);
            connLayout.Controls.Add(actionsGrid, 0, 3);
            connLayout.Controls.Add(lblTip, 0, 4);
            cardConnect.Controls.Add(connLayout);

            // RIGHT: Live Telemetry & Audio Card
            ObsidianCard cardTel = new ObsidianCard();
            cardTel.Dock = DockStyle.Fill;
            cardTel.Margin = new Padding(S(7), 0, 0, 0);

            TableLayoutPanel telLayout = new TableLayoutPanel();
            telLayout.Dock = DockStyle.Fill;
            telLayout.ColumnCount = 1;
            telLayout.RowCount = 5;
            telLayout.Padding = new Padding(S(18), S(16), S(18), S(16));
            telLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(24)));  // Header
            telLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(68)));  // 4 KPI mini-tiles
            telLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // Sparkline
            telLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(22)));  // Active window
            telLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(50)));  // Volume bar

            Label lblTelHdr = MakeCardTitle("SYSTEM TELEMETRY & AUDIO");
            lblTelHdr.Dock = DockStyle.Fill;
            lblTelHdr.TextAlign = ContentAlignment.MiddleLeft;

            // 4 KPI mini-tiles
            TableLayoutPanel kpiGrid = new TableLayoutPanel();
            kpiGrid.Dock = DockStyle.Fill;
            kpiGrid.ColumnCount = 4;
            kpiGrid.RowCount = 1;
            kpiGrid.Margin = new Padding(0, S(4), 0, S(8));
            for (int c = 0; c < 4; c++) kpiGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));

            ObsidianCard kCpu = MakeKpiTile("CPU", out _lblKpiCpuVal, out _barCpu, ThemeColors.Blue, new Padding(0, 0, S(4), 0));
            ObsidianCard kRam = MakeKpiTile("RAM", out _lblKpiRamVal, out _barRam, ThemeColors.Cyan, new Padding(S(3), 0, S(3), 0));
            ObsidianCard kDisk = MakeKpiTile("DISK", out _lblKpiDiskVal, out _barDisk, ThemeColors.Emerald, new Padding(S(3), 0, S(3), 0));
            ProgressStrip unusedPwrBar;
            ObsidianCard kPwr = MakeKpiTile("POWER", out _lblKpiPowerVal, out unusedPwrBar, ThemeColors.Amber, new Padding(S(4), 0, 0, 0));
            unusedPwrBar.Visible = false;

            kpiGrid.Controls.Add(kCpu, 0, 0);
            kpiGrid.Controls.Add(kRam, 1, 0);
            kpiGrid.Controls.Add(kDisk, 2, 0);
            kpiGrid.Controls.Add(kPwr, 3, 0);

            _sparkline = new SparklineChart();
            _sparkline.Dock = DockStyle.Fill;
            _sparkline.Margin = new Padding(0, 0, 0, S(6));

            _lblActiveWinValue = new Label();
            _lblActiveWinValue.Text = "Active window: --";
            _lblActiveWinValue.Font = new Font("Segoe UI", 8.0f);
            _lblActiveWinValue.ForeColor = ThemeColors.TextMuted;
            _lblActiveWinValue.Dock = DockStyle.Fill;
            _lblActiveWinValue.TextAlign = ContentAlignment.MiddleLeft;
            _lblActiveWinValue.AutoEllipsis = true;

            // Volume Control Row
            TableLayoutPanel volLayout = new TableLayoutPanel();
            volLayout.Dock = DockStyle.Fill;
            volLayout.ColumnCount = 2;
            volLayout.RowCount = 2;
            volLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            volLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(94)));
            volLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(18)));
            volLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(30)));

            _lblVolumeValue = new Label();
            _lblVolumeValue.Text = "Master Volume  •  --%";
            _lblVolumeValue.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            _lblVolumeValue.ForeColor = ThemeColors.TextSecondary;
            _lblVolumeValue.Dock = DockStyle.Fill;
            _lblVolumeValue.TextAlign = ContentAlignment.MiddleLeft;

            _sliderVolume = new VolumeSlider();
            _sliderVolume.Dock = DockStyle.Fill;
            _sliderVolume.ValuePreview += delegate
            {
                _lblVolumeValue.Text = string.Format("Master Volume  •  {0}%", _sliderVolume.Value);
            };
            _sliderVolume.ValueCommitted += delegate
            {
                AudioEngine.SetVolume(_sliderVolume.Value);
                _lblVolumeValue.Text = string.Format("Master Volume  •  {0}%", _sliderVolume.Value);
            };

            _btnMute = new AccentButton();
            _btnMute.Text = "Mute";
            _btnMute.Icon = IconKind.Volume;
            _btnMute.NormalColor = ThemeColors.SurfaceButton;
            _btnMute.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnMute.BorderColor = ThemeColors.Border;
            _btnMute.CornerRadius = S(8);
            _btnMute.Dock = DockStyle.Fill;
            _btnMute.Margin = new Padding(S(8), S(1), 0, S(1));
            _btnMute.Font = new Font("Segoe UI", 8.1f, FontStyle.Bold);
            _btnMute.Click += delegate
            {
                int vol; bool muted;
                if (AudioEngine.ToggleMute(out vol, out muted))
                {
                    _sliderVolume.Value = vol;
                    _btnMute.Text = muted ? "Unmute" : "Mute";
                    _btnMute.Icon = muted ? IconKind.VolumeMuted : IconKind.Volume;
                    _btnMute.IconColor = muted ? ThemeColors.Red : ThemeColors.TextPrimary;
                    _lblVolumeValue.Text = muted ? "Master Volume  •  MUTED" : string.Format("Master Volume  •  {0}%", vol);
                }
            };

            volLayout.Controls.Add(_lblVolumeValue, 0, 0);
            volLayout.SetColumnSpan(_lblVolumeValue, 2);
            volLayout.Controls.Add(_sliderVolume, 0, 1);
            volLayout.Controls.Add(_btnMute, 1, 1);

            telLayout.Controls.Add(lblTelHdr, 0, 0);
            telLayout.Controls.Add(kpiGrid, 0, 1);
            telLayout.Controls.Add(_sparkline, 0, 2);
            telLayout.Controls.Add(_lblActiveWinValue, 0, 3);
            telLayout.Controls.Add(volLayout, 0, 4);
            cardTel.Controls.Add(telLayout);

            topGrid.Controls.Add(cardConnect, 0, 0);
            topGrid.Controls.Add(cardTel, 1, 0);

            // Bottom Card: Recent Activity Console
            ObsidianCard cardRecent = new ObsidianCard();
            cardRecent.Dock = DockStyle.Fill;

            TableLayoutPanel recLayout = new TableLayoutPanel();
            recLayout.Dock = DockStyle.Fill;
            recLayout.ColumnCount = 1;
            recLayout.RowCount = 2;
            recLayout.Padding = new Padding(S(18), S(12), S(18), S(14));
            recLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(30)));
            recLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            TableLayoutPanel recHdr = new TableLayoutPanel();
            recHdr.Dock = DockStyle.Fill;
            recHdr.ColumnCount = 2;
            recHdr.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            recHdr.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            Label lblRecHdr = MakeCardTitle("RECENT ACTIVITY");
            lblRecHdr.Dock = DockStyle.Fill;
            lblRecHdr.TextAlign = ContentAlignment.MiddleLeft;

            AccentButton btnViewLogs = new AccentButton();
            btnViewLogs.Text = "Open Full Log";
            btnViewLogs.Icon = IconKind.Terminal;
            btnViewLogs.NormalColor = ThemeColors.SurfaceButton;
            btnViewLogs.HoverColor = ThemeColors.SurfaceButtonHover;
            btnViewLogs.BorderColor = ThemeColors.Border;
            btnViewLogs.CornerRadius = S(7);
            btnViewLogs.Size = new Size(S(124), S(26));
            btnViewLogs.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            btnViewLogs.Click += delegate { SelectTab(4); };

            recHdr.Controls.Add(lblRecHdr, 0, 0);
            recHdr.Controls.Add(btnViewLogs, 1, 0);

            ObsidianCard logWrap = new ObsidianCard();
            logWrap.Dock = DockStyle.Fill;
            logWrap.CardFill = ThemeColors.InputBg;
            logWrap.BorderColor = ThemeColors.Border;
            logWrap.CornerRadius = S(8);
            logWrap.Padding = new Padding(S(10), S(8), S(10), S(8));
            logWrap.Margin = new Padding(0, S(6), 0, 0);

            _txtOverviewLogs = new RichTextBox();
            _txtOverviewLogs.ReadOnly = true;
            _txtOverviewLogs.BorderStyle = BorderStyle.None;
            _txtOverviewLogs.BackColor = ThemeColors.InputBg;
            _txtOverviewLogs.ForeColor = ThemeColors.TextSecondary;
            _txtOverviewLogs.Font = new Font("Consolas", 8.4f);
            _txtOverviewLogs.Dock = DockStyle.Fill;
            _txtOverviewLogs.DetectUrls = false;
            NativeUi.ApplyDarkScrollbars(_txtOverviewLogs);
            logWrap.Controls.Add(_txtOverviewLogs);

            recLayout.Controls.Add(recHdr, 0, 0);
            recLayout.Controls.Add(logWrap, 0, 1);
            cardRecent.Controls.Add(recLayout);

            // Stack bottom-up
            page.Controls.Add(cardRecent);
            page.Controls.Add(topGrid);
            page.Controls.Add(_cardDndBanner);
            page.Controls.Add(_powerSpacer);
            page.Controls.Add(_cardPowerBanner);
            return page;
        }

        private ObsidianCard MakeKpiTile(string title, out Label valueLabel, out ProgressStrip bar, Color accent, Padding margin)
        {
            ObsidianCard tile = new ObsidianCard();
            tile.Size = new Size(S(112), S(60));
            tile.Dock = DockStyle.Fill;
            tile.CardFill = ThemeColors.InputBg;
            tile.BorderColor = ThemeColors.Border;
            tile.CornerRadius = S(9);
            tile.Margin = margin;

            Label lblT = new Label();
            lblT.Text = title;
            lblT.Font = new Font("Segoe UI", 7.3f, FontStyle.Bold);
            lblT.ForeColor = ThemeColors.TextMuted;
            lblT.Location = new Point(S(10), S(7));
            lblT.Size = new Size(tile.Width - S(20), S(14));
            lblT.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            valueLabel = new Label();
            valueLabel.Text = "--";
            valueLabel.Font = new Font("Segoe UI", 10.6f, FontStyle.Bold);
            valueLabel.ForeColor = ThemeColors.TextPrimary;
            valueLabel.Location = new Point(S(10), S(22));
            valueLabel.Size = new Size(tile.Width - S(20), S(22));
            valueLabel.AutoEllipsis = true;
            valueLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            bar = new ProgressStrip();
            bar.FillColor = accent;
            bar.Location = new Point(S(10), S(46));
            bar.Size = new Size(tile.Width - S(20), S(5));
            bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            tile.Controls.Add(lblT);
            tile.Controls.Add(valueLabel);
            tile.Controls.Add(bar);
            return tile;
        }

        private AccentButton MakeTileAction(string text, IconKind icon, Color iconColor, Color bg, Color border)
        {
            AccentButton b = new AccentButton();
            b.Text = text;
            b.Icon = icon;
            b.IconColor = iconColor;
            b.NormalColor = bg;
            b.HoverColor = ThemeColors.SurfaceButtonHover;
            b.BorderColor = border;
            b.CornerRadius = S(9);
            b.Dock = DockStyle.Fill;
            b.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            return b;
        }

        // ==================== PAGE 1: DEVICES ====================
        private Panel BuildDevicesPage()
        {
            Panel page = new Panel();
            page.BackColor = ThemeColors.WindowBg;

            ObsidianCard headerCard = new ObsidianCard();
            headerCard.Dock = DockStyle.Top;
            headerCard.Height = S(72);

            TableLayoutPanel hg = new TableLayoutPanel();
            hg.Dock = DockStyle.Fill;
            hg.ColumnCount = 3;
            hg.Padding = new Padding(S(20), S(12), S(18), S(12));
            hg.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            hg.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(90)));
            hg.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(116)));

            Panel txtStack = new Panel { Size = new Size(S(500), S(48)), Dock = DockStyle.Fill };
            _lblDevicesCount = new Label();
            _lblDevicesCount.Text = "Paired Android Devices";
            _lblDevicesCount.Font = new Font("Segoe UI", 11.2f, FontStyle.Bold);
            _lblDevicesCount.ForeColor = ThemeColors.TextPrimary;
            _lblDevicesCount.Location = new Point(0, S(2));
            _lblDevicesCount.Size = new Size(S(380), S(22));
            _lblDevicesCount.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lblSec = new Label();
            lblSec.Text = "Authenticated with unique 48-character cryptographic bearer tokens.";
            lblSec.Font = new Font("Segoe UI", 8.3f);
            lblSec.ForeColor = ThemeColors.TextSecondary;
            lblSec.Location = new Point(0, S(25));
            lblSec.Size = new Size(S(460), S(18));
            lblSec.AutoEllipsis = true;
            lblSec.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtStack.Controls.Add(_lblDevicesCount);
            txtStack.Controls.Add(lblSec);

            _badgeDevices = new StatusBadge();
            _badgeDevices.Text = "0 ACTIVE";
            _badgeDevices.TintColor = ThemeColors.Cyan;
            _badgeDevices.TextColor = ThemeColors.Cyan;
            _badgeDevices.Dock = DockStyle.Fill;
            _badgeDevices.Margin = new Padding(0, S(12), S(10), S(12));

            AccentButton btnRefresh = new AccentButton();
            btnRefresh.Text = "Refresh";
            btnRefresh.Icon = IconKind.Refresh;
            btnRefresh.NormalColor = ThemeColors.SurfaceButton;
            btnRefresh.HoverColor = ThemeColors.SurfaceButtonHover;
            btnRefresh.BorderColor = ThemeColors.Border;
            btnRefresh.CornerRadius = S(8);
            btnRefresh.Dock = DockStyle.Fill;
            btnRefresh.Margin = new Padding(0, S(6), 0, S(6));
            btnRefresh.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            btnRefresh.Click += delegate { RefreshDevicesList(); };

            hg.Controls.Add(txtStack, 0, 0);
            hg.Controls.Add(_badgeDevices, 1, 0);
            hg.Controls.Add(btnRefresh, 2, 0);
            headerCard.Controls.Add(hg);

            Panel gap = new Panel { Dock = DockStyle.Top, Height = S(14), BackColor = ThemeColors.WindowBg };

            _devicesListPanel = new Panel();
            _devicesListPanel.Dock = DockStyle.Fill;
            _devicesListPanel.AutoScroll = true;
            _devicesListPanel.BackColor = ThemeColors.WindowBg;
            NativeUi.ApplyDarkScrollbars(_devicesListPanel);

            page.Controls.Add(_devicesListPanel);
            page.Controls.Add(gap);
            page.Controls.Add(headerCard);
            return page;
        }

        // ==================== PAGE 2: TRANSFERS ====================
        private Panel BuildTransfersPage()
        {
            Panel page = new Panel();
            page.BackColor = ThemeColors.WindowBg;

            // Interactive Drop Zone
            _dropZone = new DropZoneCard();
            _dropZone.Dock = DockStyle.Top;
            _dropZone.Height = S(92);
            WireFileDrop(_dropZone);

            TableLayoutPanel dzGrid = new TableLayoutPanel();
            dzGrid.Dock = DockStyle.Fill;
            dzGrid.ColumnCount = 3;
            dzGrid.Padding = new Padding(S(84), S(16), S(20), S(16));
            dzGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            dzGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(142)));
            dzGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(142)));
            dzGrid.BackColor = Color.Transparent;
            WireFileDrop(dzGrid);

            Panel dzTxt = new Panel { Size = new Size(S(440), S(60)), Dock = DockStyle.Fill, BackColor = Color.Transparent };
            WireFileDrop(dzTxt);

            Label lblDzTitle = new Label();
            lblDzTitle.Text = "Drop files or folders to send to phone";
            lblDzTitle.Font = new Font("Segoe UI", 10.6f, FontStyle.Bold);
            lblDzTitle.ForeColor = ThemeColors.TextPrimary;
            lblDzTitle.Location = new Point(0, S(8));
            lblDzTitle.Size = new Size(S(420), S(22));
            lblDzTitle.AutoEllipsis = true;
            lblDzTitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            WireFileDrop(lblDzTitle);

            Label lblDzSub = new Label();
            lblDzSub.Text = "Instant background Wi-Fi transfer • Also works via Win11 Share & Right-Click Send To.";
            lblDzSub.Font = new Font("Segoe UI", 8.2f);
            lblDzSub.ForeColor = ThemeColors.TextSecondary;
            lblDzSub.Location = new Point(0, S(31));
            lblDzSub.Size = new Size(S(420), S(18));
            lblDzSub.AutoEllipsis = true;
            lblDzSub.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            WireFileDrop(lblDzSub);

            dzTxt.Controls.Add(lblDzTitle);
            dzTxt.Controls.Add(lblDzSub);

            AccentButton btnSendFiles = new AccentButton();
            btnSendFiles.Text = "Send Files...";
            btnSendFiles.Icon = IconKind.Upload;
            btnSendFiles.NormalColor = ThemeColors.Blue;
            btnSendFiles.HoverColor = ThemeColors.BlueHover;
            btnSendFiles.CornerRadius = S(8);
            btnSendFiles.Dock = DockStyle.Fill;
            btnSendFiles.Margin = new Padding(S(8), S(11), S(4), S(11));
            btnSendFiles.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            btnSendFiles.Click += delegate { ShowSendFilesPicker(); };

            AccentButton btnSendFolder = new AccentButton();
            btnSendFolder.Text = "Send Folder...";
            btnSendFolder.Icon = IconKind.Folder;
            btnSendFolder.NormalColor = ThemeColors.SurfaceButton;
            btnSendFolder.HoverColor = ThemeColors.SurfaceButtonHover;
            btnSendFolder.BorderColor = ThemeColors.Border;
            btnSendFolder.CornerRadius = S(8);
            btnSendFolder.Dock = DockStyle.Fill;
            btnSendFolder.Margin = new Padding(S(4), S(11), 0, S(11));
            btnSendFolder.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            btnSendFolder.Click += delegate { ShowSendFolderPicker(); };

            dzGrid.Controls.Add(dzTxt, 0, 0);
            dzGrid.Controls.Add(btnSendFiles, 1, 0);
            dzGrid.Controls.Add(btnSendFolder, 2, 0);
            _dropZone.Controls.Add(dzGrid);

            Panel gap1 = new Panel { Dock = DockStyle.Top, Height = S(12), BackColor = ThemeColors.WindowBg };

            // Receive Folder Card
            ObsidianCard folderCard = new ObsidianCard();
            folderCard.Dock = DockStyle.Top;
            folderCard.Height = S(92);

            TableLayoutPanel fcLayout = new TableLayoutPanel();
            fcLayout.Dock = DockStyle.Fill;
            fcLayout.ColumnCount = 3;
            fcLayout.RowCount = 2;
            fcLayout.Padding = new Padding(S(18), S(12), S(18), S(14));
            fcLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            fcLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(126)));
            fcLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(118)));
            fcLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(22)));
            fcLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(36)));

            Label lblDirTitle = MakeCardTitle("PHONE → PC RECEIVE FOLDER");
            lblDirTitle.Dock = DockStyle.Fill;
            lblDirTitle.TextAlign = ContentAlignment.MiddleLeft;

            _uploadDirBox = MakeInputFrame(out _txtUploadDir, true);
            _uploadDirBox.Dock = DockStyle.Fill;
            _uploadDirBox.Margin = new Padding(0, S(2), S(10), S(2));

            AccentButton btnBrowse = new AccentButton();
            btnBrowse.Text = "Browse...";
            btnBrowse.Icon = IconKind.Folder;
            btnBrowse.NormalColor = ThemeColors.SurfaceButton;
            btnBrowse.HoverColor = ThemeColors.SurfaceButtonHover;
            btnBrowse.BorderColor = ThemeColors.Border;
            btnBrowse.CornerRadius = S(8);
            btnBrowse.Dock = DockStyle.Fill;
            btnBrowse.Margin = new Padding(0, S(2), S(8), S(2));
            btnBrowse.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            btnBrowse.Click += delegate
            {
                using (FolderBrowserDialog fbd = new FolderBrowserDialog())
                {
                    fbd.SelectedPath = Program.Settings.GetEffectiveUploadDir();
                    fbd.Description = "Choose where files sent from Android are saved:";
                    if (fbd.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
                    {
                        Program.Settings.upload_dir = fbd.SelectedPath;
                        Program.Settings.Save();
                        _txtUploadDir.Text = Program.Settings.GetEffectiveUploadDir();
                        AppLogger.Info("Storage", "Receive folder changed to: " + _txtUploadDir.Text);
                    }
                }
            };

            AccentButton btnOpenDir = new AccentButton();
            btnOpenDir.Text = "Open";
            btnOpenDir.Icon = IconKind.Share;
            btnOpenDir.NormalColor = ThemeColors.SurfaceButton;
            btnOpenDir.HoverColor = ThemeColors.SurfaceButtonHover;
            btnOpenDir.BorderColor = ThemeColors.Border;
            btnOpenDir.CornerRadius = S(8);
            btnOpenDir.Dock = DockStyle.Fill;
            btnOpenDir.Margin = new Padding(0, S(2), 0, S(2));
            btnOpenDir.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            btnOpenDir.Click += delegate
            {
                try { Process.Start("explorer.exe", Program.Settings.GetEffectiveUploadDir()); } catch { }
            };

            fcLayout.Controls.Add(lblDirTitle, 0, 0);
            fcLayout.SetColumnSpan(lblDirTitle, 3);
            fcLayout.Controls.Add(_uploadDirBox, 0, 1);
            fcLayout.Controls.Add(btnBrowse, 1, 1);
            fcLayout.Controls.Add(btnOpenDir, 2, 1);
            folderCard.Controls.Add(fcLayout);

            // Transfers Header Strip
            Panel listHdr = new Panel { Dock = DockStyle.Top, Height = S(42), BackColor = ThemeColors.WindowBg };
            TableLayoutPanel lhGrid = new TableLayoutPanel();
            lhGrid.Dock = DockStyle.Fill;
            lhGrid.ColumnCount = 2;
            lhGrid.Padding = new Padding(S(2), S(10), S(2), S(4));
            lhGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            lhGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _lblTransfersHeader = MakeCardTitle("ACTIVE & RECENT TRANSFERS (0)");
            _lblTransfersHeader.Dock = DockStyle.Fill;
            _lblTransfersHeader.TextAlign = ContentAlignment.MiddleLeft;

            AccentButton btnClearDone = new AccentButton();
            btnClearDone.Text = "Clear Completed";
            btnClearDone.Icon = IconKind.Trash;
            btnClearDone.NormalColor = ThemeColors.SurfaceButton;
            btnClearDone.HoverColor = ThemeColors.SurfaceButtonHover;
            btnClearDone.BorderColor = ThemeColors.Border;
            btnClearDone.CornerRadius = S(7);
            btnClearDone.Size = new Size(S(136), S(26));
            btnClearDone.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            btnClearDone.Click += delegate { TransferRegistry.ClearCompleted(); };

            lhGrid.Controls.Add(_lblTransfersHeader, 0, 0);
            lhGrid.Controls.Add(btnClearDone, 1, 0);
            listHdr.Controls.Add(lhGrid);

            _transfersListPanel = new Panel();
            _transfersListPanel.Dock = DockStyle.Fill;
            _transfersListPanel.AutoScroll = true;
            _transfersListPanel.BackColor = ThemeColors.WindowBg;
            NativeUi.ApplyDarkScrollbars(_transfersListPanel);

            page.Controls.Add(_transfersListPanel);
            page.Controls.Add(listHdr);
            page.Controls.Add(folderCard);
            page.Controls.Add(gap1);
            page.Controls.Add(_dropZone);
            return page;
        }

        // ==================== PAGE 3: PHOTO VAULT (DRIVE P:) ====================
        private Panel BuildPhotoVaultPage()
        {
            _vaultScroll = new Panel();
            _vaultScroll.BackColor = ThemeColors.WindowBg;
            _vaultScroll.AutoScroll = true;
            NativeUi.ApplyDarkScrollbars(_vaultScroll);

            // CARD 1: Hero Drive Controls
            _cardVaultHero = new ObsidianCard();
            _cardVaultHero.TopHighlight = true;

            _lblVaultBadge = new Label();
            _lblVaultBadge.Text = PhotoVaultEngine.GetEffectiveDriveLetter() + ":";
            _lblVaultBadge.Font = new Font("Segoe UI", 14.5f, FontStyle.Bold);
            _lblVaultBadge.ForeColor = ThemeColors.Cyan;
            _lblVaultBadge.BackColor = ThemeColors.InputBg;
            _lblVaultBadge.TextAlign = ContentAlignment.MiddleCenter;

            _lblVaultTitle = new Label();
            _lblVaultTitle.Text = "Phone Photos Vault (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)";
            _lblVaultTitle.Font = new Font("Segoe UI", 11.4f, FontStyle.Bold);
            _lblVaultTitle.ForeColor = ThemeColors.TextPrimary;
            _lblVaultTitle.AutoEllipsis = true;

            _lblVaultSub = new Label();
            _lblVaultSub.Text = "Offline persistent drive organized by Timeline, Albums & deduplicated SHA-256 — survives app uninstall.";
            _lblVaultSub.Font = new Font("Segoe UI", 8.2f);
            _lblVaultSub.ForeColor = ThemeColors.TextSecondary;
            _lblVaultSub.AutoEllipsis = true;

            _badgeVaultState = new StatusBadge();
            _badgeVaultState.Text = "OFFLINE";
            _badgeVaultState.TintColor = ThemeColors.TextMuted;
            _badgeVaultState.TextColor = ThemeColors.TextSecondary;

            _swVaultEnabled = new ToggleSwitch();
            _swVaultEnabled.OnColor = ThemeColors.Emerald;
            _swVaultEnabled.OnHoverColor = ThemeColors.EmeraldHover;
            _swVaultEnabled.CheckedChanged += delegate { ToggleVaultMount(); };

            _lblVaultLetterCap = MakeCardTitle("DRIVE LETTER");
            _cbVaultLetter = new ComboBox();
            _cbVaultLetter.DropDownStyle = ComboBoxStyle.DropDownList;
            _cbVaultLetter.BackColor = ThemeColors.InputBg;
            _cbVaultLetter.ForeColor = ThemeColors.TextPrimary;
            _cbVaultLetter.FlatStyle = FlatStyle.Flat;
            _cbVaultLetter.Font = new Font("Consolas", 9.6f, FontStyle.Bold);
            _cbVaultLetter.SelectedIndexChanged += delegate { HandleVaultLetterChanged(); };

            _lblVaultPathCap = MakeCardTitle("STORAGE FOLDER ON PC");
            _vaultPathBox = MakeInputFrame(out _txtVaultPath, true);

            _btnVaultBrowse = new AccentButton();
            _btnVaultBrowse.Text = "Change...";
            _btnVaultBrowse.Icon = IconKind.Folder;
            _btnVaultBrowse.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultBrowse.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultBrowse.BorderColor = ThemeColors.Border;
            _btnVaultBrowse.CornerRadius = S(8);
            _btnVaultBrowse.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnVaultBrowse.Click += delegate { PickVaultFolder(); };

            _btnVaultOpenDrive = new AccentButton();
            _btnVaultOpenDrive.Text = "Open " + PhotoVaultEngine.GetEffectiveDriveLetter() + ":\\";
            _btnVaultOpenDrive.Icon = IconKind.Folder;
            _btnVaultOpenDrive.NormalColor = ThemeColors.Blue;
            _btnVaultOpenDrive.HoverColor = ThemeColors.BlueHover;
            _btnVaultOpenDrive.CornerRadius = S(8);
            _btnVaultOpenDrive.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnVaultOpenDrive.Click += delegate { PhotoVaultEngine.OpenDriveInExplorer(); };

            _btnVaultOpenGallery = new AccentButton();
            _btnVaultOpenGallery.Text = "Open Gallery";
            _btnVaultOpenGallery.Icon = IconKind.Image;
            _btnVaultOpenGallery.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultOpenGallery.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultOpenGallery.BorderColor = ThemeColors.Cyan;
            _btnVaultOpenGallery.CornerRadius = S(8);
            _btnVaultOpenGallery.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnVaultOpenGallery.Click += delegate { PhotoVaultEngine.OpenSmartGallery(); };

            _btnVaultImport = new AccentButton();
            _btnVaultImport.Text = "Import Folder";
            _btnVaultImport.Icon = IconKind.Download;
            _btnVaultImport.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultImport.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultImport.BorderColor = ThemeColors.Border;
            _btnVaultImport.CornerRadius = S(8);
            _btnVaultImport.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnVaultImport.Click += delegate { RunVaultImportFolder(); };

            _btnVaultRebuild = new AccentButton();
            _btnVaultRebuild.Text = "Rebuild Index";
            _btnVaultRebuild.Icon = IconKind.Refresh;
            _btnVaultRebuild.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultRebuild.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultRebuild.BorderColor = ThemeColors.Border;
            _btnVaultRebuild.CornerRadius = S(8);
            _btnVaultRebuild.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnVaultRebuild.Click += delegate { RunVaultRebuild(); };

            _lblVaultOpStatus = new Label();
            _lblVaultOpStatus.Text = "";
            _lblVaultOpStatus.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            _lblVaultOpStatus.ForeColor = ThemeColors.Cyan;
            _lblVaultOpStatus.AutoEllipsis = true;

            _cardVaultHero.Controls.Add(_lblVaultBadge);
            _cardVaultHero.Controls.Add(_lblVaultTitle);
            _cardVaultHero.Controls.Add(_lblVaultSub);
            _cardVaultHero.Controls.Add(_badgeVaultState);
            _cardVaultHero.Controls.Add(_swVaultEnabled);
            _cardVaultHero.Controls.Add(_lblVaultLetterCap);
            _cardVaultHero.Controls.Add(_cbVaultLetter);
            _cardVaultHero.Controls.Add(_lblVaultPathCap);
            _cardVaultHero.Controls.Add(_vaultPathBox);
            _cardVaultHero.Controls.Add(_btnVaultBrowse);
            _cardVaultHero.Controls.Add(_btnVaultOpenDrive);
            _cardVaultHero.Controls.Add(_btnVaultOpenGallery);
            _cardVaultHero.Controls.Add(_btnVaultImport);
            _cardVaultHero.Controls.Add(_btnVaultRebuild);
            _cardVaultHero.Controls.Add(_lblVaultOpStatus);

            // CARD 2: Vault Stats KPI Tiles
            _cardVaultStats = new ObsidianCard();
            Label vStatsHdr = MakeCardTitle("VAULT LIBRARY STATS");
            vStatsHdr.Name = "hdr";

            _vaultKpiGrid = new TableLayoutPanel();
            _vaultKpiGrid.ColumnCount = 4;
            _vaultKpiGrid.RowCount = 1;
            _vaultKpiGrid.BackColor = ThemeColors.CardBg;
            for (int c = 0; c < 4; c++) _vaultKpiGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));

            ProgressStrip unused1, unused2, unused3, unused4;
            ObsidianCard kPh = MakeKpiTile("PHOTOS", out _lblVaultKpiPhotos, out unused1, ThemeColors.Cyan, new Padding(0, 0, S(5), 0));
            ObsidianCard kVid = MakeKpiTile("VIDEOS", out _lblVaultKpiVideos, out unused2, ThemeColors.Blue, new Padding(S(4), 0, S(4), 0));
            ObsidianCard kSize = MakeKpiTile("VAULT SIZE", out _lblVaultKpiStorage, out unused3, ThemeColors.Emerald, new Padding(S(4), 0, S(4), 0));
            ObsidianCard kDup = MakeKpiTile("DUPS SKIPPED", out _lblVaultKpiDups, out unused4, ThemeColors.Violet, new Padding(S(5), 0, 0, 0));
            unused1.Visible = false; unused2.Visible = false; unused3.Visible = false; unused4.Visible = false;

            _vaultKpiGrid.Controls.Add(kPh, 0, 0);
            _vaultKpiGrid.Controls.Add(kVid, 1, 0);
            _vaultKpiGrid.Controls.Add(kSize, 2, 0);
            _vaultKpiGrid.Controls.Add(kDup, 3, 0);

            _lblVaultMeta = new Label();
            _lblVaultMeta.Text = "Last sync: Never  •  Hard links: Ready";
            _lblVaultMeta.Font = new Font("Segoe UI", 8.2f);
            _lblVaultMeta.ForeColor = ThemeColors.TextSecondary;
            _lblVaultMeta.AutoEllipsis = true;

            _cardVaultStats.Controls.Add(vStatsHdr);
            _cardVaultStats.Controls.Add(_vaultKpiGrid);
            _cardVaultStats.Controls.Add(_lblVaultMeta);

            // CARD 3: Persistence & Sync Options
            _cardVaultOpts = new ObsidianCard();
            Label vOptsHdr = MakeCardTitle("PERSISTENCE & AUTO-SYNC OPTIONS");
            vOptsHdr.Name = "hdr";
            _cardVaultOpts.Controls.Add(vOptsHdr);

            _vaultRows.Clear();
            _swVaultPersist = AddToggleRowRef(_cardVaultOpts, _vaultRows,
                "Keep drive mounted automatically on Windows boot",
                "Uses an independent startup script so Drive P: stays online even if PC Controller is uninstalled.",
                ThemeColors.Emerald, ThemeColors.EmeraldHover,
                delegate { PhotoVaultEngine.SetPersistOnBoot(_swVaultPersist.Checked); RefreshVaultUi(); });

            _swVaultVideos = AddToggleRowRef(_cardVaultOpts, _vaultRows,
                "Sync videos alongside photos",
                "When enabled, Android auto-backup also archives phone videos into your vault.",
                ThemeColors.Blue, ThemeColors.BlueHover,
                delegate { Program.Settings.vault_sync_videos = _swVaultVideos.Checked; Program.Settings.Save(); });

            _lblVaultDosTitle = new Label();
            _lblVaultDosTitle.Text = "System-Wide Permanent DOS Device (Admin)";
            _lblVaultDosTitle.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
            _lblVaultDosTitle.ForeColor = ThemeColors.TextPrimary;

            _lblVaultDosDesc = new Label();
            _lblVaultDosDesc.Text = "Registers the drive in HKLM DOS Devices so elevated apps & Explorer see it immediately at boot.";
            _lblVaultDosDesc.Font = new Font("Segoe UI", 8.1f);
            _lblVaultDosDesc.ForeColor = ThemeColors.TextSecondary;
            _lblVaultDosDesc.AutoEllipsis = true;

            _badgeVaultDos = new StatusBadge();
            _badgeVaultDos.Text = "OPTIONAL";
            _badgeVaultDos.TintColor = ThemeColors.TextMuted;
            _badgeVaultDos.TextColor = ThemeColors.TextSecondary;

            _btnVaultDos = new AccentButton();
            _btnVaultDos.Text = "Register Drive";
            _btnVaultDos.Icon = IconKind.Shield;
            _btnVaultDos.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultDos.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultDos.BorderColor = ThemeColors.Border;
            _btnVaultDos.CornerRadius = S(8);
            _btnVaultDos.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            _btnVaultDos.Click += delegate
            {
                string err;
                if (PhotoVaultEngine.EnableSystemWideDosDevice(out err))
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "vault_syswide", kind = "success", title = "Permanent Drive Registered",
                        subtitle = PhotoVaultEngine.GetEffectiveDriveLetter() + ": registered in Windows DOS Devices.",
                        badge = "ACTIVE", duration_ms = 4200, sound = "done", force_show = true
                    });
                    RefreshVaultUi();
                }
                else
                {
                    MessageBox.Show(this, "Could not register system-wide drive:\n" + err, "Photo Vault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };

            _cardVaultOpts.Controls.Add(_lblVaultDosTitle);
            _cardVaultOpts.Controls.Add(_lblVaultDosDesc);
            _cardVaultOpts.Controls.Add(_badgeVaultDos);
            _cardVaultOpts.Controls.Add(_btnVaultDos);

            _vaultScroll.Controls.Add(_cardVaultHero);
            _vaultScroll.Controls.Add(_cardVaultStats);
            _vaultScroll.Controls.Add(_cardVaultOpts);
            _vaultScroll.Resize += delegate { LayoutVaultPage(); };
            LayoutVaultPage();
            return _vaultScroll;
        }

        private void LayoutVaultPage()
        {
            if (_vaultScroll == null || _cardVaultHero == null) return;
            int scrollPad = SystemInformation.VerticalScrollBarWidth + S(8);
            int w = Math.Max(S(520), _vaultScroll.ClientSize.Width - scrollPad);
            int pad = S(20);
            int innerW = w - pad * 2;
            int y = 0;

            _vaultScroll.SuspendLayout();

            // Hero Card
            _lblVaultBadge.Location = new Point(pad, S(18));
            _lblVaultBadge.Size = new Size(S(52), S(50));
            int swW = _swVaultEnabled.Width;
            int badgeW = S(88);
            int titleW = Math.Max(S(160), innerW - S(66) - badgeW - swW - S(22));
            _lblVaultTitle.Location = new Point(pad + S(64), S(18));
            _lblVaultTitle.Size = new Size(titleW, S(24));
            _lblVaultSub.Location = new Point(pad + S(64), S(43));
            _lblVaultSub.Size = new Size(Math.Max(S(180), innerW - S(66) - swW - S(16)), S(20));
            _badgeVaultState.Location = new Point(w - pad - swW - S(12) - badgeW, S(21));
            _badgeVaultState.Size = new Size(badgeW, S(21));
            _swVaultEnabled.Location = new Point(w - pad - swW, S(20));

            _lblVaultLetterCap.Location = new Point(pad, S(84));
            _lblVaultLetterCap.Size = new Size(S(96), S(16));
            _cbVaultLetter.Location = new Point(pad, S(102));
            _cbVaultLetter.Size = new Size(S(82), S(30));

            int pathX = pad + S(98);
            int browseW = S(106);
            int pathW = Math.Max(S(180), w - pad - browseW - S(10) - pathX);
            _lblVaultPathCap.Location = new Point(pathX, S(84));
            _lblVaultPathCap.Size = new Size(pathW, S(16));
            _vaultPathBox.Location = new Point(pathX, S(102));
            _vaultPathBox.Size = new Size(pathW, S(34));
            _btnVaultBrowse.Location = new Point(w - pad - browseW, S(102));
            _btnVaultBrowse.Size = new Size(browseW, S(34));

            int bx = pad;
            int by = S(150);
            int bw = Math.Max(S(116), (innerW - S(30)) / 4);
            _btnVaultOpenDrive.Location = new Point(bx, by); _btnVaultOpenDrive.Size = new Size(bw, S(36)); bx += bw + S(10);
            _btnVaultOpenGallery.Location = new Point(bx, by); _btnVaultOpenGallery.Size = new Size(bw, S(36)); bx += bw + S(10);
            _btnVaultImport.Location = new Point(bx, by); _btnVaultImport.Size = new Size(bw, S(36)); bx += bw + S(10);
            _btnVaultRebuild.Location = new Point(bx, by); _btnVaultRebuild.Size = new Size(w - pad - bx, S(36));

            _lblVaultOpStatus.Location = new Point(pad, S(194));
            _lblVaultOpStatus.Size = new Size(innerW, S(18));

            _cardVaultHero.Location = new Point(0, y);
            _cardVaultHero.Size = new Size(w, S(222));
            y += _cardVaultHero.Height + S(14);

            // Stats Card
            Control sh = _cardVaultStats.Controls["hdr"];
            if (sh != null) { sh.Location = new Point(pad, S(16)); sh.Size = new Size(S(260), S(16)); }
            _vaultKpiGrid.Location = new Point(pad, S(40));
            _vaultKpiGrid.Size = new Size(innerW, S(60));
            _lblVaultMeta.Location = new Point(pad, S(108));
            _lblVaultMeta.Size = new Size(innerW, S(20));
            _cardVaultStats.Location = new Point(0, y);
            _cardVaultStats.Size = new Size(w, S(142));
            y += _cardVaultStats.Height + S(14);

            // Persistence & Options Card
            Control oh = _cardVaultOpts.Controls["hdr"];
            if (oh != null) { oh.Location = new Point(pad, S(16)); oh.Size = new Size(S(320), S(16)); }
            int ry = S(44);
            for (int i = 0; i < _vaultRows.Count; i++)
            {
                LayoutToggleRow(_vaultRows[i], pad, w, ry);
                ry += S(56);
            }
            int dbw = S(132);
            int dbgW = S(96);
            int dtw = Math.Max(S(180), innerW - dbw - dbgW - S(24));
            _lblVaultDosTitle.Location = new Point(pad, ry + S(4));
            _lblVaultDosTitle.Size = new Size(dtw, S(20));
            _lblVaultDosDesc.Location = new Point(pad, ry + S(25));
            _lblVaultDosDesc.Size = new Size(dtw, S(18));
            _badgeVaultDos.Location = new Point(w - pad - dbw - S(10) - dbgW, ry + S(12));
            _badgeVaultDos.Size = new Size(dbgW, S(22));
            _btnVaultDos.Location = new Point(w - pad - dbw, ry + S(6));
            _btnVaultDos.Size = new Size(dbw, S(34));
            _cardVaultOpts.Location = new Point(0, y);
            _cardVaultOpts.Size = new Size(w, ry + S(60));
            y += _cardVaultOpts.Height + S(16);

            _vaultScroll.AutoScrollMinSize = new Size(0, y);
            _vaultScroll.ResumeLayout();
        }

        private void HandleVaultChanged()
        {
            if (!IsDisposed && IsHandleCreated)
            {
                try { BeginInvoke((MethodInvoker)delegate { RefreshVaultUi(); }); } catch { }
            }
        }

        private bool _updatingVaultUi = false;

        private void RefreshVaultUi()
        {
            if (_cardVaultHero == null || _updatingVaultUi) return;
            _updatingVaultUi = true;
            try
            {
                VaultStats st = PhotoVaultEngine.GetStats();
                string letter = st.DriveLetter;

                if (_navButtons != null && _navButtons.Length > 3)
                {
                    _navButtons[3].Text = "Photo Vault (" + letter + ":)";
                    _navButtons[3].Invalidate();
                }

                _lblVaultBadge.Text = letter + ":";
                _lblVaultBadge.ForeColor = st.IsMounted ? ThemeColors.Emerald : ThemeColors.Cyan;
                _lblVaultTitle.Text = "Phone Photos Vault (" + letter + ":)";
                _btnVaultOpenDrive.Text = "Open " + letter + ":\\";
                _txtVaultPath.Text = st.VaultPath;

                _badgeVaultState.Text = st.IsMounted ? "MOUNTED" : (st.Enabled ? "UNMOUNTED" : "OFFLINE");
                _badgeVaultState.TintColor = st.IsMounted ? ThemeColors.Emerald : (st.Enabled ? ThemeColors.Amber : ThemeColors.TextMuted);
                _badgeVaultState.TextColor = st.IsMounted ? ThemeColors.Emerald : (st.Enabled ? ThemeColors.Amber : ThemeColors.TextSecondary);
                _badgeVaultState.Invalidate();

                _swVaultEnabled.SetCheckedSilent(st.Enabled && st.IsMounted);
                _swVaultPersist.SetCheckedSilent(st.PersistEnabled);
                _swVaultVideos.SetCheckedSilent(Program.Settings.vault_sync_videos);

                _badgeVaultDos.Text = st.IsSystemWidePersistent ? "REGISTERED" : "OPTIONAL";
                _badgeVaultDos.TintColor = st.IsSystemWidePersistent ? ThemeColors.Emerald : ThemeColors.TextMuted;
                _badgeVaultDos.TextColor = st.IsSystemWidePersistent ? ThemeColors.Emerald : ThemeColors.TextSecondary;
                _badgeVaultDos.Invalidate();

                List<string> avail = PhotoVaultEngine.GetAvailableDriveLetters(letter);
                _cbVaultLetter.Items.Clear();
                for (int i = 0; i < avail.Count; i++) _cbVaultLetter.Items.Add(avail[i] + ":");
                int sel = avail.IndexOf(letter);
                if (sel >= 0) _cbVaultLetter.SelectedIndex = sel;

                _lblVaultKpiPhotos.Text = st.PhotoCount.ToString();
                _lblVaultKpiVideos.Text = st.VideoCount.ToString();
                _lblVaultKpiStorage.Text = FileBrowserEngine.FormatSize(st.TotalBytes);
                _lblVaultKpiDups.Text = st.DuplicatesSkipped.ToString();

                string last = string.IsNullOrEmpty(st.LastSync) ? "Never" : st.LastSync;
                string free = st.FreeBytes > 0 ? FileBrowserEngine.FormatSize(st.FreeBytes) + " free" : "Unknown";
                _lblVaultMeta.Text = string.Format("Last sync: {0}  •  Disk space: {1}  •  Hard links: {2}",
                    last, free, st.HardLinksSupported ? "Enabled (0% extra copy)" : "Fallback copy");
            }
            catch { }
            finally { _updatingVaultUi = false; }
        }

        private void ToggleVaultMount()
        {
            if (_updatingVaultUi) return;
            string letter = PhotoVaultEngine.GetEffectiveDriveLetter();
            string path = PhotoVaultEngine.GetEffectiveVaultPath();
            string err;
            if (_swVaultEnabled.Checked)
            {
                if (!PhotoVaultEngine.EnableDrive(letter, path, _swVaultPersist.Checked, out err))
                {
                    MessageBox.Show(this, "Could not mount Drive " + letter + ":\n" + err, "Photo Vault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else
            {
                PhotoVaultEngine.DisableDrive(true, out err);
            }
            RefreshVaultUi();
        }

        private void HandleVaultLetterChanged()
        {
            if (_updatingVaultUi || _cbVaultLetter.SelectedItem == null) return;
            string picked = _cbVaultLetter.SelectedItem.ToString().Replace(":", "").Trim();
            string cur = PhotoVaultEngine.GetEffectiveDriveLetter();
            if (string.IsNullOrEmpty(picked) || picked == cur) return;

            if (Program.Settings.vault_enabled && PhotoVaultEngine.IsVaultMountedAt(cur, PhotoVaultEngine.GetEffectiveVaultPath()))
            {
                string err;
                if (!PhotoVaultEngine.EnableDrive(picked, PhotoVaultEngine.GetEffectiveVaultPath(), _swVaultPersist.Checked, out err))
                {
                    MessageBox.Show(this, "Could not move vault to " + picked + ":\n" + err, "Photo Vault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    RefreshVaultUi();
                    return;
                }
            }
            else
            {
                Program.Settings.vault_drive_letter = picked;
                Program.Settings.Save();
            }
            RefreshVaultUi();
        }

        private void PickVaultFolder()
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.SelectedPath = PhotoVaultEngine.GetEffectiveVaultPath();
                fbd.Description = "Choose where your Phone Photos Vault is stored on this PC:";
                if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath)) return;
                string chosen = fbd.SelectedPath;
                if (Program.Settings.vault_enabled)
                {
                    string letter = PhotoVaultEngine.GetEffectiveDriveLetter();
                    string oldPath = PhotoVaultEngine.GetEffectiveVaultPath();
                    string ignored, err, restoreErr;
                    PhotoVaultEngine.DisableDrive(false, out ignored);
                    if (!PhotoVaultEngine.EnableDrive(letter, chosen, _swVaultPersist.Checked, out err))
                    {
                        PhotoVaultEngine.EnableDrive(letter, oldPath, _swVaultPersist.Checked, out restoreErr);
                        MessageBox.Show(this, "Failed to switch vault folder:\n" + err, "Photo Vault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
                else
                {
                    Program.Settings.vault_path = chosen;
                    Program.Settings.Save();
                    PhotoVaultEngine.EnsureVaultStructure(chosen);
                }
                RefreshVaultUi();
            }
        }

        private void RunVaultImportFolder()
        {
            if (_vaultBusy) return;
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "Select a folder of existing photos/videos to import & deduplicate into your Vault:";
                if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath)) return;
                string src = fbd.SelectedPath;
                _vaultBusy = true;
                _btnVaultImport.Enabled = false;
                _btnVaultRebuild.Enabled = false;
                _lblVaultOpStatus.Text = "Scanning folder for media...";

                PhotoVaultEngine.ImportFolderAsync(
                    src,
                    delegate(int done, int total, string cur)
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            try { BeginInvoke((MethodInvoker)delegate { _lblVaultOpStatus.Text = string.Format("Importing {0}/{1}: {2}", done, total, cur); }); } catch { }
                        }
                    },
                    delegate(int added, int dups)
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            try
                            {
                                BeginInvoke((MethodInvoker)delegate
                                {
                                    _vaultBusy = false;
                                    _btnVaultImport.Enabled = true;
                                    _btnVaultRebuild.Enabled = true;
                                    _lblVaultOpStatus.Text = string.Format("Import complete: {0} added, {1} duplicate(s) skipped.", added, dups);
                                    RefreshVaultUi();
                                });
                            }
                            catch { }
                        }
                    });
            }
        }

        private void RunVaultRebuild()
        {
            if (_vaultBusy) return;
            _vaultBusy = true;
            _btnVaultImport.Enabled = false;
            _btnVaultRebuild.Enabled = false;
            _lblVaultOpStatus.Text = "Rebuilding timeline, albums & offline Gallery.html...";

            PhotoVaultEngine.RebuildAndOrganizeAsync(
                delegate(string status)
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try { BeginInvoke((MethodInvoker)delegate { _lblVaultOpStatus.Text = status; }); } catch { }
                    }
                },
                delegate(VaultStats st)
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                _vaultBusy = false;
                                _btnVaultImport.Enabled = true;
                                _btnVaultRebuild.Enabled = true;
                                _lblVaultOpStatus.Text = string.Format("Vault organized: {0} photos, {1} videos.", st.PhotoCount, st.VideoCount);
                                RefreshVaultUi();
                            });
                        }
                        catch { }
                    }
                });
        }

        // ==================== PAGE 4: ACTIVITY LOG ====================
        private Panel BuildActivityPage()
        {
            Panel page = new Panel();
            page.BackColor = ThemeColors.WindowBg;

            ObsidianCard toolbar = new ObsidianCard();
            toolbar.Dock = DockStyle.Top;
            toolbar.Height = S(54);

            TableLayoutPanel tb = new TableLayoutPanel();
            tb.Dock = DockStyle.Fill;
            tb.ColumnCount = 2;
            tb.Padding = new Padding(S(14), S(10), S(14), S(10));
            tb.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            tb.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            FlowLayoutPanel filters = new FlowLayoutPanel();
            filters.Dock = DockStyle.Fill;
            filters.WrapContents = false;
            filters.BackColor = ThemeColors.CardBg;

            string[] filterNames = new string[] { "ALL", "CMD", "TRANSFER", "AUTH", "DND", "SYSTEM" };
            int[] filterWidths = new int[] { 48, 52, 76, 54, 48, 66 };
            _logFilterButtons = new AccentButton[filterNames.Length];
            for (int i = 0; i < filterNames.Length; i++)
            {
                string fKey = filterNames[i];
                AccentButton fb = new AccentButton();
                fb.Text = fKey;
                fb.Size = new Size(S(filterWidths[i]), S(30));
                fb.Margin = new Padding(0, S(1), S(5), 0);
                fb.CornerRadius = S(7);
                fb.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
                fb.Click += delegate { SetLogFilter(fKey); };
                _logFilterButtons[i] = fb;
                filters.Controls.Add(fb);
            }

            FlowLayoutPanel tools = new FlowLayoutPanel();
            tools.AutoSize = true;
            tools.WrapContents = false;
            tools.BackColor = ThemeColors.CardBg;

            AccentButton btnCopyLogs = new AccentButton();
            btnCopyLogs.Text = "Copy";
            btnCopyLogs.Icon = IconKind.Copy;
            btnCopyLogs.NormalColor = ThemeColors.SurfaceButton;
            btnCopyLogs.HoverColor = ThemeColors.SurfaceButtonHover;
            btnCopyLogs.BorderColor = ThemeColors.Border;
            btnCopyLogs.Size = new Size(S(72), S(30));
            btnCopyLogs.Margin = new Padding(0, S(1), S(5), 0);
            btnCopyLogs.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            btnCopyLogs.Click += delegate
            {
                if (_txtLogs != null && !string.IsNullOrEmpty(_txtLogs.Text))
                    ClipboardManagerService.SetWindowsClipboard(_txtLogs.Text);
            };

            AccentButton btnOpenLogFile = new AccentButton();
            btnOpenLogFile.Text = "File";
            btnOpenLogFile.Icon = IconKind.Folder;
            btnOpenLogFile.NormalColor = ThemeColors.SurfaceButton;
            btnOpenLogFile.HoverColor = ThemeColors.SurfaceButtonHover;
            btnOpenLogFile.BorderColor = ThemeColors.Border;
            btnOpenLogFile.Size = new Size(S(70), S(30));
            btnOpenLogFile.Margin = new Padding(0, S(1), S(5), 0);
            btnOpenLogFile.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            btnOpenLogFile.Click += delegate
            {
                try { if (!File.Exists(AppPaths.LogFile)) File.WriteAllText(AppPaths.LogFile, ""); Process.Start("notepad.exe", AppPaths.LogFile); } catch { }
            };

            AccentButton btnClearLogs = new AccentButton();
            btnClearLogs.Text = "Clear";
            btnClearLogs.Icon = IconKind.Trash;
            btnClearLogs.NormalColor = ThemeColors.SurfaceButton;
            btnClearLogs.HoverColor = Color.FromArgb(60, 26, 38);
            btnClearLogs.BorderColor = ThemeColors.Border;
            btnClearLogs.TextColor = Color.FromArgb(253, 164, 175);
            btnClearLogs.Size = new Size(S(74), S(30));
            btnClearLogs.Margin = new Padding(0, S(1), 0, 0);
            btnClearLogs.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            btnClearLogs.Click += delegate
            {
                AppLogger.ClearLogs();
                ReloadLogsDisplay();
            };

            tools.Controls.Add(btnCopyLogs);
            tools.Controls.Add(btnOpenLogFile);
            tools.Controls.Add(btnClearLogs);

            tb.Controls.Add(filters, 0, 0);
            tb.Controls.Add(tools, 1, 0);
            toolbar.Controls.Add(tb);

            Panel gap = new Panel { Dock = DockStyle.Top, Height = S(12), BackColor = ThemeColors.WindowBg };

            ObsidianCard consoleWrap = new ObsidianCard();
            consoleWrap.Dock = DockStyle.Fill;
            consoleWrap.CardFill = ThemeColors.InputBg;
            consoleWrap.Padding = new Padding(S(14), S(12), S(14), S(12));

            _txtLogs = new RichTextBox();
            _txtLogs.ReadOnly = true;
            _txtLogs.BorderStyle = BorderStyle.None;
            _txtLogs.BackColor = ThemeColors.InputBg;
            _txtLogs.ForeColor = ThemeColors.TextSecondary;
            _txtLogs.Font = new Font("Consolas", 8.8f);
            _txtLogs.Dock = DockStyle.Fill;
            _txtLogs.DetectUrls = false;
            NativeUi.ApplyDarkScrollbars(_txtLogs);
            consoleWrap.Controls.Add(_txtLogs);

            page.Controls.Add(consoleWrap);
            page.Controls.Add(gap);
            page.Controls.Add(toolbar);

            UpdateFilterButtonStyles();
            return page;
        }

        // ==================== PAGE 4: SETTINGS ====================
        private Panel BuildSettingsPage()
        {
            _settingsScroll = new Panel();
            _settingsScroll.BackColor = ThemeColors.WindowBg;
            _settingsScroll.AutoScroll = true;
            NativeUi.ApplyDarkScrollbars(_settingsScroll);

            // CARD 1: Auto-Updater
            _cardUpdate = new ObsidianCard();
            _cardUpdate.TopHighlight = true;

            Label lblUpHdr = MakeCardTitle("SOFTWARE UPDATES");
            lblUpHdr.Name = "hdr";

            _badgeUpdateMode = new StatusBadge();
            _badgeUpdateMode.Text = UpdateManager.IsInstalledViaSetup() ? "INSTALLED" : "PORTABLE";
            _badgeUpdateMode.TintColor = ThemeColors.Cyan;
            _badgeUpdateMode.TextColor = ThemeColors.Cyan;

            _badgeAutoUpdate = new StatusBadge();
            _badgeAutoUpdate.Text = "AUTO ON";
            _badgeAutoUpdate.TintColor = ThemeColors.Emerald;
            _badgeAutoUpdate.TextColor = ThemeColors.Emerald;

            _lblUpdateStatus = new Label();
            _lblUpdateStatus.Text = string.Format("PC Controller v{0}  •  Ready to check GitHub Releases.", AppPaths.Version);
            _lblUpdateStatus.Font = new Font("Segoe UI", 9.8f, FontStyle.Bold);
            _lblUpdateStatus.ForeColor = ThemeColors.TextPrimary;
            _lblUpdateStatus.AutoEllipsis = true;

            _lblUpdateNotes = new Label();
            _lblUpdateNotes.Text = UpdateManager.IsInstalledViaSetup()
                ? "Silent in-place upgrade via PCControllerSetup.exe — keeps your paired devices and settings."
                : "Portable in-place upgrade via PCController-Portable.zip — preserves all config files.";
            _lblUpdateNotes.Font = new Font("Segoe UI", 8.4f);
            _lblUpdateNotes.ForeColor = ThemeColors.TextSecondary;

            _barUpdate = new ProgressStrip();
            _barUpdate.FillColor = ThemeColors.Emerald;

            _updateRows.Clear();
            _swAutoUpdate = AddToggleRowRef(_cardUpdate, _updateRows,
                "Auto-Update (100% Automatic)",
                "Downloads, verifies integrity (MZ/PK), installs & restarts silently every 30 min — waits for active transfers.",
                ThemeColors.Emerald, ThemeColors.EmeraldHover,
                delegate { Program.SetAutoUpdateMode(_swAutoUpdate.Checked, "Settings toggle"); });

            _btnAutoUpdateToggle = new AccentButton();
            _btnAutoUpdateToggle.Text = "Auto-Update: ON";
            _btnAutoUpdateToggle.Icon = IconKind.Sparkle;
            _btnAutoUpdateToggle.NormalColor = ThemeColors.Emerald;
            _btnAutoUpdateToggle.HoverColor = ThemeColors.EmeraldHover;
            _btnAutoUpdateToggle.CornerRadius = S(8);
            _btnAutoUpdateToggle.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            _btnAutoUpdateToggle.Click += delegate { Program.SetAutoUpdateMode(!Program.Settings.auto_update, "Auto-Update button"); };

            _btnCheckUpdate = new AccentButton();
            _btnCheckUpdate.Text = "Check for Updates";
            _btnCheckUpdate.Icon = IconKind.Refresh;
            _btnCheckUpdate.NormalColor = ThemeColors.Blue;
            _btnCheckUpdate.HoverColor = ThemeColors.BlueHover;
            _btnCheckUpdate.CornerRadius = S(8);
            _btnCheckUpdate.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            _btnCheckUpdate.Click += delegate { RunUpdateCheckInteractive(); };

            _btnInstallUpdate = new AccentButton();
            _btnInstallUpdate.Text = "Install Update";
            _btnInstallUpdate.Icon = IconKind.Download;
            _btnInstallUpdate.NormalColor = ThemeColors.Emerald;
            _btnInstallUpdate.HoverColor = ThemeColors.EmeraldHover;
            _btnInstallUpdate.CornerRadius = S(8);
            _btnInstallUpdate.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            _btnInstallUpdate.Enabled = false;
            _btnInstallUpdate.Click += delegate { StartInteractiveUpdateDownload(); };

            _cardUpdate.Controls.Add(lblUpHdr);
            _cardUpdate.Controls.Add(_badgeAutoUpdate);
            _cardUpdate.Controls.Add(_badgeUpdateMode);
            _cardUpdate.Controls.Add(_lblUpdateStatus);
            _cardUpdate.Controls.Add(_lblUpdateNotes);
            _cardUpdate.Controls.Add(_barUpdate);
            _cardUpdate.Controls.Add(_btnAutoUpdateToggle);
            _cardUpdate.Controls.Add(_btnCheckUpdate);
            _cardUpdate.Controls.Add(_btnInstallUpdate);

            // CARD 2: Focus & Notifications (DND)
            _cardFocus = new ObsidianCard();
            Label lblFocusHdr = MakeCardTitle("FOCUS MODE & NOTIFICATIONS (DND)");
            lblFocusHdr.Name = "hdr";
            _cardFocus.Controls.Add(lblFocusHdr);

            _focusRows.Clear();
            _swDnd = AddToggleRowRef(_cardFocus, _focusRows,
                "Focus Mode / Do Not Disturb (DND)",
                "Silences ALL sounds and hides ALL bottom floating sync, transfer & clipboard overlays while studying.",
                ThemeColors.Violet, ThemeColors.VioletHover,
                delegate { Program.SetDndMode(_swDnd.Checked, "Settings toggle"); });

            _swDndAllowErrors = AddToggleRowRef(_cardFocus, _focusRows,
                "Allow critical error popups during DND",
                "Off by default — keep off for zero interruptions even if a transfer fails.",
                ThemeColors.Amber, Color.FromArgb(217, 119, 6),
                delegate
                {
                    Program.Settings.dnd_allow_errors = _swDndAllowErrors.Checked;
                    Program.Settings.Save();
                });

            _swSounds = AddToggleRowRef(_cardFocus, _focusRows,
                "Play subtle notification chimes",
                "Soft synthesized audio cues when DND is turned off.",
                ThemeColors.Emerald, ThemeColors.EmeraldHover,
                delegate
                {
                    Program.Settings.sounds_enabled = _swSounds.Checked;
                    Program.Settings.Save();
                    if (Program.Tray != null) Program.Tray.SyncChecks();
                });

            _btnDismissToasts = new AccentButton();
            _btnDismissToasts.Text = "Dismiss Active Popups";
            _btnDismissToasts.Icon = IconKind.Trash;
            _btnDismissToasts.NormalColor = ThemeColors.SurfaceButton;
            _btnDismissToasts.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnDismissToasts.BorderColor = ThemeColors.Border;
            _btnDismissToasts.CornerRadius = S(8);
            _btnDismissToasts.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            _btnDismissToasts.Click += delegate { ToastManager.DismissAll(); };

            _btnPreviewToast = new AccentButton();
            _btnPreviewToast.Text = "Preview Glass Toast";
            _btnPreviewToast.Icon = IconKind.Sparkle;
            _btnPreviewToast.NormalColor = ThemeColors.SurfaceButton;
            _btnPreviewToast.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnPreviewToast.BorderColor = ThemeColors.Cyan;
            _btnPreviewToast.CornerRadius = S(8);
            _btnPreviewToast.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            _btnPreviewToast.Click += delegate
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "settings_preview_" + DateTime.UtcNow.Ticks,
                    kind = "success",
                    title = "Glass Toast Preview",
                    subtitle = Program.Settings.silent_mode ? "Manual preview — DND still blocks all background sync popups." : "Background alerts will look like this.",
                    badge = Program.Settings.silent_mode ? "DND ON" : "READY",
                    progress = 100,
                    duration_ms = 3800,
                    sound = "done",
                    force_show = true
                });
            };

            _cardFocus.Controls.Add(_btnDismissToasts);
            _cardFocus.Controls.Add(_btnPreviewToast);

            // CARD 3: Windows Integration & Startup
            _cardIntegration = new ObsidianCard();
            Label lblIntHdr = MakeCardTitle("WINDOWS INTEGRATION & STARTUP");
            lblIntHdr.Name = "hdr";
            _cardIntegration.Controls.Add(lblIntHdr);

            _integrationRows.Clear();
            _swAutostart = AddToggleRowRef(_cardIntegration, _integrationRows,
                "Launch automatically when Windows starts",
                "Adds PC Controller to HKCU Run so it is always ready on your Wi-Fi.",
                ThemeColors.Emerald, ThemeColors.EmeraldHover,
                delegate
                {
                    bool ok = StartupManager.SetAutoStart(_swAutostart.Checked);
                    if (!ok) _swAutostart.SetCheckedSilent(StartupManager.IsAutoStartEnabled());
                });

            _swStartMinimized = AddToggleRowRef(_cardIntegration, _integrationRows,
                "Start silently minimized to System Tray",
                "Avoids opening this window on sign-in.",
                ThemeColors.Emerald, ThemeColors.EmeraldHover,
                delegate
                {
                    Program.Settings.start_minimized = _swStartMinimized.Checked;
                    Program.Settings.Save();
                });

            _swExplorerShare = AddToggleRowRef(_cardIntegration, _integrationRows,
                "Explorer 'Send to Phone' right-click & Send-To menu",
                "Adds quick send actions for files and folders in Windows Explorer.",
                ThemeColors.Emerald, ThemeColors.EmeraldHover,
                delegate
                {
                    bool ok = StartupManager.SetExplorerShareIntegration(_swExplorerShare.Checked);
                    if (!ok) _swExplorerShare.SetCheckedSilent(StartupManager.IsExplorerShareIntegrationEnabled());
                });

            _swAutoCheckUpdates = AddToggleRowRef(_cardIntegration, _integrationRows,
                "Check for updates on launch (notify when Auto-Update is OFF)",
                "Shows a silent toast if a newer version exists (suppressed during DND).",
                ThemeColors.Emerald, ThemeColors.EmeraldHover,
                delegate
                {
                    Program.Settings.auto_check_updates = _swAutoCheckUpdates.Checked;
                    Program.Settings.Save();
                });

            // Win11 native Share Target row
            _lblWin11RowTitle = new Label();
            _lblWin11RowTitle.Text = "Windows 11 Native Share Target (MSIX)";
            _lblWin11RowTitle.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
            _lblWin11RowTitle.ForeColor = ThemeColors.TextPrimary;

            _lblWin11RowDesc = new Label();
            _lblWin11RowDesc.Text = "Adds 'PC Controller' inside Windows 11's native Share flyout (~150 KB C++/WinRT).";
            _lblWin11RowDesc.Font = new Font("Segoe UI", 8.1f);
            _lblWin11RowDesc.ForeColor = ThemeColors.TextSecondary;
            _lblWin11RowDesc.AutoEllipsis = true;

            _badgeWin11Share = new StatusBadge();
            _badgeWin11Share.Text = "CHECKING";

            _btnWin11Share = new AccentButton();
            _btnWin11Share.Text = "Enable Share";
            _btnWin11Share.Icon = IconKind.Share;
            _btnWin11Share.NormalColor = ThemeColors.SurfaceButton;
            _btnWin11Share.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnWin11Share.BorderColor = ThemeColors.Border;
            _btnWin11Share.CornerRadius = S(8);
            _btnWin11Share.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnWin11Share.Click += delegate { RunWin11ShareHelper(); };

            _cardIntegration.Controls.Add(_lblWin11RowTitle);
            _cardIntegration.Controls.Add(_lblWin11RowDesc);
            _cardIntegration.Controls.Add(_badgeWin11Share);
            _cardIntegration.Controls.Add(_btnWin11Share);

            // CARD 4: Network & Data
            _cardNetwork = new ObsidianCard();
            Label lblNetHdr = MakeCardTitle("NETWORK, PORTS & STORAGE");
            lblNetHdr.Name = "hdr";

            _lblPortsTitle = new Label();
            _lblPortsTitle.Text = "Server Listening Ports";
            _lblPortsTitle.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
            _lblPortsTitle.ForeColor = ThemeColors.TextPrimary;

            _lblTcpSub = new Label();
            _lblTcpSub.Text = "HTTP TCP";
            _lblTcpSub.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            _lblTcpSub.ForeColor = ThemeColors.TextMuted;

            _lblUdpSub = new Label();
            _lblUdpSub.Text = "UDP Discovery";
            _lblUdpSub.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            _lblUdpSub.ForeColor = ThemeColors.TextMuted;

            _portBox = MakeInputFrame(out _txtPort, false);
            _udpBox = MakeInputFrame(out _txtDiscoveryPort, false);

            _btnSavePorts = new AccentButton();
            _btnSavePorts.Text = "Save & Restart Server";
            _btnSavePorts.Icon = IconKind.Refresh;
            _btnSavePorts.NormalColor = ThemeColors.Blue;
            _btnSavePorts.HoverColor = ThemeColors.BlueHover;
            _btnSavePorts.CornerRadius = S(8);
            _btnSavePorts.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            _btnSavePorts.Click += delegate
            {
                int tcp, udp;
                if (!int.TryParse(_txtPort.Text.Trim(), out tcp) || tcp < 1024 || tcp > 65535 ||
                    !int.TryParse(_txtDiscoveryPort.Text.Trim(), out udp) || udp < 1024 || udp > 65535)
                {
                    MessageBox.Show(this, "Enter valid port numbers between 1024 and 65535.", "Invalid Port", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Program.Settings.port = tcp;
                Program.Settings.discovery_port = udp;
                Program.Settings.Save();
                Program.RestartServer();
                if (_activeTabIndex == 0)
                    _lblHeaderSubtitle.Text = "Connected desktop hub • Auto-discovery on UDP " + Program.Settings.discovery_port;
            };

            _btnFw = new AccentButton();
            _btnFw.Text = "Configure Firewall";
            _btnFw.Icon = IconKind.Shield;
            _btnFw.NormalColor = ThemeColors.SurfaceButton;
            _btnFw.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnFw.BorderColor = ThemeColors.Border;
            _btnFw.CornerRadius = S(8);
            _btnFw.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            _btnFw.Click += delegate { RunFirewallHelper(); };

            _btnOpenData = new AccentButton();
            _btnOpenData.Text = "Open App Data";
            _btnOpenData.Icon = IconKind.Folder;
            _btnOpenData.NormalColor = ThemeColors.SurfaceButton;
            _btnOpenData.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnOpenData.BorderColor = ThemeColors.Border;
            _btnOpenData.CornerRadius = S(8);
            _btnOpenData.Font = new Font("Segoe UI", 8.4f, FontStyle.Bold);
            _btnOpenData.Click += delegate { try { Process.Start("explorer.exe", AppPaths.DataDir); } catch { } };

            _cardNetwork.Controls.Add(lblNetHdr);

            _badgeBluetooth = new StatusBadge();
            _badgeBluetooth.Text = "BT READY";
            _badgeBluetooth.TintColor = ThemeColors.Cyan;
            _badgeBluetooth.TextColor = ThemeColors.Cyan;
            _cardNetwork.Controls.Add(_badgeBluetooth);

            _networkRows.Clear();
            _swBluetooth = AddToggleRowRef(_cardNetwork, _networkRows,
                "Bluetooth Direct Server (Router-Free RFCOMM)",
                "Allows paired Android phones to connect directly over Bluetooth with Wi-Fi OFF — zero router or firewall needed.",
                ThemeColors.Cyan, ThemeColors.BlueHover,
                delegate { Program.SetBluetoothEnabled(_swBluetooth.Checked, "Settings toggle"); });

            _lblBtDetail = new Label();
            _lblBtDetail.Text = "Bluetooth RFCOMM: Starting...";
            _lblBtDetail.Font = new Font("Consolas", 8.2f);
            _lblBtDetail.ForeColor = ThemeColors.TextSecondary;
            _lblBtDetail.AutoEllipsis = true;
            _cardNetwork.Controls.Add(_lblBtDetail);

            _cardNetwork.Controls.Add(_lblPortsTitle);
            _cardNetwork.Controls.Add(_lblTcpSub);
            _cardNetwork.Controls.Add(_lblUdpSub);
            _cardNetwork.Controls.Add(_portBox);
            _cardNetwork.Controls.Add(_udpBox);
            _cardNetwork.Controls.Add(_btnSavePorts);
            _cardNetwork.Controls.Add(_btnFw);
            _cardNetwork.Controls.Add(_btnOpenData);

            _settingsScroll.Controls.Add(_cardUpdate);
            _settingsScroll.Controls.Add(_cardFocus);
            _settingsScroll.Controls.Add(_cardIntegration);
            _settingsScroll.Controls.Add(_cardNetwork);

            _settingsScroll.Resize += delegate { LayoutSettingsPage(); };
            LayoutSettingsPage();
            return _settingsScroll;
        }

        private void LayoutSettingsPage()
        {
            if (_settingsScroll == null || _cardUpdate == null) return;
            int scrollPad = SystemInformation.VerticalScrollBarWidth + S(8);
            int w = Math.Max(S(520), _settingsScroll.ClientSize.Width - scrollPad);
            int pad = S(20);
            int innerW = w - pad * 2;
            int y = 0;

            _settingsScroll.SuspendLayout();

            // 1. Update Card
            Control upHdr = _cardUpdate.Controls["hdr"];
            if (upHdr != null) { upHdr.Location = new Point(pad, S(16)); upHdr.Size = new Size(S(240), S(16)); }
            _badgeUpdateMode.Location = new Point(w - pad - S(92), S(13));
            _badgeUpdateMode.Size = new Size(S(92), S(21));
            _badgeAutoUpdate.Location = new Point(w - pad - S(92) - S(92), S(13));
            _badgeAutoUpdate.Size = new Size(S(84), S(21));
            _lblUpdateStatus.Location = new Point(pad, S(40));
            _lblUpdateStatus.Size = new Size(innerW, S(24));
            _lblUpdateNotes.Location = new Point(pad, S(66));
            _lblUpdateNotes.Size = new Size(innerW, S(38));
            _barUpdate.Location = new Point(pad, S(112));
            _barUpdate.Size = new Size(innerW, S(7));
            int ury = S(128);
            for (int i = 0; i < _updateRows.Count; i++)
            {
                LayoutToggleRow(_updateRows[i], pad, w, ury);
                ury += S(54);
            }
            int gap = S(10);
            int bw = Math.Min(S(184), Math.Max(S(136), (innerW - gap * 2) / 3));
            _btnAutoUpdateToggle.Location = new Point(pad, ury + S(6));
            _btnAutoUpdateToggle.Size = new Size(bw, S(36));
            _btnCheckUpdate.Location = new Point(pad + bw + gap, ury + S(6));
            _btnCheckUpdate.Size = new Size(bw, S(36));
            _btnInstallUpdate.Location = new Point(pad + (bw + gap) * 2, ury + S(6));
            _btnInstallUpdate.Size = new Size(bw, S(36));
            _cardUpdate.Location = new Point(0, y);
            _cardUpdate.Size = new Size(w, ury + S(58));
            y += _cardUpdate.Height + S(14);

            // 2. Focus / DND Card
            Control fHdr = _cardFocus.Controls["hdr"];
            if (fHdr != null) { fHdr.Location = new Point(pad, S(16)); fHdr.Size = new Size(S(320), S(16)); }
            int ry = S(44);
            for (int i = 0; i < _focusRows.Count; i++)
            {
                LayoutToggleRow(_focusRows[i], pad, w, ry);
                ry += S(56);
            }
            _btnDismissToasts.Location = new Point(pad, ry + S(6));
            _btnDismissToasts.Size = new Size(S(186), S(34));
            _btnPreviewToast.Location = new Point(pad + S(196), ry + S(6));
            _btnPreviewToast.Size = new Size(S(172), S(34));
            _cardFocus.Location = new Point(0, y);
            _cardFocus.Size = new Size(w, ry + S(56));
            y += _cardFocus.Height + S(14);

            // 3. Integration Card
            Control iHdr = _cardIntegration.Controls["hdr"];
            if (iHdr != null) { iHdr.Location = new Point(pad, S(16)); iHdr.Size = new Size(S(320), S(16)); }
            ry = S(44);
            for (int i = 0; i < _integrationRows.Count; i++)
            {
                LayoutToggleRow(_integrationRows[i], pad, w, ry);
                ry += S(54);
            }
            int btnWinW = S(130);
            int badgeW = S(104);
            int textW = Math.Max(S(180), innerW - btnWinW - badgeW - S(24));
            _lblWin11RowTitle.Location = new Point(pad, ry + S(4));
            _lblWin11RowTitle.Size = new Size(textW, S(20));
            _lblWin11RowDesc.Location = new Point(pad, ry + S(25));
            _lblWin11RowDesc.Size = new Size(textW, S(18));
            _badgeWin11Share.Location = new Point(w - pad - btnWinW - S(10) - badgeW, ry + S(12));
            _badgeWin11Share.Size = new Size(badgeW, S(22));
            _btnWin11Share.Location = new Point(w - pad - btnWinW, ry + S(6));
            _btnWin11Share.Size = new Size(btnWinW, S(34));
            _cardIntegration.Location = new Point(0, y);
            _cardIntegration.Size = new Size(w, ry + S(60));
            y += _cardIntegration.Height + S(14);

            // 4. Network Card
            Control nHdr = _cardNetwork.Controls["hdr"];
            if (nHdr != null) { nHdr.Location = new Point(pad, S(16)); nHdr.Size = new Size(S(300), S(16)); }
            if (_badgeBluetooth != null)
            {
                _badgeBluetooth.Location = new Point(w - pad - S(116), S(13));
                _badgeBluetooth.Size = new Size(S(116), S(21));
            }
            int nry = S(42);
            for (int i = 0; i < _networkRows.Count; i++)
            {
                LayoutToggleRow(_networkRows[i], pad, w, nry);
                nry += S(54);
            }
            if (_lblBtDetail != null)
            {
                _lblBtDetail.Location = new Point(pad, nry);
                _lblBtDetail.Size = new Size(innerW, S(18));
                nry += S(28);
            }
            _lblPortsTitle.Location = new Point(pad, nry);
            _lblPortsTitle.Size = new Size(innerW, S(20));
            _lblTcpSub.Location = new Point(pad, nry + S(26));
            _lblTcpSub.Size = new Size(S(110), S(16));
            _portBox.Location = new Point(pad, nry + S(44));
            _portBox.Size = new Size(S(110), S(34));
            _lblUdpSub.Location = new Point(pad + S(124), nry + S(26));
            _lblUdpSub.Size = new Size(S(120), S(16));
            _udpBox.Location = new Point(pad + S(124), nry + S(44));
            _udpBox.Size = new Size(S(110), S(34));

            _btnSavePorts.Location = new Point(pad, nry + S(92));
            _btnSavePorts.Size = new Size(S(184), S(36));
            _btnFw.Location = new Point(pad + S(194), nry + S(92));
            _btnFw.Size = new Size(S(164), S(36));
            _btnOpenData.Location = new Point(pad + S(368), nry + S(92));
            _btnOpenData.Size = new Size(S(142), S(36));

            _cardNetwork.Location = new Point(0, y);
            _cardNetwork.Size = new Size(w, nry + S(148));
            y += _cardNetwork.Height + S(16);

            _settingsScroll.AutoScrollMinSize = new Size(0, y);
            _settingsScroll.ResumeLayout();
        }

        private void LayoutToggleRow(ToggleRowRef row, int pad, int cardW, int y)
        {
            int swW = row.Switch.Width;
            int maxTextW = Math.Max(S(160), cardW - pad * 2 - swW - S(20));
            row.Title.Location = new Point(pad, y + S(2));
            row.Title.Size = new Size(maxTextW, S(20));
            row.Desc.Location = new Point(pad, y + S(23));
            row.Desc.Size = new Size(maxTextW, S(20));
            row.Switch.Location = new Point(cardW - pad - swW, y + S(10));
        }

        private ToggleSwitch AddToggleRowRef(ObsidianCard parent, List<ToggleRowRef> list, string title, string desc, Color onColor, Color onHover, EventHandler onToggle)
        {
            Label lbl = new Label();
            lbl.Text = title;
            lbl.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold);
            lbl.ForeColor = ThemeColors.TextPrimary;
            lbl.AutoEllipsis = true;

            Label sub = new Label();
            sub.Text = desc;
            sub.Font = new Font("Segoe UI", 8.1f);
            sub.ForeColor = ThemeColors.TextSecondary;
            sub.AutoEllipsis = true;

            ToggleSwitch sw = new ToggleSwitch();
            sw.OnColor = onColor;
            sw.OnHoverColor = onHover;
            sw.CheckedChanged += onToggle;

            parent.Controls.Add(lbl);
            parent.Controls.Add(sub);
            parent.Controls.Add(sw);
            list.Add(new ToggleRowRef { Title = lbl, Desc = sub, Switch = sw });
            return sw;
        }

        private Panel MakeInputFrame(out TextBox inner, bool readOnly)
        {
            ObsidianCard frame = new ObsidianCard();
            frame.CardFill = ThemeColors.InputBg;
            frame.BorderColor = ThemeColors.BorderLight;
            frame.CornerRadius = S(8);
            frame.Padding = new Padding(S(10), S(7), S(10), S(6));

            inner = new TextBox();
            inner.BorderStyle = BorderStyle.None;
            inner.BackColor = ThemeColors.InputBg;
            inner.ForeColor = ThemeColors.TextPrimary;
            inner.Font = new Font("Consolas", 9.4f);
            inner.ReadOnly = readOnly;
            inner.Dock = DockStyle.Fill;
            frame.Controls.Add(inner);
            return frame;
        }

        private Label MakeCardTitle(string text)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            lbl.ForeColor = ThemeColors.TextMuted;
            return lbl;
        }

        // ==================== NAVIGATION & SYNC ====================
        public void SelectTab(int idx)
        {
            _activeTabIndex = idx;
            for (int i = 0; i < _pages.Length; i++)
            {
                _pages[i].Visible = (i == idx);
                _navButtons[i].IsActive = (i == idx);
                _navButtons[i].Invalidate();
            }

            switch (idx)
            {
                case 0:
                    _lblHeaderTitle.Text = "Overview";
                    _lblHeaderSubtitle.Text = "Quick connect, live system health, audio & focus status  •  UDP " + Program.Settings.discovery_port;
                    RefreshLiveData();
                    break;
                case 1:
                    _lblHeaderTitle.Text = "Paired Devices";
                    _lblHeaderSubtitle.Text = "Manage trusted Android devices and revoke access tokens anytime.";
                    RefreshDevicesList();
                    break;
                case 2:
                    _lblHeaderTitle.Text = "Transfers & Storage";
                    _lblHeaderSubtitle.Text = "Drag & drop files or folders, track speeds live, and pick your receive folder.";
                    RefreshTransfersList();
                    break;
                case 3:
                    _lblHeaderTitle.Text = "Phone Photos Vault (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)";
                    _lblHeaderSubtitle.Text = "Persistent offline Drive " + PhotoVaultEngine.GetEffectiveDriveLetter() + ": — smart EXIF sorting, dedup & offline Gallery.html.";
                    RefreshVaultUi();
                    LayoutVaultPage();
                    break;
                case 4:
                    _lblHeaderTitle.Text = "Activity Console";
                    _lblHeaderSubtitle.Text = "Real-time color-coded log stream (transfers & syncs record here even in DND).";
                    ReloadLogsDisplay();
                    break;
                case 5:
                    _lblHeaderTitle.Text = "Settings & Updates";
                    _lblHeaderSubtitle.Text = "Focus Mode (DND), Windows integration, network ports & 1-click updates.";
                    SyncSettingsControls();
                    LayoutSettingsPage();
                    break;
            }
        }

        public void NavigateToSettingsAndCheckUpdate()
        {
            SelectTab(5);
            RunUpdateCheckInteractive();
        }

        public void ShowSendFilesPicker()
        {
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.Title = "Select File(s) to Send to Your Phone";
                ofd.Multiselect = true;
                ofd.Filter = "All Files (*.*)|*.*";
                if (ofd.ShowDialog(this.Visible ? (IWin32Window)this : null) == DialogResult.OK && ofd.FileNames != null && ofd.FileNames.Length > 0)
                {
                    string[] chosen = ofd.FileNames;
                    ThreadPool.QueueUserWorkItem(delegate { OutboxManager.EnqueuePaths(chosen); });
                }
            }
        }

        public void ShowSendFolderPicker()
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "Select a folder to send directly to your phone:";
                if (fbd.ShowDialog(this.Visible ? (IWin32Window)this : null) == DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
                {
                    string chosen = fbd.SelectedPath;
                    ThreadPool.QueueUserWorkItem(delegate { OutboxManager.EnqueuePaths(new string[] { chosen }); });
                }
            }
        }

        public void SyncSettingsControls()
        {
            if (_txtUploadDir != null) _txtUploadDir.Text = Program.Settings.GetEffectiveUploadDir();
            if (_swAutostart != null) _swAutostart.SetCheckedSilent(StartupManager.IsAutoStartEnabled());
            if (_swStartMinimized != null) _swStartMinimized.SetCheckedSilent(Program.Settings.start_minimized);
            if (_swSounds != null) _swSounds.SetCheckedSilent(Program.Settings.sounds_enabled);
            if (_swDnd != null) _swDnd.SetCheckedSilent(Program.Settings.silent_mode);
            if (_swDndAllowErrors != null) _swDndAllowErrors.SetCheckedSilent(Program.Settings.dnd_allow_errors);
            if (_swAutoCheckUpdates != null) _swAutoCheckUpdates.SetCheckedSilent(Program.Settings.auto_check_updates);
            if (_swAutoUpdate != null) _swAutoUpdate.SetCheckedSilent(Program.Settings.auto_update);
            SyncAutoUpdateUi();
            SyncBluetoothUi();
            if (_swExplorerShare != null) _swExplorerShare.SetCheckedSilent(StartupManager.IsExplorerShareIntegrationEnabled());
            if (_txtPort != null) _txtPort.Text = Program.Settings.port.ToString();
            if (_txtDiscoveryPort != null) _txtDiscoveryPort.Text = Program.Settings.discovery_port.ToString();
            RefreshWin11ShareBadge();
            SyncDndUi();
            UpdateServerStatusUi();
        }

        private void RefreshWin11ShareBadge()
        {
            if (_badgeWin11Share == null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool installed = StartupManager.IsWin11ShareInstalled();
                if (!IsDisposed && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            _badgeWin11Share.Text = installed ? "INSTALLED" : "NOT SET";
                            _badgeWin11Share.TintColor = installed ? ThemeColors.Emerald : ThemeColors.Amber;
                            _badgeWin11Share.TextColor = installed ? ThemeColors.Emerald : ThemeColors.Amber;
                            _badgeWin11Share.Invalidate();
                            if (_btnWin11Share != null) _btnWin11Share.Text = installed ? "Reinstall" : "Enable Share";
                        });
                    }
                    catch { }
                }
            });
        }

        private void HandleDndStateChanged()
        {
            if (!IsDisposed && IsHandleCreated)
            {
                try { BeginInvoke((MethodInvoker)delegate { SyncDndUi(); }); } catch { }
            }
        }

        private void HandleBluetoothStateChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate { SyncBluetoothUi(); if (Program.Tray != null) Program.Tray.SyncChecks(); }); } catch { }
        }

        public void SyncBluetoothUi()
        {
            bool enabled = Program.Settings != null && Program.Settings.bluetooth_enabled;
            if (_swBluetooth != null) _swBluetooth.SetCheckedSilent(enabled);
            int clients = BluetoothServerEngine.ActiveClientCount;
            string st = BluetoothServerEngine.State;
            if (_badgeBluetooth != null)
            {
                if (!enabled)
                {
                    _badgeBluetooth.Text = "BT OFF";
                    _badgeBluetooth.TintColor = ThemeColors.TextMuted;
                    _badgeBluetooth.TextColor = ThemeColors.TextMuted;
                }
                else if (clients > 0)
                {
                    _badgeBluetooth.Text = "BT CONNECTED";
                    _badgeBluetooth.TintColor = ThemeColors.Emerald;
                    _badgeBluetooth.TextColor = ThemeColors.Emerald;
                }
                else if (BluetoothServerEngine.IsListening)
                {
                    _badgeBluetooth.Text = "BT READY";
                    _badgeBluetooth.TintColor = ThemeColors.Cyan;
                    _badgeBluetooth.TextColor = ThemeColors.Cyan;
                }
                else if (st == "unavailable")
                {
                    _badgeBluetooth.Text = "NO BT RADIO";
                    _badgeBluetooth.TintColor = ThemeColors.Amber;
                    _badgeBluetooth.TextColor = ThemeColors.Amber;
                }
                else
                {
                    _badgeBluetooth.Text = "STARTING";
                    _badgeBluetooth.TintColor = ThemeColors.Blue;
                    _badgeBluetooth.TextColor = ThemeColors.Blue;
                }
                _badgeBluetooth.Invalidate();
            }
            if (_lblBtDetail != null)
            {
                string addr = BluetoothServerEngine.AdapterAddress;
                string detail = BluetoothServerEngine.StatusDetail;
                if (!string.IsNullOrEmpty(addr) && enabled)
                    _lblBtDetail.Text = string.Format("RFCOMM: {0}  •  PC MAC: {1}", detail, addr);
                else
                    _lblBtDetail.Text = "RFCOMM: " + detail;
            }
        }

        private void HandleAutoUpdateStateChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate { SyncAutoUpdateUi(); }); } catch { }
        }

        private void HandleLiveUpdateStatus(int pct, string msg, bool isError)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (_barUpdate != null) _barUpdate.Value = Math.Max(0, Math.Min(100, pct));
                    if (_lblUpdateStatus != null && !string.IsNullOrEmpty(msg)) _lblUpdateStatus.Text = msg;
                    if (isError)
                    {
                        if (_btnCheckUpdate != null) _btnCheckUpdate.Enabled = true;
                        if (_btnInstallUpdate != null && _lastRelease != null && _lastRelease.UpdateAvailable) _btnInstallUpdate.Enabled = true;
                    }
                });
            }
            catch { }
        }

        public void SyncAutoUpdateUi()
        {
            bool autoOn = Program.Settings != null && Program.Settings.auto_update;
            if (_swAutoUpdate != null) _swAutoUpdate.SetCheckedSilent(autoOn);
            if (_badgeAutoUpdate != null)
            {
                _badgeAutoUpdate.Text = autoOn ? "AUTO ON" : "AUTO OFF";
                _badgeAutoUpdate.TintColor = autoOn ? ThemeColors.Emerald : ThemeColors.Amber;
                _badgeAutoUpdate.TextColor = autoOn ? ThemeColors.Emerald : ThemeColors.Amber;
                _badgeAutoUpdate.Invalidate();
            }
            if (_btnAutoUpdateToggle != null)
            {
                _btnAutoUpdateToggle.Text = autoOn ? "Auto-Update: ON" : "Auto-Update: OFF";
                _btnAutoUpdateToggle.NormalColor = autoOn ? ThemeColors.Emerald : ThemeColors.SurfaceButton;
                _btnAutoUpdateToggle.HoverColor = autoOn ? ThemeColors.EmeraldHover : ThemeColors.SurfaceButtonHover;
                _btnAutoUpdateToggle.BorderColor = autoOn ? ThemeColors.Emerald : ThemeColors.Border;
                _btnAutoUpdateToggle.TextColor = autoOn ? Color.White : ThemeColors.TextSecondary;
                _btnAutoUpdateToggle.IconColor = autoOn ? Color.White : ThemeColors.TextSecondary;
                _btnAutoUpdateToggle.Invalidate();
            }
        }

        public void SyncDndUi()
        {
            bool dnd = Program.Settings != null && Program.Settings.silent_mode;
            int muted = ToastManager.SuppressedCount;

            if (_swDnd != null) _swDnd.SetCheckedSilent(dnd);

            if (_btnHeaderDnd != null)
            {
                _btnHeaderDnd.Text = dnd
                    ? (muted > 0 ? string.Format("Focus: ON ({0})", muted) : "Focus (DND): ON")
                    : "Focus (DND): OFF";
                _btnHeaderDnd.NormalColor = dnd ? ThemeColors.DndBg : ThemeColors.SurfaceButton;
                _btnHeaderDnd.HoverColor = dnd ? Color.FromArgb(44, 30, 78) : ThemeColors.SurfaceButtonHover;
                _btnHeaderDnd.BorderColor = dnd ? ThemeColors.Violet : ThemeColors.Border;
                _btnHeaderDnd.TextColor = dnd ? Color.FromArgb(221, 214, 254) : ThemeColors.TextSecondary;
                _btnHeaderDnd.IconColor = dnd ? ThemeColors.Violet : ThemeColors.TextSecondary;
                _btnHeaderDnd.Invalidate();
            }

            if (_cardDndBanner != null)
            {
                _cardDndBanner.Visible = dnd;
                _lblDndBannerText.Text = muted > 0
                    ? string.Format("Focus Mode active — {0} alert(s)/sync popup(s) silenced so you can study undisturbed.", muted)
                    : "Focus Mode active — all sounds & bottom floating sync popups are silenced.";
            }

            if (Program.Tray != null) Program.Tray.SyncChecks();
        }

        private void UpdateServerStatusUi()
        {
            bool up = HttpServerEngine.IsRunning;
            _lblSidebarStatusDot.ForeColor = up ? ThemeColors.Emerald : ThemeColors.Red;
            _lblSidebarStatusText.Text = up
                ? ("Online :" + Program.Settings.port)
                : "Server Stopped";
            if (_badgeConnState != null)
            {
                _badgeConnState.Text = up ? "ONLINE" : "OFFLINE";
                _badgeConnState.TintColor = up ? ThemeColors.Emerald : ThemeColors.Red;
                _badgeConnState.TextColor = up ? ThemeColors.Emerald : ThemeColors.Red;
                _badgeConnState.Invalidate();
            }
            if (Program.Tray != null) Program.Tray.SyncChecks();
        }

        private void HandleServerStateChanged()
        {
            if (!this.IsDisposed && this.IsHandleCreated)
            {
                try { this.BeginInvoke((MethodInvoker)delegate { UpdateServerStatusUi(); }); } catch { }
            }
        }

        // ==================== LOGGING ====================
        private void SetLogFilter(string key)
        {
            _logFilter = key;
            UpdateFilterButtonStyles();
            ReloadLogsDisplay();
        }

        private void UpdateFilterButtonStyles()
        {
            if (_logFilterButtons == null) return;
            for (int i = 0; i < _logFilterButtons.Length; i++)
            {
                bool active = _logFilterButtons[i].Text == _logFilter;
                _logFilterButtons[i].NormalColor = active ? ThemeColors.Blue : ThemeColors.SurfaceButton;
                _logFilterButtons[i].HoverColor = active ? ThemeColors.BlueHover : ThemeColors.SurfaceButtonHover;
                _logFilterButtons[i].BorderColor = active ? ThemeColors.Blue : ThemeColors.Border;
                _logFilterButtons[i].TextColor = active ? Color.White : ThemeColors.TextSecondary;
                _logFilterButtons[i].Invalidate();
            }
        }

        private bool LineMatchesFilter(string line)
        {
            if (_logFilter == "ALL") return true;
            if (_logFilter == "TRANSFER") return line.Contains("[TRANSFER]") || line.Contains("[Outbox]") || line.Contains("[UPLOAD]") || line.Contains("[SSH]") || line.Contains("[Vault]");
            if (_logFilter == "SYSTEM") return line.Contains("[Boot]") || line.Contains("[HTTP]") || line.Contains("[BT]") || line.Contains("[BTSPK]") || line.Contains("[Server]") || line.Contains("[Updater]") || line.Contains("[Clipboard]") || line.Contains("[Storage]");
            return line.IndexOf("[" + _logFilter + "]", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private Color ColorForLogLine(string line)
        {
            if (line.Contains("[DND]")) return Color.FromArgb(196, 181, 253);
            if (line.Contains("[BT]") || line.Contains("[BTSPK]")) return Color.FromArgb(56, 189, 248);
            if (line.Contains("[Vault]")) return Color.FromArgb(103, 232, 249);
            if (line.Contains("[AUTH]")) return Color.FromArgb(110, 231, 183);
            if (line.Contains("[TRANSFER]") || line.Contains("[UPLOAD]") || line.Contains("[Outbox]") || line.Contains("[SSH]")) return Color.FromArgb(125, 211, 252);
            if (line.Contains("[CMD]")) return Color.FromArgb(147, 197, 253);
            if (line.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 || line.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0) return Color.FromArgb(253, 164, 175);
            return ThemeColors.TextSecondary;
        }

        private void AppendColoredLine(RichTextBox rtb, string line, int maxLines)
        {
            if (rtb == null || rtb.IsDisposed) return;
            rtb.SelectionStart = rtb.TextLength;
            rtb.SelectionLength = 0;
            rtb.SelectionColor = ColorForLogLine(line);
            rtb.AppendText(line + Environment.NewLine);
            if (rtb.Lines.Length > maxLines)
            {
                int cutIdx = rtb.GetFirstCharIndexFromLine(rtb.Lines.Length - (maxLines - 40));
                if (cutIdx > 0)
                {
                    rtb.Select(0, cutIdx);
                    rtb.SelectedText = "";
                }
            }
            rtb.SelectionStart = rtb.TextLength;
            rtb.ScrollToCaret();
        }

        private void HandleLogAdded(string line)
        {
            if (!this.IsDisposed && this.IsHandleCreated)
            {
                try
                {
                    this.BeginInvoke((MethodInvoker)delegate
                    {
                        if (_txtOverviewLogs != null && !_txtOverviewLogs.IsDisposed)
                            AppendColoredLine(_txtOverviewLogs, line, 60);
                        if (_txtLogs != null && !_txtLogs.IsDisposed && LineMatchesFilter(line))
                            AppendColoredLine(_txtLogs, line, 300);
                    });
                }
                catch { }
            }
        }

        private void LoadInitialLogs()
        {
            ReloadLogsDisplay();
            if (_txtOverviewLogs != null)
            {
                _txtOverviewLogs.Clear();
                string[] lines = AppLogger.GetRecentLogs();
                int start = Math.Max(0, lines.Length - 20);
                for (int i = start; i < lines.Length; i++)
                    AppendColoredLine(_txtOverviewLogs, lines[i], 60);
            }
        }

        private void ReloadLogsDisplay()
        {
            if (_txtLogs == null || _txtLogs.IsDisposed) return;
            _txtLogs.SuspendLayout();
            _txtLogs.Clear();
            string[] lines = AppLogger.GetRecentLogs();
            for (int i = 0; i < lines.Length; i++)
            {
                if (LineMatchesFilter(lines[i]))
                    AppendColoredLine(_txtLogs, lines[i], 300);
            }
            _txtLogs.ResumeLayout();
        }

        // ==================== LIVE TELEMETRY ====================
        private void HandleTransfersChanged()
        {
            if (!this.IsDisposed && this.IsHandleCreated)
            {
                try
                {
                    this.BeginInvoke((MethodInvoker)delegate
                    {
                        UpdateNavBadges();
                        if (_activeTabIndex == 2) RefreshTransfersList();
                    });
                }
                catch { }
            }
        }

        private void UpdateNavBadges()
        {
            if (_navButtons == null) return;
            int devCount = AuthManager.GetAllDevices().Count;
            _navButtons[1].BadgeText = devCount > 0 ? devCount.ToString() : "";
            _navButtons[1].BadgeColor = ThemeColors.Cyan;
            _navButtons[1].Invalidate();

            int activeXfer = TransferRegistry.GetActiveCount();
            _navButtons[2].BadgeText = activeXfer > 0 ? activeXfer.ToString() : "";
            _navButtons[2].BadgeColor = ThemeColors.Emerald;
            _navButtons[2].Invalidate();
        }

        private void RefreshLiveData()
        {
            if (this.IsDisposed) return;

            UpdateServerStatusUi();
            UpdateNavBadges();

            List<PairedDeviceInfo> devs = AuthManager.GetAllDevices();
            if (_lastDevicesCount != devs.Count)
            {
                _lastDevicesCount = devs.Count;
                if (_activeTabIndex == 1) RefreshDevicesList();
            }

            if (!this.Visible || this.WindowState == FormWindowState.Minimized || _activeTabIndex != 0) return;

            // Non-blocking call: ZERO UI thread sleep!
            Dictionary<string, object> stats = TelemetryEngine.GetStatsNonBlocking();
            string primaryIp = stats["primary_ip"].ToString();
            _lblLanIpValue.Text = string.Format("{0}:{1}", primaryIp, Program.Settings.port);

            List<string> ips = stats["ips"] as List<string>;
            if (ips != null && ips.Count > 1)
            {
                _lblOtherIpsValue.Text = string.Format("Host: {0}  •  Uptime: {1}  •  +{2} interface(s)", Environment.MachineName, stats["uptime_human"], ips.Count - 1);
            }
            else
            {
                _lblOtherIpsValue.Text = string.Format("Host: {0}  •  Uptime: {1}", Environment.MachineName, stats["uptime_human"]);
            }
            _lblConnMeta.Text = string.Format("UDP :{0}  •  BT: {1}  •  {2} paired", Program.Settings.discovery_port, BluetoothServerEngine.GetShortSummary(), devs.Count);

            double cpu = Convert.ToDouble(stats["cpu_percent"]);
            int cpuInt = (int)Math.Round(cpu);
            _lblKpiCpuVal.Text = string.Format("{0:0}%", cpu);
            _barCpu.Value = cpuInt;
            _barCpu.FillColor = cpuInt >= 85 ? ThemeColors.Red : (cpuInt >= 65 ? ThemeColors.Amber : ThemeColors.Blue);

            int ramPct = Convert.ToInt32(stats["ram_percent"]);
            _lblKpiRamVal.Text = string.Format("{0}%", ramPct);
            _barRam.Value = ramPct;
            _barRam.FillColor = ramPct >= 88 ? ThemeColors.Red : ThemeColors.Cyan;

            int diskPct = Convert.ToInt32(stats["disk_percent"]);
            _lblKpiDiskVal.Text = string.Format("{0:0}G", stats["disk_free_gb"]);
            _barDisk.Value = diskPct;

            Dictionary<string, object> bat = stats["battery"] as Dictionary<string, object>;
            if (bat != null)
            {
                bool charging = Convert.ToBoolean(bat["plugged"]);
                _lblKpiPowerVal.Text = string.Format("{0}%{1}", bat["percent"], charging ? " AC" : "");
            }
            else
            {
                _lblKpiPowerVal.Text = "AC";
            }

            _sparkline.SetData(TelemetryEngine.GetCpuHistory(), TelemetryEngine.GetRamHistory());

            string win = stats["active_window"].ToString();
            _lblActiveWinValue.Text = "Active window: " + (string.IsNullOrEmpty(win) ? "--" : win);

            if (!_sliderVolume.IsDragging)
            {
                int vol = Convert.ToInt32(stats["volume"]);
                bool muted = Convert.ToBoolean(stats["muted"]);
                _sliderVolume.Value = vol;
                _btnMute.Text = muted ? "Unmute" : "Mute";
                _btnMute.Icon = muted ? IconKind.VolumeMuted : IconKind.Volume;
                _btnMute.IconColor = muted ? ThemeColors.Red : ThemeColors.TextPrimary;
                _lblVolumeValue.Text = muted ? "Master Volume  •  MUTED" : string.Format("Master Volume  •  {0}%", vol);
            }

            Dictionary<string, object> pt = stats["power_timer"] as Dictionary<string, object>;
            if (pt != null && pt.ContainsKey("active") && Convert.ToBoolean(pt["active"]))
            {
                _cardPowerBanner.Visible = true;
                if (_powerSpacer != null) _powerSpacer.Visible = true;
                string act = pt.ContainsKey("action") && pt["action"] != null ? pt["action"].ToString().ToUpperInvariant() : "POWER";
                string rem = pt.ContainsKey("remaining_human") && pt["remaining_human"] != null ? pt["remaining_human"].ToString() : "--";
                string tgt = pt.ContainsKey("target_time") && pt["target_time"] != null ? pt["target_time"].ToString() : "";
                _lblPowerBannerText.Text = string.IsNullOrEmpty(tgt)
                    ? string.Format("Scheduled {0} in {1}", act, rem)
                    : string.Format("Scheduled {0} in {1} (at {2})", act, rem, tgt);
            }
            else
            {
                _cardPowerBanner.Visible = false;
                if (_powerSpacer != null) _powerSpacer.Visible = false;
            }
        }

        // ==================== DEVICES LIST ====================
        private void LayoutDevicesCardWidths()
        {
            if (_devicesListPanel == null) return;
            int w = Math.Max(S(420), _devicesListPanel.ClientSize.Width - S(6));
            for (int i = 0; i < _devicesListPanel.Controls.Count; i++)
            {
                _devicesListPanel.Controls[i].Width = w;
            }
        }

        private void RefreshDevicesList()
        {
            if (_devicesListPanel == null) return;
            List<PairedDeviceInfo> list = AuthManager.GetAllDevices();
            _lblDevicesCount.Text = "Paired Android Devices";
            _badgeDevices.Text = list.Count + " ACTIVE";
            _badgeDevices.Invalidate();
            UpdateNavBadges();

            _devicesListPanel.SuspendLayout();
            _devicesListPanel.Controls.Clear();
            int cardW = Math.Max(S(440), _devicesListPanel.ClientSize.Width - S(8));

            if (list.Count == 0)
            {
                ObsidianCard empty = new ObsidianCard();
                empty.Width = cardW;
                empty.Height = S(156);
                empty.Location = new Point(0, 0);
                empty.Paint += delegate(object s, PaintEventArgs e)
                {
                    int sz = S(38);
                    Rectangle bx = new Rectangle((empty.Width - sz) / 2, S(24), sz, sz);
                    using (GraphicsPath gp = GdiHelpers.CreateRoundedRect(bx, S(10)))
                    using (SolidBrush br = new SolidBrush(Color.FromArgb(24, 34, 211, 238)))
                        e.Graphics.FillPath(br, gp);
                    VectorIcons.Draw(e.Graphics, IconKind.Phone, new Rectangle(bx.X + S(9), bx.Y + S(9), S(20), S(20)), ThemeColors.Cyan);
                };

                Label l1 = new Label();
                l1.Text = "No paired phones yet";
                l1.Font = new Font("Segoe UI", 10.6f, FontStyle.Bold);
                l1.ForeColor = ThemeColors.TextPrimary;
                l1.TextAlign = ContentAlignment.MiddleCenter;
                l1.Location = new Point(S(20), S(74));
                l1.Size = new Size(cardW - S(40), S(24));
                l1.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                Label l2 = new Label();
                l2.Text = "Open PC Controller on your Android phone on the same Wi-Fi and tap Pair.\r\nAn approval dialog will appear right here.";
                l2.Font = new Font("Segoe UI", 8.8f);
                l2.ForeColor = ThemeColors.TextSecondary;
                l2.TextAlign = ContentAlignment.TopCenter;
                l2.Location = new Point(S(20), S(100));
                l2.Size = new Size(cardW - S(40), S(40));
                l2.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                empty.Controls.Add(l1);
                empty.Controls.Add(l2);
                _devicesListPanel.Controls.Add(empty);
            }
            else
            {
                int y = 0;
                foreach (PairedDeviceInfo d in list)
                {
                    PairedDeviceInfo item = d;
                    ObsidianCard card = new ObsidianCard();
                    card.Width = cardW;
                    card.Height = S(84);
                    card.Location = new Point(0, y);

                    TableLayoutPanel row = new TableLayoutPanel();
                    row.Dock = DockStyle.Fill;
                    row.ColumnCount = 4;
                    row.Padding = new Padding(S(16), S(14), S(16), S(14));
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(54)));
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(86)));
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(108)));

                    Panel iconBox = new Panel { Dock = DockStyle.Fill, BackColor = ThemeColors.CardBg };
                    iconBox.Paint += delegate(object s, PaintEventArgs e)
                    {
                        Rectangle r = new Rectangle(0, (iconBox.Height - S(42)) / 2, S(42), S(42));
                        using (GraphicsPath gp = GdiHelpers.CreateRoundedRect(r, S(11)))
                        using (SolidBrush br = new SolidBrush(Color.FromArgb(30, 34, 211, 238)))
                            e.Graphics.FillPath(br, gp);
                        VectorIcons.Draw(e.Graphics, IconKind.Phone, new Rectangle(r.X + S(11), r.Y + S(11), S(20), S(20)), ThemeColors.Cyan);
                    };

                    Panel info = new Panel { Size = new Size(Math.Max(S(240), cardW - S(280)), S(56)), Dock = DockStyle.Fill };
                    Label lblName = new Label();
                    lblName.Text = item.device_name;
                    lblName.Font = new Font("Segoe UI", 10.6f, FontStyle.Bold);
                    lblName.ForeColor = ThemeColors.TextPrimary;
                    lblName.Location = new Point(0, S(4));
                    lblName.Size = new Size(info.Width, S(22));
                    lblName.AutoEllipsis = true;
                    lblName.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                    string shortId = item.device_id.Length > 14 ? item.device_id.Substring(0, 14) + "..." : item.device_id;
                    Label lblMeta = new Label();
                    lblMeta.Text = string.Format("IP {0}  •  ID {1}  •  Paired {2}", item.ip, shortId, item.paired_at);
                    lblMeta.Font = new Font("Consolas", 8.2f);
                    lblMeta.ForeColor = ThemeColors.TextSecondary;
                    lblMeta.Location = new Point(0, S(28));
                    lblMeta.Size = new Size(info.Width, S(18));
                    lblMeta.AutoEllipsis = true;
                    lblMeta.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                    info.Controls.Add(lblName);
                    info.Controls.Add(lblMeta);

                    AccentButton btnCopyId = new AccentButton();
                    btnCopyId.Text = "ID";
                    btnCopyId.Icon = IconKind.Copy;
                    btnCopyId.NormalColor = ThemeColors.SurfaceButton;
                    btnCopyId.HoverColor = ThemeColors.SurfaceButtonHover;
                    btnCopyId.BorderColor = ThemeColors.Border;
                    btnCopyId.CornerRadius = S(8);
                    btnCopyId.Dock = DockStyle.Fill;
                    btnCopyId.Margin = new Padding(S(6), S(10), S(4), S(10));
                    btnCopyId.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
                    btnCopyId.Click += delegate { ClipboardManagerService.SetWindowsClipboard(item.device_id); };

                    AccentButton btnRevoke = new AccentButton();
                    btnRevoke.Text = "Revoke";
                    btnRevoke.NormalColor = Color.FromArgb(44, 22, 34);
                    btnRevoke.HoverColor = ThemeColors.Red;
                    btnRevoke.BorderColor = ThemeColors.Red;
                    btnRevoke.TextColor = Color.FromArgb(253, 164, 175);
                    btnRevoke.CornerRadius = S(8);
                    btnRevoke.Dock = DockStyle.Fill;
                    btnRevoke.Margin = new Padding(S(4), S(10), 0, S(10));
                    btnRevoke.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
                    btnRevoke.Click += delegate
                    {
                        DialogResult dr = MessageBox.Show(this,
                            "Revoke pairing access for '" + item.device_name + "'?",
                            "Confirm Revoke", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        if (dr == DialogResult.Yes)
                        {
                            AuthManager.RevokeDevice(item.device_id, item.auth_token);
                            RefreshDevicesList();
                        }
                    };

                    row.Controls.Add(iconBox, 0, 0);
                    row.Controls.Add(info, 1, 0);
                    row.Controls.Add(btnCopyId, 2, 0);
                    row.Controls.Add(btnRevoke, 3, 0);
                    card.Controls.Add(row);
                    _devicesListPanel.Controls.Add(card);
                    y += S(94);
                }
            }
            _devicesListPanel.ResumeLayout();
        }

        // ==================== TRANSFERS LIST (IN-PLACE UPDATE, ZERO FLICKER) ====================
        private void LayoutTransferCardWidths()
        {
            if (_transfersListPanel == null) return;
            int w = Math.Max(S(440), _transfersListPanel.ClientSize.Width - S(8));
            for (int i = 0; i < _transfersListPanel.Controls.Count; i++)
            {
                _transfersListPanel.Controls[i].Width = w;
            }
        }

        private void RefreshTransfersList()
        {
            if (_transfersListPanel == null) return;
            List<TransferJob> jobs = TransferRegistry.GetRecentCopy();
            if (_lblTransfersHeader != null)
                _lblTransfersHeader.Text = string.Format("ACTIVE & RECENT TRANSFERS ({0})", jobs.Count);

            StringBuilder keySb = new StringBuilder();
            for (int i = 0; i < jobs.Count; i++) keySb.Append(jobs[i].job_id).Append('|');
            string orderKey = keySb.ToString();

            int cardW = Math.Max(S(440), _transfersListPanel.ClientSize.Width - S(8));

            if (jobs.Count == 0)
            {
                if (_lastTransfersOrderKey != "EMPTY")
                {
                    _lastTransfersOrderKey = "EMPTY";
                    _transferCards.Clear();
                    _transfersListPanel.SuspendLayout();
                    _transfersListPanel.Controls.Clear();
                    ObsidianCard empty = new ObsidianCard();
                    empty.Width = cardW;
                    empty.Height = S(104);
                    empty.Location = new Point(0, 0);

                    Label l1 = new Label();
                    l1.Text = "No transfers in this session yet";
                    l1.Font = new Font("Segoe UI", 9.8f, FontStyle.Bold);
                    l1.ForeColor = ThemeColors.TextPrimary;
                    l1.TextAlign = ContentAlignment.MiddleCenter;
                    l1.Location = new Point(S(16), S(28));
                    l1.Size = new Size(cardW - S(32), S(22));
                    l1.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                    Label l2 = new Label();
                    l2.Text = "Files dropped above, sent via Explorer, or uploaded from Android will appear here live.";
                    l2.Font = new Font("Segoe UI", 8.4f);
                    l2.ForeColor = ThemeColors.TextSecondary;
                    l2.TextAlign = ContentAlignment.MiddleCenter;
                    l2.Location = new Point(S(16), S(54));
                    l2.Size = new Size(cardW - S(32), S(20));
                    l2.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                    empty.Controls.Add(l1);
                    empty.Controls.Add(l2);
                    _transfersListPanel.Controls.Add(empty);
                    _transfersListPanel.ResumeLayout();
                }
                return;
            }

            if (orderKey != _lastTransfersOrderKey)
            {
                _lastTransfersOrderKey = orderKey;
                _transferCards.Clear();
                _transfersListPanel.SuspendLayout();
                _transfersListPanel.Controls.Clear();

                int y = 0;
                for (int i = 0; i < jobs.Count; i++)
                {
                    TransferJob j = jobs[i];
                    TransferCardView view = CreateTransferCard(j, cardW, y);
                    _transferCards[j.job_id] = view;
                    _transfersListPanel.Controls.Add(view.Card);
                    y += S(102);
                }
                _transfersListPanel.ResumeLayout();
            }
            else
            {
                // Update existing cards in-place: zero flicker!
                for (int i = 0; i < jobs.Count; i++)
                {
                    TransferCardView view;
                    if (_transferCards.TryGetValue(jobs[i].job_id, out view))
                    {
                        UpdateTransferCard(view, jobs[i]);
                    }
                }
            }
        }

        private TransferCardView CreateTransferCard(TransferJob j, int cardW, int y)
        {
            TransferCardView v = new TransferCardView();
            string jobId = j.job_id;

            ObsidianCard card = new ObsidianCard();
            card.Width = cardW;
            card.Height = S(92);
            card.Location = new Point(0, y);

            TableLayoutPanel grid = new TableLayoutPanel();
            grid.Dock = DockStyle.Fill;
            grid.ColumnCount = 2;
            grid.Padding = new Padding(S(16), S(12), S(16), S(12));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(104)));

            Panel left = new Panel { Size = new Size(Math.Max(S(240), cardW - S(136)), S(68)), Dock = DockStyle.Fill };

            v.BadgeDir = new StatusBadge();
            v.BadgeDir.Location = new Point(0, S(3));
            v.BadgeDir.Size = new Size(S(78), S(19));

            v.Title = new Label();
            v.Title.Font = new Font("Segoe UI", 9.6f, FontStyle.Bold);
            v.Title.ForeColor = ThemeColors.TextPrimary;
            v.Title.Location = new Point(S(86), S(2));
            v.Title.Size = new Size(Math.Max(S(140), left.Width - S(92)), S(21));
            v.Title.AutoEllipsis = true;
            v.Title.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            v.Meta = new Label();
            v.Meta.Font = new Font("Segoe UI", 8.2f);
            v.Meta.Location = new Point(0, S(28));
            v.Meta.Size = new Size(Math.Max(S(180), left.Width - S(6)), S(18));
            v.Meta.AutoEllipsis = true;
            v.Meta.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            v.Bar = new ProgressStrip();
            v.Bar.Location = new Point(0, S(54));
            v.Bar.Size = new Size(Math.Max(S(180), left.Width - S(6)), S(7));
            v.Bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            left.Controls.Add(v.BadgeDir);
            left.Controls.Add(v.Title);
            left.Controls.Add(v.Meta);
            left.Controls.Add(v.Bar);

            v.ActionBtn = new AccentButton();
            v.ActionBtn.CornerRadius = S(8);
            v.ActionBtn.Dock = DockStyle.Fill;
            v.ActionBtn.Margin = new Padding(S(10), S(17), 0, S(17));
            v.ActionBtn.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            v.ActionBtn.Click += delegate
            {
                if (v.LastMode == "cancel")
                {
                    TransferRegistry.Cancel(jobId);
                }
                else if (v.LastMode == "reveal" && !string.IsNullOrEmpty(v.FilePath) && File.Exists(v.FilePath))
                {
                    try { Process.Start("explorer.exe", "/select,\"" + v.FilePath + "\""); } catch { }
                }
            };

            grid.Controls.Add(left, 0, 0);
            grid.Controls.Add(v.ActionBtn, 1, 0);
            card.Controls.Add(grid);
            v.Card = card;

            UpdateTransferCard(v, j);
            return v;
        }

        private void UpdateTransferCard(TransferCardView v, TransferJob j)
        {
            v.FilePath = j.file_path ?? "";
            bool isIncoming = j.direction == "upload_in";
            v.BadgeDir.Text = isIncoming ? "INBOUND" : (j.direction == "ssh_out" ? "SSH OUT" : "OUTBOX");
            Color dirColor = isIncoming ? ThemeColors.Cyan : ThemeColors.Blue;
            v.BadgeDir.TintColor = dirColor;
            v.BadgeDir.TextColor = dirColor;
            v.BadgeDir.Invalidate();

            v.Title.Text = string.Format("{0}  ({1})", j.name, j.size_str);
            string spdPart = string.IsNullOrEmpty(j.speed) ? "" : ("  •  " + j.speed);
            v.Meta.Text = string.Format("{0}  •  {1}{2}", j.status.ToUpperInvariant(), j.message, spdPart);
            v.Meta.ForeColor = j.status == "failed" ? ThemeColors.Red
                : (j.status == "completed" ? ThemeColors.Emerald
                : (j.status == "cancelled" ? ThemeColors.Amber : ThemeColors.TextSecondary));

            v.Bar.Value = j.progress;
            v.Bar.FillColor = j.status == "completed" ? ThemeColors.Emerald
                : (j.status == "failed" ? ThemeColors.Red
                : (j.status == "cancelled" ? ThemeColors.Amber : dirColor));

            if (j.status == "running")
            {
                v.LastMode = "cancel";
                v.ActionBtn.Visible = true;
                v.ActionBtn.Text = "Cancel";
                v.ActionBtn.NormalColor = Color.FromArgb(44, 22, 34);
                v.ActionBtn.HoverColor = ThemeColors.Red;
                v.ActionBtn.BorderColor = ThemeColors.Red;
                v.ActionBtn.TextColor = Color.FromArgb(253, 164, 175);
                v.ActionBtn.Invalidate();
            }
            else if (!string.IsNullOrEmpty(j.file_path) && File.Exists(j.file_path))
            {
                v.LastMode = "reveal";
                v.ActionBtn.Visible = true;
                v.ActionBtn.Text = "Reveal";
                v.ActionBtn.NormalColor = ThemeColors.SurfaceButton;
                v.ActionBtn.HoverColor = ThemeColors.SurfaceButtonHover;
                v.ActionBtn.BorderColor = ThemeColors.Border;
                v.ActionBtn.TextColor = ThemeColors.TextPrimary;
                v.ActionBtn.Invalidate();
            }
            else
            {
                v.LastMode = "";
                v.ActionBtn.Visible = false;
            }
        }

        // ==================== HELPERS ====================
        private void RunFirewallHelper()
        {
            bool ok = StartupManager.ConfigureWindowsFirewall(Program.Settings.port, Program.Settings.discovery_port);
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = "firewall_cfg",
                kind = ok ? "success" : "warning",
                title = ok ? "Windows Firewall Updated" : "Firewall Update Cancelled",
                subtitle = ok
                    ? string.Format("Allowed TCP {0} & UDP {1} on all profiles", Program.Settings.port, Program.Settings.discovery_port)
                    : "Administrator approval is required to add firewall rules.",
                badge = ok ? "ALLOWED" : "SKIPPED",
                duration_ms = 4000,
                sound = ok ? "done" : "error",
                force_show = true
            });
        }

        private void RunWin11ShareHelper()
        {
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = "win11_share_cfg",
                kind = "info",
                title = "Setting up Windows 11 Share",
                subtitle = "Importing trusted cert & registering MSIX share target...",
                badge = "SETUP",
                duration_ms = 0,
                force_show = true
            });
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err;
                bool ok = StartupManager.InstallWin11Share(out err);
                RefreshWin11ShareBadge();
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "win11_share_cfg",
                    kind = ok ? "success" : "warning",
                    title = ok ? "Windows 11 Share Enabled" : "Win11 Share Setup Cancelled",
                    subtitle = ok
                        ? "Right-click any file, photo or link → Share → PC Controller"
                        : err,
                    badge = ok ? "READY" : "FAILED",
                    duration_ms = 5000,
                    sound = ok ? "done" : "error",
                    force_show = true
                });
            });
        }

        private void RunUpdateCheckInteractive()
        {
            UpdateManager.ResetAutoFailCooldown();
            _btnCheckUpdate.Enabled = false;
            _btnInstallUpdate.Enabled = false;
            _barUpdate.Value = 25;
            _lblUpdateStatus.Text = "Checking GitHub Releases for latest version...";

            UpdateManager.CheckForUpdatesAsync(delegate(UpdateCheckResult res)
            {
                _btnCheckUpdate.Enabled = true;
                _barUpdate.Value = 0;

                if (!res.Success)
                {
                    _lblUpdateStatus.Text = "Update check failed: " + res.ErrorMessage;
                    return;
                }

                _lastRelease = res;
                if (res.UpdateAvailable)
                {
                    _lblUpdateStatus.Text = string.Format("New update available: v{0} (installed: v{1})", res.LatestVersion, AppPaths.Version);
                    _lblUpdateNotes.Text = string.IsNullOrWhiteSpace(res.ReleaseNotes)
                        ? "Ready to download and install automatically in 1 click."
                        : res.ReleaseNotes.Replace("\r", "").Replace("\n", "  ");
                    _btnInstallUpdate.Text = "Install v" + res.LatestVersion;
                    _btnInstallUpdate.Enabled = true;
                }
                else
                {
                    _lblUpdateStatus.Text = string.Format("Up to date — running PC Controller v{0}.", AppPaths.Version);
                    _lblUpdateNotes.Text = string.Format("Latest GitHub release is v{0}. Mode: {1}",
                        res.LatestVersion,
                        UpdateManager.IsInstalledViaSetup() ? "Installed App (Setup Upgrade)" : "Portable App");
                    _btnInstallUpdate.Enabled = false;
                }
            });
        }

        private void StartInteractiveUpdateDownload()
        {
            if (_lastRelease == null) return;
            _btnCheckUpdate.Enabled = false;
            _btnInstallUpdate.Enabled = false;
            UpdateManager.DownloadAndInstallUpdateAsync(
                _lastRelease,
                delegate(int pct, string msg)
                {
                    _barUpdate.Value = pct;
                    _lblUpdateStatus.Text = string.Format("Updating to v{0}: {1}%  •  {2}", _lastRelease.LatestVersion, pct, msg);
                },
                delegate(string err)
                {
                    _btnCheckUpdate.Enabled = true;
                    _btnInstallUpdate.Enabled = true;
                    _lblUpdateStatus.Text = "Update error: " + err;
                });
        }
    }
}
