using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace PCControllerApp
{
    internal static class BluetoothSpeakerEngine
    {
        private static readonly object StateLock = new object();
        private static object _activeConnection = null;
        private static bool _active = false;
        private static string _deviceName = "";
        private static string _deviceId = "";
        private static string _lastError = "";
        private static bool _hasSavedVol = false;
        private static int _savedPrevVol = 50;
        private static bool _savedPrevMuted = false;
        private static int _monitorGen = 0;
        private static Type _apcType = null;
        private static Type _diType = null;
        private static Type _dicType = null;
        private static Type _openResultType = null;
        private static MethodInfo _asTaskGeneric = null;
        private static bool _typesLoaded = false;

        public static event Action OnStateChanged;

        public static bool IsActive
        {
            get
            {
                lock (StateLock)
                {
                    return _active;
                }
            }
        }

        public static string GetShortSummary()
        {
            lock (StateLock)
            {
                if (!_active) return "OFF";
                return string.IsNullOrEmpty(_deviceName) ? "ON" : ("ON • " + _deviceName);
            }
        }

        public static Dictionary<string, object> GetStatusDict()
        {
            int curVol;
            bool curMuted;
            AudioEngine.GetState(out curVol, out curMuted);

            Dictionary<string, object> r = new Dictionary<string, object>();
            lock (StateLock)
            {
                r["status"] = "success";
                r["enabled"] = _active;
                r["state"] = _active ? "Opened" : "Closed";
                r["device_name"] = _deviceName ?? "";
                r["device_id"] = _deviceId ?? "";
                r["pc_volume"] = curVol;
                r["pc_muted"] = curMuted;
                r["has_saved_volume"] = _hasSavedVol;
                r["saved_prev_volume"] = _savedPrevVol;
                r["saved_prev_muted"] = _savedPrevMuted;
                r["last_error"] = _lastError ?? "";
            }
            return r;
        }

        private static bool EnsureWinRtTypes(out string err)
        {
            err = "";
            if (_typesLoaded)
            {
                if (_apcType != null && _diType != null && _dicType != null && _openResultType != null && _asTaskGeneric != null)
                {
                    return true;
                }
                err = "Windows Bluetooth Audio Sink (A2DP) API is unavailable on this OS.";
                return false;
            }

            _typesLoaded = true;
            try
            {
                _apcType = Type.GetType("Windows.Media.Audio.AudioPlaybackConnection, Windows.Media.Audio, ContentType=WindowsRuntime", false);
                _diType = Type.GetType("Windows.Devices.Enumeration.DeviceInformation, Windows.Devices.Enumeration, ContentType=WindowsRuntime", false);
                _dicType = Type.GetType("Windows.Devices.Enumeration.DeviceInformationCollection, Windows.Devices.Enumeration, ContentType=WindowsRuntime", false);
                _openResultType = Type.GetType("Windows.Media.Audio.AudioPlaybackConnectionOpenResult, Windows.Media.Audio, ContentType=WindowsRuntime", false);

                Assembly wrAsm = Assembly.Load("System.Runtime.WindowsRuntime, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
                Type extType = wrAsm.GetType("System.WindowsRuntimeSystemExtensions", false);
                if (extType != null)
                {
                    MethodInfo[] methods = extType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo m = methods[i];
                        if (m.Name == "AsTask" && m.IsGenericMethodDefinition)
                        {
                            ParameterInfo[] ps = m.GetParameters();
                            if (ps.Length == 1 && ps[0].ParameterType.Name.StartsWith("IAsyncOperation", StringComparison.Ordinal))
                            {
                                _asTaskGeneric = m;
                                break;
                            }
                        }
                    }
                }

                if (_apcType == null || _diType == null || _dicType == null || _openResultType == null || _asTaskGeneric == null)
                {
                    err = "Bluetooth Audio Sink requires Windows 10 (2004+) or Windows 11.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                err = "WinRT load error: " + ex.Message;
                return false;
            }
        }

        private static object AwaitWinRtOp(object winRtOp, Type resultType, int timeoutMs)
        {
            MethodInfo gm = _asTaskGeneric.MakeGenericMethod(resultType);
            object taskObj = gm.Invoke(null, new object[] { winRtOp });
            MethodInfo waitMethod = taskObj.GetType().GetMethod("Wait", new Type[] { typeof(int) });
            bool finished = (bool)waitMethod.Invoke(taskObj, new object[] { timeoutMs });
            if (!finished)
            {
                throw new TimeoutException("Bluetooth Audio Sink operation timed out.");
            }
            PropertyInfo resProp = taskObj.GetType().GetProperty("Result");
            return resProp.GetValue(taskObj, null);
        }

        private static string NormalizeMacHex(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw.Replace(":", "").Replace("-", "").Replace("bt://", "").Trim().ToUpperInvariant();
        }

        public static Dictionary<string, object> Toggle(string preferredMac, string preferredName)
        {
            bool currentlyActive = IsActive;
            return currentlyActive ? Disable("Toggle") : Enable(preferredMac, preferredName);
        }

        public static Dictionary<string, object> Enable(string preferredMac, string preferredName)
        {
            string macHex = NormalizeMacHex(preferredMac);
            string nameHint = (preferredName ?? "").Trim();

            lock (StateLock)
            {
                if (_active && _activeConnection != null)
                {
                    try
                    {
                        object stObj = _apcType.GetProperty("State").GetValue(_activeConnection, null);
                        if (stObj != null && stObj.ToString() == "Opened")
                        {
                            Dictionary<string, object> already = GetStatusDictLocked();
                            already["message"] = "BT Speaker already active (" + _deviceName + ")";
                            return already;
                        }
                    }
                    catch { }
                    CleanupConnectionLocked(true);
                }

                string typeErr;
                if (!EnsureWinRtTypes(out typeErr))
                {
                    _lastError = typeErr;
                    Dictionary<string, object> er = GetStatusDictLocked();
                    er["status"] = "error";
                    er["message"] = typeErr;
                    return er;
                }

                object apc = null;
                try
                {
                    string selector = (string)_apcType.GetMethod("GetDeviceSelector", Type.EmptyTypes).Invoke(null, null);
                    MethodInfo findAll = _diType.GetMethod("FindAllAsync", new Type[] { typeof(string) });
                    object findOp = findAll.Invoke(null, new object[] { selector });
                    object devCol = AwaitWinRtOp(findOp, _dicType, 10000);

                    string chosenId = null;
                    string chosenName = null;
                    string firstId = null;
                    string firstName = null;
                    string nameMatchId = null;
                    string nameMatchName = null;

                    IEnumerable en = devCol as IEnumerable;
                    if (en != null)
                    {
                        foreach (object d in en)
                        {
                            string id = d.GetType().GetProperty("Id").GetValue(d, null) as string ?? "";
                            string nm = d.GetType().GetProperty("Name").GetValue(d, null) as string ?? "Bluetooth Phone";
                            if (firstId == null) { firstId = id; firstName = nm; }
                            if (!string.IsNullOrEmpty(macHex) && id.ToUpperInvariant().IndexOf(macHex, StringComparison.Ordinal) >= 0)
                            {
                                chosenId = id;
                                chosenName = nm;
                                break;
                            }
                            if (nameMatchId == null && !string.IsNullOrEmpty(nameHint) &&
                                string.Equals(nm.Trim(), nameHint, StringComparison.OrdinalIgnoreCase))
                            {
                                nameMatchId = id;
                                nameMatchName = nm;
                            }
                        }
                    }

                    if (chosenId == null)
                    {
                        if (nameMatchId != null) { chosenId = nameMatchId; chosenName = nameMatchName; }
                        else { chosenId = firstId; chosenName = firstName; }
                    }

                    if (string.IsNullOrEmpty(chosenId))
                    {
                        string msg = "No paired Bluetooth audio source (phone) found. Make sure your phone is paired with this PC.";
                        _lastError = msg;
                        Dictionary<string, object> er = GetStatusDictLocked();
                        er["status"] = "error";
                        er["message"] = msg;
                        return er;
                    }

                    apc = _apcType.GetMethod("TryCreateFromId", new Type[] { typeof(string) }).Invoke(null, new object[] { chosenId });
                    if (apc == null)
                    {
                        string msg = "Could not create Bluetooth Audio Sink for " + chosenName;
                        _lastError = msg;
                        Dictionary<string, object> er = GetStatusDictLocked();
                        er["status"] = "error";
                        er["message"] = msg;
                        return er;
                    }

                    // Start endpoint listener, then open A2DP Sink connection to the phone
                    _apcType.GetMethod("Start", Type.EmptyTypes).Invoke(apc, null);
                    object openOp = _apcType.GetMethod("OpenAsync", Type.EmptyTypes).Invoke(apc, null);
                    object openResult = AwaitWinRtOp(openOp, _openResultType, 15000);
                    object statusVal = _openResultType.GetProperty("Status").GetValue(openResult, null);
                    string statusStr = statusVal != null ? statusVal.ToString() : "UnknownFailure";

                    if (!string.Equals(statusStr, "Success", StringComparison.OrdinalIgnoreCase))
                    {
                        try { ((IDisposable)apc).Dispose(); } catch { }
                        apc = null;
                        string detail = "Bluetooth speaker failed (" + statusStr + "). Ensure phone Bluetooth is ON and in range.";
                        _lastError = detail;
                        AppLogger.Info("BTSPK", detail);
                        Dictionary<string, object> er = GetStatusDictLocked();
                        er["status"] = "error";
                        er["message"] = detail;
                        return er;
                    }

                    // Save previous PC Master Volume & Mute state ONCE before setting Master to 100%
                    if (!_hasSavedVol)
                    {
                        int pv;
                        bool pm;
                        AudioEngine.GetState(out pv, out pm);
                        _savedPrevVol = pv;
                        _savedPrevMuted = pm;
                        _hasSavedVol = true;
                    }
                    AudioEngine.SetVolume(100);

                    _activeConnection = apc;
                    _active = true;
                    _deviceName = chosenName;
                    _deviceId = chosenId;
                    _lastError = "";

                    int myGen = Interlocked.Increment(ref _monitorGen);
                    StartMonitorThread(myGen);

                    AppLogger.Info("BTSPK", string.Format("BT Speaker ON ({0}) • PC Master 100% (saved {1}%{2})",
                        chosenName, _savedPrevVol, _savedPrevMuted ? " muted" : ""));

                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "bt_speaker_state",
                        kind = "success",
                        title = "BT Speaker Mode: ON",
                        subtitle = chosenName + " audio routed to PC (Vol → 100%, saved " + _savedPrevVol + "%)",
                        badge = "SPEAKER",
                        duration_ms = 4200,
                        sound = "done"
                    });

                    RaiseState();
                    Dictionary<string, object> ok = GetStatusDictLocked();
                    ok["message"] = string.Format("🔊 BT Speaker ON ({0}) — PC Vol set to 100% (saved {1}%)", chosenName, _savedPrevVol);
                    return ok;
                }
                catch (Exception ex)
                {
                    if (apc != null) { try { ((IDisposable)apc).Dispose(); } catch { } }
                    string err = "BT Speaker error: " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message);
                    _lastError = err;
                    AppLogger.Info("BTSPK", err);
                    Dictionary<string, object> er = GetStatusDictLocked();
                    er["status"] = "error";
                    er["message"] = err;
                    return er;
                }
            }
        }

        public static Dictionary<string, object> Disable(string reason)
        {
            int restoredVol = -1;
            bool wasActive;
            string prevName;
            lock (StateLock)
            {
                wasActive = _active || _activeConnection != null || _hasSavedVol;
                prevName = _deviceName;
                if (_hasSavedVol) restoredVol = _savedPrevVol;
                CleanupConnectionLocked(true);
            }

            if (wasActive)
            {
                string detail = restoredVol >= 0
                    ? string.Format("BT Speaker OFF ({0}) • Restored PC Vol to {1}%", string.IsNullOrEmpty(reason) ? "user" : reason, restoredVol)
                    : "BT Speaker OFF";
                AppLogger.Info("BTSPK", detail);
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "bt_speaker_state",
                    kind = "info",
                    title = "BT Speaker Mode: OFF",
                    subtitle = restoredVol >= 0
                        ? string.Format("{0} disconnected • PC volume restored to {1}%", string.IsNullOrEmpty(prevName) ? "Phone" : prevName, restoredVol)
                        : "Bluetooth audio receiver closed.",
                    badge = "RESTORED",
                    duration_ms = 3600,
                    sound = "clip"
                });
                RaiseState();
            }

            Dictionary<string, object> ok = GetStatusDict();
            ok["message"] = restoredVol >= 0
                ? string.Format("🔇 BT Speaker OFF — PC volume restored to {0}%", restoredVol)
                : "🔇 BT Speaker OFF";
            return ok;
        }

        public static void Shutdown()
        {
            lock (StateLock)
            {
                CleanupConnectionLocked(true);
            }
        }

        private static void CleanupConnectionLocked(bool restoreVolume)
        {
            Interlocked.Increment(ref _monitorGen);
            object conn = _activeConnection;
            _activeConnection = null;
            _active = false;
            _deviceName = "";
            _deviceId = "";

            if (conn != null)
            {
                try { ((IDisposable)conn).Dispose(); } catch { }
            }

            if (restoreVolume && _hasSavedVol)
            {
                int prevVol = _savedPrevVol;
                bool prevMuted = _savedPrevMuted;
                _hasSavedVol = false;
                try
                {
                    AudioEngine.SetVolume(prevVol);
                    if (prevMuted) AudioEngine.SetMute(true);
                }
                catch { }
            }
        }

        private static void StartMonitorThread(int myGen)
        {
            Thread t = new Thread(delegate()
            {
                while (Thread.VolatileRead(ref _monitorGen) == myGen)
                {
                    Thread.Sleep(2000);
                    if (Thread.VolatileRead(ref _monitorGen) != myGen) break;
                    bool dropped = false;
                    lock (StateLock)
                    {
                        if (Thread.VolatileRead(ref _monitorGen) != myGen || !_active || _activeConnection == null) break;
                        try
                        {
                            object stObj = _apcType.GetProperty("State").GetValue(_activeConnection, null);
                            if (stObj == null || stObj.ToString() != "Opened")
                            {
                                dropped = true;
                            }
                        }
                        catch
                        {
                            dropped = true;
                        }
                    }
                    if (dropped)
                    {
                        Disable("phone disconnected");
                        break;
                    }
                }
            });
            t.IsBackground = true;
            t.Name = "BtSpeakerMonitor";
            t.Start();
        }

        private static Dictionary<string, object> GetStatusDictLocked()
        {
            int curVol;
            bool curMuted;
            AudioEngine.GetState(out curVol, out curMuted);

            Dictionary<string, object> r = new Dictionary<string, object>();
            r["status"] = "success";
            r["enabled"] = _active;
            r["state"] = _active ? "Opened" : "Closed";
            r["device_name"] = _deviceName ?? "";
            r["device_id"] = _deviceId ?? "";
            r["pc_volume"] = curVol;
            r["pc_muted"] = curMuted;
            r["has_saved_volume"] = _hasSavedVol;
            r["saved_prev_volume"] = _savedPrevVol;
            r["saved_prev_muted"] = _savedPrevMuted;
            r["last_error"] = _lastError ?? "";
            return r;
        }

        private static void RaiseState()
        {
            Action cb = OnStateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }
    }
}
