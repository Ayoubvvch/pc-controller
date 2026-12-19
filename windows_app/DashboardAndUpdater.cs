using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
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
        public ReleaseAssetInfo PreferredInstallerAsset = null;
        public ReleaseAssetInfo PortableZipAsset = null;
        public ReleaseAssetInfo PortableExeAsset = null;
        public ReleaseAssetInfo AndroidApkAsset = null;
    }

    internal static class UpdateManager
    {
        private static readonly object _sync = new object();
        private static bool _busy = false;

        public static bool IsBusy
        {
            get { lock (_sync) { return _busy; } }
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

                        if (asset.Name.Equals("PCControllerSetup.exe", StringComparison.OrdinalIgnoreCase))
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
                try
                {
                    if (release == null || !release.Success)
                    {
                        throw new InvalidOperationException("No valid release metadata found.");
                    }

                    bool isInstalled = IsInstalledViaSetup();
                    ReleaseAssetInfo targetAsset = null;
                    string updateMode = "";

                    if (isInstalled && release.PreferredInstallerAsset != null)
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
                    if (File.Exists(downloadPath)) File.Delete(downloadPath);

                    AppLogger.Info("Updater", string.Format("Downloading v{0}: {1}", release.LatestVersion, targetAsset.DownloadUrl));
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "app_update",
                        kind = "info",
                        title = "Downloading v" + release.LatestVersion,
                        subtitle = targetAsset.Name,
                        badge = "UPDATE",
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
                    using (FileStream outStream = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None))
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
                                    title = "Downloading v" + release.LatestVersion,
                                    subtitle = targetAsset.Name,
                                    meta = detail,
                                    badge = pct + "%",
                                    progress = pct,
                                    duration_ms = 0
                                });
                            }
                        }
                    }

                    FileInfo fi = new FileInfo(downloadPath);
                    if (!fi.Exists || fi.Length < 100 * 1024)
                    {
                        throw new InvalidOperationException("Downloaded update binary failed size verification.");
                    }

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

                    if (onProgress != null)
                    {
                        DispatchToUi(delegate { onProgress(100, "Launching seamless installer..."); });
                    }

                    LaunchSelfUpdaterScript(downloadPath, updateMode);
                    Thread.Sleep(350);
                    DispatchToUi(delegate { Program.QuitApplication(); });
                }
                catch (Exception ex)
                {
                    AppLogger.Info("Updater", "Update failed: " + ex.Message);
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

        private static void LaunchSelfUpdaterScript(string downloadedFile, string updateMode)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "PCControllerUpdate");
            Directory.CreateDirectory(tempDir);
            string cmdPath = Path.Combine(tempDir, "apply_update.cmd");
            string currentExe = Application.ExecutablePath;
            string currentDir = Path.GetDirectoryName(currentExe) ?? tempDir;
            int myPid = Process.GetCurrentProcess().Id;

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal");
            sb.AppendLine("set PID=" + myPid);
            sb.AppendLine(":waitloop");
            sb.AppendLine("tasklist /FI \"PID eq %PID%\" 2>NUL | find /I \"%PID%\" >NUL");
            sb.AppendLine("if %ERRORLEVEL%==0 (");
            sb.AppendLine("  timeout /t 1 /nobreak >NUL");
            sb.AppendLine("  goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine("timeout /t 1 /nobreak >NUL");

            if (updateMode == "SetupExe")
            {
                string installedExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "PCController", "PCController.exe");
                sb.AppendLine(string.Format("start /wait \"\" \"{0}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART", downloadedFile));
                sb.AppendLine(string.Format("if exist \"{0}\" start \"\" \"{0}\"", installedExe));
            }
            else if (updateMode == "PortableZip")
            {
                string extractDir = Path.Combine(tempDir, "extracted");
                sb.AppendLine(string.Format("powershell -NoProfile -ExecutionPolicy Bypass -Command \"Remove-Item -LiteralPath '{0}' -Recurse -Force -ErrorAction SilentlyContinue; Expand-Archive -LiteralPath '{1}' -DestinationPath '{0}' -Force\"",
                    extractDir.Replace("'", "''"), downloadedFile.Replace("'", "''")));
                sb.AppendLine(string.Format("if exist \"{0}\\PCController.exe\" copy /Y \"{0}\\PCController.exe\" \"{1}\"", extractDir, currentExe));
                sb.AppendLine(string.Format("if exist \"{0}\\Win11-Share\" xcopy /E /I /Y \"{0}\\Win11-Share\" \"{1}\\Win11-Share\" >NUL 2>&1", extractDir, currentDir));
                sb.AppendLine(string.Format("rmdir /S /Q \"{0}\" >NUL 2>&1", extractDir));
                sb.AppendLine(string.Format("start \"\" \"{0}\"", currentExe));
            }
            else
            {
                sb.AppendLine(string.Format("copy /Y \"{0}\" \"{1}\"", downloadedFile, currentExe));
                sb.AppendLine(string.Format("start \"\" \"{0}\"", currentExe));
            }

            sb.AppendLine("del /f /q \"%~f0\" >NUL 2>&1");
            File.WriteAllText(cmdPath, sb.ToString(), Encoding.Default);

            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + cmdPath + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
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
        public static readonly Color WindowBg = Color.FromArgb(9, 13, 22);
        public static readonly Color SidebarBg = Color.FromArgb(13, 19, 32);
        public static readonly Color CardBg = Color.FromArgb(18, 27, 43);
        public static readonly Color CardBgHover = Color.FromArgb(24, 36, 56);
        public static readonly Color InputBg = Color.FromArgb(11, 17, 28);
        public static readonly Color Border = Color.FromArgb(30, 45, 69);
        public static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
        public static readonly Color TextSecondary = Color.FromArgb(148, 163, 184);
        public static readonly Color TextMuted = Color.FromArgb(100, 116, 139);
        public static readonly Color Blue = Color.FromArgb(59, 130, 246);
        public static readonly Color BlueHover = Color.FromArgb(37, 99, 235);
        public static readonly Color Emerald = Color.FromArgb(16, 185, 129);
        public static readonly Color EmeraldHover = Color.FromArgb(5, 150, 105);
        public static readonly Color Cyan = Color.FromArgb(6, 182, 212);
        public static readonly Color Amber = Color.FromArgb(245, 158, 11);
        public static readonly Color Red = Color.FromArgb(239, 68, 68);
        public static readonly Color RedHover = Color.FromArgb(220, 38, 38);
        public static readonly Color SurfaceButton = Color.FromArgb(26, 38, 60);
        public static readonly Color SurfaceButtonHover = Color.FromArgb(35, 51, 79);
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
    }

    internal sealed class ObsidianCard : Panel
    {
        public Color CardFill { get; set; }
        public Color BorderColor { get; set; }
        public int CornerRadius { get; set; }

        public ObsidianCard()
        {
            this.DoubleBuffered = true;
            this.BackColor = ThemeColors.WindowBg;
            this.CardFill = ThemeColors.CardBg;
            this.BorderColor = ThemeColors.Border;
            this.CornerRadius = 12;
            this.Padding = new Padding(16);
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
                e.Graphics.DrawPath(pen, path);
            }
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

        public AccentButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            this.NormalColor = ThemeColors.Blue;
            this.HoverColor = ThemeColors.BlueHover;
            this.BorderColor = Color.Transparent;
            this.TextColor = Color.White;
            this.CornerRadius = 8;
            this.Cursor = Cursors.Hand;
            this.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            this.Size = new Size(140, 36);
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
            Rectangle rect = new Rectangle(0, 0, Math.Max(1, this.Width - 1), Math.Max(1, this.Height - 1));
            Color bg = !this.Enabled
                ? Color.FromArgb(24, 34, 52)
                : (_pressed ? ControlPaint.Dark(this.HoverColor, 0.1f) : (_hover ? this.HoverColor : this.NormalColor));
            Color fg = this.Enabled ? this.TextColor : ThemeColors.TextMuted;

            using (GraphicsPath path = GdiHelpers.CreateRoundedRect(rect, this.CornerRadius))
            using (SolidBrush br = new SolidBrush(bg))
            {
                e.Graphics.FillPath(br, path);
                if (this.BorderColor != Color.Transparent)
                {
                    using (Pen pen = new Pen(this.BorderColor, 1f))
                    {
                        e.Graphics.DrawPath(pen, path);
                    }
                }
            }

            TextRenderer.DrawText(
                e.Graphics,
                this.Text,
                this.Font,
                this.ClientRectangle,
                fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    internal sealed class ToggleSwitch : Control
    {
        private bool _checked = false;
        private bool _hover = false;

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
            this.Size = new Size(46, 24);
            this.Cursor = Cursors.Hand;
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
            Rectangle track = new Rectangle(1, 1, this.Width - 3, this.Height - 3);
            Color trackColor = _checked
                ? (_hover ? ThemeColors.EmeraldHover : ThemeColors.Emerald)
                : (_hover ? Color.FromArgb(44, 62, 92) : Color.FromArgb(30, 41, 59));

            using (GraphicsPath path = GdiHelpers.CreateRoundedRect(track, track.Height / 2))
            using (SolidBrush br = new SolidBrush(trackColor))
            {
                e.Graphics.FillPath(br, path);
            }

            int knobSize = track.Height - 6;
            int knobX = _checked ? (track.Right - knobSize - 3) : (track.Left + 3);
            int knobY = track.Top + 3;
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
            this.Height = 8;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle bg = new Rectangle(0, 0, Math.Max(2, this.Width - 1), Math.Max(2, this.Height - 1));
            using (GraphicsPath bgPath = GdiHelpers.CreateRoundedRect(bg, bg.Height / 2))
            using (SolidBrush bgBrush = new SolidBrush(Color.FromArgb(24, 35, 54)))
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

        public event EventHandler ValueCommitted;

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
            this.Height = 26;
            this.Cursor = Cursors.Hand;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                UpdateFromX(e.X);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging) UpdateFromX(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_dragging)
            {
                _dragging = false;
                UpdateFromX(e.X);
                if (ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
            }
            base.OnMouseUp(e);
        }

        private void UpdateFromX(int x)
        {
            int pad = 8;
            int span = Math.Max(1, this.Width - pad * 2);
            double ratio = Math.Max(0.0, Math.Min(1.0, (x - pad) / (double)span));
            int val = (int)Math.Round(ratio * 100.0);
            if (val != _value)
            {
                _value = val;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = 8;
            int trackH = 6;
            int trackY = (this.Height - trackH) / 2;
            int trackW = Math.Max(10, this.Width - pad * 2);
            Rectangle trackRect = new Rectangle(pad, trackY, trackW, trackH);

            using (GraphicsPath bg = GdiHelpers.CreateRoundedRect(trackRect, 3))
            using (SolidBrush br = new SolidBrush(Color.FromArgb(26, 38, 58)))
            {
                e.Graphics.FillPath(br, bg);
            }

            int fillW = (trackW * _value) / 100;
            if (fillW > 2)
            {
                Rectangle fillRect = new Rectangle(pad, trackY, fillW, trackH);
                using (GraphicsPath fg = GdiHelpers.CreateRoundedRect(fillRect, 3))
                using (SolidBrush br = new SolidBrush(ThemeColors.Cyan))
                {
                    e.Graphics.FillPath(br, fg);
                }
            }

            int thumbX = pad + fillW - 7;
            int thumbY = (this.Height - 14) / 2;
            using (SolidBrush outer = new SolidBrush(Color.White))
            using (Pen border = new Pen(ThemeColors.Cyan, 2f))
            {
                e.Graphics.FillEllipse(outer, thumbX, thumbY, 14, 14);
                e.Graphics.DrawEllipse(border, thumbX, thumbY, 14, 14);
            }
        }
    }

    internal sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color MenuStripGradientBegin { get { return ThemeColors.SidebarBg; } }
        public override Color MenuStripGradientEnd { get { return ThemeColors.SidebarBg; } }
        public override Color ToolStripDropDownBackground { get { return ThemeColors.CardBg; } }
        public override Color MenuBorder { get { return ThemeColors.Border; } }
        public override Color MenuItemBorder { get { return Color.FromArgb(48, 68, 102); } }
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
        private DashboardWindow _dashboard;

        public TrayHub(DashboardWindow dashboard)
        {
            _dashboard = dashboard;
            _menu = new ContextMenuStrip();
            _menu.Renderer = new DarkMenuRenderer();
            _menu.ShowImageMargin = true;
            _menu.ForeColor = ThemeColors.TextPrimary;
            _menu.BackColor = ThemeColors.CardBg;
            _menu.Font = new Font("Segoe UI", 9.5f);

            ToolStripMenuItem miOpen = new ToolStripMenuItem("Open Control Center");
            miOpen.Font = new Font(_menu.Font, FontStyle.Bold);
            miOpen.Click += delegate { _dashboard.ShowAndFocus(); };

            ToolStripMenuItem miSendFiles = new ToolStripMenuItem("Send File(s) to Phone...");
            miSendFiles.Click += delegate { _dashboard.ShowSendFilesPicker(); };

            ToolStripMenuItem miStatus = new ToolStripMenuItem("Show Status Glass Toast");
            miStatus.Click += delegate { ShowStatusToast(); };

            ToolStripMenuItem miDownloads = new ToolStripMenuItem("Open Downloads Folder");
            miDownloads.Click += delegate
            {
                try { Process.Start("explorer.exe", Program.Settings.GetEffectiveUploadDir()); } catch { }
            };

            ToolStripMenuItem miOpenVault = new ToolStripMenuItem("Open Phone Photos (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)");
            miOpenVault.Click += delegate { PhotoVaultEngine.OpenDriveInExplorer(); };

            ToolStripMenuItem miOpenGallery = new ToolStripMenuItem("Open Smart Photo Gallery");
            miOpenGallery.Click += delegate { PhotoVaultEngine.OpenSmartGallery(); };

            ToolStripMenuItem miTestToast = new ToolStripMenuItem("Test Glass Toast & Sound");
            miTestToast.Click += delegate
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "tray_test_" + DateTime.UtcNow.Ticks,
                    kind = "success",
                    title = "PC Controller v" + AppPaths.Version,
                    subtitle = string.Format("Active on {0}:{1}", NetworkUtils.GetPrimaryLanIp(), Program.Settings.port),
                    meta = "Native Windows Desktop Edition • Glass Engine Ready",
                    badge = "ONLINE",
                    progress = -1,
                    duration_ms = 4200,
                    sound = "done"
                });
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

            _miDnd = new ToolStripMenuItem("Do Not Disturb (DND)");
            _miDnd.CheckOnClick = false;
            _miDnd.Click += delegate
            {
                Program.Settings.silent_mode = !Program.Settings.silent_mode;
                Program.Settings.Save();
                SyncChecks();
                _dashboard.SyncSettingsControls();
            };

            ToolStripMenuItem miRestart = new ToolStripMenuItem("Restart Server");
            miRestart.Click += delegate { Program.RestartServer(); };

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
            _menu.Items.Add(miOpenVault);
            _menu.Items.Add(miOpenGallery);
            _menu.Items.Add(miStatus);
            _menu.Items.Add(miDownloads);
            _menu.Items.Add(miTestToast);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_miSounds);
            _menu.Items.Add(_miDnd);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miRestart);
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
            if (_miDnd != null) _miDnd.Checked = Program.Settings.silent_mode;
            if (_tray != null)
            {
                string state = HttpServerEngine.IsRunning ? "Online" : "Stopped";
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
                meta = string.Format("{0} paired device(s)  •  UDP {1}", count, Program.Settings.discovery_port),
                badge = HttpServerEngine.IsRunning ? "ONLINE" : "OFFLINE",
                duration_ms = 4200,
                sound = "clip"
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
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private bool _allowShow;
        private bool _realExit = false;
        private int _activeTabIndex = 0;
        private System.Windows.Forms.Timer _refreshTimer;
        private UpdateCheckResult _lastRelease;

        // Sidebar & Header
        private AccentButton[] _navButtons;
        private Label _lblSidebarStatusDot;
        private Label _lblSidebarStatusText;
        private Label _lblHeaderTitle;
        private Label _lblHeaderSubtitle;
        private AccentButton _btnRestartServer;
        private Panel _contentHost;
        private Panel[] _pages;

        // Overview Controls
        private Label _lblLanIpValue;
        private Label _lblOtherIpsValue;
        private Label _lblCpuValue;
        private ProgressStrip _barCpu;
        private Label _lblRamValue;
        private ProgressStrip _barRam;
        private Label _lblDiskValue;
        private ProgressStrip _barDisk;
        private Label _lblBatteryValue;
        private Label _lblActiveWinValue;
        private VolumeSlider _sliderVolume;
        private Label _lblVolumeValue;
        private AccentButton _btnMute;
        private ObsidianCard _cardPowerBanner;
        private Label _lblPowerBannerText;
        private RichTextBox _txtLogs;

        // Devices Controls
        private Panel _devicesListPanel;
        private Label _lblDevicesCount;
        private int _lastDevicesCount = -1;

        // Transfers Controls
        private TextBox _txtUploadDir;
        private Panel _transfersListPanel;

        // Photo Vault (Drive P:) Controls
        private Label _lblVaultBadge;
        private Label _lblVaultTitle;
        private Label _lblVaultSubtitle;
        private ToggleSwitch _swVaultEnabled;
        private ComboBox _cmbVaultLetter;
        private AccentButton _btnVaultOpenDrive;
        private AccentButton _btnVaultOpenGallery;
        private AccentButton _btnVaultImport;
        private AccentButton _btnVaultRebuild;
        private TextBox _txtVaultPath;
        private ToggleSwitch _swVaultPersist;
        private ToggleSwitch _swVaultVideos;
        private AccentButton _btnVaultSystemWide;
        private Label _lblVaultPhotos;
        private Label _lblVaultVideos;
        private Label _lblVaultSize;
        private Label _lblVaultDups;
        private Label _lblVaultMeta;
        private FlowLayoutPanel _vaultAlbumsPanel;
        private Label _lblVaultActionStatus;
        private bool _vaultUiUpdating = false;

        // Settings & Updater Controls
        private ToggleSwitch _swAutostart;
        private ToggleSwitch _swStartMinimized;
        private ToggleSwitch _swSounds;
        private ToggleSwitch _swDnd;
        private ToggleSwitch _swAutoCheckUpdates;
        private ToggleSwitch _swExplorerShare;
        private TextBox _txtPort;
        private TextBox _txtDiscoveryPort;
        private Label _lblUpdateStatus;
        private Label _lblUpdateNotes;
        private ProgressStrip _barUpdate;
        private AccentButton _btnCheckUpdate;
        private AccentButton _btnInstallUpdate;

        public DashboardWindow(bool startHidden)
        {
            _allowShow = !startHidden;
            InitializeLayout();
            this.CreateHandle();
            ApplyDarkTitleBar();
            ClipboardManagerService.RegisterWindowHook(this.Handle);

            AppLogger.OnLogAdded += HandleLogAdded;
            TransferRegistry.OnChanged += HandleTransfersChanged;
            HttpServerEngine.OnServerStateChanged += HandleServerStateChanged;
            PhotoVaultEngine.OnVaultChanged += HandleVaultChanged;

            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = 1500;
            _refreshTimer.Tick += delegate { RefreshLiveData(); };

            SyncSettingsControls();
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
        }

        private void UpdateRefreshTimerState()
        {
            if (_refreshTimer == null || _realExit) return;
            bool shouldPoll = this.Visible && this.WindowState != FormWindowState.Minimized;
            if (shouldPoll && !_refreshTimer.Enabled)
            {
                _refreshTimer.Start();
            }
            else if (!shouldPoll && _refreshTimer.Enabled)
            {
                _refreshTimer.Stop();
            }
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
            RefreshLiveData();
            RefreshDevicesList();
            RefreshTransfersList();
        }

        public void ForceClose()
        {
            _realExit = true;
            if (_refreshTimer != null) _refreshTimer.Stop();
            ClipboardManagerService.UnregisterWindowHook();
            AppLogger.OnLogAdded -= HandleLogAdded;
            TransferRegistry.OnChanged -= HandleTransfersChanged;
            HttpServerEngine.OnServerStateChanged -= HandleServerStateChanged;
            PhotoVaultEngine.OnVaultChanged -= HandleVaultChanged;
            this.Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_realExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                this.Hide();
                UpdateRefreshTimerState();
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

        private void ApplyDarkTitleBar()
        {
            try
            {
                int val = 1;
                if (DwmSetWindowAttribute(this.Handle, 20, ref val, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(this.Handle, 19, ref val, sizeof(int));
                }
            }
            catch { }
        }

        private void InitializeLayout()
        {
            this.Text = "PC Controller v" + AppPaths.Version;
            this.Icon = Program.AppIcon;
            this.Size = new Size(1060, 700);
            this.MinimumSize = new Size(920, 620);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = ThemeColors.WindowBg;
            this.ForeColor = ThemeColors.TextPrimary;
            this.Font = new Font("Segoe UI", 9.5f);
            this.AutoScaleMode = AutoScaleMode.None;
            this.AllowDrop = true;
            this.DragEnter += delegate(object s, DragEventArgs e)
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                    e.Effect = DragDropEffects.Copy;
                else
                    e.Effect = DragDropEffects.None;
            };
            this.DragDrop += delegate(object s, DragEventArgs e)
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (paths != null && paths.Length > 0)
                    {
                        ThreadPool.QueueUserWorkItem(delegate { OutboxManager.EnqueuePaths(paths); });
                    }
                }
            };

            // Left Sidebar
            Panel sidebar = new Panel();
            sidebar.Dock = DockStyle.Left;
            sidebar.Width = 235;
            sidebar.BackColor = ThemeColors.SidebarBg;

            Panel brandPanel = new Panel();
            brandPanel.Dock = DockStyle.Top;
            brandPanel.Height = 92;
            brandPanel.Padding = new Padding(20, 20, 16, 12);

            Label lblBrand = new Label();
            lblBrand.Text = "PC Controller";
            lblBrand.Font = new Font("Segoe UI", 14.5f, FontStyle.Bold);
            lblBrand.ForeColor = ThemeColors.TextPrimary;
            lblBrand.Location = new Point(20, 18);
            lblBrand.AutoSize = true;

            Label lblEdition = new Label();
            lblEdition.Text = "v" + AppPaths.Version + "  •  Desktop App";
            lblEdition.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            lblEdition.ForeColor = ThemeColors.Cyan;
            lblEdition.Location = new Point(21, 48);
            lblEdition.AutoSize = true;

            brandPanel.Controls.Add(lblBrand);
            brandPanel.Controls.Add(lblEdition);

            Panel navStack = new Panel();
            navStack.Dock = DockStyle.Fill;
            navStack.Padding = new Padding(14, 10, 14, 10);

            string[] titles = new string[] {
                "  Overview & Connect",
                "  Photo Vault (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)",
                "  Paired Devices",
                "  Transfers & Storage",
                "  Settings & Updates"
            };
            _navButtons = new AccentButton[titles.Length];
            for (int i = 0; i < titles.Length; i++)
            {
                int idx = i;
                AccentButton btn = new AccentButton();
                btn.Text = titles[i];
                btn.Width = 207;
                btn.Height = 42;
                btn.Location = new Point(14, 8 + i * 50);
                btn.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
                btn.CornerRadius = 9;
                btn.Click += delegate { SelectTab(idx); };
                _navButtons[i] = btn;
                navStack.Controls.Add(btn);
            }

            // Bottom status pill inside sidebar
            Panel sideFooter = new Panel();
            sideFooter.Dock = DockStyle.Bottom;
            sideFooter.Height = 112;
            sideFooter.Padding = new Padding(14, 8, 14, 14);

            ObsidianCard statusBox = new ObsidianCard();
            statusBox.Dock = DockStyle.Top;
            statusBox.Height = 52;
            statusBox.CardFill = Color.FromArgb(16, 24, 39);
            statusBox.CornerRadius = 10;

            _lblSidebarStatusDot = new Label();
            _lblSidebarStatusDot.Text = "●";
            _lblSidebarStatusDot.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
            _lblSidebarStatusDot.ForeColor = ThemeColors.Emerald;
            _lblSidebarStatusDot.Location = new Point(12, 14);
            _lblSidebarStatusDot.AutoSize = true;

            _lblSidebarStatusText = new Label();
            _lblSidebarStatusText.Text = "Server Running :5050";
            _lblSidebarStatusText.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            _lblSidebarStatusText.ForeColor = ThemeColors.TextPrimary;
            _lblSidebarStatusText.Location = new Point(32, 16);
            _lblSidebarStatusText.AutoSize = true;

            statusBox.Controls.Add(_lblSidebarStatusDot);
            statusBox.Controls.Add(_lblSidebarStatusText);

            AccentButton btnHideTray = new AccentButton();
            btnHideTray.Text = "Hide to System Tray";
            btnHideTray.NormalColor = ThemeColors.SurfaceButton;
            btnHideTray.HoverColor = ThemeColors.SurfaceButtonHover;
            btnHideTray.BorderColor = ThemeColors.Border;
            btnHideTray.Width = 207;
            btnHideTray.Height = 34;
            btnHideTray.Location = new Point(14, 68);
            btnHideTray.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            btnHideTray.Click += delegate { this.Hide(); };

            sideFooter.Controls.Add(statusBox);
            sideFooter.Controls.Add(btnHideTray);

            sidebar.Controls.Add(navStack);
            sidebar.Controls.Add(brandPanel);
            sidebar.Controls.Add(sideFooter);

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
            header.Size = new Size(824, 76);
            header.Dock = DockStyle.Top;
            header.Height = 76;
            header.BackColor = ThemeColors.WindowBg;
            header.Padding = new Padding(26, 16, 26, 10);

            _lblHeaderTitle = new Label();
            _lblHeaderTitle.Text = "Overview & Quick Connect";
            _lblHeaderTitle.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
            _lblHeaderTitle.ForeColor = ThemeColors.TextPrimary;
            _lblHeaderTitle.Location = new Point(26, 14);
            _lblHeaderTitle.AutoSize = true;

            _lblHeaderSubtitle = new Label();
            _lblHeaderSubtitle.Text = "Zero-dependency Windows Control Center  •  Automatic LAN discovery on UDP 5051";
            _lblHeaderSubtitle.Font = new Font("Segoe UI", 9f);
            _lblHeaderSubtitle.ForeColor = ThemeColors.TextSecondary;
            _lblHeaderSubtitle.Location = new Point(28, 45);
            _lblHeaderSubtitle.AutoSize = true;

            _btnRestartServer = new AccentButton();
            _btnRestartServer.Text = "Restart Server";
            _btnRestartServer.NormalColor = ThemeColors.SurfaceButton;
            _btnRestartServer.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnRestartServer.BorderColor = ThemeColors.Border;
            _btnRestartServer.Size = new Size(128, 34);
            _btnRestartServer.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRestartServer.Location = new Point(header.Width - 154, 21);
            _btnRestartServer.Click += delegate { Program.RestartServer(); };

            header.Controls.Add(_lblHeaderTitle);
            header.Controls.Add(_lblHeaderSubtitle);
            header.Controls.Add(_btnRestartServer);

            Panel headerLine = new Panel();
            headerLine.Dock = DockStyle.Top;
            headerLine.Height = 1;
            headerLine.BackColor = ThemeColors.Border;

            _contentHost = new Panel();
            _contentHost.Dock = DockStyle.Fill;
            _contentHost.BackColor = ThemeColors.WindowBg;
            _contentHost.Padding = new Padding(24, 18, 24, 20);

            _pages = new Panel[5];
            _pages[0] = BuildOverviewPage();
            _pages[1] = BuildVaultPage();
            _pages[2] = BuildDevicesPage();
            _pages[3] = BuildTransfersPage();
            _pages[4] = BuildSettingsPage();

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
            this.Controls.Add(sidebar);

            SelectTab(0);
        }

        private Panel BuildOverviewPage()
        {
            Panel page = new Panel();
            page.AutoScroll = true;
            page.BackColor = ThemeColors.WindowBg;

            // Active Power Timer Banner (hidden unless scheduled)
            _cardPowerBanner = new ObsidianCard();
            _cardPowerBanner.Size = new Size(760, 56);
            _cardPowerBanner.Dock = DockStyle.Top;
            _cardPowerBanner.Height = 56;
            _cardPowerBanner.CardFill = Color.FromArgb(46, 26, 16);
            _cardPowerBanner.BorderColor = ThemeColors.Amber;
            _cardPowerBanner.Visible = false;

            _lblPowerBannerText = new Label();
            _lblPowerBannerText.Text = "Scheduled power action active";
            _lblPowerBannerText.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _lblPowerBannerText.ForeColor = Color.FromArgb(253, 224, 71);
            _lblPowerBannerText.Location = new Point(16, 17);
            _lblPowerBannerText.AutoSize = true;

            AccentButton btnCancelPower = new AccentButton();
            btnCancelPower.Text = "Cancel Timer";
            btnCancelPower.NormalColor = ThemeColors.Red;
            btnCancelPower.HoverColor = ThemeColors.RedHover;
            btnCancelPower.Size = new Size(118, 30);
            btnCancelPower.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCancelPower.Location = new Point(_cardPowerBanner.Width - 134, 13);
            btnCancelPower.Click += delegate
            {
                PowerManager.Cancel();
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "power_timer",
                    kind = "info",
                    title = "Power Timer Cancelled",
                    subtitle = "Cancelled from PC Control Center",
                    badge = "CANCELLED",
                    duration_ms = 3000,
                    sound = "clip"
                });
                RefreshLiveData();
            };
            _cardPowerBanner.Controls.Add(_lblPowerBannerText);
            _cardPowerBanner.Controls.Add(btnCancelPower);

            // Top Row: 2 columns via TableLayoutPanel
            TableLayoutPanel topGrid = new TableLayoutPanel();
            topGrid.Dock = DockStyle.Top;
            topGrid.Height = 278;
            topGrid.ColumnCount = 2;
            topGrid.RowCount = 1;
            topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48f));
            topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52f));
            topGrid.Padding = new Padding(0, 0, 0, 14);

            // Quick Connect Card
            ObsidianCard cardConnect = new ObsidianCard();
            cardConnect.Size = new Size(370, 264);
            cardConnect.Dock = DockStyle.Fill;
            cardConnect.Margin = new Padding(0, 0, 8, 0);

            Label lblConnHdr = MakeCardTitle("QUICK CONNECT & DISCOVERY", 18, 16);
            _lblLanIpValue = new Label();
            _lblLanIpValue.Text = "192.168.x.x:5050";
            _lblLanIpValue.Font = new Font("Consolas", 15f, FontStyle.Bold);
            _lblLanIpValue.ForeColor = ThemeColors.Emerald;
            _lblLanIpValue.Location = new Point(18, 44);
            _lblLanIpValue.AutoSize = true;

            _lblOtherIpsValue = new Label();
            _lblOtherIpsValue.Text = "Machine: " + Environment.MachineName + "  •  Auto-discovered by Android";
            _lblOtherIpsValue.Font = new Font("Segoe UI", 8.5f);
            _lblOtherIpsValue.ForeColor = ThemeColors.TextSecondary;
            _lblOtherIpsValue.Location = new Point(18, 78);
            _lblOtherIpsValue.Size = new Size(334, 36);
            _lblOtherIpsValue.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            AccentButton btnCopyIp = new AccentButton();
            btnCopyIp.Text = "Copy Address";
            btnCopyIp.Size = new Size(124, 34);
            btnCopyIp.Location = new Point(18, 122);
            btnCopyIp.Click += delegate
            {
                string addr = string.Format("{0}:{1}", NetworkUtils.GetPrimaryLanIp(), Program.Settings.port);
                ClipboardManagerService.SetWindowsClipboard(addr);
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "copy_ip",
                    kind = "clipboard",
                    title = "Copied Server Address",
                    subtitle = addr,
                    badge = "COPIED",
                    duration_ms = 2400,
                    sound = "clip"
                });
            };

            AccentButton btnFirewall = new AccentButton();
            btnFirewall.Text = "Allow Firewall";
            btnFirewall.NormalColor = ThemeColors.SurfaceButton;
            btnFirewall.HoverColor = ThemeColors.SurfaceButtonHover;
            btnFirewall.BorderColor = ThemeColors.Border;
            btnFirewall.Size = new Size(124, 34);
            btnFirewall.Location = new Point(150, 122);
            btnFirewall.Click += delegate { RunFirewallHelper(); };

            AccentButton btnTestGlass = new AccentButton();
            btnTestGlass.Text = "Test Glass HUD";
            btnTestGlass.NormalColor = ThemeColors.SurfaceButton;
            btnTestGlass.HoverColor = ThemeColors.SurfaceButtonHover;
            btnTestGlass.BorderColor = ThemeColors.Cyan;
            btnTestGlass.Size = new Size(146, 34);
            btnTestGlass.Location = new Point(18, 168);
            btnTestGlass.Click += delegate
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "hud_test_" + DateTime.UtcNow.Ticks,
                    kind = "transfer_in",
                    title = "Glassmorphic HUD Ready",
                    subtitle = "Smooth zero-CMD overlay & studio audio active.",
                    meta = "Sample notification from Control Center",
                    badge = "VERIFIED",
                    progress = 72,
                    duration_ms = 4200,
                    sound = "done"
                });
            };

            AccentButton btnAndroidReleases = new AccentButton();
            btnAndroidReleases.Text = "Get Android APK";
            btnAndroidReleases.NormalColor = ThemeColors.SurfaceButton;
            btnAndroidReleases.HoverColor = ThemeColors.SurfaceButtonHover;
            btnAndroidReleases.BorderColor = ThemeColors.Border;
            btnAndroidReleases.Size = new Size(134, 34);
            btnAndroidReleases.Location = new Point(172, 168);
            btnAndroidReleases.Click += delegate
            {
                try { Process.Start("https://github.com/Ayoubvvch/pc-controller/releases/latest"); } catch { }
            };

            Label lblTip = new Label();
            lblTip.Text = "Open PC Controller on Android on the same Wi-Fi — it finds this PC automatically.";
            lblTip.Font = new Font("Segoe UI", 8.2f);
            lblTip.ForeColor = ThemeColors.TextMuted;
            lblTip.Location = new Point(18, 214);
            lblTip.Size = new Size(334, 34);
            lblTip.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            cardConnect.Controls.Add(lblConnHdr);
            cardConnect.Controls.Add(_lblLanIpValue);
            cardConnect.Controls.Add(_lblOtherIpsValue);
            cardConnect.Controls.Add(btnCopyIp);
            cardConnect.Controls.Add(btnFirewall);
            cardConnect.Controls.Add(btnTestGlass);
            cardConnect.Controls.Add(btnAndroidReleases);
            cardConnect.Controls.Add(lblTip);

            // Live Telemetry & Volume Card
            ObsidianCard cardTel = new ObsidianCard();
            cardTel.Size = new Size(390, 264);
            cardTel.Dock = DockStyle.Fill;
            cardTel.Margin = new Padding(8, 0, 0, 0);

            Label lblTelHdr = MakeCardTitle("SYSTEM TELEMETRY & AUDIO", 18, 16);

            _lblCpuValue = MakeStatLabel("CPU: 0%", 18, 44);
            _barCpu = new ProgressStrip { Location = new Point(18, 66), Width = 354, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, FillColor = ThemeColors.Blue };

            _lblRamValue = MakeStatLabel("RAM: 0 / 0 GB", 18, 84);
            _barRam = new ProgressStrip { Location = new Point(18, 106), Width = 354, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, FillColor = ThemeColors.Cyan };

            _lblDiskValue = MakeStatLabel("System Drive: 0 GB free", 18, 124);
            _barDisk = new ProgressStrip { Location = new Point(18, 146), Width = 354, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, FillColor = ThemeColors.Emerald };

            _lblBatteryValue = new Label();
            _lblBatteryValue.Text = "Power: AC Desktop";
            _lblBatteryValue.Font = new Font("Segoe UI", 8.5f);
            _lblBatteryValue.ForeColor = ThemeColors.TextSecondary;
            _lblBatteryValue.Location = new Point(18, 164);
            _lblBatteryValue.AutoSize = true;

            _lblActiveWinValue = new Label();
            _lblActiveWinValue.Text = "Active Window: --";
            _lblActiveWinValue.Font = new Font("Segoe UI", 8.5f);
            _lblActiveWinValue.ForeColor = ThemeColors.TextMuted;
            _lblActiveWinValue.Location = new Point(18, 184);
            _lblActiveWinValue.Size = new Size(354, 18);
            _lblActiveWinValue.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _lblVolumeValue = new Label();
            _lblVolumeValue.Text = "Master Volume: --%";
            _lblVolumeValue.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            _lblVolumeValue.ForeColor = ThemeColors.TextPrimary;
            _lblVolumeValue.Location = new Point(18, 210);
            _lblVolumeValue.AutoSize = true;

            _sliderVolume = new VolumeSlider();
            _sliderVolume.Location = new Point(16, 226);
            _sliderVolume.Width = 258;
            _sliderVolume.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _sliderVolume.ValueCommitted += delegate
            {
                AudioEngine.SetVolume(_sliderVolume.Value);
                _lblVolumeValue.Text = string.Format("Master Volume: {0}%", _sliderVolume.Value);
            };

            _btnMute = new AccentButton();
            _btnMute.Text = "Mute";
            _btnMute.NormalColor = ThemeColors.SurfaceButton;
            _btnMute.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnMute.BorderColor = ThemeColors.Border;
            _btnMute.Size = new Size(86, 30);
            _btnMute.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnMute.Location = new Point(cardTel.Width - 104, 224);
            _btnMute.Click += delegate
            {
                int vol; bool muted;
                if (AudioEngine.ToggleMute(out vol, out muted))
                {
                    _sliderVolume.Value = vol;
                    _btnMute.Text = muted ? "Unmute" : "Mute";
                    _lblVolumeValue.Text = muted ? "Master Volume: MUTED" : string.Format("Master Volume: {0}%", vol);
                }
            };

            cardTel.Controls.Add(lblTelHdr);
            cardTel.Controls.Add(_lblCpuValue);
            cardTel.Controls.Add(_barCpu);
            cardTel.Controls.Add(_lblRamValue);
            cardTel.Controls.Add(_barRam);
            cardTel.Controls.Add(_lblDiskValue);
            cardTel.Controls.Add(_barDisk);
            cardTel.Controls.Add(_lblBatteryValue);
            cardTel.Controls.Add(_lblActiveWinValue);
            cardTel.Controls.Add(_lblVolumeValue);
            cardTel.Controls.Add(_sliderVolume);
            cardTel.Controls.Add(_btnMute);

            topGrid.Controls.Add(cardConnect, 0, 0);
            topGrid.Controls.Add(cardTel, 1, 0);

            // Live Activity Log Card
            ObsidianCard cardLogs = new ObsidianCard();
            cardLogs.Size = new Size(760, 260);
            cardLogs.Dock = DockStyle.Fill;

            Label lblLogHdr = MakeCardTitle("LIVE ACTIVITY LOG", 18, 14);
            AccentButton btnOpenLogFile = new AccentButton();
            btnOpenLogFile.Text = "Open Log File";
            btnOpenLogFile.NormalColor = ThemeColors.SurfaceButton;
            btnOpenLogFile.HoverColor = ThemeColors.SurfaceButtonHover;
            btnOpenLogFile.BorderColor = ThemeColors.Border;
            btnOpenLogFile.Size = new Size(114, 28);
            btnOpenLogFile.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            btnOpenLogFile.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnOpenLogFile.Location = new Point(cardLogs.Width - 132, 10);
            btnOpenLogFile.Click += delegate
            {
                try { Process.Start("notepad.exe", AppPaths.LogFile); } catch { }
            };

            _txtLogs = new RichTextBox();
            _txtLogs.ReadOnly = true;
            _txtLogs.BorderStyle = BorderStyle.None;
            _txtLogs.BackColor = ThemeColors.InputBg;
            _txtLogs.ForeColor = Color.FromArgb(186, 210, 236);
            _txtLogs.Font = new Font("Consolas", 8.8f);
            _txtLogs.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _txtLogs.Location = new Point(16, 44);
            _txtLogs.Size = new Size(cardLogs.Width - 32, cardLogs.Height - 58);

            cardLogs.Controls.Add(lblLogHdr);
            cardLogs.Controls.Add(btnOpenLogFile);
            cardLogs.Controls.Add(_txtLogs);

            // Dock order: bottom-up / Fill last
            page.Controls.Add(cardLogs);
            page.Controls.Add(topGrid);
            page.Controls.Add(_cardPowerBanner);
            return page;
        }

        private Panel BuildVaultPage()
        {
            Panel page = new Panel();
            page.AutoScroll = true;
            page.BackColor = ThemeColors.WindowBg;

            // Hero Card: Drive Letter Badge + Enable Toggle + Primary Actions
            ObsidianCard hero = new ObsidianCard();
            hero.Size = new Size(760, 152);
            hero.Dock = DockStyle.Top;
            hero.Height = 152;
            hero.BorderColor = Color.FromArgb(42, 74, 126);

            _lblVaultBadge = new Label();
            _lblVaultBadge.Text = PhotoVaultEngine.GetEffectiveDriveLetter() + ":";
            _lblVaultBadge.Font = new Font("Segoe UI", 22f, FontStyle.Bold);
            _lblVaultBadge.ForeColor = Color.White;
            _lblVaultBadge.BackColor = Color.FromArgb(30, 41, 59);
            _lblVaultBadge.TextAlign = ContentAlignment.MiddleCenter;
            _lblVaultBadge.Size = new Size(66, 66);
            _lblVaultBadge.Location = new Point(18, 18);

            _lblVaultTitle = new Label();
            _lblVaultTitle.Text = "Phone Photos Vault (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)";
            _lblVaultTitle.Font = new Font("Segoe UI", 13.5f, FontStyle.Bold);
            _lblVaultTitle.ForeColor = ThemeColors.TextPrimary;
            _lblVaultTitle.Location = new Point(98, 22);
            _lblVaultTitle.AutoSize = true;

            _lblVaultSubtitle = new Label();
            _lblVaultSubtitle.Text = "Toggle ON to mount a persistent local drive for all synced phone photos (works offline).";
            _lblVaultSubtitle.Font = new Font("Segoe UI", 8.9f);
            _lblVaultSubtitle.ForeColor = ThemeColors.TextSecondary;
            _lblVaultSubtitle.Location = new Point(100, 52);
            _lblVaultSubtitle.Size = new Size(440, 32);
            _lblVaultSubtitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            Label lblLetter = new Label();
            lblLetter.Text = "Drive:";
            lblLetter.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            lblLetter.ForeColor = ThemeColors.TextMuted;
            lblLetter.Location = new Point(hero.Width - 188, 30);
            lblLetter.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lblLetter.AutoSize = true;

            _cmbVaultLetter = new ComboBox();
            _cmbVaultLetter.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbVaultLetter.BackColor = ThemeColors.InputBg;
            _cmbVaultLetter.ForeColor = ThemeColors.TextPrimary;
            _cmbVaultLetter.FlatStyle = FlatStyle.Flat;
            _cmbVaultLetter.Font = new Font("Consolas", 10f, FontStyle.Bold);
            _cmbVaultLetter.Size = new Size(56, 26);
            _cmbVaultLetter.Location = new Point(hero.Width - 144, 26);
            _cmbVaultLetter.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _cmbVaultLetter.SelectedIndexChanged += delegate
            {
                if (_vaultUiUpdating || _cmbVaultLetter.SelectedItem == null) return;
                string picked = _cmbVaultLetter.SelectedItem.ToString().TrimEnd(':');
                if (Program.Settings.vault_enabled && PhotoVaultEngine.IsVaultMountedAt(PhotoVaultEngine.GetEffectiveDriveLetter(), PhotoVaultEngine.GetEffectiveVaultPath()))
                {
                    string err;
                    if (!PhotoVaultEngine.EnableDrive(picked, PhotoVaultEngine.GetEffectiveVaultPath(), _swVaultPersist.Checked, out err))
                    {
                        MessageBox.Show(this, err, "Drive Letter Unavailable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    RefreshVaultUi();
                }
                else
                {
                    Program.Settings.vault_drive_letter = picked;
                    Program.Settings.Save();
                    RefreshVaultUi();
                }
            };

            _swVaultEnabled = new ToggleSwitch();
            _swVaultEnabled.Size = new Size(52, 26);
            _swVaultEnabled.Location = new Point(hero.Width - 72, 26);
            _swVaultEnabled.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _swVaultEnabled.CheckedChanged += delegate
            {
                if (_vaultUiUpdating) return;
                HandleToggleVaultDrive(_swVaultEnabled.Checked);
            };

            _btnVaultOpenDrive = new AccentButton();
            _btnVaultOpenDrive.Text = "Open " + PhotoVaultEngine.GetEffectiveDriveLetter() + ":\\";
            _btnVaultOpenDrive.Size = new Size(118, 36);
            _btnVaultOpenDrive.Location = new Point(18, 100);
            _btnVaultOpenDrive.Click += delegate { PhotoVaultEngine.OpenDriveInExplorer(); };

            _btnVaultOpenGallery = new AccentButton();
            _btnVaultOpenGallery.Text = "Open Smart Gallery";
            _btnVaultOpenGallery.NormalColor = ThemeColors.Emerald;
            _btnVaultOpenGallery.HoverColor = ThemeColors.EmeraldHover;
            _btnVaultOpenGallery.Size = new Size(162, 36);
            _btnVaultOpenGallery.Location = new Point(146, 100);
            _btnVaultOpenGallery.Click += delegate { PhotoVaultEngine.OpenSmartGallery(); };

            _btnVaultImport = new AccentButton();
            _btnVaultImport.Text = "Import PC Folder...";
            _btnVaultImport.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultImport.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultImport.BorderColor = ThemeColors.Border;
            _btnVaultImport.Size = new Size(154, 36);
            _btnVaultImport.Location = new Point(318, 100);
            _btnVaultImport.Click += delegate { RunVaultImportFolder(); };

            _btnVaultRebuild = new AccentButton();
            _btnVaultRebuild.Text = "Rebuild & Organize";
            _btnVaultRebuild.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultRebuild.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultRebuild.BorderColor = ThemeColors.Border;
            _btnVaultRebuild.Size = new Size(154, 36);
            _btnVaultRebuild.Location = new Point(482, 100);
            _btnVaultRebuild.Click += delegate { RunVaultRebuild(); };

            _lblVaultActionStatus = new Label();
            _lblVaultActionStatus.Text = "";
            _lblVaultActionStatus.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _lblVaultActionStatus.ForeColor = ThemeColors.Cyan;
            _lblVaultActionStatus.Location = new Point(646, 110);
            _lblVaultActionStatus.AutoSize = true;

            hero.Controls.Add(_lblVaultBadge);
            hero.Controls.Add(_lblVaultTitle);
            hero.Controls.Add(_lblVaultSubtitle);
            hero.Controls.Add(lblLetter);
            hero.Controls.Add(_cmbVaultLetter);
            hero.Controls.Add(_swVaultEnabled);
            hero.Controls.Add(_btnVaultOpenDrive);
            hero.Controls.Add(_btnVaultOpenGallery);
            hero.Controls.Add(_btnVaultImport);
            hero.Controls.Add(_btnVaultRebuild);
            hero.Controls.Add(_lblVaultActionStatus);

            Panel sp1 = new Panel { Dock = DockStyle.Top, Height = 12, BackColor = ThemeColors.WindowBg };

            // 4 Smart Metric Tiles
            TableLayoutPanel statsGrid = new TableLayoutPanel();
            statsGrid.Dock = DockStyle.Top;
            statsGrid.Height = 84;
            statsGrid.ColumnCount = 4;
            statsGrid.RowCount = 1;
            for (int i = 0; i < 4; i++) statsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));

            _lblVaultPhotos = AddVaultStatCard(statsGrid, 0, "PHOTOS", "0", ThemeColors.Blue);
            _lblVaultVideos = AddVaultStatCard(statsGrid, 1, "VIDEOS", "0", ThemeColors.Cyan);
            _lblVaultSize = AddVaultStatCard(statsGrid, 2, "VAULT SIZE", "0 B", ThemeColors.Emerald);
            _lblVaultDups = AddVaultStatCard(statsGrid, 3, "DUPLICATES SKIPPED", "0", ThemeColors.Amber);

            Panel sp2 = new Panel { Dock = DockStyle.Top, Height = 12, BackColor = ThemeColors.WindowBg };

            // Storage Location & Uninstall-Safe Persistence Card
            ObsidianCard cardStore = new ObsidianCard();
            cardStore.Size = new Size(760, 198);
            cardStore.Dock = DockStyle.Top;
            cardStore.Height = 198;

            Label lblStoreHdr = MakeCardTitle("LINKED STORAGE FOLDER & UNINSTALL-SAFE PERSISTENCE", 18, 14);

            _txtVaultPath = new TextBox();
            _txtVaultPath.ReadOnly = true;
            _txtVaultPath.BackColor = ThemeColors.InputBg;
            _txtVaultPath.ForeColor = ThemeColors.TextPrimary;
            _txtVaultPath.BorderStyle = BorderStyle.FixedSingle;
            _txtVaultPath.Font = new Font("Consolas", 9.5f);
            _txtVaultPath.Location = new Point(18, 42);
            _txtVaultPath.Width = cardStore.Width - 284;
            _txtVaultPath.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            AccentButton btnChooseVault = new AccentButton();
            btnChooseVault.Text = "Choose Folder...";
            btnChooseVault.Size = new Size(134, 32);
            btnChooseVault.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnChooseVault.Location = new Point(cardStore.Width - 258, 39);
            btnChooseVault.Click += delegate { HandleChooseVaultFolder(); };

            AccentButton btnOpenFolder = new AccentButton();
            btnOpenFolder.Text = "Open Folder";
            btnOpenFolder.NormalColor = ThemeColors.SurfaceButton;
            btnOpenFolder.HoverColor = ThemeColors.SurfaceButtonHover;
            btnOpenFolder.BorderColor = ThemeColors.Border;
            btnOpenFolder.Size = new Size(102, 32);
            btnOpenFolder.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnOpenFolder.Location = new Point(cardStore.Width - 118, 39);
            btnOpenFolder.Click += delegate
            {
                try
                {
                    string vp = PhotoVaultEngine.GetEffectiveVaultPath();
                    if (!Directory.Exists(vp)) PhotoVaultEngine.EnsureVaultStructure(vp);
                    Process.Start("explorer.exe", "\"" + vp + "\"");
                }
                catch { }
            };

            Label lblSafeNote = new Label();
            lblSafeNote.Text = "✓ Safe on Uninstall: Removing PC Controller will NEVER delete your photos or unlink this drive.";
            lblSafeNote.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            lblSafeNote.ForeColor = ThemeColors.Emerald;
            lblSafeNote.Location = new Point(18, 80);
            lblSafeNote.AutoSize = true;

            _swVaultPersist = AddToggleRow(cardStore, "Persist drive across Windows restarts (independent, zero-Admin)", 106, delegate
            {
                if (_vaultUiUpdating) return;
                PhotoVaultEngine.SetPersistOnBoot(_swVaultPersist.Checked);
            });

            _swVaultVideos = AddToggleRow(cardStore, "Also sync & organize phone videos in Videos\\", 146, delegate
            {
                if (_vaultUiUpdating) return;
                Program.Settings.vault_sync_videos = _swVaultVideos.Checked;
                Program.Settings.Save();
            });

            _btnVaultSystemWide = new AccentButton();
            _btnVaultSystemWide.Text = "System-Wide (Admin)";
            _btnVaultSystemWide.NormalColor = ThemeColors.SurfaceButton;
            _btnVaultSystemWide.HoverColor = ThemeColors.SurfaceButtonHover;
            _btnVaultSystemWide.BorderColor = ThemeColors.Border;
            _btnVaultSystemWide.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnVaultSystemWide.Size = new Size(158, 28);
            _btnVaultSystemWide.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnVaultSystemWide.Location = new Point(cardStore.Width - 236, 145);
            _btnVaultSystemWide.Click += delegate
            {
                string err;
                if (PhotoVaultEngine.EnableSystemWideDosDevice(out err))
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "vault_syswide",
                        kind = "success",
                        title = "System-Wide Drive Enabled",
                        subtitle = PhotoVaultEngine.GetEffectiveDriveLetter() + ": registered in Windows DOS Devices (permanent across reboots).",
                        badge = "SYSTEM",
                        duration_ms = 4600,
                        sound = "done"
                    });
                }
                else
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "vault_syswide",
                        kind = "warning",
                        title = "Admin Setup Cancelled",
                        subtitle = err,
                        badge = "SKIPPED",
                        duration_ms = 4200
                    });
                }
                RefreshVaultUi();
            };

            cardStore.Controls.Add(lblStoreHdr);
            cardStore.Controls.Add(_txtVaultPath);
            cardStore.Controls.Add(btnChooseVault);
            cardStore.Controls.Add(btnOpenFolder);
            cardStore.Controls.Add(lblSafeNote);
            cardStore.Controls.Add(_btnVaultSystemWide);

            Panel sp3 = new Panel { Dock = DockStyle.Top, Height = 12, BackColor = ThemeColors.WindowBg };

            // Smart Albums Card
            ObsidianCard cardAlbums = new ObsidianCard();
            cardAlbums.Size = new Size(760, 178);
            cardAlbums.Dock = DockStyle.Top;
            cardAlbums.Height = 178;

            Label lblAlbHdr = MakeCardTitle("SMART ALBUMS (ZERO-BYTE NTFS HARD LINKS)", 18, 14);
            _lblVaultMeta = new Label();
            _lblVaultMeta.Text = "Ready • Enable Auto Backup on Android to stream new photos automatically over Wi-Fi.";
            _lblVaultMeta.Font = new Font("Segoe UI", 8.2f);
            _lblVaultMeta.ForeColor = ThemeColors.TextSecondary;
            _lblVaultMeta.Location = new Point(18, 36);
            _lblVaultMeta.Size = new Size(cardAlbums.Width - 36, 18);
            _lblVaultMeta.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _vaultAlbumsPanel = new FlowLayoutPanel();
            _vaultAlbumsPanel.Location = new Point(16, 62);
            _vaultAlbumsPanel.Size = new Size(cardAlbums.Width - 32, 100);
            _vaultAlbumsPanel.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _vaultAlbumsPanel.AutoScroll = true;
            _vaultAlbumsPanel.BackColor = ThemeColors.CardBg;

            cardAlbums.Controls.Add(lblAlbHdr);
            cardAlbums.Controls.Add(_lblVaultMeta);
            cardAlbums.Controls.Add(_vaultAlbumsPanel);

            // Dock top order (added bottom-up)
            page.Controls.Add(cardAlbums);
            page.Controls.Add(sp3);
            page.Controls.Add(cardStore);
            page.Controls.Add(sp2);
            page.Controls.Add(statsGrid);
            page.Controls.Add(sp1);
            page.Controls.Add(hero);
            return page;
        }

        private Label AddVaultStatCard(TableLayoutPanel grid, int col, string caption, string initialValue, Color accentColor)
        {
            ObsidianCard c = new ObsidianCard();
            c.Dock = DockStyle.Fill;
            c.Margin = new Padding(col == 0 ? 0 : 5, 0, col == 3 ? 0 : 5, 0);
            c.Padding = new Padding(14, 12, 14, 10);

            Label lblCap = new Label();
            lblCap.Text = caption;
            lblCap.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            lblCap.ForeColor = ThemeColors.TextMuted;
            lblCap.Location = new Point(14, 12);
            lblCap.AutoSize = true;

            Label lblVal = new Label();
            lblVal.Text = initialValue;
            lblVal.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
            lblVal.ForeColor = accentColor;
            lblVal.Location = new Point(13, 34);
            lblVal.AutoSize = true;

            c.Controls.Add(lblCap);
            c.Controls.Add(lblVal);
            grid.Controls.Add(c, col, 0);
            return lblVal;
        }

        private void HandleToggleVaultDrive(bool enable)
        {
            string letter = _cmbVaultLetter != null && _cmbVaultLetter.SelectedItem != null
                ? _cmbVaultLetter.SelectedItem.ToString().TrimEnd(':')
                : PhotoVaultEngine.GetEffectiveDriveLetter();
            string path = PhotoVaultEngine.GetEffectiveVaultPath();
            string err;
            if (enable)
            {
                if (PhotoVaultEngine.EnableDrive(letter, path, _swVaultPersist.Checked, out err))
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "vault_mount",
                        kind = "success",
                        title = "Drive " + letter + ": Activated",
                        subtitle = "Phone Photos Vault mounted at " + letter + ":\\ (independent of app uninstall)",
                        meta = path,
                        badge = letter + ": ONLINE",
                        duration_ms = 5000,
                        sound = "done"
                    });
                }
                else
                {
                    MessageBox.Show(this, err, "Could Not Mount Drive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else
            {
                if (PhotoVaultEngine.DisableDrive(true, out err))
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "vault_mount",
                        kind = "info",
                        title = "Drive " + letter + ": Disconnected",
                        subtitle = "All your photos remain safely stored in " + path,
                        badge = "SAFE",
                        duration_ms = 4200
                    });
                }
                else
                {
                    MessageBox.Show(this, err, "Unmount Notice", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            RefreshVaultUi();
        }

        private void HandleChooseVaultFolder()
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.SelectedPath = PhotoVaultEngine.GetEffectiveVaultPath();
                fbd.Description = "Choose the permanent folder where phone photos will be stored (outside the app folder):";
                if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath)) return;

                string chosen = fbd.SelectedPath;
                string normChosen = chosen.TrimEnd('\\');
                if (normChosen.Length <= 2 && normChosen.EndsWith(":"))
                {
                    MessageBox.Show(this, "Please choose a dedicated folder (e.g. D:\\PhonePhotosVault) instead of a whole drive root.", "Invalid Vault Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                string appDir = "";
                try { appDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\'); } catch { }
                if (!string.IsNullOrEmpty(appDir) && normChosen.StartsWith(appDir, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, "Choose a folder outside the PC Controller installation directory so uninstalling never removes your photos.", "Invalid Vault Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (Program.Settings.vault_enabled)
                {
                    string letter = PhotoVaultEngine.GetEffectiveDriveLetter();
                    string oldPath = PhotoVaultEngine.GetEffectiveVaultPath();
                    string ignored;
                    PhotoVaultEngine.DisableDrive(false, out ignored);
                    string err;
                    if (!PhotoVaultEngine.EnableDrive(letter, chosen, _swVaultPersist.Checked, out err))
                    {
                        string restoreErr;
                        PhotoVaultEngine.EnableDrive(letter, oldPath, _swVaultPersist.Checked, out restoreErr);
                        MessageBox.Show(this, err, "Invalid Vault Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                else
                {
                    Program.Settings.vault_path = chosen;
                    Program.Settings.Save();
                }
                RefreshVaultUi();
            }
        }

        private void RunVaultImportFolder()
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "Select a PC folder of photos/videos to import & smartly organize into your Vault:";
                if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath)) return;

                string src = fbd.SelectedPath;
                _btnVaultImport.Enabled = false;
                _btnVaultRebuild.Enabled = false;
                _lblVaultActionStatus.Text = "Importing...";
                PhotoVaultEngine.ImportFolderAsync(
                    src,
                    delegate(int done, int total, string fn)
                    {
                        if (!this.IsDisposed && this.IsHandleCreated)
                        {
                            this.BeginInvoke((MethodInvoker)delegate
                            {
                                _lblVaultActionStatus.Text = string.Format("{0}/{1} {2}", done, total, fn);
                            });
                        }
                    },
                    delegate(int added, int skipped)
                    {
                        if (!this.IsDisposed && this.IsHandleCreated)
                        {
                            this.BeginInvoke((MethodInvoker)delegate
                            {
                                _btnVaultImport.Enabled = true;
                                _btnVaultRebuild.Enabled = true;
                                _lblVaultActionStatus.Text = "";
                                ToastManager.ShowOrUpdate(new ToastPayload
                                {
                                    id = "vault_import_done",
                                    kind = "success",
                                    title = "Folder Import Complete",
                                    subtitle = string.Format("Added {0} new item(s) • Skipped {1} duplicate(s)", added, skipped),
                                    badge = "IMPORTED",
                                    duration_ms = 4800,
                                    sound = "done"
                                });
                                RefreshVaultUi();
                            });
                        }
                    });
            }
        }

        private void RunVaultRebuild()
        {
            _btnVaultRebuild.Enabled = false;
            _btnVaultImport.Enabled = false;
            _lblVaultActionStatus.Text = "Organizing...";
            PhotoVaultEngine.RebuildAndOrganizeAsync(
                delegate(string status)
                {
                    if (!this.IsDisposed && this.IsHandleCreated)
                    {
                        this.BeginInvoke((MethodInvoker)delegate { _lblVaultActionStatus.Text = status; });
                    }
                },
                delegate(VaultStats st)
                {
                    if (!this.IsDisposed && this.IsHandleCreated)
                    {
                        this.BeginInvoke((MethodInvoker)delegate
                        {
                            _btnVaultRebuild.Enabled = true;
                            _btnVaultImport.Enabled = true;
                            _lblVaultActionStatus.Text = "";
                            ToastManager.ShowOrUpdate(new ToastPayload
                            {
                                id = "vault_rebuild_done",
                                kind = "success",
                                title = "Photo Vault Rebuilt",
                                subtitle = string.Format("{0} photo(s) • {1} video(s) • Gallery.html updated", st.PhotoCount, st.VideoCount),
                                badge = "READY",
                                duration_ms = 4200,
                                sound = "done"
                            });
                            RefreshVaultUi();
                        });
                    }
                });
        }

        private void HandleVaultChanged()
        {
            if (!this.IsDisposed && this.IsHandleCreated)
            {
                try
                {
                    this.BeginInvoke((MethodInvoker)delegate
                    {
                        if (_activeTabIndex == 1) RefreshVaultUi();
                    });
                }
                catch { }
            }
        }

        private void RefreshVaultUi()
        {
            if (_lblVaultBadge == null) return;
            _vaultUiUpdating = true;
            try
            {
                VaultStats st = PhotoVaultEngine.GetStats();
                string letter = st.DriveLetter;

                if (_navButtons != null && _navButtons.Length > 1)
                {
                    _navButtons[1].Text = "  Photo Vault (" + letter + ":)";
                }

                _lblVaultBadge.Text = letter + ":";
                _lblVaultBadge.BackColor = st.IsMounted ? ThemeColors.Emerald : Color.FromArgb(30, 41, 59);
                _lblVaultTitle.Text = "Phone Photos Vault (" + letter + ":)";
                _lblVaultSubtitle.Text = st.IsMounted
                    ? string.Format("Active & mounted at {0}:\\  •  Works completely offline even without phone or app", letter)
                    : string.Format("Disabled  •  Toggle ON to create persistent Drive {0}: linked to your folder", letter);
                _btnVaultOpenDrive.Text = "Open " + letter + ":\\";

                _swVaultEnabled.SetCheckedSilent(st.Enabled && st.IsMounted);
                _swVaultPersist.SetCheckedSilent(st.PersistEnabled);
                _swVaultVideos.SetCheckedSilent(Program.Settings.vault_sync_videos);
                _txtVaultPath.Text = st.VaultPath;

                _btnVaultSystemWide.Text = st.IsSystemWidePersistent ? "✓ System-Wide Active" : "System-Wide (Admin)";
                _btnVaultSystemWide.BorderColor = st.IsSystemWidePersistent ? ThemeColors.Emerald : ThemeColors.Border;

                _cmbVaultLetter.Items.Clear();
                List<string> avail = PhotoVaultEngine.GetAvailableDriveLetters(letter);
                int sel = 0;
                for (int i = 0; i < avail.Count; i++)
                {
                    string lbl = avail[i] + ":";
                    _cmbVaultLetter.Items.Add(lbl);
                    if (string.Equals(avail[i], letter, StringComparison.OrdinalIgnoreCase)) sel = i;
                }
                if (_cmbVaultLetter.Items.Count > 0) _cmbVaultLetter.SelectedIndex = sel;

                _lblVaultPhotos.Text = st.PhotoCount.ToString();
                _lblVaultVideos.Text = st.VideoCount.ToString();
                _lblVaultSize.Text = FileBrowserEngine.FormatSize(st.TotalBytes);
                _lblVaultDups.Text = st.DuplicatesSkipped.ToString();

                string freeStr = st.FreeBytes > 0 ? FileBrowserEngine.FormatSize(st.FreeBytes) + " free" : "Ready";
                string hlStr = st.HardLinksSupported ? "NTFS Zero-Copy Hard Links" : "Single-Copy Timeline";
                string lastStr = string.IsNullOrEmpty(st.LastSync) ? "Never" : st.LastSync;
                _lblVaultMeta.Text = string.Format("Disk: {0}  •  Mode: {1}  •  Last Sync: {2}", freeStr, hlStr, lastStr);

                _vaultAlbumsPanel.SuspendLayout();
                _vaultAlbumsPanel.Controls.Clear();
                if (st.Albums.Count == 0)
                {
                    Label empty = new Label();
                    empty.Text = "No albums yet. Turn ON 'Auto Backup to PC Drive P:' on your Android phone (or click Import PC Folder) to fill this vault automatically.";
                    empty.Font = new Font("Segoe UI", 9f);
                    empty.ForeColor = ThemeColors.TextMuted;
                    empty.AutoSize = true;
                    empty.Margin = new Padding(4, 14, 4, 4);
                    _vaultAlbumsPanel.Controls.Add(empty);
                }
                else
                {
                    for (int i = 0; i < st.Albums.Count; i++)
                    {
                        KeyValuePair<string, int> kv = st.Albums[i];
                        string albumName = kv.Key;
                        AccentButton chip = new AccentButton();
                        chip.Text = string.Format("{0}  ({1})", albumName, kv.Value);
                        chip.NormalColor = ThemeColors.SurfaceButton;
                        chip.HoverColor = ThemeColors.BlueHover;
                        chip.BorderColor = ThemeColors.Border;
                        chip.Font = new Font("Segoe UI", 8.8f, FontStyle.Bold);
                        chip.CornerRadius = 15;
                        chip.Height = 32;
                        chip.Width = Math.Max(110, Math.Min(230, chip.Text.Length * 8 + 26));
                        chip.Margin = new Padding(0, 0, 8, 8);
                        chip.Click += delegate
                        {
                            try
                            {
                                string root = st.IsMounted ? (letter + ":\\") : st.VaultPath;
                                string p = Path.Combine(root, "Albums", albumName);
                                if (!Directory.Exists(p)) p = Path.Combine(root, "Timeline");
                                Process.Start("explorer.exe", "\"" + p + "\"");
                            }
                            catch { }
                        };
                        _vaultAlbumsPanel.Controls.Add(chip);
                    }
                }
                _vaultAlbumsPanel.ResumeLayout();
            }
            finally
            {
                _vaultUiUpdating = false;
            }
        }

        private Panel BuildDevicesPage()
        {
            Panel page = new Panel();
            page.BackColor = ThemeColors.WindowBg;

            ObsidianCard headerCard = new ObsidianCard();
            headerCard.Size = new Size(760, 68);
            headerCard.Dock = DockStyle.Top;
            headerCard.Height = 68;

            _lblDevicesCount = new Label();
            _lblDevicesCount.Text = "Paired Android Devices (0)";
            _lblDevicesCount.Font = new Font("Segoe UI", 11.5f, FontStyle.Bold);
            _lblDevicesCount.ForeColor = ThemeColors.TextPrimary;
            _lblDevicesCount.Location = new Point(18, 22);
            _lblDevicesCount.AutoSize = true;

            AccentButton btnRefresh = new AccentButton();
            btnRefresh.Text = "Refresh List";
            btnRefresh.NormalColor = ThemeColors.SurfaceButton;
            btnRefresh.HoverColor = ThemeColors.SurfaceButtonHover;
            btnRefresh.BorderColor = ThemeColors.Border;
            btnRefresh.Size = new Size(120, 34);
            btnRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnRefresh.Location = new Point(headerCard.Width - 138, 17);
            btnRefresh.Click += delegate { RefreshDevicesList(); };

            headerCard.Controls.Add(_lblDevicesCount);
            headerCard.Controls.Add(btnRefresh);

            _devicesListPanel = new Panel();
            _devicesListPanel.Dock = DockStyle.Fill;
            _devicesListPanel.AutoScroll = true;
            _devicesListPanel.Padding = new Padding(0, 12, 0, 0);
            _devicesListPanel.BackColor = ThemeColors.WindowBg;

            page.Controls.Add(_devicesListPanel);
            page.Controls.Add(headerCard);
            return page;
        }

        private Panel BuildTransfersPage()
        {
            Panel page = new Panel();
            page.BackColor = ThemeColors.WindowBg;

            ObsidianCard folderCard = new ObsidianCard();
            folderCard.Size = new Size(760, 148);
            folderCard.Dock = DockStyle.Top;
            folderCard.Height = 148;

            Label lblDirTitle = MakeCardTitle("DOWNLOADS & RECEIVE FOLDER", 18, 14);
            _txtUploadDir = new TextBox();
            _txtUploadDir.ReadOnly = true;
            _txtUploadDir.BackColor = ThemeColors.InputBg;
            _txtUploadDir.ForeColor = ThemeColors.TextPrimary;
            _txtUploadDir.BorderStyle = BorderStyle.FixedSingle;
            _txtUploadDir.Font = new Font("Consolas", 9.5f);
            _txtUploadDir.Location = new Point(18, 46);
            _txtUploadDir.Width = 464;
            _txtUploadDir.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            AccentButton btnBrowse = new AccentButton();
            btnBrowse.Text = "Change Folder...";
            btnBrowse.Size = new Size(134, 34);
            btnBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBrowse.Location = new Point(folderCard.Width - 266, 42);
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
            btnOpenDir.Text = "Open Folder";
            btnOpenDir.NormalColor = ThemeColors.SurfaceButton;
            btnOpenDir.HoverColor = ThemeColors.SurfaceButtonHover;
            btnOpenDir.BorderColor = ThemeColors.Border;
            btnOpenDir.Size = new Size(106, 34);
            btnOpenDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnOpenDir.Location = new Point(folderCard.Width - 124, 42);
            btnOpenDir.Click += delegate
            {
                try { Process.Start("explorer.exe", Program.Settings.GetEffectiveUploadDir()); } catch { }
            };

            folderCard.Controls.Add(lblDirTitle);
            folderCard.Controls.Add(_txtUploadDir);
            folderCard.Controls.Add(btnBrowse);
            folderCard.Controls.Add(btnOpenDir);

            AccentButton btnSendPhone = new AccentButton();
            btnSendPhone.Text = "Send Files to Phone...";
            btnSendPhone.Size = new Size(184, 34);
            btnSendPhone.Location = new Point(18, 96);
            btnSendPhone.Click += delegate { ShowSendFilesPicker(); };

            Label lblDropTip = new Label();
            lblDropTip.Text = "Or Drag & Drop files/folders onto this window, or use Windows Right-Click / Send To.";
            lblDropTip.Font = new Font("Segoe UI", 8.5f);
            lblDropTip.ForeColor = ThemeColors.TextSecondary;
            lblDropTip.Location = new Point(214, 104);
            lblDropTip.AutoSize = true;

            folderCard.Controls.Add(btnSendPhone);
            folderCard.Controls.Add(lblDropTip);

            _transfersListPanel = new Panel();
            _transfersListPanel.Dock = DockStyle.Fill;
            _transfersListPanel.AutoScroll = true;
            _transfersListPanel.Padding = new Padding(0, 14, 0, 0);
            _transfersListPanel.BackColor = ThemeColors.WindowBg;

            page.Controls.Add(_transfersListPanel);
            page.Controls.Add(folderCard);
            return page;
        }

        private Panel BuildSettingsPage()
        {
            Panel page = new Panel();
            page.AutoScroll = true;
            page.BackColor = ThemeColors.WindowBg;

            // Update Card (Top prominent)
            ObsidianCard cardUpdate = new ObsidianCard();
            cardUpdate.Size = new Size(760, 190);
            cardUpdate.Dock = DockStyle.Top;
            cardUpdate.Height = 190;
            cardUpdate.BorderColor = Color.FromArgb(42, 74, 126);

            Label lblUpHdr = MakeCardTitle("1-CLICK WINDOWS AUTO-UPDATER", 18, 16);

            _lblUpdateStatus = new Label();
            _lblUpdateStatus.Text = string.Format("Installed: v{0}  •  Click Check for Updates to fetch latest GitHub Release.", AppPaths.Version);
            _lblUpdateStatus.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            _lblUpdateStatus.ForeColor = ThemeColors.TextPrimary;
            _lblUpdateStatus.Location = new Point(18, 42);
            _lblUpdateStatus.Size = new Size(724, 22);
            _lblUpdateStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _lblUpdateNotes = new Label();
            _lblUpdateNotes.Text = "Mode: " + (UpdateManager.IsInstalledViaSetup() ? "Installed App (Silent PCControllerSetup.exe upgrade)" : "Portable Mode (In-place PCController-Portable.zip upgrade)");
            _lblUpdateNotes.Font = new Font("Segoe UI", 8.5f);
            _lblUpdateNotes.ForeColor = ThemeColors.TextSecondary;
            _lblUpdateNotes.Location = new Point(18, 68);
            _lblUpdateNotes.Size = new Size(724, 44);
            _lblUpdateNotes.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _barUpdate = new ProgressStrip();
            _barUpdate.Location = new Point(18, 118);
            _barUpdate.Width = cardUpdate.Width - 36;
            _barUpdate.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _barUpdate.FillColor = ThemeColors.Emerald;

            _btnCheckUpdate = new AccentButton();
            _btnCheckUpdate.Text = "Check for Updates";
            _btnCheckUpdate.Size = new Size(164, 36);
            _btnCheckUpdate.Location = new Point(18, 138);
            _btnCheckUpdate.Click += delegate { RunUpdateCheckInteractive(); };

            _btnInstallUpdate = new AccentButton();
            _btnInstallUpdate.Text = "Download & Install Update";
            _btnInstallUpdate.NormalColor = ThemeColors.Emerald;
            _btnInstallUpdate.HoverColor = ThemeColors.EmeraldHover;
            _btnInstallUpdate.Size = new Size(216, 36);
            _btnInstallUpdate.Location = new Point(192, 138);
            _btnInstallUpdate.Enabled = false;
            _btnInstallUpdate.Click += delegate { StartInteractiveUpdateDownload(); };

            cardUpdate.Controls.Add(lblUpHdr);
            cardUpdate.Controls.Add(_lblUpdateStatus);
            cardUpdate.Controls.Add(_lblUpdateNotes);
            cardUpdate.Controls.Add(_barUpdate);
            cardUpdate.Controls.Add(_btnCheckUpdate);
            cardUpdate.Controls.Add(_btnInstallUpdate);

            Panel spacer = new Panel { Dock = DockStyle.Top, Height = 14, BackColor = ThemeColors.WindowBg };

            // Preferences & Network Card
            ObsidianCard cardPrefs = new ObsidianCard();
            cardPrefs.Size = new Size(760, 396);
            cardPrefs.Dock = DockStyle.Top;
            cardPrefs.Height = 396;

            Label lblPrefsHdr = MakeCardTitle("PREFERENCES, STARTUP & NETWORK", 18, 16);
            cardPrefs.Controls.Add(lblPrefsHdr);

            _swAutostart = AddToggleRow(cardPrefs, "Start automatically when Windows signs in", 48, delegate
            {
                bool ok = StartupManager.SetAutoStart(_swAutostart.Checked);
                if (!ok) _swAutostart.SetCheckedSilent(StartupManager.IsAutoStartEnabled());
            });

            _swStartMinimized = AddToggleRow(cardPrefs, "Start minimized silently to System Tray", 90, delegate
            {
                Program.Settings.start_minimized = _swStartMinimized.Checked;
                Program.Settings.Save();
            });

            _swSounds = AddToggleRow(cardPrefs, "Play subtle Glass HUD notification sounds", 132, delegate
            {
                Program.Settings.sounds_enabled = _swSounds.Checked;
                Program.Settings.Save();
                if (Program.Tray != null) Program.Tray.SyncChecks();
            });

            _swDnd = AddToggleRow(cardPrefs, "Do Not Disturb (suppress non-critical popups)", 174, delegate
            {
                Program.Settings.silent_mode = _swDnd.Checked;
                Program.Settings.Save();
                if (Program.Tray != null) Program.Tray.SyncChecks();
            });

            _swAutoCheckUpdates = AddToggleRow(cardPrefs, "Automatically check for updates on launch", 216, delegate
            {
                Program.Settings.auto_check_updates = _swAutoCheckUpdates.Checked;
                Program.Settings.Save();
            });

            _swExplorerShare = AddToggleRow(cardPrefs, "Add 'Send to Phone' to Windows Send-To & Right-Click menus", 258, delegate
            {
                bool ok = StartupManager.SetExplorerShareIntegration(_swExplorerShare.Checked);
                if (!ok) _swExplorerShare.SetCheckedSilent(StartupManager.IsExplorerShareIntegrationEnabled());
            });

            Label lblPorts = new Label();
            lblPorts.Text = "HTTP TCP Port / UDP Discovery Port:";
            lblPorts.Font = new Font("Segoe UI", 9.5f);
            lblPorts.ForeColor = ThemeColors.TextPrimary;
            lblPorts.Location = new Point(18, 308);
            lblPorts.AutoSize = true;

            _txtPort = new TextBox();
            _txtPort.BackColor = ThemeColors.InputBg;
            _txtPort.ForeColor = ThemeColors.TextPrimary;
            _txtPort.BorderStyle = BorderStyle.FixedSingle;
            _txtPort.Font = new Font("Consolas", 10f);
            _txtPort.Location = new Point(268, 305);
            _txtPort.Width = 74;

            _txtDiscoveryPort = new TextBox();
            _txtDiscoveryPort.BackColor = ThemeColors.InputBg;
            _txtDiscoveryPort.ForeColor = ThemeColors.TextPrimary;
            _txtDiscoveryPort.BorderStyle = BorderStyle.FixedSingle;
            _txtDiscoveryPort.Font = new Font("Consolas", 10f);
            _txtDiscoveryPort.Location = new Point(352, 305);
            _txtDiscoveryPort.Width = 74;

            AccentButton btnSavePorts = new AccentButton();
            btnSavePorts.Text = "Save & Restart";
            btnSavePorts.Size = new Size(126, 32);
            btnSavePorts.Location = new Point(18, 344);
            btnSavePorts.Click += delegate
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
            };

            AccentButton btnFw = new AccentButton();
            btnFw.Text = "Configure Windows Firewall";
            btnFw.NormalColor = ThemeColors.SurfaceButton;
            btnFw.HoverColor = ThemeColors.SurfaceButtonHover;
            btnFw.BorderColor = ThemeColors.Border;
            btnFw.Size = new Size(202, 32);
            btnFw.Location = new Point(154, 344);
            btnFw.Click += delegate { RunFirewallHelper(); };

            AccentButton btnWin11Share = new AccentButton();
            btnWin11Share.Text = "Enable Win11 Share";
            btnWin11Share.NormalColor = ThemeColors.SurfaceButton;
            btnWin11Share.HoverColor = ThemeColors.SurfaceButtonHover;
            btnWin11Share.BorderColor = ThemeColors.Border;
            btnWin11Share.Size = new Size(168, 32);
            btnWin11Share.Location = new Point(366, 344);
            btnWin11Share.Click += delegate { RunWin11ShareHelper(); };

            cardPrefs.Controls.Add(lblPorts);
            cardPrefs.Controls.Add(_txtPort);
            cardPrefs.Controls.Add(_txtDiscoveryPort);
            cardPrefs.Controls.Add(btnSavePorts);
            cardPrefs.Controls.Add(btnFw);
            cardPrefs.Controls.Add(btnWin11Share);

            page.Controls.Add(cardPrefs);
            page.Controls.Add(spacer);
            page.Controls.Add(cardUpdate);
            return page;
        }

        private ToggleSwitch AddToggleRow(ObsidianCard parent, string labelText, int y, EventHandler onToggle)
        {
            Label lbl = new Label();
            lbl.Text = labelText;
            lbl.Font = new Font("Segoe UI", 9.5f);
            lbl.ForeColor = ThemeColors.TextPrimary;
            lbl.Location = new Point(18, y + 3);
            lbl.AutoSize = true;

            ToggleSwitch sw = new ToggleSwitch();
            sw.Location = new Point(parent.Width - 68, y);
            sw.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            sw.CheckedChanged += onToggle;

            parent.Controls.Add(lbl);
            parent.Controls.Add(sw);
            return sw;
        }

        private Label MakeCardTitle(string text, int x, int y)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            lbl.ForeColor = ThemeColors.TextMuted;
            lbl.Location = new Point(x, y);
            lbl.AutoSize = true;
            return lbl;
        }

        private Label MakeStatLabel(string text, int x, int y)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            lbl.ForeColor = ThemeColors.TextPrimary;
            lbl.Location = new Point(x, y);
            lbl.AutoSize = true;
            return lbl;
        }

        public void SelectTab(int idx)
        {
            _activeTabIndex = idx;
            for (int i = 0; i < _pages.Length; i++)
            {
                _pages[i].Visible = (i == idx);
                bool active = (i == idx);
                _navButtons[i].NormalColor = active ? ThemeColors.Blue : ThemeColors.SidebarBg;
                _navButtons[i].HoverColor = active ? ThemeColors.BlueHover : ThemeColors.CardBgHover;
                _navButtons[i].TextColor = active ? Color.White : ThemeColors.TextSecondary;
                _navButtons[i].Invalidate();
            }

            switch (idx)
            {
                case 0:
                    _lblHeaderTitle.Text = "Overview & Quick Connect";
                    _lblHeaderSubtitle.Text = "Zero-dependency Windows Control Center  •  Automatic LAN discovery on UDP " + Program.Settings.discovery_port;
                    break;
                case 1:
                    _lblHeaderTitle.Text = "Phone Photos Vault (" + PhotoVaultEngine.GetEffectiveDriveLetter() + ":)";
                    _lblHeaderSubtitle.Text = "Persistent offline Drive " + PhotoVaultEngine.GetEffectiveDriveLetter() + ": — smartly organized like Google Photos & safe on app uninstall.";
                    RefreshVaultUi();
                    break;
                case 2:
                    _lblHeaderTitle.Text = "Paired Android Devices";
                    _lblHeaderSubtitle.Text = "Manage paired mobile clients and revoke bearer tokens at any time.";
                    RefreshDevicesList();
                    break;
                case 3:
                    _lblHeaderTitle.Text = "Transfers & Storage";
                    _lblHeaderSubtitle.Text = "Live SSH/HTTP transfers and destination folder settings.";
                    RefreshTransfersList();
                    break;
                case 4:
                    _lblHeaderTitle.Text = "Settings & 1-Click Auto-Updater";
                    _lblHeaderSubtitle.Text = "Configure Windows startup, Glass HUD sounds, ports, and seamless updates.";
                    SyncSettingsControls();
                    break;
            }
        }

        public void NavigateToSettingsAndCheckUpdate()
        {
            SelectTab(4);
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

        public void SyncSettingsControls()
        {
            if (_txtUploadDir != null) _txtUploadDir.Text = Program.Settings.GetEffectiveUploadDir();
            if (_swAutostart != null) _swAutostart.SetCheckedSilent(StartupManager.IsAutoStartEnabled());
            if (_swStartMinimized != null) _swStartMinimized.SetCheckedSilent(Program.Settings.start_minimized);
            if (_swSounds != null) _swSounds.SetCheckedSilent(Program.Settings.sounds_enabled);
            if (_swDnd != null) _swDnd.SetCheckedSilent(Program.Settings.silent_mode);
            if (_swAutoCheckUpdates != null) _swAutoCheckUpdates.SetCheckedSilent(Program.Settings.auto_check_updates);
            if (_swExplorerShare != null) _swExplorerShare.SetCheckedSilent(StartupManager.IsExplorerShareIntegrationEnabled());
            if (_txtPort != null) _txtPort.Text = Program.Settings.port.ToString();
            if (_txtDiscoveryPort != null) _txtDiscoveryPort.Text = Program.Settings.discovery_port.ToString();
            UpdateServerStatusUi();
        }

        private void UpdateServerStatusUi()
        {
            bool up = HttpServerEngine.IsRunning;
            _lblSidebarStatusDot.ForeColor = up ? ThemeColors.Emerald : ThemeColors.Red;
            _lblSidebarStatusText.Text = up
                ? ("Server Online :" + Program.Settings.port)
                : "Server Stopped";
            if (Program.Tray != null) Program.Tray.SyncChecks();
        }

        private void HandleServerStateChanged()
        {
            if (!this.IsDisposed && this.IsHandleCreated)
            {
                try { this.BeginInvoke((MethodInvoker)delegate { UpdateServerStatusUi(); }); } catch { }
            }
        }

        private void HandleLogAdded(string line)
        {
            if (!this.IsDisposed && this.IsHandleCreated)
            {
                try
                {
                    this.BeginInvoke((MethodInvoker)delegate
                    {
                        if (_txtLogs != null && !_txtLogs.IsDisposed)
                        {
                            _txtLogs.AppendText(line + Environment.NewLine);
                            if (_txtLogs.Lines.Length > 250)
                            {
                                string[] lines = _txtLogs.Lines;
                                string[] tail = new string[180];
                                Array.Copy(lines, lines.Length - 180, tail, 0, 180);
                                _txtLogs.Lines = tail;
                            }
                            _txtLogs.SelectionStart = _txtLogs.TextLength;
                            _txtLogs.ScrollToCaret();
                        }
                    });
                }
                catch { }
            }
        }

        private void LoadInitialLogs()
        {
            if (_txtLogs == null) return;
            string[] lines = AppLogger.GetRecentLogs();
            if (lines.Length > 0)
            {
                _txtLogs.Text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
                _txtLogs.SelectionStart = _txtLogs.TextLength;
                _txtLogs.ScrollToCaret();
            }
        }

        private void HandleTransfersChanged()
        {
            if (!this.IsDisposed && this.IsHandleCreated)
            {
                try { this.BeginInvoke((MethodInvoker)delegate { if (_activeTabIndex == 3) RefreshTransfersList(); }); } catch { }
            }
        }

        private void RefreshLiveData()
        {
            if (this.IsDisposed) return;

            UpdateServerStatusUi();
            List<PairedDeviceInfo> devs = AuthManager.GetAllDevices();
            if (_lastDevicesCount != devs.Count)
            {
                _lastDevicesCount = devs.Count;
                if (_activeTabIndex == 2) RefreshDevicesList();
            }

            if (!this.Visible || this.WindowState == FormWindowState.Minimized || _activeTabIndex != 0) return;

            Dictionary<string, object> stats = TelemetryEngine.GetStats();
            string primaryIp = stats["primary_ip"].ToString();
            _lblLanIpValue.Text = string.Format("{0}:{1}", primaryIp, Program.Settings.port);

            List<string> ips = stats["ips"] as List<string>;
            if (ips != null && ips.Count > 1)
            {
                _lblOtherIpsValue.Text = string.Format("Host: {0}  •  Interfaces: {1}", Environment.MachineName, string.Join(", ", ips.ToArray()));
            }
            else
            {
                _lblOtherIpsValue.Text = string.Format("Host: {0}  •  Uptime: {1}", Environment.MachineName, stats["uptime_human"]);
            }

            double cpu = Convert.ToDouble(stats["cpu_percent"]);
            int cpuInt = (int)Math.Round(cpu);
            _lblCpuValue.Text = string.Format("CPU Load: {0:0.0}%", cpu);
            _barCpu.Value = cpuInt;

            int ramPct = Convert.ToInt32(stats["ram_percent"]);
            _lblRamValue.Text = string.Format("Memory (RAM): {0:0.0} / {1:0.0} GB ({2}%)", stats["ram_used_gb"], stats["ram_total_gb"], ramPct);
            _barRam.Value = ramPct;

            int diskPct = Convert.ToInt32(stats["disk_percent"]);
            _lblDiskValue.Text = string.Format("System Drive: {0:0.0} GB free / {1:0.0} GB ({2}% used)", stats["disk_free_gb"], stats["disk_total_gb"], diskPct);
            _barDisk.Value = diskPct;

            Dictionary<string, object> bat = stats["battery"] as Dictionary<string, object>;
            if (bat != null)
            {
                _lblBatteryValue.Text = string.Format("Battery: {0}% ({1})", bat["percent"], Convert.ToBoolean(bat["plugged"]) ? "Charging" : "On Battery");
            }
            else
            {
                _lblBatteryValue.Text = "Power: Desktop AC Supply";
            }

            string win = stats["active_window"].ToString();
            _lblActiveWinValue.Text = "Active Window: " + (string.IsNullOrEmpty(win) ? "--" : win);

            int vol = Convert.ToInt32(stats["volume"]);
            bool muted = Convert.ToBoolean(stats["muted"]);
            _sliderVolume.Value = vol;
            _btnMute.Text = muted ? "Unmute" : "Mute";
            _lblVolumeValue.Text = muted ? "Master Volume: MUTED" : string.Format("Master Volume: {0}%", vol);

            Dictionary<string, object> pt = stats["power_timer"] as Dictionary<string, object>;
            if (pt != null && Convert.ToBoolean(pt["active"]))
            {
                _cardPowerBanner.Visible = true;
                _lblPowerBannerText.Text = string.Format("⏳ Scheduled {0} in {1} (at {2})",
                    pt["action"].ToString().ToUpperInvariant(), pt["remaining_human"], pt["target_time"]);
            }
            else
            {
                _cardPowerBanner.Visible = false;
            }
        }

        private void RefreshDevicesList()
        {
            if (_devicesListPanel == null) return;
            List<PairedDeviceInfo> list = AuthManager.GetAllDevices();
            _lblDevicesCount.Text = string.Format("Paired Android Devices ({0})", list.Count);
            _devicesListPanel.SuspendLayout();
            _devicesListPanel.Controls.Clear();

            if (list.Count == 0)
            {
                ObsidianCard empty = new ObsidianCard();
                empty.Width = Math.Max(420, _devicesListPanel.ClientSize.Width - 20);
                empty.Height = 110;
                empty.Location = new Point(0, 0);
                empty.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                Label lbl = new Label();
                lbl.Text = "No paired devices yet.\r\nOpen the Android app on the same Wi-Fi and tap Pair — a sleek approval popup will appear here.";
                lbl.Font = new Font("Segoe UI", 9.5f);
                lbl.ForeColor = ThemeColors.TextSecondary;
                lbl.Location = new Point(18, 28);
                lbl.Size = new Size(empty.Width - 36, 54);
                empty.Controls.Add(lbl);
                _devicesListPanel.Controls.Add(empty);
            }
            else
            {
                int y = 0;
                foreach (PairedDeviceInfo d in list)
                {
                    PairedDeviceInfo item = d;
                    ObsidianCard card = new ObsidianCard();
                    card.Width = Math.Max(420, _devicesListPanel.ClientSize.Width - 22);
                    card.Height = 82;
                    card.Location = new Point(0, y);
                    card.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                    Label lblName = new Label();
                    lblName.Text = "📱 " + item.device_name;
                    lblName.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
                    lblName.ForeColor = ThemeColors.TextPrimary;
                    lblName.Location = new Point(18, 16);
                    lblName.AutoSize = true;

                    Label lblMeta = new Label();
                    lblMeta.Text = string.Format("IP: {0}  •  ID: {1}  •  Paired: {2}", item.ip, item.device_id, item.paired_at);
                    lblMeta.Font = new Font("Consolas", 8.8f);
                    lblMeta.ForeColor = ThemeColors.TextSecondary;
                    lblMeta.Location = new Point(18, 46);
                    lblMeta.AutoSize = true;

                    AccentButton btnRevoke = new AccentButton();
                    btnRevoke.Text = "Revoke Access";
                    btnRevoke.NormalColor = ThemeColors.Red;
                    btnRevoke.HoverColor = ThemeColors.RedHover;
                    btnRevoke.Size = new Size(124, 34);
                    btnRevoke.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                    btnRevoke.Location = new Point(card.Width - 142, 24);
                    btnRevoke.Click += delegate
                    {
                        AuthManager.RevokeDevice(item.device_id, item.auth_token);
                        RefreshDevicesList();
                    };

                    card.Controls.Add(lblName);
                    card.Controls.Add(lblMeta);
                    card.Controls.Add(btnRevoke);
                    _devicesListPanel.Controls.Add(card);
                    y += 94;
                }
            }
            _devicesListPanel.ResumeLayout();
        }

        private void RefreshTransfersList()
        {
            if (_transfersListPanel == null) return;
            List<TransferJob> jobs = TransferRegistry.GetRecentCopy();
            _transfersListPanel.SuspendLayout();
            _transfersListPanel.Controls.Clear();

            if (jobs.Count == 0)
            {
                ObsidianCard empty = new ObsidianCard();
                empty.Width = Math.Max(420, _transfersListPanel.ClientSize.Width - 20);
                empty.Height = 96;
                empty.Location = new Point(0, 0);
                empty.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                Label lbl = new Label();
                lbl.Text = "No active or recent transfers in this session.\r\nFiles pushed via SSH or received from Android appear here with live progress.";
                lbl.Font = new Font("Segoe UI", 9.5f);
                lbl.ForeColor = ThemeColors.TextSecondary;
                lbl.Location = new Point(18, 24);
                lbl.Size = new Size(empty.Width - 36, 48);
                empty.Controls.Add(lbl);
                _transfersListPanel.Controls.Add(empty);
            }
            else
            {
                int y = 0;
                foreach (TransferJob j in jobs)
                {
                    TransferJob job = j;
                    ObsidianCard card = new ObsidianCard();
                    card.Width = Math.Max(420, _transfersListPanel.ClientSize.Width - 22);
                    card.Height = 96;
                    card.Location = new Point(0, y);
                    card.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                    Label lblTitle = new Label();
                    lblTitle.Text = string.Format("[{0}]  {1}  ({2})", job.direction.ToUpperInvariant(), job.name, job.size_str);
                    lblTitle.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
                    lblTitle.ForeColor = ThemeColors.TextPrimary;
                    lblTitle.Location = new Point(18, 14);
                    lblTitle.AutoSize = true;

                    Label lblMsg = new Label();
                    lblMsg.Text = string.Format("{0}  •  {1}  {2}", job.status.ToUpperInvariant(), job.message, string.IsNullOrEmpty(job.speed) ? "" : ("(" + job.speed + ")"));
                    lblMsg.Font = new Font("Segoe UI", 8.5f);
                    lblMsg.ForeColor = job.status == "failed" ? ThemeColors.Red : (job.status == "completed" ? ThemeColors.Emerald : ThemeColors.TextSecondary);
                    lblMsg.Location = new Point(18, 39);
                    lblMsg.Size = new Size(Math.Max(220, card.Width - 190), 20);

                    ProgressStrip bar = new ProgressStrip();
                    bar.Value = job.progress;
                    bar.FillColor = job.status == "completed" ? ThemeColors.Emerald : (job.status == "failed" ? ThemeColors.Red : ThemeColors.Blue);
                    bar.Location = new Point(18, 66);
                    bar.Width = Math.Max(200, card.Width - 220);
                    bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

                    if (job.status == "running")
                    {
                        AccentButton btnCancel = new AccentButton();
                        btnCancel.Text = "Cancel";
                        btnCancel.NormalColor = ThemeColors.Red;
                        btnCancel.HoverColor = ThemeColors.RedHover;
                        btnCancel.Size = new Size(92, 30);
                        btnCancel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                        btnCancel.Location = new Point(card.Width - 112, 32);
                        btnCancel.Click += delegate { TransferRegistry.Cancel(job.job_id); };
                        card.Controls.Add(btnCancel);
                    }
                    else if (!string.IsNullOrEmpty(job.file_path) && File.Exists(job.file_path))
                    {
                        AccentButton btnOpen = new AccentButton();
                        btnOpen.Text = "Reveal";
                        btnOpen.NormalColor = ThemeColors.SurfaceButton;
                        btnOpen.HoverColor = ThemeColors.SurfaceButtonHover;
                        btnOpen.BorderColor = ThemeColors.Border;
                        btnOpen.Size = new Size(92, 30);
                        btnOpen.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                        btnOpen.Location = new Point(card.Width - 112, 32);
                        btnOpen.Click += delegate
                        {
                            try { Process.Start("explorer.exe", "/select,\"" + job.file_path + "\""); } catch { }
                        };
                        card.Controls.Add(btnOpen);
                    }

                    card.Controls.Add(lblTitle);
                    card.Controls.Add(lblMsg);
                    card.Controls.Add(bar);
                    _transfersListPanel.Controls.Add(card);
                    y += 108;
                }
            }
            _transfersListPanel.ResumeLayout();
        }

        private void RunFirewallHelper()
        {
            bool ok = StartupManager.ConfigureWindowsFirewall(Program.Settings.port, Program.Settings.discovery_port);
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = "firewall_cfg",
                kind = ok ? "success" : "warning",
                title = ok ? "Windows Firewall Updated" : "Firewall Update Cancelled",
                subtitle = ok
                    ? string.Format("Allowed Private/Domain ports TCP {0} & UDP {1}", Program.Settings.port, Program.Settings.discovery_port)
                    : "Administrator approval is required to add netsh firewall rules.",
                badge = ok ? "ALLOWED" : "SKIPPED",
                duration_ms = 4000,
                sound = ok ? "done" : "error"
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
                duration_ms = 0
            });
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err;
                bool ok = StartupManager.InstallWin11Share(out err);
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "win11_share_cfg",
                    kind = ok ? "success" : "warning",
                    title = ok ? "Windows 11 Share Enabled" : "Win11 Share Setup Cancelled",
                    subtitle = ok
                        ? "Right-click any file, photo or link -> Share -> PC Controller"
                        : err,
                    badge = ok ? "READY" : "FAILED",
                    duration_ms = 5000,
                    sound = ok ? "done" : "error"
                });
            });
        }

        private void RunUpdateCheckInteractive()
        {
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
                    _btnInstallUpdate.Text = "Install v" + res.LatestVersion + " Now";
                    _btnInstallUpdate.Enabled = true;
                }
                else
                {
                    _lblUpdateStatus.Text = string.Format("Up to date! You are running v{0}.", AppPaths.Version);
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
