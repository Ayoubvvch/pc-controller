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
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PCControllerApp
{
    internal static class TikTokEngine
    {
        private const int DefaultWsPort = 47825;
        private const int DefaultRpcPort = 47826;
        private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        private static readonly object StateLock = new object();
        private static int _flowGen = 0;
        private static string _stage = "stopped";
        private static string _message = "Not running";
        private static bool _loggedIn = false;
        private static bool _topmost = true;
        private static bool _miniCssEnabled = true;
        private static bool _videoMuted = false;
        private static string _lastUrl = "";
        private static int _popupWindowId = 0;
        private static int _popupTabId = 0;

        // Built-in loopback RFC6455 WS server (talks directly to Ares Local Browser Bridge in daily Chrome)
        private static readonly object BridgeLock = new object();
        private static TcpListener _wsListener = null;
        private static volatile bool _wsServerRunning = false;
        private static TcpClient _extClient = null;
        private static NetworkStream _extStream = null;
        private static readonly object SendLock = new object();
        private static int _rpcSeq = 0;
        private static readonly Dictionary<int, PendingRpc> PendingMap = new Dictionary<int, PendingRpc>();
        private static readonly AutoResetEvent ExtConnectedEvent = new AutoResetEvent(false);

        private sealed class PendingRpc
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public string RawJson = "";
        }

        private sealed class BridgeConfig
        {
            public int WsPort = DefaultWsPort;
            public int RpcPort = DefaultRpcPort;
            public string Token = "";
        }

        private static string GetProfileCachePath()
        {
            try
            {
                string dir = AppPaths.DataDir;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return Path.Combine(dir, "tiktok_profile_href.txt");
            }
            catch { return Path.Combine(Path.GetTempPath(), "pccontroller_tiktok_profile.txt"); }
        }

        private static string LoadCachedProfileHref()
        {
            try
            {
                string p = GetProfileCachePath();
                if (File.Exists(p))
                {
                    string v = File.ReadAllText(p, Encoding.UTF8).Trim();
                    if (v.StartsWith("/@") && !v.Contains("/video/")) return v;
                }
            }
            catch { }
            return "";
        }

        private static void SaveCachedProfileHref(string href)
        {
            if (string.IsNullOrEmpty(href) || !href.StartsWith("/@") || href.Contains("/video/")) return;
            try
            {
                string clean = href.Split('?')[0].Trim();
                File.WriteAllText(GetProfileCachePath(), clean, Encoding.UTF8);
            }
            catch { }
        }

        private static BridgeConfig LoadBridgeConfig()
        {
            BridgeConfig cfg = new BridgeConfig();
            try
            {
                List<string> candidates = new List<string>();
                try
                {
                    string up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(up)) candidates.Add(Path.Combine(up, @"AresChromeBridge\config.json"));
                }
                catch { }
                candidates.Add(@"C:\Users\chyad\AresChromeBridge\config.json");
                try
                {
                    if (Directory.Exists(@"C:\Users"))
                    {
                        string[] dirs = Directory.GetDirectories(@"C:\Users");
                        for (int i = 0; i < dirs.Length; i++)
                        {
                            candidates.Add(Path.Combine(dirs[i], @"AresChromeBridge\config.json"));
                        }
                    }
                }
                catch { }

                for (int i = 0; i < candidates.Count; i++)
                {
                    if (!File.Exists(candidates[i])) continue;
                    string raw = File.ReadAllText(candidates[i], Encoding.UTF8);
                    JavaScriptSerializer jss = new JavaScriptSerializer();
                    Dictionary<string, object> d = jss.Deserialize<Dictionary<string, object>>(raw);
                    if (d != null && d.ContainsKey("token") && d["token"] != null)
                    {
                        cfg.Token = d["token"].ToString().Trim();
                        if (d.ContainsKey("wsPort") && d["wsPort"] != null)
                        {
                            int wp; if (int.TryParse(d["wsPort"].ToString(), out wp) && wp > 0) cfg.WsPort = wp;
                        }
                        if (d.ContainsKey("rpcPort") && d["rpcPort"] != null)
                        {
                            int rp; if (int.TryParse(d["rpcPort"].ToString(), out rp) && rp > 0) cfg.RpcPort = rp;
                        }
                        return cfg;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Info("TikTok", "Bridge config load error: " + ex.Message);
            }
            return cfg;
        }

        private static bool IsExternalRpcConnected(BridgeConfig cfg)
        {
            if (cfg == null || string.IsNullOrEmpty(cfg.Token)) return false;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + cfg.RpcPort + "/status");
                req.Method = "GET";
                req.Timeout = 700;
                req.ReadWriteTimeout = 700;
                req.Headers["Authorization"] = "Bearer " + cfg.Token;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string body = sr.ReadToEnd();
                    return body.Contains("\"connected\":true") || body.Contains("\"connected\": true");
                }
            }
            catch { return false; }
        }

        private static bool IsExtConnected()
        {
            BridgeConfig cfg = LoadBridgeConfig();
            if (IsExternalRpcConnected(cfg)) return true;
            lock (BridgeLock)
            {
                return _extClient != null && _extClient.Connected && _extStream != null;
            }
        }

        private static void EnsureWsServerRunning(BridgeConfig cfg)
        {
            if (cfg == null || string.IsNullOrEmpty(cfg.Token)) return;
            if (IsExternalRpcConnected(cfg)) return;

            lock (BridgeLock)
            {
                if (_wsServerRunning) return;
                try
                {
                    TcpListener listener = new TcpListener(IPAddress.Loopback, cfg.WsPort);
                    listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    listener.Start(4);
                    _wsListener = listener;
                    _wsServerRunning = true;
                    string expectedToken = cfg.Token;
                    Thread t = new Thread(new ThreadStart(delegate { WsAcceptLoop(listener, expectedToken); }));
                    t.IsBackground = true;
                    t.Name = "TikTokBridgeWsAccept";
                    t.Start();
                    AppLogger.Info("TikTok", "Built-in Chrome Bridge WS listener started on 127.0.0.1:" + cfg.WsPort);
                }
                catch (Exception ex)
                {
                    AppLogger.Info("TikTok", "WS listener bind skipped (" + ex.Message + ")");
                }
            }
        }

        private static void StopWsServer()
        {
            TcpListener lst = null;
            TcpClient cli = null;
            lock (BridgeLock)
            {
                _wsServerRunning = false;
                lst = _wsListener;
                _wsListener = null;
                cli = _extClient;
                _extClient = null;
                _extStream = null;
            }
            try { if (cli != null) cli.Close(); } catch { }
            try { if (lst != null) lst.Stop(); } catch { }
            FailAllPending();
        }

        private static void WsAcceptLoop(TcpListener listener, string expectedToken)
        {
            while (_wsServerRunning)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                    TcpClient accepted = client;
                    ThreadPool.QueueUserWorkItem(delegate { HandleWsClient(accepted, expectedToken); });
                }
                catch
                {
                    if (!_wsServerRunning) break;
                    try { if (client != null) client.Close(); } catch { }
                    Thread.Sleep(200);
                }
            }
        }

        private static void HandleWsClient(TcpClient client, string expectedToken)
        {
            try
            {
                client.ReceiveTimeout = 60000;
                client.SendTimeout = 10000;
                client.NoDelay = true;
                NetworkStream ns = client.GetStream();

                // Read HTTP Upgrade request headers
                StringBuilder hdr = new StringBuilder();
                int match = 0;
                int b;
                while (match < 4 && hdr.Length < 8192 && (b = ns.ReadByte()) >= 0)
                {
                    hdr.Append((char)b);
                    if ((match == 0 || match == 2) && b == '\r') match++;
                    else if ((match == 1 || match == 3) && b == '\n') match++;
                    else match = (b == '\r') ? 1 : 0;
                }
                string hStr = hdr.ToString();
                if (!hStr.StartsWith("GET ")) { client.Close(); return; }

                // Verify token query parameter
                Match tm = Regex.Match(hStr, @"GET /[^\s]*[?&]token=([^&\s]+)", RegexOptions.IgnoreCase);
                string provided = tm.Success ? Uri.UnescapeDataString(tm.Groups[1].Value) : "";
                if (!FixedTimeEquals(provided, expectedToken))
                {
                    byte[] deny = Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n");
                    ns.Write(deny, 0, deny.Length);
                    client.Close();
                    return;
                }

                Match km = Regex.Match(hStr, @"Sec-WebSocket-Key:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
                if (!km.Success) { client.Close(); return; }
                string key = km.Groups[1].Value.Trim();
                string accept;
                using (SHA1 sha1 = SHA1.Create())
                {
                    byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(key + WsMagicGuid));
                    accept = Convert.ToBase64String(hash);
                }
                string resp =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
                byte[] respBytes = Encoding.ASCII.GetBytes(resp);
                ns.Write(respBytes, 0, respBytes.Length);
                ns.Flush();

                TcpClient oldClient = null;
                lock (BridgeLock)
                {
                    oldClient = _extClient;
                    _extClient = client;
                    _extStream = ns;
                }
                try { if (oldClient != null && oldClient != client) oldClient.Close(); } catch { }
                ExtConnectedEvent.Set();
                AppLogger.Info("TikTok", "Chrome extension connected to built-in WS bridge.");

                // Reader loop
                JavaScriptSerializer jss = new JavaScriptSerializer();
                jss.MaxJsonLength = 1024 * 1024 * 8;
                while (_wsServerRunning && client.Connected)
                {
                    int op;
                    byte[] payload = ReadWsMessage(ns, out op);
                    if (payload == null) break;
                    if (op == 0x8) break; // close
                    if (op == 0x9) { SendWsFrame(ns, 0xA, payload, false); continue; } // ping -> pong
                    if (op == 0xA) continue; // pong
                    if (op != 0x1) continue;

                    string txt = Encoding.UTF8.GetString(payload);
                    if (txt.Contains("\"type\":\"ping\"") || txt.Contains("\"type\": \"ping\"")) continue;
                    if (txt.Contains("\"type\":\"hello\"") || txt.Contains("\"type\": \"hello\"")) continue;

                    try
                    {
                        Dictionary<string, object> msg = jss.Deserialize<Dictionary<string, object>>(txt);
                        if (msg != null && msg.ContainsKey("id") && msg["id"] != null)
                        {
                            int id;
                            if (int.TryParse(msg["id"].ToString(), out id))
                            {
                                PendingRpc pr = null;
                                lock (PendingMap)
                                {
                                    if (PendingMap.TryGetValue(id, out pr)) PendingMap.Remove(id);
                                }
                                if (pr != null)
                                {
                                    pr.RawJson = txt;
                                    pr.Done.Set();
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                bool wasActive = false;
                lock (BridgeLock)
                {
                    if (_extClient == client)
                    {
                        _extClient = null;
                        _extStream = null;
                        wasActive = true;
                    }
                }
                if (wasActive) FailAllPending();
                try { client.Close(); } catch { }
            }
        }

        private static void FailAllPending()
        {
            List<PendingRpc> list = new List<PendingRpc>();
            lock (PendingMap)
            {
                foreach (KeyValuePair<int, PendingRpc> kv in PendingMap) list.Add(kv.Value);
                PendingMap.Clear();
            }
            for (int i = 0; i < list.Count; i++)
            {
                try { list[i].Done.Set(); } catch { }
            }
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static Dictionary<string, object> ExtCall(Dictionary<string, object> payload, int timeoutMs)
        {
            BridgeConfig cfg = LoadBridgeConfig();
            if (string.IsNullOrEmpty(cfg.Token)) return null;

            JavaScriptSerializer jss = new JavaScriptSerializer();
            jss.MaxJsonLength = 1024 * 1024 * 8;

            // Mode A: proxy through running pc-gui-control bridge.js if already connected
            if (IsExternalRpcConnected(cfg))
            {
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + cfg.RpcPort + "/cmd");
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    req.Headers["Authorization"] = "Bearer " + cfg.Token;
                    req.Timeout = timeoutMs;
                    req.ReadWriteTimeout = timeoutMs;
                    byte[] body = Encoding.UTF8.GetBytes(jss.Serialize(payload));
                    req.ContentLength = body.Length;
                    using (Stream reqS = req.GetRequestStream()) reqS.Write(body, 0, body.Length);
                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        return jss.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                    }
                }
                catch { return null; }
            }

            // Mode B: direct built-in WS bridge
            NetworkStream ns;
            lock (BridgeLock)
            {
                ns = (_extClient != null && _extClient.Connected) ? _extStream : null;
            }
            if (ns == null) return null;

            int id = Interlocked.Increment(ref _rpcSeq);
            payload["id"] = id;
            PendingRpc pr = new PendingRpc();
            lock (PendingMap) { PendingMap[id] = pr; }

            try
            {
                byte[] jsonBytes = Encoding.UTF8.GetBytes(jss.Serialize(payload));
                lock (SendLock)
                {
                    SendWsFrame(ns, 0x1, jsonBytes, false);
                }
                if (!pr.Done.WaitOne(timeoutMs))
                {
                    lock (PendingMap) { PendingMap.Remove(id); }
                    return null;
                }
                if (string.IsNullOrEmpty(pr.RawJson)) return null;
                return jss.Deserialize<Dictionary<string, object>>(pr.RawJson);
            }
            catch
            {
                lock (PendingMap) { PendingMap.Remove(id); }
                return null;
            }
        }

        private static Dictionary<string, object> ExtResult(Dictionary<string, object> resp)
        {
            if (resp == null) return null;
            if (!GetDictBool(resp, "ok")) return null;
            if (resp.ContainsKey("result") && resp["result"] is Dictionary<string, object>)
                return (Dictionary<string, object>)resp["result"];
            return null;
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

        public static string FindChromeExe()
        {
            string local = "";
            try { local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } catch { }
            string[] candidates = new string[]
            {
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                string.IsNullOrEmpty(local) ? "" : Path.Combine(local, @"Google\Chrome\Application\chrome.exe")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (!string.IsNullOrEmpty(candidates[i]) && File.Exists(candidates[i]))
                    return candidates[i];
            }
            return "";
        }

        public static void OpenRealChromeInteractive()
        {
            try
            {
                string chrome = FindChromeExe();
                if (string.IsNullOrEmpty(chrome)) return;
                ProcessStartInfo psi = new ProcessStartInfo(chrome, "--profile-directory=\"Default\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = false;
                psi.WindowStyle = ProcessWindowStyle.Normal;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                AppLogger.Info("TikTok", "Failed launching daily Chrome: " + ex.Message);
            }
        }

        private static bool IsPopupAlive()
        {
            int tid;
            lock (StateLock) { tid = _popupTabId; }
            if (tid <= 0) return false;
            if (!IsExtConnected()) return false;
            Dictionary<string, object> r = ExtResult(ExtCall(new Dictionary<string, object> { { "cmd", "tabs" } }, 2000));
            if (r == null || !r.ContainsKey("tabs")) return false;
            System.Collections.ArrayList arr = r["tabs"] as System.Collections.ArrayList;
            if (arr == null) return false;
            for (int i = 0; i < arr.Count; i++)
            {
                Dictionary<string, object> t = arr[i] as Dictionary<string, object>;
                if (t != null && GetDictInt(t, "id") == tid) return true;
            }
            lock (StateLock) { _popupTabId = 0; _popupWindowId = 0; }
            return false;
        }

        public static Dictionary<string, object> GetStatus()
        {
            bool running;
            int vol = 50;
            bool pcMuted = false;
            try { AudioEngine.GetState(out vol, out pcMuted); } catch { }

            lock (StateLock)
            {
                running = _popupTabId > 0 || _stage == "starting" || _stage == "opening_profile" || _stage == "opening_liked" || _stage == "opening_latest" || _stage == "login_required";
                if (!running && _stage != "error")
                {
                    _stage = "stopped";
                    _message = "Not running";
                }
                Dictionary<string, object> r = new Dictionary<string, object>();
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
                return r;
            }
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
                return LaunchOrFocus(true);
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
                int tid;
                lock (StateLock) { _miniCssEnabled = !_miniCssEnabled; nextMini = _miniCssEnabled; tid = _popupTabId; }
                if (tid > 0 && IsExtConnected())
                {
                    ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_mini_css" }, { "tabId", tid }, { "enabled", nextMini } }, 3000);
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
            int gen = Interlocked.Increment(ref _flowGen);
            lock (StateLock) { _miniCssEnabled = true; }
            SetState("starting", "Connecting to your Chrome…");
            ThreadPool.QueueUserWorkItem(delegate { RunAutoOpenLikedFlow(gen, forceLikedNav); });
            return GetStatus();
        }

        private static void RunAutoOpenLikedFlow(int gen, bool forceRestartToLiked)
        {
            try
            {
                BridgeConfig cfg = LoadBridgeConfig();
                if (string.IsNullOrEmpty(cfg.Token))
                {
                    SetState("error", "AresChromeBridge config not found on PC");
                    return;
                }

                // Step 1: Ensure built-in WS server is listening (unless external bridge.js is already connected)
                EnsureWsServerRunning(cfg);

                // Step 2: Wait up to 4s for Chrome extension to auto-connect
                bool connected = IsExtConnected();
                if (!connected)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        if (gen != Volatile.Read(ref _flowGen)) return;
                        if (ExtConnectedEvent.WaitOne(500) || IsExtConnected()) { connected = true; break; }
                    }
                }

                // Step 3: If Chrome wasn't open, launch owner's REAL daily Chrome (Default profile) & wait patiently!
                if (!connected)
                {
                    SetState("starting", "Opening your Chrome…");
#if SERVICE_HOST
                    if (MachinePaths.IsRunningAsSystem())
                        WinlogonHelper.RunAsUserInActiveSession("--tiktok-open-chrome", 0);
                    else
                        OpenRealChromeInteractive();
#else
                    OpenRealChromeInteractive();
#endif
                    DateTime connDeadline = DateTime.UtcNow.AddSeconds(35);
                    while (DateTime.UtcNow < connDeadline)
                    {
                        if (gen != Volatile.Read(ref _flowGen)) return;
                        if (ExtConnectedEvent.WaitOne(600) || IsExtConnected()) { connected = true; break; }
                    }
                }

                if (!connected)
                {
                    SetState("error", "Open Chrome (check Ares Bridge extension is ON)");
                    return;
                }

                // Step 4: Determine target URL (cached /@username skips heavy For You feed!)
                string cachedProfile = LoadCachedProfileHref();
                string startUrl = !string.IsNullOrEmpty(cachedProfile)
                    ? ("https://www.tiktok.com" + cachedProfile)
                    : "https://www.tiktok.com/";

                int tabId, winId;
                lock (StateLock) { tabId = _popupTabId; winId = _popupWindowId; }

                bool reuseExisting = false;
                if (tabId > 0)
                {
                    reuseExisting = IsPopupAlive();
                }

                if (!reuseExisting)
                {
                    // Compute clean right-edge phone popup position
                    int w = 420, h = 780, left = 1480, top = 120;
                    try
                    {
                        Rectangle wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1920, 1040);
                        if (wa.Width >= 1000 && wa.Height >= 600)
                        {
                            h = Math.Min(780, Math.Max(540, wa.Height - 50));
                            w = Math.Min(420, Math.Max(360, wa.Width / 3));
                            left = Math.Max(wa.Left, wa.Right - w - 16);
                            top = wa.Top + Math.Max(0, (wa.Height - h) / 2);
                        }
                    }
                    catch { }

                    SetState("opening_profile", "Opening TikTok mini window…");
                    Dictionary<string, object> pop = ExtResult(ExtCall(new Dictionary<string, object>
                    {
                        { "cmd", "popup_open" },
                        { "url", startUrl },
                        { "width", w },
                        { "height", h },
                        { "left", left },
                        { "top", top },
                        { "focused", true }
                    }, 8000));

                    if (pop == null)
                    {
                        SetState("error", "Could not open Chrome popup window");
                        return;
                    }
                    winId = GetDictInt(pop, "windowId");
                    tabId = GetDictInt(pop, "tabId");
                    lock (StateLock) { _popupWindowId = winId; _popupTabId = tabId; }
                    AppLogger.Info("TikTok", "Opened mini Chrome popup win=" + winId + " tab=" + tabId + " url=" + startUrl);
                }
                else
                {
                    ExtCall(new Dictionary<string, object> { { "cmd", "window_update" }, { "windowId", winId }, { "focused", true } }, 3000);
                    if (forceRestartToLiked)
                    {
                        SetState("opening_profile", "Jumping to latest Liked video…");
                        ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_mini_css" }, { "tabId", tabId }, { "enabled", false } }, 2500);
                        ExtCall(new Dictionary<string, object> { { "cmd", "open" }, { "tabId", tabId }, { "url", startUrl }, { "focus", true } }, 5000);
                    }
                }

                // Step 5: Patient slow-internet-resilient state machine (up to 90s!)
                DateTime deadline = DateTime.UtcNow.AddSeconds(90);
                DateTime likedSelectedAt = DateTime.MinValue;
                DateTime lastLikedClickAt = DateTime.MinValue;
                DateTime lastVideoClickAt = DateTime.MinValue;
                DateTime lastProfileClickAt = DateTime.MinValue;
                DateTime pageStartedAt = DateTime.UtcNow;
                bool didReloadStuck = false;
                bool loginWaiting = false;
                int likedClickAttempts = 0;
                int videoClickAttempts = 0;

                while (DateTime.UtcNow < deadline)
                {
                    if (gen != Volatile.Read(ref _flowGen)) return;
                    Thread.Sleep(900);

                    Dictionary<string, object> pr = ExtResult(ExtCall(new Dictionary<string, object>
                    {
                        { "cmd", "tiktok_probe" },
                        { "tabId", tabId }
                    }, 5000));

                    if (pr == null)
                    {
                        // Popup might be loading or closed
                        if (!IsPopupAlive())
                        {
                            SetState("stopped", "TikTok window closed");
                            return;
                        }
                        continue;
                    }

                    string url = GetDictStr(pr, "url");
                    string path = GetDictStr(pr, "path");
                    string rs = GetDictStr(pr, "rs");
                    bool loggedIn = GetDictBool(pr, "loggedIn");
                    bool loggedOut = GetDictBool(pr, "loggedOut");
                    string profHref = GetDictStr(pr, "profileHref");
                    bool likedTabFound = GetDictBool(pr, "likedTabFound");
                    bool likedSelected = GetDictBool(pr, "likedSelected");
                    int likedCount = GetDictInt(pr, "likedCount");
                    bool hasModal = GetDictBool(pr, "hasModal");
                    bool emptyLiked = GetDictBool(pr, "emptyLiked");
                    bool hasCaptcha = GetDictBool(pr, "hasCaptcha");

                    lock (StateLock) { _lastUrl = url; }
                    if (!string.IsNullOrEmpty(profHref)) SaveCachedProfileHref(profHref);

                    // SUCCESS: Browse modal or video opened!
                    if (hasModal || url.Contains("/video/"))
                    {
                        if (forceRestartToLiked && videoClickAttempts == 0)
                        {
                            // Wait — if user hit "Liked" button while already inside a video, close modal first
                            ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_modal_nav" }, { "tabId", tabId }, { "dir", "close_modal" } }, 2500);
                            forceRestartToLiked = false;
                            Thread.Sleep(500);
                            continue;
                        }
                        ApplyReadyPolish(tabId);
                        return;
                    }

                    if (hasCaptcha)
                    {
                        SetState("login_required", "Verify captcha on PC once");
                        Thread.Sleep(1500);
                        continue;
                    }

                    if (loggedOut && !loggedIn)
                    {
                        if (!loginWaiting)
                        {
                            loginWaiting = true;
                            deadline = DateTime.UtcNow.AddSeconds(180);
                        }
                        SetState("login_required", "Sign in to TikTok on Chrome", false);
                        Thread.Sleep(1500);
                        continue;
                    }

                    if (loggedIn)
                    {
                        lock (StateLock) { _loggedIn = true; }
                        if (loginWaiting)
                        {
                            loginWaiting = false;
                            deadline = DateTime.UtcNow.AddSeconds(70);
                        }
                    }

                    // Slow internet: auto-reload once if page stuck completely empty for 16s
                    if (!didReloadStuck && rs == "complete" && !likedTabFound && !loggedOut && (DateTime.UtcNow - pageStartedAt).TotalSeconds > 16)
                    {
                        didReloadStuck = true;
                        SetState("opening_profile", "Slow network — retrying load…");
                        ExtCall(new Dictionary<string, object> { { "cmd", "tab_reload" }, { "tabId", tabId } }, 4000);
                        pageStartedAt = DateTime.UtcNow;
                        Thread.Sleep(1800);
                        continue;
                    }

                    bool onProfile = path.StartsWith("/@") && !url.Contains("/video/");

                    // Stage A: Go to Profile page
                    if (!onProfile)
                    {
                        SetState("opening_profile", "Opening your Profile…", true);
                        if ((DateTime.UtcNow - lastProfileClickAt).TotalSeconds >= 2.8)
                        {
                            lastProfileClickAt = DateTime.UtcNow;
                            if (!string.IsNullOrEmpty(profHref))
                            {
                                ExtCall(new Dictionary<string, object> { { "cmd", "open" }, { "tabId", tabId }, { "url", "https://www.tiktok.com" + profHref }, { "focus", true } }, 4000);
                            }
                            else if (loggedIn)
                            {
                                ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_click_profile" }, { "tabId", tabId } }, 3500);
                            }
                            else if (!string.IsNullOrEmpty(cachedProfile))
                            {
                                ExtCall(new Dictionary<string, object> { { "cmd", "open" }, { "tabId", tabId }, { "url", "https://www.tiktok.com" + cachedProfile }, { "focus", true } }, 4000);
                            }
                        }
                        continue;
                    }

                    // Stage B: Click Liked tab
                    if (!likedSelected && likedCount == 0)
                    {
                        SetState("opening_liked", "Opening Liked tab…", true);
                        if (likedTabFound && (DateTime.UtcNow - lastLikedClickAt).TotalSeconds >= 2.0)
                        {
                            lastLikedClickAt = DateTime.UtcNow;
                            likedClickAttempts++;
                            ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_click_liked" }, { "tabId", tabId } }, 3500);
                        }
                        continue;
                    }

                    if (likedSelectedAt == DateTime.MinValue) likedSelectedAt = DateTime.UtcNow;

                    // Stage C: Wait patiently for Liked grid thumbnails (slow internet!)
                    if (likedCount == 0)
                    {
                        SetState("opening_latest", "Waiting for Liked videos…", true);
                        double waitedLiked = (DateTime.UtcNow - likedSelectedAt).TotalSeconds;
                        if (emptyLiked && waitedLiked > 6.0)
                        {
                            SetState("error", "No liked videos (or list is private)", true);
                            return;
                        }
                        // Occasionally re-click Liked tab if grid stalled
                        if (waitedLiked > 10.0 && likedClickAttempts < 4 && (DateTime.UtcNow - lastLikedClickAt).TotalSeconds >= 5.0)
                        {
                            lastLikedClickAt = DateTime.UtcNow;
                            likedClickAttempts++;
                            ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_click_liked" }, { "tabId", tabId } }, 3500);
                        }
                        continue;
                    }

                    // Stage D: Click the EXACT FIRST Liked video ([data-e2e="user-liked-item"] a[href*="/video/"])
                    SetState("opening_latest", "Opening latest Liked video…", true);
                    if (videoClickAttempts < 6 && (DateTime.UtcNow - lastVideoClickAt).TotalSeconds >= 2.4)
                    {
                        lastVideoClickAt = DateTime.UtcNow;
                        videoClickAttempts++;
                        Dictionary<string, object> cr = ExtResult(ExtCall(new Dictionary<string, object>
                        {
                            { "cmd", "tiktok_click_first_liked" },
                            { "tabId", tabId }
                        }, 3500));
                        AppLogger.Info("TikTok", "Click first liked attempt " + videoClickAttempts + ": " + (cr != null ? GetDictStr(cr, "href") : "null"));
                    }
                }

                SetState("ready", "TikTok opened • Tap Liked to retry");
            }
            catch (Exception ex)
            {
                AppLogger.Info("TikTok", "Auto-flow error: " + ex.Message);
                SetState("error", "Error: " + ex.Message);
            }
        }

        private static void ApplyReadyPolish(int tabId)
        {
            Thread.Sleep(550);
            if (_miniCssEnabled)
            {
                ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_mini_css" }, { "tabId", tabId }, { "enabled", true } }, 3000);
            }
            ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_modal_nav" }, { "tabId", tabId }, { "dir", "unmute_play" } }, 3000);
            lock (StateLock) { _videoMuted = false; }
            TriggerWindowPosition(_topmost);
            SetState("ready", "Ready • Swipe or adjust volume", true);
        }

        private static Dictionary<string, object> NavigateVideo(bool next)
        {
            int tid;
            lock (StateLock) { tid = _popupTabId; }
            if (tid > 0 && IsExtConnected())
            {
                string dir = next ? "next" : "prev";
                ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_modal_nav" }, { "tabId", tid }, { "dir", dir } }, 3000);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(350);
                    if (_miniCssEnabled)
                        ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_mini_css" }, { "tabId", tid }, { "enabled", true } }, 2500);
                    if (!_videoMuted)
                        ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_modal_nav" }, { "tabId", tid }, { "dir", "unmute_play" } }, 2000);
                });
                Dictionary<string, object> r = GetStatus();
                r["nav"] = dir;
                return r;
            }
            InputEngine.SendShortcut(next ? "down" : "up");
            Dictionary<string, object> rf = GetStatus();
            rf["nav"] = next ? "next" : "prev";
            return rf;
        }

        private static Dictionary<string, object> TogglePlayPause()
        {
            int tid;
            lock (StateLock) { tid = _popupTabId; }
            if (tid > 0 && IsExtConnected())
            {
                ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_modal_nav" }, { "tabId", tid }, { "dir", "play_pause" } }, 2500);
                return GetStatus();
            }
            InputEngine.SendShortcut("space");
            return GetStatus();
        }

        private static Dictionary<string, object> ToggleVideoMute()
        {
            int tid;
            lock (StateLock) { tid = _popupTabId; }
            if (tid > 0 && IsExtConnected())
            {
                Dictionary<string, object> r = ExtResult(ExtCall(new Dictionary<string, object> { { "cmd", "tiktok_modal_nav" }, { "tabId", tid }, { "dir", "toggle_mute" } }, 2500));
                if (r != null) lock (StateLock) { _videoMuted = GetDictBool(r, "muted"); }
            }
            return GetStatus();
        }

        private static Dictionary<string, object> CloseMiniWindow()
        {
            Interlocked.Increment(ref _flowGen);
            int wid;
            lock (StateLock) { wid = _popupWindowId; _popupWindowId = 0; _popupTabId = 0; }
            if (wid > 0 && IsExtConnected())
            {
                ExtCall(new Dictionary<string, object> { { "cmd", "window_close" }, { "windowId", wid } }, 3000);
            }
            StopWsServer();
            SetState("stopped", "Closed");
            return GetStatus();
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
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int SW_RESTORE = 9;

        public static void PositionTikTokWindowInteractive(bool topmost)
        {
            try
            {
                IntPtr found = IntPtr.Zero;
                int smallestWidth = int.MaxValue;
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    StringBuilder cls = new StringBuilder(64);
                    GetClassName(hWnd, cls, 64);
                    if (cls.ToString() != "Chrome_WidgetWin_1") return true;

                    RECT rc;
                    if (!GetWindowRect(hWnd, out rc)) return true;
                    int width = rc.Right - rc.Left;
                    // Target the narrow mini popup window (never the main maximized Chrome!)
                    if (width > 650 || width < 220) return true;

                    StringBuilder title = new StringBuilder(256);
                    GetWindowText(hWnd, title, 256);
                    string t = title.ToString();
                    if (t.IndexOf("TikTok", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf("private", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (width < smallestWidth) { smallestWidth = width; found = hWnd; }
                    }
                    return true;
                }, IntPtr.Zero);

                if (found != IntPtr.Zero)
                {
                    Rectangle wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1920, 1040);
                    int w = Math.Min(420, Math.Max(360, wa.Width / 3));
                    int h = Math.Min(780, Math.Max(540, wa.Height - 50));
                    int x = Math.Max(wa.Left, wa.Right - w - 16);
                    int y = wa.Top + Math.Max(0, (wa.Height - h) / 2);
                    ShowWindow(found, SW_RESTORE);
                    SetWindowPos(found, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, x, y, w, h, SWP_SHOWWINDOW);
                    SetForegroundWindow(found);
                }
            }
            catch { }
        }

        private static void SendWsFrame(NetworkStream ns, byte opcode, byte[] payload, bool masked)
        {
            MemoryStream ms = new MemoryStream();
            ms.WriteByte((byte)(0x80 | opcode));
            long len = payload != null ? payload.Length : 0;
            byte maskBit = masked ? (byte)0x80 : (byte)0x00;
            if (len < 126)
            {
                ms.WriteByte((byte)(maskBit | (int)len));
            }
            else if (len <= 65535)
            {
                ms.WriteByte((byte)(maskBit | 126));
                ms.WriteByte((byte)((len >> 8) & 0xFF));
                ms.WriteByte((byte)(len & 0xFF));
            }
            else
            {
                ms.WriteByte((byte)(maskBit | 127));
                for (int i = 7; i >= 0; i--) ms.WriteByte((byte)((len >> (8 * i)) & 0xFF));
            }
            if (masked)
            {
                byte[] mask = new byte[4];
                using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(mask);
                ms.Write(mask, 0, 4);
                if (payload != null)
                {
                    for (int i = 0; i < payload.Length; i++) ms.WriteByte((byte)(payload[i] ^ mask[i % 4]));
                }
            }
            else if (payload != null && payload.Length > 0)
            {
                ms.Write(payload, 0, payload.Length);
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

        private static int GetDictInt(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return 0;
            try { return Convert.ToInt32(d[key]); } catch { return 0; }
        }
    }
}
