using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PCControllerApp
{
    internal static class TikTokEngine
    {
        public const int CdpPort = 9235;
        private static readonly object StateLock = new object();
        private static int _flowGen = 0;
        private static string _stage = "stopped";
        private static string _message = "Not running";
        private static bool _loggedIn = false;
        private static bool _topmost = true;
        private static bool _miniCssEnabled = true;
        private static bool _videoMuted = false;
        private static string _lastUrl = "";
        private static int _lastPid = 0;

        private const string MiniCssJs =
            "(function(){var id='pc-ctrl-tiktok-mini';" +
            "var css=`" +
            "header, [data-e2e=\"nav-bar\"], [class*=\"DivHeaderContainer\"], [class*=\"DivSideNavContainer\"], " +
            "[class*=\"DivLeftSidebar\"], [data-e2e=\"left-sidebar\"], footer, [class*=\"DivPromotionBanner\"], " +
            "[class*=\"DivDownloadApp\"], [data-e2e=\"download-app\"], [class*=\"DivCookieBanner\"] { display: none !important; } " +
            "[class*=\"DivBrowserModeContainer\"], [data-e2e=\"browse-video\"] { " +
            "position: fixed !important; inset: 0 !important; width: 100vw !important; height: 100vh !important; " +
            "z-index: 2147483000 !important; background: #000 !important; margin: 0 !important; padding: 0 !important; } " +
            "[class*=\"DivBrowserModeContainer\"] [class*=\"DivVideoContainer\"] { " +
            "position: fixed !important; inset: 0 !important; width: 100vw !important; height: 100vh !important; " +
            "max-width: 100vw !important; max-height: 100vh !important; flex: none !important; background: #000 !important; } " +
            "[class*=\"DivBrowserModeContainer\"] [class*=\"DivContentContainer\"] { display: none !important; } " +
            "[data-e2e=\"browse-close\"] { opacity: 0.25 !important; transition: opacity .2s; z-index: 2147483600 !important; } " +
            "[data-e2e=\"browse-close\"]:hover { opacity: 1 !important; } " +
            "[data-e2e=\"arrow-left\"], [data-e2e=\"arrow-right\"] { opacity: 0.22 !important; transition: opacity .2s; z-index: 2147483600 !important; } " +
            "[data-e2e=\"arrow-left\"]:hover, [data-e2e=\"arrow-right\"]:hover { opacity: 1 !important; } " +
            "html, body { overflow: hidden !important; background: #000 !important; margin: 0 !important; padding: 0 !important; } " +
            "video { object-fit: contain !important; background: #000 !important; max-width: 100vw !important; max-height: 100vh !important; } " +
            "`;" +
            "var el=document.getElementById(id);" +
            "if(!el){el=document.createElement('style');el.id=id;document.head.appendChild(el);}" +
            "el.textContent=css;" +
            "return 'on';" +
            "})()";

        private const string RemoveMiniCssJs =
            "(function(){var el=document.getElementById('pc-ctrl-tiktok-mini');if(el){el.remove();return 'off';}return 'none';})()";

        private static string GetPidFilePath()
        {
            try
            {
                string dir = AppPaths.DataDir;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return Path.Combine(dir, "tiktok_mini.pid");
            }
            catch { return Path.Combine(Path.GetTempPath(), "pccontroller_tiktok_mini.pid"); }
        }

        private static void SavePid(int pid)
        {
            _lastPid = pid;
            try { File.WriteAllText(GetPidFilePath(), pid.ToString(), Encoding.ASCII); } catch { }
        }

        private static int LoadSavedPid()
        {
            if (_lastPid > 0) return _lastPid;
            try
            {
                string p = GetPidFilePath();
                if (File.Exists(p))
                {
                    int v;
                    if (int.TryParse(File.ReadAllText(p, Encoding.ASCII).Trim(), out v)) return v;
                }
            }
            catch { }
            return 0;
        }

        private static void SetState(string stage, string message, bool? loggedIn = null)
        {
            lock (StateLock)
            {
                _stage = stage;
                _message = message;
                if (loggedIn.HasValue) _loggedIn = loggedIn.Value;
            }
        }

        public static string FindBrowserExe()
        {
            string local = "";
            try { local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } catch { }
            string[] candidates = new string[]
            {
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                string.IsNullOrEmpty(local) ? "" : Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (!string.IsNullOrEmpty(candidates[i]) && File.Exists(candidates[i]))
                    return candidates[i];
            }
            return "";
        }

        private static bool IsCdpAlive()
        {
            try
            {
                string json = HttpGet("http://127.0.0.1:" + CdpPort + "/json/version", 700);
                return !string.IsNullOrEmpty(json) && json.Contains("webSocketDebuggerUrl");
            }
            catch { return false; }
        }

        public static Dictionary<string, object> GetStatus()
        {
            bool running = IsCdpAlive();
            int vol = 50;
            bool pcMuted = false;
            try { AudioEngine.GetState(out vol, out pcMuted); } catch { }

            Dictionary<string, object> r = new Dictionary<string, object>();
            lock (StateLock)
            {
                if (!running && _stage != "starting")
                {
                    _stage = "stopped";
                    _message = "Not running";
                }
                r["status"] = "success";
                r["running"] = running;
                r["stage"] = _stage;
                r["message"] = _message;
                r["logged_in"] = _loggedIn;
                r["topmost"] = _topmost;
                r["mini_mode"] = _miniCssEnabled;
                r["video_muted"] = _videoMuted;
                r["volume"] = vol;
                r["pc_muted"] = pcMuted;
                r["url"] = _lastUrl;
            }
            return r;
        }

        public static Dictionary<string, object> ExecuteAction(string action, bool reopenLiked)
        {
            string act = (action ?? "").Trim().ToLowerInvariant();
            if (act == "launch" || act == "open" || act == "start")
            {
                return LaunchOrFocus(reopenLiked);
            }
            if (act == "liked" || act == "latest")
            {
                if (!IsCdpAlive()) return LaunchOrFocus(true);
                int gen = Interlocked.Increment(ref _flowGen);
                SetState("opening_profile", "Opening Liked videos…");
                ThreadPool.QueueUserWorkItem(delegate { RunAutoOpenLikedFlow(gen, true); });
                return GetStatus();
            }
            if (act == "next" || act == "down")
            {
                return NavigateVideo(true);
            }
            if (act == "prev" || act == "previous" || act == "up")
            {
                return NavigateVideo(false);
            }
            if (act == "play_pause" || act == "toggle" || act == "space")
            {
                return TogglePlayPause();
            }
            if (act == "video_mute" || act == "mute_video")
            {
                return ToggleVideoMute();
            }
            if (act == "topmost" || act == "pin")
            {
                bool nextTop;
                lock (StateLock) { _topmost = !_topmost; nextTop = _topmost; }
                TriggerWindowPosition(nextTop);
                Dictionary<string, object> r = GetStatus();
                r["message"] = nextTop ? "Pinned on top" : "Unpinned";
                return r;
            }
            if (act == "toggle_mini" || act == "mini")
            {
                bool nextMini;
                lock (StateLock) { _miniCssEnabled = !_miniCssEnabled; nextMini = _miniCssEnabled; }
                string wsUrl = GetActiveTikTokPageWsUrl();
                if (!string.IsNullOrEmpty(wsUrl))
                {
                    CdpEval(wsUrl, nextMini ? MiniCssJs : RemoveMiniCssJs, 2500);
                }
                Dictionary<string, object> r = GetStatus();
                r["message"] = nextMini ? "Mini phone view ON" : "Full TikTok view ON";
                return r;
            }
            if (act == "close" || act == "stop" || act == "exit")
            {
                return CloseMiniWindow();
            }
            Dictionary<string, object> err = GetStatus();
            err["status"] = "error";
            err["message"] = "Unknown TikTok action: " + act;
            return err;
        }

        private static Dictionary<string, object> LaunchOrFocus(bool forceLikedNav)
        {
            bool alive = IsCdpAlive();
            int gen = Interlocked.Increment(ref _flowGen);
            bool needTopmost;
            lock (StateLock)
            {
                _miniCssEnabled = true;
                needTopmost = _topmost;
            }

            if (!alive)
            {
                SetState("starting", "Starting mini TikTok on PC…");
                AppLogger.Info("TikTok", "Launching mini TikTok window...");
#if SERVICE_HOST
                if (MachinePaths.IsRunningAsSystem())
                {
                    bool launched = WinlogonHelper.RunAsUserInActiveSession("--tiktok-launch", 0);
                    if (!launched)
                    {
                        SetState("error", "Could not launch in active user session");
                        Dictionary<string, object> er = GetStatus();
                        er["status"] = "error";
                        return er;
                    }
                }
                else
                {
                    LaunchBrowserInteractive();
                }
#else
                LaunchBrowserInteractive();
#endif
                ThreadPool.QueueUserWorkItem(delegate { RunAutoOpenLikedFlow(gen, true); });
            }
            else
            {
                TriggerWindowPosition(needTopmost);
                string wsUrl = GetActiveTikTokPageWsUrl();
                if (forceLikedNav || string.IsNullOrEmpty(wsUrl) || !_lastUrl.Contains("/video/"))
                {
                    SetState("opening_profile", "Jumping to latest Liked video…");
                    ThreadPool.QueueUserWorkItem(delegate { RunAutoOpenLikedFlow(gen, true); });
                }
                else
                {
                    SetState("ready", "Ready • Swipe or adjust volume");
                    if (_miniCssEnabled) CdpEval(wsUrl, MiniCssJs, 2500);
                }
            }

            return GetStatus();
        }

        public static void LaunchBrowserInteractive()
        {
            string browser = FindBrowserExe();
            if (string.IsNullOrEmpty(browser))
            {
                SetState("error", "Chrome / Edge not found on PC");
                return;
            }
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string profileDir = Path.Combine(local, "PCController", "TikTokProfile");
                if (!Directory.Exists(profileDir)) Directory.CreateDirectory(profileDir);

                Rectangle wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1280, 720);
                int w = Math.Min(420, Math.Max(360, wa.Width / 3));
                int h = Math.Min(780, Math.Max(520, wa.Height - 40));
                int x = Math.Max(wa.Left, wa.Right - w - 16);
                int y = wa.Top + Math.Max(0, (wa.Height - h) / 2);

                string args = string.Format(
                    "--app=\"https://www.tiktok.com/\" " +
                    "--user-data-dir=\"{0}\" " +
                    "--remote-debugging-port={1} " +
                    "--remote-debugging-address=127.0.0.1 " +
                    "--window-size={2},{3} " +
                    "--window-position={4},{5} " +
                    "--no-first-run --no-default-browser-check " +
                    "--disable-extensions --disable-sync --disable-default-apps " +
                    "--disable-background-networking --disable-component-update " +
                    "--disable-features=TranslateUI " +
                    "--autoplay-policy=no-user-gesture-required",
                    profileDir, CdpPort, w, h, x, y);

                ProcessStartInfo psi = new ProcessStartInfo(browser, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = false;
                psi.WindowStyle = ProcessWindowStyle.Normal;
                Process proc = Process.Start(psi);
                if (proc != null) SavePid(proc.Id);
            }
            catch (Exception ex)
            {
                AppLogger.Info("TikTok", "Launch failed: " + ex.Message);
                SetState("error", "Launch failed: " + ex.Message);
            }
        }

        private static void TriggerWindowPosition(bool topmost)
        {
#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                WinlogonHelper.RunAsUserInActiveSession("--tiktok-position " + (topmost ? "1" : "0"), 3000);
                return;
            }
#endif
            PositionTikTokWindowInteractive(topmost);
        }

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int SW_RESTORE = 9;

        public static void PositionTikTokWindowInteractive(bool topmost)
        {
            try
            {
                int targetPid = LoadSavedPid();
                IntPtr found = IntPtr.Zero;
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    StringBuilder cls = new StringBuilder(64);
                    GetClassName(hWnd, cls, 64);
                    if (cls.ToString() != "Chrome_WidgetWin_1") return true;

                    StringBuilder title = new StringBuilder(256);
                    GetWindowText(hWnd, title, 256);
                    string t = title.ToString();
                    if (string.IsNullOrWhiteSpace(t)) return true;

                    uint wpid;
                    GetWindowThreadProcessId(hWnd, out wpid);
                    if ((targetPid > 0 && (int)wpid == targetPid) || t.IndexOf("TikTok", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        found = hWnd;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);

                if (found != IntPtr.Zero)
                {
                    Rectangle wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1280, 720);
                    int w = Math.Min(420, Math.Max(360, wa.Width / 3));
                    int h = Math.Min(780, Math.Max(520, wa.Height - 40));
                    int x = Math.Max(wa.Left, wa.Right - w - 16);
                    int y = wa.Top + Math.Max(0, (wa.Height - h) / 2);
                    ShowWindow(found, SW_RESTORE);
                    SetWindowPos(found, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, x, y, w, h, SWP_SHOWWINDOW);
                    SetForegroundWindow(found);
                }
            }
            catch { }
        }

        private static void RunAutoOpenLikedFlow(int gen, bool forceRestartToLiked)
        {
            try
            {
                // Step 1: Wait for CDP target
                string wsUrl = "";
                for (int i = 0; i < 40; i++)
                {
                    if (gen != Volatile.Read(ref _flowGen)) return;
                    wsUrl = GetActiveTikTokPageWsUrl();
                    if (!string.IsNullOrEmpty(wsUrl)) break;
                    Thread.Sleep(400);
                }
                if (string.IsNullOrEmpty(wsUrl))
                {
                    SetState("error", "TikTok mini window did not start");
                    return;
                }

                TriggerWindowPosition(_topmost);

                bool clickedProfile = false;
                bool clickedLiked = false;
                bool clickedFirstVideo = false;
                bool loginWaiting = false;
                DateTime deadline = DateTime.UtcNow.AddSeconds(55);

                while (DateTime.UtcNow < deadline)
                {
                    if (gen != Volatile.Read(ref _flowGen)) return;

                    wsUrl = GetActiveTikTokPageWsUrl();
                    if (string.IsNullOrEmpty(wsUrl))
                    {
                        SetState("stopped", "TikTok window closed");
                        return;
                    }

                    string probeJs =
                        "(function(){" +
                        "var url = location.href || '';" +
                        "var path = location.pathname || '';" +
                        "var rs = document.readyState;" +
                        "var navProf = document.querySelector('a[data-e2e=\"nav-profile\"]');" +
                        "var loginBtn = document.querySelector('[data-e2e=\"top-login-button\"], [data-e2e=\"nav-login-button\"]');" +
                        "var likedTab = document.querySelector('[data-e2e=\"liked-tab\"]');" +
                        "if(!likedTab){" +
                        "  var tabs = document.querySelectorAll('[role=\"tab\"], p[class*=\"PLiked\"], div[class*=\"DivTabItem\"]');" +
                        "  for(var i=0;i<tabs.length;i++){" +
                        "    var tx=(tabs[i].innerText||'').trim().toLowerCase();" +
                        "    if(tx==='liked'||tx==='أعجبتني'||tx===\"j'aime\"||tx==='me gusta'||tx==='curtidas'){likedTab=tabs[i];break;}" +
                        "  }" +
                        "}" +
                        "var likedSelected = likedTab && (likedTab.getAttribute('aria-selected')==='true' || (likedTab.className||'').toString().toLowerCase().indexOf('active')>=0);" +
                        "var firstVid = document.querySelector('[data-e2e=\"user-liked-item\"] a, [data-e2e=\"user-liked-item\"]');" +
                        "if(!firstVid && likedSelected){" +
                        "  firstVid = document.querySelector('a[href*=\"/video/\"]');" +
                        "}" +
                        "var browseVid = document.querySelector('[data-e2e=\"browse-video\"], [class*=\"DivBrowserModeContainer\"] video');" +
                        "var bodyText = (document.body ? (document.body.innerText||'') : '').slice(0,1800).toLowerCase();" +
                        "var emptyLiked = likedSelected && !firstVid && (bodyText.indexOf('no liked videos')>=0 || bodyText.indexOf('liked videos are private')>=0 || bodyText.indexOf('لم تقم بالإعجاب')>=0);" +
                        "var loggedIn = !!navProf || (path.indexOf('/@')===0 && !loginBtn) || (!!likedTab && !loginBtn);" +
                        "var loggedOut = (!navProf && (!!loginBtn || path.indexOf('/login')>=0));" +
                        "return JSON.stringify({" +
                        "  url:url, path:path, rs:rs, loggedIn:loggedIn, loggedOut:loggedOut," +
                        "  hasNavProf:!!navProf, navProfHref:navProf?(navProf.getAttribute('href')||''):''," +
                        "  hasLikedTab:!!likedTab, likedSelected:!!likedSelected," +
                        "  hasFirstVid:!!firstVid, hasBrowseVid:!!browseVid, emptyLiked:!!emptyLiked" +
                        "});" +
                        "})()";

                    string raw = CdpEval(wsUrl, probeJs, 4000);
                    if (string.IsNullOrEmpty(raw))
                    {
                        Thread.Sleep(700);
                        continue;
                    }

                    JavaScriptSerializer jss = new JavaScriptSerializer();
                    Dictionary<string, object> st = null;
                    try { st = jss.Deserialize<Dictionary<string, object>>(raw); } catch { }
                    if (st == null) { Thread.Sleep(700); continue; }

                    string url = GetDictStr(st, "url");
                    string path = GetDictStr(st, "path");
                    bool loggedIn = GetDictBool(st, "loggedIn");
                    bool loggedOut = GetDictBool(st, "loggedOut");
                    bool hasNavProf = GetDictBool(st, "hasNavProf");
                    string navProfHref = GetDictStr(st, "navProfHref");
                    bool hasLikedTab = GetDictBool(st, "hasLikedTab");
                    bool likedSelected = GetDictBool(st, "likedSelected");
                    bool hasFirstVid = GetDictBool(st, "hasFirstVid");
                    bool hasBrowseVid = GetDictBool(st, "hasBrowseVid");
                    bool emptyLiked = GetDictBool(st, "emptyLiked");

                    lock (StateLock) { _lastUrl = url; }

                    // Ready check: video modal opened!
                    if ((url.Contains("/video/") || hasBrowseVid) && !forceRestartToLiked)
                    {
                        ApplyReadyPolish(wsUrl);
                        return;
                    }
                    if (clickedFirstVideo && (url.Contains("/video/") || hasBrowseVid))
                    {
                        ApplyReadyPolish(wsUrl);
                        return;
                    }

                    // Check login required
                    if (loggedOut && !loggedIn)
                    {
                        if (!loginWaiting)
                        {
                            loginWaiting = true;
                            deadline = DateTime.UtcNow.AddSeconds(180); // give owner 3 minutes for first-time login
                        }
                        SetState("login_required", "Sign in on PC once (waiting…)", false);
                        Thread.Sleep(1800);
                        continue;
                    }

                    if (loggedIn)
                    {
                        lock (StateLock) { _loggedIn = true; }
                        if (loginWaiting)
                        {
                            loginWaiting = false;
                            deadline = DateTime.UtcNow.AddSeconds(45);
                        }
                    }

                    // Dismiss existing video modal if restarting to Liked
                    if (forceRestartToLiked && (url.Contains("/video/") || hasBrowseVid) && !clickedFirstVideo)
                    {
                        CdpEval(wsUrl, "(function(){var c=document.querySelector('[data-e2e=\"browse-close\"]');if(c)c.click();})()", 2500);
                        CdpEval(wsUrl, RemoveMiniCssJs, 2000);
                        forceRestartToLiked = false;
                        Thread.Sleep(450);
                        continue;
                    }

                    // If we're on a user profile page (/@...)
                    bool onProfile = path.StartsWith("/@") && !url.Contains("/video/");
                    if (!onProfile)
                    {
                        SetState("opening_profile", "Opening your profile…", true);
                        if (!clickedProfile && hasNavProf)
                        {
                            clickedProfile = true;
                            if (!string.IsNullOrEmpty(navProfHref) && navProfHref.StartsWith("/@"))
                            {
                                CdpSendMethod(wsUrl, "Page.navigate", new Dictionary<string, object> { { "url", "https://www.tiktok.com" + navProfHref } }, 4000);
                            }
                            else
                            {
                                CdpEval(wsUrl, "(function(){var a=document.querySelector('a[data-e2e=\"nav-profile\"]');if(a)a.click();})()", 3000);
                            }
                            Thread.Sleep(1300);
                            continue;
                        }
                        else if (!clickedProfile && loggedIn)
                        {
                            CdpSendMethod(wsUrl, "Page.navigate", new Dictionary<string, object> { { "url", "https://www.tiktok.com/profile" } }, 4000);
                            clickedProfile = true;
                            Thread.Sleep(1500);
                            continue;
                        }
                        Thread.Sleep(800);
                        continue;
                    }

                    // On profile — click Liked tab
                    if (!likedSelected)
                    {
                        SetState("opening_liked", "Opening Liked tab…", true);
                        if (hasLikedTab)
                        {
                            if (!clickedLiked)
                            {
                                clickedLiked = true;
                                CdpEval(wsUrl,
                                    "(function(){" +
                                    "var t=document.querySelector('[data-e2e=\"liked-tab\"]');" +
                                    "if(!t){var tabs=document.querySelectorAll('[role=\"tab\"], p[class*=\"PLiked\"], div[class*=\"DivTabItem\"]');" +
                                    "for(var i=0;i<tabs.length;i++){var tx=(tabs[i].innerText||'').trim().toLowerCase();" +
                                    "if(tx==='liked'||tx==='أعجبتني'||tx===\"j'aime\"||tx==='me gusta'||tx==='curtidas'){t=tabs[i];break;}}}" +
                                    "if(t){t.scrollIntoView({block:'center'});t.click();return 'clicked';}return 'missing';" +
                                    "})()", 3000);
                            }
                            Thread.Sleep(1000);
                            // Allow retry after a couple ticks if tab still not active
                            if (!clickedFirstVideo) clickedLiked = false;
                            continue;
                        }
                        Thread.Sleep(800);
                        continue;
                    }

                    // Liked tab selected — check empty or click latest video
                    if (emptyLiked)
                    {
                        SetState("error", "No liked videos found (or list is private)", true);
                        return;
                    }

                    SetState("opening_latest", "Opening latest Liked video…", true);
                    if (hasFirstVid)
                    {
                        clickedFirstVideo = true;
                        CdpEval(wsUrl,
                            "(function(){" +
                            "var el=document.querySelector('[data-e2e=\"user-liked-item\"] a, [data-e2e=\"user-liked-item\"]');" +
                            "if(!el){el=document.querySelector('a[href*=\"/video/\"]');}" +
                            "if(el){el.scrollIntoView({block:'center'});el.click();return 'ok';}" +
                            "return 'none';" +
                            "})()", 3000);
                        Thread.Sleep(1000);
                        continue;
                    }

                    Thread.Sleep(700);
                }

                // Timeout fallback
                SetState("ready", "TikTok opened • Tap Liked if needed");
            }
            catch (Exception ex)
            {
                AppLogger.Info("TikTok", "Auto-flow error: " + ex.Message);
                SetState("error", "Error: " + ex.Message);
            }
        }

        private static void ApplyReadyPolish(string wsUrl)
        {
            Thread.Sleep(350);
            if (_miniCssEnabled)
            {
                CdpEval(wsUrl, MiniCssJs, 3000);
            }
            string unmuteJs =
                "(function(){" +
                "var vs=document.querySelectorAll('video');" +
                "for(var i=0;i<vs.length;i++){try{vs[i].muted=false;vs[i].volume=1.0;if(vs[i].paused)vs[i].play().catch(function(){});}catch(e){}}" +
                "return vs.length;" +
                "})()";
            CdpEval(wsUrl, unmuteJs, 2500);
            lock (StateLock) { _videoMuted = false; }
            TriggerWindowPosition(_topmost);
            SetState("ready", "Ready • Swipe or adjust volume", true);
        }

        private static Dictionary<string, object> NavigateVideo(bool next)
        {
            string wsUrl = GetActiveTikTokPageWsUrl();
            if (!string.IsNullOrEmpty(wsUrl))
            {
                // Prefer clicking TikTok modal chevron if visible, else real ArrowDown/ArrowUp via CDP
                string btnSel = next ? "[data-e2e=\"arrow-right\"]" : "[data-e2e=\"arrow-left\"]";
                string clickRes = CdpEval(wsUrl,
                    "(function(){" +
                    "var b=document.querySelector('" + btnSel + "');" +
                    "if(b && !b.disabled && b.offsetParent!==null){b.click();return 'clicked';}" +
                    "return 'none';" +
                    "})()", 2000);

                if (clickRes != "clicked")
                {
                    CdpKeyPress(wsUrl, next ? "ArrowDown" : "ArrowUp", next ? 40 : 38);
                }

                // Re-apply mini CSS & keep unmuted after brief settle
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(300);
                    if (_miniCssEnabled) CdpEval(wsUrl, MiniCssJs, 2000);
                    if (!_videoMuted)
                    {
                        CdpEval(wsUrl, "(function(){var vs=document.querySelectorAll('video');for(var i=0;i<vs.length;i++){try{if(!vs[i].paused){vs[i].muted=false;vs[i].volume=1.0;}}catch(e){}}})()", 1500);
                    }
                });

                Dictionary<string, object> r = GetStatus();
                r["nav"] = next ? "next" : "prev";
                return r;
            }

            // Fallback: Win32 key press on active desktop
            InputEngine.SendShortcut(next ? "down" : "up");
            Dictionary<string, object> rf = GetStatus();
            rf["nav"] = next ? "next" : "prev";
            return rf;
        }

        private static Dictionary<string, object> TogglePlayPause()
        {
            string wsUrl = GetActiveTikTokPageWsUrl();
            if (!string.IsNullOrEmpty(wsUrl))
            {
                string res = CdpEval(wsUrl,
                    "(function(){" +
                    "var vs=document.querySelectorAll('video');" +
                    "var target=null;" +
                    "for(var i=0;i<vs.length;i++){var r=vs[i].getBoundingClientRect();if(r.width>100&&r.height>100){target=vs[i];break;}}" +
                    "if(!target && vs.length>0) target=vs[0];" +
                    "if(!target) return 'none';" +
                    "if(target.paused){target.play().catch(function(){});return 'playing';}" +
                    "target.pause();return 'paused';" +
                    "})()", 2000);
                if (res == "none") CdpKeyPress(wsUrl, " ", 32);
                Dictionary<string, object> r = GetStatus();
                r["playback"] = res;
                return r;
            }
            InputEngine.SendShortcut("space");
            return GetStatus();
        }

        private static Dictionary<string, object> ToggleVideoMute()
        {
            string wsUrl = GetActiveTikTokPageWsUrl();
            if (!string.IsNullOrEmpty(wsUrl))
            {
                bool nextMute;
                lock (StateLock) { _videoMuted = !_videoMuted; nextMute = _videoMuted; }
                CdpEval(wsUrl,
                    "(function(m){var vs=document.querySelectorAll('video');for(var i=0;i<vs.length;i++){try{vs[i].muted=m;}catch(e){}}return m?'muted':'unmuted';})(" + (nextMute ? "true" : "false") + ")",
                    2000);
            }
            return GetStatus();
        }

        private static Dictionary<string, object> CloseMiniWindow()
        {
            Interlocked.Increment(ref _flowGen);
            string wsUrl = GetActiveTikTokPageWsUrl();
            if (!string.IsNullOrEmpty(wsUrl))
            {
                try { CdpSendMethod(wsUrl, "Browser.close", null, 2000); } catch { }
            }
            else
            {
                try
                {
                    string ver = HttpGet("http://127.0.0.1:" + CdpPort + "/json/version", 800);
                    if (!string.IsNullOrEmpty(ver))
                    {
                        JavaScriptSerializer jss = new JavaScriptSerializer();
                        Dictionary<string, object> v = jss.Deserialize<Dictionary<string, object>>(ver);
                        string bws = GetDictStr(v, "webSocketDebuggerUrl");
                        if (!string.IsNullOrEmpty(bws)) CdpSendMethod(bws, "Browser.close", null, 2000);
                    }
                }
                catch { }
            }

            // Verify exit cleanly after brief delay; only touch tracked PID
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(1200);
                if (IsCdpAlive())
                {
                    int pid = LoadSavedPid();
                    if (pid > 0)
                    {
                        try
                        {
                            Process p = Process.GetProcessById(pid);
                            if (p != null && !p.HasExited)
                            {
                                string n = (p.ProcessName ?? "").ToLowerInvariant();
                                if (n == "chrome" || n == "msedge")
                                {
                                    p.CloseMainWindow();
                                    if (!p.WaitForExit(1500)) p.Kill();
                                }
                            }
                        }
                        catch { }
                    }
                }
            });

            _lastPid = 0;
            try { if (File.Exists(GetPidFilePath())) File.Delete(GetPidFilePath()); } catch { }
            SetState("stopped", "Closed");
            return GetStatus();
        }

        private static string GetActiveTikTokPageWsUrl()
        {
            try
            {
                string json = HttpGet("http://127.0.0.1:" + CdpPort + "/json/list", 1200);
                if (string.IsNullOrEmpty(json)) return "";
                JavaScriptSerializer jss = new JavaScriptSerializer();
                System.Collections.ArrayList arr = jss.Deserialize<System.Collections.ArrayList>(json);
                if (arr == null) return "";
                string fallback = "";
                for (int i = 0; i < arr.Count; i++)
                {
                    Dictionary<string, object> item = arr[i] as Dictionary<string, object>;
                    if (item == null) continue;
                    string type = GetDictStr(item, "type");
                    if (type != "page") continue;
                    string url = GetDictStr(item, "url");
                    string ws = GetDictStr(item, "webSocketDebuggerUrl");
                    if (string.IsNullOrEmpty(ws)) continue;
                    if (url.IndexOf("tiktok.com", StringComparison.OrdinalIgnoreCase) >= 0) return ws;
                    if (string.IsNullOrEmpty(fallback)) fallback = ws;
                }
                return fallback;
            }
            catch { return ""; }
        }

        private static string CdpEval(string wsUrl, string jsExpr, int timeoutMs)
        {
            try
            {
                Dictionary<string, object> prms = new Dictionary<string, object>();
                prms["expression"] = jsExpr;
                prms["returnByValue"] = true;
                prms["awaitPromise"] = false;
                string resp = CdpSendMethod(wsUrl, "Runtime.evaluate", prms, timeoutMs);
                if (string.IsNullOrEmpty(resp)) return "";
                JavaScriptSerializer jss = new JavaScriptSerializer();
                jss.MaxJsonLength = 1024 * 1024 * 2;
                Dictionary<string, object> root = jss.Deserialize<Dictionary<string, object>>(resp);
                if (root == null || !root.ContainsKey("result")) return "";
                Dictionary<string, object> r1 = root["result"] as Dictionary<string, object>;
                if (r1 == null || !r1.ContainsKey("result")) return "";
                Dictionary<string, object> r2 = r1["result"] as Dictionary<string, object>;
                if (r2 == null || !r2.ContainsKey("value") || r2["value"] == null) return "";
                return r2["value"].ToString();
            }
            catch { return ""; }
        }

        private static void CdpKeyPress(string wsUrl, string key, int vkCode)
        {
            try
            {
                string code = key == " " ? "Space" : key;
                Dictionary<string, object> down = new Dictionary<string, object>();
                down["type"] = "keyDown";
                down["key"] = key;
                down["code"] = code;
                down["windowsVirtualKeyCode"] = vkCode;
                down["nativeVirtualKeyCode"] = vkCode;
                CdpSendMethod(wsUrl, "Input.dispatchKeyEvent", down, 1500);

                Dictionary<string, object> up = new Dictionary<string, object>();
                up["type"] = "keyUp";
                up["key"] = key;
                up["code"] = code;
                up["windowsVirtualKeyCode"] = vkCode;
                up["nativeVirtualKeyCode"] = vkCode;
                CdpSendMethod(wsUrl, "Input.dispatchKeyEvent", up, 1500);
            }
            catch { }
        }

        private static string CdpSendMethod(string wsUrl, string method, Dictionary<string, object> prms, int timeoutMs)
        {
            if (string.IsNullOrEmpty(wsUrl)) return "";
            try
            {
                Uri uri = new Uri(wsUrl);
                string path = uri.PathAndQuery;
                using (TcpClient tcp = new TcpClient())
                {
                    IAsyncResult ar = tcp.BeginConnect(uri.Host, uri.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(Math.Min(timeoutMs, 1500))) return "";
                    tcp.EndConnect(ar);
                    tcp.ReceiveTimeout = timeoutMs;
                    tcp.SendTimeout = timeoutMs;
                    NetworkStream ns = tcp.GetStream();

                    byte[] keyBytes = new byte[16];
                    using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(keyBytes);
                    string wsKey = Convert.ToBase64String(keyBytes);

                    string handshake =
                        "GET " + path + " HTTP/1.1\r\n" +
                        "Host: " + uri.Host + ":" + uri.Port + "\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Connection: Upgrade\r\n" +
                        "Sec-WebSocket-Key: " + wsKey + "\r\n" +
                        "Sec-WebSocket-Version: 13\r\n\r\n";
                    byte[] hBytes = Encoding.ASCII.GetBytes(handshake);
                    ns.Write(hBytes, 0, hBytes.Length);
                    ns.Flush();

                    // Read HTTP 101 headers
                    StringBuilder hdr = new StringBuilder();
                    int match = 0;
                    int b;
                    while (match < 4 && (b = ns.ReadByte()) >= 0)
                    {
                        hdr.Append((char)b);
                        if ((match == 0 || match == 2) && b == '\r') match++;
                        else if ((match == 1 || match == 3) && b == '\n') match++;
                        else match = (b == '\r') ? 1 : 0;
                    }
                    if (!hdr.ToString().Contains("101")) return "";

                    // Send JSON frame
                    JavaScriptSerializer jss = new JavaScriptSerializer();
                    Dictionary<string, object> cmd = new Dictionary<string, object>();
                    cmd["id"] = 1;
                    cmd["method"] = method;
                    if (prms != null) cmd["params"] = prms;
                    byte[] payload = Encoding.UTF8.GetBytes(jss.Serialize(cmd));
                    SendWsFrame(ns, 0x1, payload);

                    // Read frames until response with id == 1
                    DateTime limit = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    while (DateTime.UtcNow < limit)
                    {
                        int opcode;
                        byte[] msg = ReadWsMessage(ns, out opcode);
                        if (msg == null) break;
                        if (opcode == 0x8) break; // close
                        if (opcode == 0x9) { SendWsFrame(ns, 0xA, msg); continue; } // ping -> pong
                        if (opcode == 0x1)
                        {
                            string txt = Encoding.UTF8.GetString(msg);
                            if (txt.Contains("\"id\":1") || txt.Contains("\"id\": 1")) return txt;
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        private static void SendWsFrame(NetworkStream ns, byte opcode, byte[] payload)
        {
            byte[] mask = new byte[4];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(mask);

            MemoryStream ms = new MemoryStream();
            ms.WriteByte((byte)(0x80 | opcode));
            long len = payload != null ? payload.Length : 0;
            if (len < 126)
            {
                ms.WriteByte((byte)(0x80 | (int)len));
            }
            else if (len <= 65535)
            {
                ms.WriteByte((byte)(0x80 | 126));
                ms.WriteByte((byte)((len >> 8) & 0xFF));
                ms.WriteByte((byte)(len & 0xFF));
            }
            else
            {
                ms.WriteByte((byte)(0x80 | 127));
                for (int i = 7; i >= 0; i--) ms.WriteByte((byte)((len >> (8 * i)) & 0xFF));
            }
            ms.Write(mask, 0, 4);
            if (payload != null)
            {
                for (int i = 0; i < payload.Length; i++) ms.WriteByte((byte)(payload[i] ^ mask[i % 4]));
            }
            byte[] outBytes = ms.ToArray();
            ns.Write(outBytes, 0, outBytes.Length);
            ns.Flush();
        }

        private static byte[] ReadWsMessage(NetworkStream ns, out int firstOpcode)
        {
            firstOpcode = 0;
            MemoryStream full = new MemoryStream();
            bool first = true;
            while (true)
            {
                int b0 = ns.ReadByte();
                int b1 = ns.ReadByte();
                if (b0 < 0 || b1 < 0) return null;
                bool fin = (b0 & 0x80) != 0;
                int op = b0 & 0x0F;
                if (first) { firstOpcode = op; first = false; }
                bool masked = (b1 & 0x80) != 0;
                long len = b1 & 0x7F;
                if (len == 126)
                {
                    byte[] lb = ReadExact(ns, 2);
                    if (lb == null) return null;
                    len = ((lb[0] << 8) | lb[1]);
                }
                else if (len == 127)
                {
                    byte[] lb = ReadExact(ns, 8);
                    if (lb == null) return null;
                    len = 0;
                    for (int i = 0; i < 8; i++) len = (len << 8) | lb[i];
                }
                byte[] maskKey = masked ? ReadExact(ns, 4) : null;
                byte[] data = len > 0 ? ReadExact(ns, (int)len) : new byte[0];
                if (data == null) return null;
                if (masked && maskKey != null)
                {
                    for (int i = 0; i < data.Length; i++) data[i] = (byte)(data[i] ^ maskKey[i % 4]);
                }
                if (data.Length > 0) full.Write(data, 0, data.Length);
                if (fin) break;
            }
            return full.ToArray();
        }

        private static byte[] ReadExact(NetworkStream ns, int count)
        {
            byte[] buf = new byte[count];
            int done = 0;
            while (done < count)
            {
                int n = ns.Read(buf, done, count - done);
                if (n <= 0) return null;
                done += n;
            }
            return buf;
        }

        private static string HttpGet(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static string GetDictStr(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return "";
            return d[key].ToString();
        }

        private static bool GetDictBool(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return false;
            try { return Convert.ToBoolean(d[key]); } catch { return false; }
        }
    }
}
