using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace PCControllerApp
{
    internal class TransferJob
    {
        public string job_id = "";
        public string direction = "";     // ssh_out, http_out, upload_in
        public string name = "";
        public string size_str = "";
        public string dest = "";
        public string file_path = "";
        public long total_bytes = 0;
        public long bytes_done = 0;
        public int progress = 0;
        public string speed = "";
        public string eta = "";
        public string status = "running"; // running, completed, failed, cancelled
        public string message = "Starting...";
        public bool is_folder = false;
        public bool cancelled = false;
        public double created_at = 0;
        public double updated_at = 0;

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["job_id"] = job_id;
            d["direction"] = direction;
            d["name"] = name;
            d["size_str"] = size_str;
            d["dest"] = dest;
            d["total_bytes"] = total_bytes;
            d["bytes_done"] = bytes_done;
            d["progress"] = progress;
            d["speed"] = speed;
            d["eta"] = eta;
            d["status"] = status;
            d["message"] = message;
            d["is_folder"] = is_folder;
            d["cancelled"] = cancelled;
            d["created_at"] = created_at;
            d["updated_at"] = updated_at;
            return d;
        }
    }

    internal static class TransferRegistry
    {
        private static readonly object LockObj = new object();
        private static readonly List<TransferJob> Jobs = new List<TransferJob>();
        public static event Action OnChanged;

        private static double EpochNow() { return (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; }

        public static string Create(string direction, string name, string sizeStr, string dest, long totalBytes, bool isFolder, string filePath)
        {
            string id = Guid.NewGuid().ToString("N").Substring(0, 12);
            TransferJob job = new TransferJob
            {
                job_id = id, direction = direction, name = name, size_str = sizeStr, dest = dest,
                file_path = filePath ?? "", total_bytes = totalBytes, is_folder = isFolder,
                created_at = EpochNow(), updated_at = EpochNow()
            };
            lock (LockObj)
            {
                Jobs.Insert(0, job);
                if (Jobs.Count > 35)
                {
                    for (int i = Jobs.Count - 1; i >= 0 && Jobs.Count > 35; i--)
                    {
                        if (Jobs[i].status != "running") Jobs.RemoveAt(i);
                    }
                }
            }
            RaiseChanged();
            return id;
        }

        public static void Update(string jobId, string status, int progress, long bytesDone, string speed, string eta, string message)
        {
            lock (LockObj)
            {
                TransferJob j = FindLocked(jobId);
                if (j == null) return;
                if (status != null) j.status = status;
                if (progress >= 0) j.progress = progress;
                if (bytesDone >= 0) j.bytes_done = bytesDone;
                if (speed != null) j.speed = speed;
                if (eta != null) j.eta = eta;
                if (message != null) j.message = message;
                j.updated_at = EpochNow();
            }
            RaiseChanged();
        }

        public static bool IsCancelled(string jobId)
        {
            lock (LockObj)
            {
                TransferJob j = FindLocked(jobId);
                return j != null && j.cancelled;
            }
        }

        public static void Cancel(string jobId)
        {
            lock (LockObj)
            {
                TransferJob j = FindLocked(jobId);
                if (j != null)
                {
                    j.cancelled = true;
                    j.status = "cancelled";
                    j.message = "Cancelled by user";
                    j.updated_at = EpochNow();
                }
            }
            ConPtyTransferEngine.CancelJob(jobId);
            OutboxManager.CancelByJobId(jobId);
            RaiseChanged();
        }

        public static int GetActiveCount()
        {
            lock (LockObj)
            {
                int c = 0;
                for (int i = 0; i < Jobs.Count; i++) if (Jobs[i].status == "running") c++;
                return c;
            }
        }

        public static TransferJob GetById(string jobId)
        {
            lock (LockObj)
            {
                return FindLocked(jobId);
            }
        }

        public static List<TransferJob> GetRecentCopy()
        {
            lock (LockObj) { return new List<TransferJob>(Jobs); }
        }

        public static int ClearCompleted()
        {
            int removed;
            lock (LockObj)
            {
                removed = Jobs.RemoveAll(delegate(TransferJob j) { return j.status != "running"; });
            }
            if (removed > 0) RaiseChanged();
            return removed;
        }

        private static TransferJob FindLocked(string jobId)
        {
            for (int i = 0; i < Jobs.Count; i++) if (Jobs[i].job_id == jobId) return Jobs[i];
            return null;
        }

        private static void RaiseChanged()
        {
            Action cb = OnChanged;
            if (cb != null) { try { cb(); } catch { } }
        }
    }

    internal sealed class OutboxItem
    {
        public string id = "";
        public string name = "";
        public string path = "";
        public bool is_folder = false;
        public long size_bytes = 0;
        public string size_str = "";
        public string status = "pending";
        public string job_id = "";
        public double created_at = 0;

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["id"] = id; d["name"] = name; d["path"] = path;
            d["is_folder"] = is_folder; d["size_bytes"] = size_bytes;
            d["size_str"] = size_str; d["status"] = status;
            d["created_at"] = created_at;
            return d;
        }
    }

    internal static class OutboxManager
    {
        private static readonly object LockObj = new object();
        private static readonly List<OutboxItem> Items = new List<OutboxItem>();
        private static long _version = 1;

        public static int GetPendingCount()
        {
            lock (LockObj)
            {
                int count = 0;
                for (int i = 0; i < Items.Count; i++) if (Items[i].status == "pending") count++;
                return count;
            }
        }

        private static bool HasPendingUnsafe()
        {
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i].status == "pending") return true;
            }
            return false;
        }

        private static List<Dictionary<string, object>> GetPendingListUnsafe()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i].status == "pending") list.Add(Items[i].ToDict());
            }
            return list;
        }

        public static List<Dictionary<string, object>> GetPendingList()
        {
            lock (LockObj)
            {
                return GetPendingListUnsafe();
            }
        }

        public static Dictionary<string, object> WaitAndGetPending(long clientVersion, long clientOpsVersion, int waitSeconds)
        {
            // Allow up to 120s long-poll so Android wakes 5x less often with zero extra latency.
            // Track vault_ops_version so deletes awaiting Android 11+ user consent never spin-loop.
            int clamped = Math.Max(0, Math.Min(waitSeconds, 120));
            lock (LockObj)
            {
                int pendingOpsNow = PhotoVaultEngine.GetPendingOpsCount();
                long opsVerNow = PhotoVaultEngine.GetOpsVersion();
                bool vaultNeedsWake = clientOpsVersion >= 0 && pendingOpsNow > 0 && opsVerNow != clientOpsVersion;
                if (clamped > 0 && !HasPendingUnsafe() && !vaultNeedsWake &&
                    (clientVersion <= 0 || clientVersion == _version))
                {
                    Monitor.Wait(LockObj, clamped * 1000);
                    pendingOpsNow = PhotoVaultEngine.GetPendingOpsCount();
                    opsVerNow = PhotoVaultEngine.GetOpsVersion();
                }
                Dictionary<string, object> r = new Dictionary<string, object>();
                r["status"] = "success";
                r["version"] = _version;
                r["items"] = GetPendingListUnsafe();
                r["vault_ops_pending"] = pendingOpsNow;
                r["vault_ops_version"] = opsVerNow;
                return r;
            }
        }

        public static void WakeWaiters()
        {
            lock (LockObj)
            {
                _version++;
                Monitor.PulseAll(LockObj);
            }
        }

        public static int EnqueuePaths(string[] rawPaths)
        {
            if (rawPaths == null || rawPaths.Length == 0) return 0;
#if !SERVICE_HOST
            if (Program.AgentMode)
            {
                List<string> validPaths = new List<string>();
                for (int i = 0; i < rawPaths.Length; i++)
                {
                    string raw = rawPaths[i] != null ? rawPaths[i].Trim().Trim('"') : "";
                    if (string.IsNullOrEmpty(raw)) continue;
                    try
                    {
                        string full = Path.GetFullPath(raw);
                        bool isDir = Directory.Exists(full);
                        bool isFile = !isDir && File.Exists(full);
                        if (!isDir && !isFile) continue;
                        if (isDir && FileBrowserEngine.IsDriveRoot(full)) continue;
                        validPaths.Add(full);
                    }
                    catch { }
                }
                if (validPaths.Count == 0) return 0;

                Dictionary<string, object> req = new Dictionary<string, object>();
                req["cmd"] = "enqueue_paths";
                req["paths"] = validPaths.ToArray();
                Dictionary<string, object> resp = ServiceAgentBridge.SendCommand(req, 8000);
                if (resp != null && resp.ContainsKey("status") &&
                    string.Equals(Convert.ToString(resp["status"]), "success", StringComparison.OrdinalIgnoreCase))
                {
                    int forwarded = resp.ContainsKey("added") ? Convert.ToInt32(resp["added"]) : validPaths.Count;
                    AppLogger.Info("Outbox", string.Format("Forwarded {0} item(s) to PCControllerService.", forwarded));
                    return forwarded;
                }

                string errMsg = (resp != null && resp.ContainsKey("message") && resp["message"] != null)
                    ? resp["message"].ToString()
                    : "PC Controller Service unreachable.";
                AppLogger.Info("Outbox", "Failed to forward item(s) to PCControllerService: " + errMsg);
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "outbox_ipc_err",
                    kind = "error",
                    title = "Send to Phone Failed",
                    subtitle = errMsg,
                    badge = "ERROR",
                    progress = -1,
                    duration_ms = 5500,
                    sound = "error"
                });
                return 0;
            }
#endif
            int added = 0;
            string firstName = "";
            string firstSize = "";
            string lastId = "";

            for (int i = 0; i < rawPaths.Length; i++)
            {
                string raw = rawPaths[i] != null ? rawPaths[i].Trim().Trim('"') : "";
                if (string.IsNullOrEmpty(raw)) continue;

                string full;
                try { full = Path.GetFullPath(raw); } catch { continue; }
                bool isDir = Directory.Exists(full);
                bool isFile = !isDir && File.Exists(full);
                if (!isDir && !isFile) continue;
                if (isDir && FileBrowserEngine.IsDriveRoot(full)) continue;

                string name = Path.GetFileName(full.TrimEnd('\\', '/'));
                if (string.IsNullOrEmpty(name)) name = full;

                long sz = 0;
                string sizeStr = "";
                if (isFile)
                {
                    try { sz = new FileInfo(full).Length; } catch { sz = 0; }
                    sizeStr = FileBrowserEngine.FormatSize(sz);
                }
                else
                {
                    try
                    {
                        Dictionary<string, object> info = FileBrowserEngine.CheckFolderSizeSafe(full);
                        if (info.ContainsKey("size_bytes")) sz = Convert.ToInt64(info["size_bytes"]);
                        if (info.ContainsKey("size_str") && info["size_str"] != null) sizeStr = info["size_str"].ToString();
                        if (string.IsNullOrEmpty(sizeStr)) sizeStr = "Folder";
                    }
                    catch { sizeStr = "Folder"; }
                }

                string jobId = null;
                lock (LockObj)
                {
                    bool dup = false;
                    for (int k = 0; k < Items.Count; k++)
                    {
                        if (Items[k].status == "pending" && string.Equals(Items[k].path, full, StringComparison.OrdinalIgnoreCase))
                        {
                            dup = true; break;
                        }
                    }
                    if (!dup)
                    {
                        jobId = TransferRegistry.Create("pc_to_phone", name, sizeStr, "Android Phone (Wi-Fi / BT)", sz, isDir, full);
                        TransferRegistry.Update(jobId, "running", 0, 0, "", "", "Waiting for phone to receive...");
                        OutboxItem it = new OutboxItem();
                        it.id = jobId; it.job_id = jobId; it.name = name; it.path = full;
                        it.is_folder = isDir; it.size_bytes = sz; it.size_str = sizeStr;
                        it.status = "pending";
                        it.created_at = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                        Items.Add(it);
                        added++;
                        if (string.IsNullOrEmpty(firstName)) { firstName = name; firstSize = sizeStr; }
                        lastId = jobId;
                    }
                }
            }

            if (added > 0)
            {
                lock (LockObj)
                {
                    _version++;
                    Monitor.PulseAll(LockObj);
                }
                AppLogger.Info("Outbox", string.Format("Queued {0} item(s) for phone: {1}", added, firstName));
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = added == 1 ? lastId : "pc_outbox_" + DateTime.UtcNow.Ticks,
                    kind = "transfer_out",
                    title = added == 1 ? ("Sending to Phone: " + firstName) : string.Format("Sending to Phone: {0} items", added),
                    subtitle = added == 1 ? firstSize : ("Starting with " + firstName),
                    meta = "Delivering automatically over Wi-Fi / Bluetooth",
                    badge = "OUTBOX",
                    progress = -2,
                    can_cancel = added == 1,
                    duration_ms = 5500,
                    sound = "clip"
                });
            }
            return added;
        }

        public static void Ack(string id, string outcome)
        {
            if (string.IsNullOrEmpty(id)) return;
            OutboxItem target = null;
            lock (LockObj)
            {
                for (int i = 0; i < Items.Count; i++)
                {
                    if (Items[i].id == id) { target = Items[i]; break; }
                }
                if (target != null)
                {
                    bool ok = string.IsNullOrEmpty(outcome) || outcome == "delivered" || outcome == "completed" || outcome == "ok";
                    target.status = ok ? "delivered" : "cancelled";
                    if (Items.Count > 60) Items.RemoveAt(0);
                    _version++;
                    Monitor.PulseAll(LockObj);
                }
            }

            if (target != null)
            {
                bool ok = target.status == "delivered";
                TransferRegistry.Update(target.job_id, ok ? "completed" : "cancelled", ok ? 100 : 0, ok ? target.size_bytes : -1, "", "",
                    ok ? "Received on Android phone" : "Cancelled");
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = target.job_id,
                    kind = ok ? "success" : "warning",
                    title = ok ? "Sent to Phone" : "Share Cancelled",
                    subtitle = target.name + (string.IsNullOrEmpty(target.size_str) ? "" : (" (" + target.size_str + ")")),
                    badge = ok ? "100%" : "Cancelled",
                    progress = ok ? 100 : -1,
                    duration_ms = 4200,
                    sound = ok ? "done" : "error"
                });
            }
        }

        public static void CancelByJobId(string jobId)
        {
            lock (LockObj)
            {
                for (int i = 0; i < Items.Count; i++)
                {
                    if (Items[i].job_id == jobId && Items[i].status == "pending")
                    {
                        Items[i].status = "cancelled";
                        _version++;
                        Monitor.PulseAll(LockObj);
                    }
                }
            }
        }
    }

    internal static class ConPtyTransferEngine
    {
        private class ActiveJob
        {
            public Process ProcessRef;
            public IntPtr ProcessHandle = IntPtr.Zero;
            public bool Cancelled = false;
        }

        private static readonly Dictionary<string, ActiveJob> Active = new Dictionary<string, ActiveJob>();
        private static readonly object ActiveLock = new object();

        public static void StartTransfer(string jobId, string source, string dest, string phoneIp, string itemName,
            string sizeStr, string keyPath, bool isFolder, long totalBytes, int fileCount)
        {
            Thread t = new Thread(delegate()
            {
                Run(jobId, source, dest, phoneIp, itemName, sizeStr, keyPath, isFolder, totalBytes, fileCount);
            });
            t.IsBackground = true;
            t.Start();
        }

        public static void CancelJob(string jobId)
        {
            ActiveJob job = null;
            lock (ActiveLock) { Active.TryGetValue(jobId, out job); }
            if (job != null)
            {
                job.Cancelled = true;
                try { if (job.ProcessRef != null && !job.ProcessRef.HasExited) job.ProcessRef.Kill(); } catch { }
                try { if (job.ProcessHandle != IntPtr.Zero) TerminateProcess(job.ProcessHandle, 1); } catch { }
            }
        }

        private static void Run(string jobId, string source, string dest, string phoneIp, string itemName,
            string sizeStr, string keyPath, bool isFolder, long totalBytes, int totalFiles)
        {
            ActiveJob job = new ActiveJob();
            lock (ActiveLock) { Active[jobId] = job; }

            try
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = jobId, kind = "transfer_out", title = "Sending " + itemName,
                    subtitle = string.Format("Connecting to {0} • {1}", phoneIp, sizeStr),
                    badge = "0%", progress = -2, can_cancel = true, duration_ms = 0, sound = "start"
                });
                TransferRegistry.Update(jobId, "running", 0, -1, "", "", "Connecting to phone...");

                string sshExe = FindExecutable("ssh.exe", @"C:\Windows\System32\OpenSSH\ssh.exe");
                string scpExe = FindExecutable("scp.exe", @"C:\Windows\System32\OpenSSH\scp.exe");

                if (string.IsNullOrEmpty(scpExe))
                {
                    Fail(jobId, itemName, "OpenSSH client (scp.exe) not found.");
                    return;
                }

                string targetHost = string.IsNullOrEmpty(phoneIp) ? "phone" : ("root@" + phoneIp);
                bool ok = ExecScp(job, jobId, sshExe, scpExe, targetHost, keyPath, source, dest, isFolder, itemName, totalBytes, totalFiles);

                if (!ok && !job.Cancelled && targetHost != "phone")
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = jobId, kind = "transfer_out", title = "Sending " + itemName,
                        subtitle = "Retrying via SSH alias 'phone'...", badge = "...", progress = -2, can_cancel = true, duration_ms = 0
                    });
                    ok = ExecScp(job, jobId, sshExe, scpExe, "phone", "", source, dest, isFolder, itemName, totalBytes, totalFiles);
                }

                if (job.Cancelled)
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = jobId, kind = "warning", title = "Transfer Cancelled",
                        subtitle = itemName + " stopped", badge = "Cancelled", progress = -1, duration_ms = 3200, sound = "error"
                    });
                    TransferRegistry.Update(jobId, "cancelled", 0, -1, "", "", "Cancelled by user");
                }
                else if (ok)
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = jobId, kind = "success", title = "Sent to Phone",
                        subtitle = string.Format("{0} ({1}) → {2}", itemName, sizeStr, dest),
                        badge = "100%", progress = 100, duration_ms = 4500, sound = "done"
                    });
                    TransferRegistry.Update(jobId, "completed", 100, totalBytes, "", "", "Sent to " + dest);
                    AppLogger.Info("SSH", string.Format("Sent {0} ({1}) -> {2}", itemName, sizeStr, dest));
                }
                else
                {
                    Fail(jobId, itemName, "Phone SSH unreachable on " + targetHost);
                }
            }
            catch (Exception ex)
            {
                Fail(jobId, itemName, ex.Message);
            }
            finally
            {
                lock (ActiveLock) { Active.Remove(jobId); }
            }
        }

        private static void Fail(string jobId, string itemName, string reason)
        {
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = jobId, kind = "error", title = "Transfer Failed: " + itemName,
                subtitle = reason, badge = "Failed", progress = -1, duration_ms = 5000, sound = "error"
            });
            TransferRegistry.Update(jobId, "failed", 0, -1, "", "", reason);
        }

        private static bool ExecScp(ActiveJob job, string jobId, string sshExe, string scpExe, string host, string keyPath,
            string source, string dest, bool isFolder, string itemName, long totalBytes, int totalFiles)
        {
            if (job.Cancelled) return false;
            string keyArg = (!string.IsNullOrEmpty(keyPath) && File.Exists(keyPath)) ? string.Format("-i \"{0}\" ", keyPath) : "";

            if (!string.IsNullOrEmpty(sshExe))
            {
                try
                {
                    ProcessStartInfo psiMk = new ProcessStartInfo(sshExe,
                        string.Format("-o BatchMode=yes -o ConnectTimeout=4 -o StrictHostKeyChecking=no {0}{1} \"mkdir -p '{2}'\"",
                            keyArg, host, dest.Replace("'", "'\\''")));
                    psiMk.CreateNoWindow = true;
                    psiMk.UseShellExecute = false;
                    using (Process mk = Process.Start(psiMk)) { if (mk != null) mk.WaitForExit(6000); }
                }
                catch { }
            }

            if (job.Cancelled) return false;
            string rFlag = isFolder ? "-r " : "";
            string scpArgs = string.Format("{0}-o BatchMode=yes -o ConnectTimeout=5 -o StrictHostKeyChecking=no {1}\"{2}\" {3}:\"{4}\"",
                rFlag, keyArg, source, host, dest);

            int code = RunWithConPty(job, jobId, scpExe, scpArgs, itemName, isFolder, totalBytes, totalFiles);
            if (code == -999) code = RunSilentFallback(job, scpExe, scpArgs);
            return code == 0;
        }

        private static int RunSilentFallback(ActiveJob job, string scpExe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(scpExe, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process proc = Process.Start(psi))
                {
                    job.ProcessRef = proc;
                    proc.WaitForExit();
                    job.ProcessRef = null;
                    return proc.ExitCode;
                }
            }
            catch { return -1; }
        }

        private static int RunWithConPty(ActiveJob job, string jobId, string scpExe, string args, string itemName,
            bool isFolder, long totalBytes, int totalFiles)
        {
            IntPtr kernel = GetModuleHandle("kernel32.dll");
            if (GetProcAddress(kernel, "CreatePseudoConsole") == IntPtr.Zero) return -999;

            IntPtr inR = IntPtr.Zero, inW = IntPtr.Zero, outR = IntPtr.Zero, outW = IntPtr.Zero;
            IntPtr hPC = IntPtr.Zero, attrList = IntPtr.Zero, hProc = IntPtr.Zero, hThr = IntPtr.Zero;
            try
            {
                SECURITY_ATTRIBUTES sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), bInheritHandle = true };
                if (!CreatePipe(out inR, out inW, ref sa, 0)) return -999;
                if (!CreatePipe(out outR, out outW, ref sa, 0)) return -999;
                COORD sz = new COORD { X = 120, Y = 30 };
                if (CreatePseudoConsole(sz, inR, outW, 0, out hPC) != 0 || hPC == IntPtr.Zero) return -999;
                CloseHandle(inR); inR = IntPtr.Zero;
                CloseHandle(outW); outW = IntPtr.Zero;

                IntPtr lpSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
                attrList = Marshal.AllocHGlobal(lpSize);
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize)) return -999;
                if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)0x00020016, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) return -999;

                STARTUPINFOEX si = new STARTUPINFOEX();
                si.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
                si.lpAttributeList = attrList;
                PROCESS_INFORMATION pi;
                StringBuilder cmdLine = new StringBuilder("\"" + scpExe + "\" " + args);
                if (!CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, 0x00080000 | 0x08000000, IntPtr.Zero, null, ref si, out pi)) return -999;

                hProc = pi.hProcess; hThr = pi.hThread;
                job.ProcessHandle = hProc;

                long lastUiMs = 0, completedBytes = 0, curFileBytes = 0;
                int fileIdx = 0;
                string lastFile = "";
                Regex ansiRx = new Regex(@"\x1B\[[0-9;?]*[A-Za-z]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)", RegexOptions.Compiled);
                Regex progRx = new Regex(@"(\d{1,3})%\s+([\d\.]+\s*[KMGT]?B)\s+([\d\.]+\s*[KMGT]?B/s)(?:\s+(\S+))?", RegexOptions.Compiled);

                Thread reader = new Thread(delegate()
                {
                    try
                    {
                        byte[] buf = new byte[4096];
                        StringBuilder lb = new StringBuilder();
                        while (true)
                        {
                            uint n;
                            if (!ReadFile(outR, buf, (uint)buf.Length, out n, IntPtr.Zero) || n == 0) break;
                            string clean = ansiRx.Replace(Encoding.UTF8.GetString(buf, 0, (int)n), "");
                            for (int i = 0; i < clean.Length; i++)
                            {
                                char ch = clean[i];
                                if (ch == '\r' || ch == '\n')
                                {
                                    string line = lb.ToString().Trim();
                                    lb.Length = 0;
                                    if (line.Length == 0) continue;
                                    Match m = progRx.Match(line);
                                    if (m.Success)
                                    {
                                        int pct = 0; int.TryParse(m.Groups[1].Value, out pct);
                                        pct = Math.Max(0, Math.Min(100, pct));
                                        string xfer = m.Groups[2].Value;
                                        string speed = m.Groups[3].Value;
                                        string eta = m.Groups[4].Success ? m.Groups[4].Value : "";
                                        string curItem = line.Substring(0, m.Index).Trim();
                                        if (string.IsNullOrEmpty(curItem)) curItem = itemName;

                                        int overall = pct;
                                        if (isFolder)
                                        {
                                            long pb = ParseSize(xfer);
                                            if (curItem != lastFile)
                                            {
                                                if (!string.IsNullOrEmpty(lastFile)) completedBytes += curFileBytes;
                                                lastFile = curItem; fileIdx++; curFileBytes = 0;
                                            }
                                            if (pb > curFileBytes) curFileBytes = pb;
                                            if (totalBytes > 0) overall = (int)Math.Min(99, ((completedBytes + curFileBytes) * 100L) / totalBytes);
                                            else if (totalFiles > 0) overall = (int)Math.Min(99, (fileIdx * 100L) / totalFiles);
                                        }

                                        long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                                        if (now - lastUiMs >= 95 || (!isFolder && overall == 100))
                                        {
                                            lastUiMs = now;
                                            string cnt = (isFolder && totalFiles > 0) ? string.Format("({0}/{1}) ", Math.Min(fileIdx, totalFiles), totalFiles) : "";
                                            string sub = string.Format("{0}{1} • {2} • {3}", cnt, curItem, xfer, speed);
                                            if (!string.IsNullOrEmpty(eta) && eta != "ETA") sub += " • " + eta;
                                            ToastManager.ShowOrUpdate(new ToastPayload
                                            {
                                                id = jobId, kind = "transfer_out", title = "Sending " + itemName,
                                                subtitle = sub, badge = overall + "%", progress = overall, can_cancel = true, duration_ms = 0
                                            });
                                            TransferRegistry.Update(jobId, "running", overall, completedBytes + curFileBytes, speed, eta, sub);
                                        }
                                    }
                                }
                                else lb.Append(ch);
                            }
                        }
                    }
                    catch { }
                });
                reader.IsBackground = true;
                reader.Start();

                WaitForSingleObject(hProc, 0xFFFFFFFF);
                uint exitCode = 1;
                GetExitCodeProcess(hProc, out exitCode);
                ClosePseudoConsole(hPC); hPC = IntPtr.Zero;
                reader.Join(1000);
                return (int)exitCode;
            }
            catch { return -999; }
            finally
            {
                job.ProcessHandle = IntPtr.Zero;
                if (hThr != IntPtr.Zero) CloseHandle(hThr);
                if (hProc != IntPtr.Zero) CloseHandle(hProc);
                if (attrList != IntPtr.Zero) { try { DeleteProcThreadAttributeList(attrList); } catch { } Marshal.FreeHGlobal(attrList); }
                if (hPC != IntPtr.Zero) try { ClosePseudoConsole(hPC); } catch { }
                if (inR != IntPtr.Zero) CloseHandle(inR);
                if (inW != IntPtr.Zero) CloseHandle(inW);
                if (outR != IntPtr.Zero) CloseHandle(outR);
                if (outW != IntPtr.Zero) CloseHandle(outW);
            }
        }

        private static long ParseSize(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            Match m = Regex.Match(s.Trim(), @"^([\d\.]+)\s*([KMGT]?B?)$", RegexOptions.IgnoreCase);
            if (!m.Success) return 0;
            double v = 0; double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
            string u = m.Groups[2].Value.ToUpper();
            if (u.StartsWith("G")) return (long)(v * 1024 * 1024 * 1024);
            if (u.StartsWith("M")) return (long)(v * 1024 * 1024);
            if (u.StartsWith("K")) return (long)(v * 1024);
            return (long)v;
        }

        private static string FindExecutable(string name, string preferred)
        {
            if (File.Exists(preferred)) return preferred;
            string p = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] dirs = p.Split(';');
            for (int i = 0; i < dirs.Length; i++)
            {
                try { string c = Path.Combine(dirs[i].Trim(), name); if (File.Exists(c)) return c; } catch { }
            }
            return "";
        }

        [StructLayout(LayoutKind.Sequential)] private struct COORD { public short X; public short Y; }
        [StructLayout(LayoutKind.Sequential)] private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFO { public int cb; public string lpReserved; public string lpDesktop; public string lpTitle; public int dwX; public int dwY; public int dwXSize; public int dwYSize; public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute; public int dwFlags; public short wShowWindow; public short cbReserved2; public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
        [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

        [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("kernel32.dll")] private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out IntPtr hR, out IntPtr hW, ref SECURITY_ATTRIBUTES sa, uint sz);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern int CreatePseudoConsole(COORD sz, IntPtr hIn, IntPtr hOut, uint fl, out IntPtr phPC);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern void ClosePseudoConsole(IntPtr hPC);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr lp, int cnt, int fl, ref IntPtr sz);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr lp, uint fl, IntPtr attr, IntPtr val, IntPtr cb, IntPtr pv, IntPtr rs);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern void DeleteProcThreadAttributeList(IntPtr lp);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inh, uint fl, IntPtr env, string dir, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(IntPtr hF, byte[] buf, uint n, out uint r, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr h, out uint ec);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr h, uint ec);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    }

    internal static class FileBrowserEngine
    {
        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F2} GB", bytes / (1024.0 * 1024 * 1024));
            if (bytes >= 1024L * 1024) return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F1} MB", bytes / (1024.0 * 1024));
            if (bytes >= 1024L) return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F1} KB", bytes / 1024.0);
            return bytes + " B";
        }

        public static bool IsDriveRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            string n = path.Trim().Replace('/', '\\').TrimEnd('\\');
            return (n.Length <= 2 && n.EndsWith(":")) || n == "\\" || n == "/";
        }

        public static Dictionary<string, object> Browse(string targetPath)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            List<Dictionary<string, object>> shortcuts = new List<Dictionary<string, object>>();
            shortcuts.Add(MakeShortcut("Downloads", Path.Combine(home, "Downloads"), "📥"));
            shortcuts.Add(MakeShortcut("Desktop", Path.Combine(home, "Desktop"), "🖥️"));
            shortcuts.Add(MakeShortcut("Documents", Path.Combine(home, "Documents"), "📄"));
            shortcuts.Add(MakeShortcut("Pictures", Path.Combine(home, "Pictures"), "🖼️"));
            shortcuts.Add(MakeShortcut("Videos", Path.Combine(home, "Videos"), "🎬"));
            if (Directory.Exists(@"F:\ZPCController")) shortcuts.Add(MakeShortcut("ZPCController", @"F:\ZPCController", "🎮"));

            List<string> drives = new List<string>();
            try
            {
                DriveInfo[] dis = DriveInfo.GetDrives();
                for (int i = 0; i < dis.Length; i++) if (dis[i].IsReady) drives.Add(dis[i].Name);
            }
            catch { }

            string cur = string.IsNullOrWhiteSpace(targetPath) ? Program.Settings.GetEffectiveUploadDir() : targetPath;
            try { cur = Path.GetFullPath(cur); } catch { }
            if (!Directory.Exists(cur)) cur = Program.Settings.GetEffectiveUploadDir();

            string parent = null;
            try { DirectoryInfo pdi = Directory.GetParent(cur); if (pdi != null) parent = pdi.FullName; } catch { }

            List<Dictionary<string, object>> folders = new List<Dictionary<string, object>>();
            List<Dictionary<string, object>> files = new List<Dictionary<string, object>>();

            try
            {
                DirectoryInfo dirInfo = new DirectoryInfo(cur);
                foreach (DirectoryInfo sub in dirInfo.EnumerateDirectories())
                {
                    try
                    {
                        if (sub.Name.StartsWith(".") || sub.Name.StartsWith("$") || sub.Name == "System Volume Information") continue;
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        double mt = (sub.LastWriteTimeUtc - new DateTime(1970, 1, 1)).TotalSeconds;
                        Dictionary<string, object> fd = new Dictionary<string, object>();
                        fd["name"] = sub.Name; fd["path"] = sub.FullName; fd["mtime"] = mt;
                        folders.Add(fd);
                    }
                    catch { }
                }
                foreach (FileInfo fi in dirInfo.EnumerateFiles())
                {
                    try
                    {
                        if (fi.Name.StartsWith(".") || fi.Name.StartsWith("$") ||
                            fi.Name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
                            fi.Name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
                            fi.Name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase)) continue;
                        double mt = (fi.LastWriteTimeUtc - new DateTime(1970, 1, 1)).TotalSeconds;
                        Dictionary<string, object> fd = new Dictionary<string, object>();
                        fd["name"] = fi.Name;
                        fd["path"] = fi.FullName;
                        fd["size"] = fi.Length;
                        fd["size_str"] = FormatSize(fi.Length) + " • " + fi.LastWriteTime.ToString("yyyy-MM-dd hh:mm tt");
                        fd["ext"] = fi.Extension.ToLower();
                        fd["mtime"] = mt;
                        files.Add(fd);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Dictionary<string, object> err = new Dictionary<string, object>();
                err["status"] = "error"; err["message"] = ex.Message; err["current_path"] = cur; err["parent_path"] = parent;
                err["drives"] = drives; err["shortcuts"] = shortcuts; err["folders"] = folders; err["files"] = files;
                return err;
            }

            folders.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b) { return Convert.ToDouble(b["mtime"]).CompareTo(Convert.ToDouble(a["mtime"])); });
            files.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b) { return Convert.ToDouble(b["mtime"]).CompareTo(Convert.ToDouble(a["mtime"])); });
            if (folders.Count > 200) folders.RemoveRange(200, folders.Count - 200);
            if (files.Count > 250) files.RemoveRange(250, files.Count - 250);

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["status"] = "success";
            res["current_path"] = cur;
            res["parent_path"] = parent;
            res["drives"] = drives;
            res["shortcuts"] = shortcuts;
            res["folders"] = folders;
            res["files"] = files;
            return res;
        }

        private static Dictionary<string, object> MakeShortcut(string name, string path, string icon)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["name"] = name; d["path"] = path; d["icon"] = icon;
            return d;
        }

        public static Dictionary<string, object> CheckFolderSizeSafe(string folderPath)
        {
            Dictionary<string, object> res = new Dictionary<string, object>();
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
            {
                res["status"] = "error"; res["message"] = "Folder does not exist"; return res;
            }
            if (IsDriveRoot(folderPath))
            {
                res["status"] = "error"; res["is_drive"] = true; res["message"] = "Transferring an entire drive root is not allowed."; return res;
            }
            long totalBytes = 0;
            int fileCount = 0;
            bool isLarge = false;
            WalkFolderSafe(new DirectoryInfo(folderPath), 524288000L, 20000, ref totalBytes, ref fileCount, ref isLarge, null, folderPath);
            string szStr = FormatSize(totalBytes);
            if (isLarge) szStr = "> " + szStr;
            res["status"] = "success";
            res["name"] = Path.GetFileName(folderPath.TrimEnd('\\', '/')) ?? "Folder";
            res["path"] = folderPath;
            res["size_bytes"] = totalBytes;
            res["size_str"] = szStr;
            res["is_large"] = isLarge;
            res["is_drive"] = false;
            res["file_count"] = fileCount;
            return res;
        }

        public static Dictionary<string, object> BuildManifest(string folderPath)
        {
            Dictionary<string, object> res = new Dictionary<string, object>();
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath) || IsDriveRoot(folderPath))
            {
                res["status"] = "error"; res["message"] = "Invalid or restricted folder path"; return res;
            }
            string fullBase = Path.GetFullPath(folderPath).TrimEnd('\\', '/');
            long totalBytes = 0;
            int fileCount = 0;
            bool dummy = false;
            List<Dictionary<string, object>> items = new List<Dictionary<string, object>>();
            WalkFolderSafe(new DirectoryInfo(fullBase), long.MaxValue, 5000, ref totalBytes, ref fileCount, ref dummy, items, fullBase);

            res["status"] = "success";
            res["folder_name"] = Path.GetFileName(fullBase) ?? "Folder";
            res["total_bytes"] = totalBytes;
            res["size_str"] = FormatSize(totalBytes);
            res["file_count"] = items.Count;
            res["files"] = items;
            return res;
        }

        private static void WalkFolderSafe(DirectoryInfo dir, long maxBytes, int maxFiles, ref long totalBytes,
            ref int fileCount, ref bool hitLimit, List<Dictionary<string, object>> manifestOut, string rootBase)
        {
            if (hitLimit || fileCount >= maxFiles) return;
            try
            {
                foreach (FileInfo f in dir.EnumerateFiles())
                {
                    if (f.Name.StartsWith("$")) continue;
                    totalBytes += f.Length;
                    fileCount++;
                    if (manifestOut != null)
                    {
                        string rel = f.FullName.Substring(rootBase.Length).TrimStart('\\', '/').Replace('\\', '/');
                        Dictionary<string, object> item = new Dictionary<string, object>();
                        item["rel_path"] = rel; item["path"] = f.FullName; item["size"] = f.Length;
                        manifestOut.Add(item);
                    }
                    if (totalBytes >= maxBytes || fileCount >= maxFiles) { hitLimit = true; return; }
                }
                foreach (DirectoryInfo sub in dir.EnumerateDirectories())
                {
                    if (sub.Name.StartsWith("$") || sub.Name == "System Volume Information" || sub.Name == "$RECYCLE.BIN") continue;
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    WalkFolderSafe(sub, maxBytes, maxFiles, ref totalBytes, ref fileCount, ref hitLimit, manifestOut, rootBase);
                    if (hitLimit || fileCount >= maxFiles) return;
                }
            }
            catch { }
        }
    }

    internal static class CommandDispatcher
    {
        public static Dictionary<string, object> Execute(string rawAction)
        {
            return Execute(rawAction, false);
        }

        public static Dictionary<string, object> Execute(string rawAction, bool confirmed)
        {
            string actionType = (rawAction ?? "").Trim();
            string cmd = actionType.ToLower();

            if (cmd == "yes" || cmd == "y" || cmd == "نعم" || cmd == "ايوه" || cmd == "ok")
            {
                if (!string.IsNullOrEmpty(PowerManager.PendingAction) && (DateTime.UtcNow - PowerManager.PendingAt).TotalSeconds <= 60)
                {
                    string act = PowerManager.PendingAction;
                    PowerManager.PendingAction = "";
                    RunDelayed(delegate { PowerManager.ExecuteNow(act); }, 1100);
                    return MakeMsg("success", "✅ Confirmed! Executing " + act + "...");
                }
                PowerManager.PendingAction = "";
                return MakeMsg("info", "ℹ️ No pending action awaiting confirmation.");
            }
            if (cmd == "no" || cmd == "n" || cmd == "لا" || cmd == "رفض")
            {
                if (!string.IsNullOrEmpty(PowerManager.PendingAction))
                {
                    string act = PowerManager.PendingAction;
                    PowerManager.PendingAction = "";
                    return MakeMsg("success", "✅ Cancelled '" + act + "' successfully.");
                }
                return MakeMsg("info", "ℹ️ No pending action to cancel.");
            }

            bool isTimedSleep = (cmd.StartsWith("sleep ") || cmd.StartsWith("نوم ") || cmd.StartsWith("سكون ") || cmd.StartsWith("slp ")) &&
                                !(cmd.StartsWith("sleep rain") || cmd.StartsWith("sleeprain"));
            bool isTimedShutdown = cmd.StartsWith("shutdown ") || cmd.StartsWith("طفي ") || cmd.StartsWith("إطفاء ") || cmd.StartsWith("إيقاف ") || cmd.StartsWith("sd ") || cmd.StartsWith("poweroff ");
            bool isTimedHibernate = cmd.StartsWith("hibernate ") || cmd.StartsWith("سبات ") || cmd.StartsWith("hib ");
            bool isTimedRestart = cmd.StartsWith("restart ") || cmd.StartsWith("reboot ") || cmd.StartsWith("إعادة تشغيل ");

            if (isTimedSleep || isTimedShutdown || isTimedHibernate || isTimedRestart)
            {
                string act = isTimedSleep ? "sleep" : (isTimedShutdown ? "shutdown" : (isTimedHibernate ? "hibernate" : "restart"));
                string durPart = cmd.Contains(" ") ? cmd.Substring(cmd.IndexOf(' ') + 1).Trim() : "";
                int sec = PowerManager.ParseDurationSeconds(durPart, 900);
                string human = PowerManager.FormatDuration(sec);
                string target = DateTime.Now.AddSeconds(sec).ToString("hh:mm tt");
                PowerManager.Schedule(act, sec, human);
                return MakeMsg("success", string.Format("⏱️ {0} scheduled in {1} (at {2}). Send 'cancel' to abort.", char.ToUpper(act[0]) + act.Substring(1), human, target));
            }

            if (cmd == "sleep" || cmd == "نوم" || cmd == "سكون" || cmd == "suspend")
            {
                if (confirmed)
                {
                    PowerManager.PendingAction = "";
                    RunDelayed(delegate { PowerManager.ExecuteNow("sleep"); }, 650);
                    return MakeMsg("success", "😴 Putting PC to sleep...");
                }
                PowerManager.PendingAction = "sleep"; PowerManager.PendingAt = DateTime.UtcNow;
                Dictionary<string, object> w = MakeMsg("warning", "⚠️ Safety Confirmation: Put PC to Sleep now?\nSend 'yes' to confirm or 'no' to cancel.");
                w["requires_confirmation"] = true; w["pending_action"] = "sleep";
                return w;
            }
            if (cmd == "shutdown" || cmd == "طفي" || cmd == "إيقاف" || cmd == "إطفاء")
            {
                if (confirmed)
                {
                    PowerManager.PendingAction = "";
                    RunDelayed(delegate { PowerManager.ExecuteNow("shutdown"); }, 650);
                    return MakeMsg("success", "⏻ Shutting down PC...");
                }
                PowerManager.PendingAction = "shutdown"; PowerManager.PendingAt = DateTime.UtcNow;
                Dictionary<string, object> w = MakeMsg("warning", "⚠️ Safety Confirmation: Shut down PC completely?\nSend 'yes' to confirm or 'no' to cancel.");
                w["requires_confirmation"] = true; w["pending_action"] = "shutdown";
                return w;
            }
            if (cmd == "restart" || cmd == "reboot" || cmd == "إعادة تشغيل")
            {
                if (confirmed)
                {
                    PowerManager.PendingAction = "";
                    RunDelayed(delegate { PowerManager.ExecuteNow("restart"); }, 650);
                    return MakeMsg("success", "🔄 Restarting PC...");
                }
                PowerManager.PendingAction = "restart"; PowerManager.PendingAt = DateTime.UtcNow;
                Dictionary<string, object> w = MakeMsg("warning", "⚠️ Safety Confirmation: Restart PC now?\nSend 'yes' to confirm or 'no' to cancel.");
                w["requires_confirmation"] = true; w["pending_action"] = "restart";
                return w;
            }
            if (cmd == "hibernate" || cmd == "سبات")
            {
                if (confirmed)
                {
                    PowerManager.PendingAction = "";
                    RunDelayed(delegate { PowerManager.ExecuteNow("hibernate"); }, 650);
                    return MakeMsg("success", "💤 Putting PC into Hibernate...");
                }
                PowerManager.PendingAction = "hibernate"; PowerManager.PendingAt = DateTime.UtcNow;
                Dictionary<string, object> w = MakeMsg("warning", "⚠️ Safety Confirmation: Put PC into Hibernate mode?\nSend 'yes' to confirm or 'no' to cancel.");
                w["requires_confirmation"] = true; w["pending_action"] = "hibernate";
                return w;
            }

            if (cmd.StartsWith("sleep rain") || cmd.StartsWith("rain") || cmd.StartsWith("sr ") || cmd == "sr" || cmd.StartsWith("srm ") || cmd == "srm")
            {
                bool isMin = Regex.IsMatch(cmd, @"\b(min|minimize|minimized)\b") || cmd.Contains("مصغر") || cmd.Contains("مخفي") || cmd.StartsWith("srm");
                string cleaned = cmd;
                string[] words = new string[] { "sleep rain", "rain", "srm", "sr", "minimized", "minimize", "min", "مصغر", "مخفي" };
                for (int i = 0; i < words.Length; i++) cleaned = cleaned.Replace(words[i], "");
                int sec = PowerManager.ParseDurationSeconds(cleaned.Trim(), 900);
                string human = PowerManager.FormatDuration(sec);
                if (!File.Exists(VideoLooperEngine.RainVideo)) return MakeMsg("error", "❌ Video file not found: " + VideoLooperEngine.RainVideo);
                VideoLooperEngine.PlayAmbientRain(isMin);
                PowerManager.Schedule("sleep", sec, human);
                return MakeMsg("success", string.Format("🌧️ Playing Rain.mp4 at 28% volume! Sleep scheduled in {0}.", human));
            }

            if (cmd.StartsWith("loop ") || cmd.StartsWith("play ") || cmd.StartsWith("video ") ||
                cmd == "loop" || cmd == "video" || cmd == "looper" || cmd == "messi" || cmd == "ميسي" || cmd == "m")
            {
                if (cmd == "messi" || cmd == "ميسي" || cmd == "m")
                {
                    string v = File.Exists(VideoLooperEngine.MessiVideo) ? VideoLooperEngine.MessiVideo : VideoLooperEngine.GetLastLoopVideo();
                    return string.IsNullOrEmpty(v) ? MakeMsg("error", "❌ Messi video not found.") : VideoLooperEngine.PlayLoop(v);
                }
                string arg = actionType.Contains(" ") ? actionType.Substring(actionType.IndexOf(' ') + 1).Trim().Trim('"', '\'') : "";
                if (!string.IsNullOrEmpty(arg))
                {
                    if (arg.ToLower() == "stop" || arg.ToLower() == "close") { VideoLooperEngine.KillMpv(); return MakeMsg("success", "⏹️ Video stopped."); }
                    return VideoLooperEngine.PlayLoop(arg);
                }
                string last = VideoLooperEngine.GetLastLoopVideo();
                return string.IsNullOrEmpty(last) ? MakeMsg("info", "🎬 Use 📁 PC Files or Looper to pick a video.") : VideoLooperEngine.PlayLoop(last);
            }

            if (cmd == "cancel" || cmd == "abort" || cmd == "إلغاء" || cmd == "stop" || cmd == "إيقاف" || cmd == "close")
            {
                bool had = PowerManager.Cancel();
                return MakeMsg("success", had ? "✅ Media stopped and scheduled power timer cancelled!" : "✅ Media player closed and timers verified clear.");
            }
            if (cmd == "lock" || cmd == "قفل")
            {
                RunDelayed(delegate { PowerManager.LockScreen(); }, 300);
                return MakeMsg("success", "🔒 PC screen locked.");
            }
            if (cmd == "unlock" || cmd == "فتح القفل" || cmd == "فك القفل")
            {
                Dictionary<string, object> ur = UnlockPipeServer.ExecuteUnlock(null, null, null);
                return MakeMsg(
                    ur.ContainsKey("status") && ur["status"] != null ? ur["status"].ToString() : "error",
                    ur.ContainsKey("message") && ur["message"] != null ? ur["message"].ToString() : "Unlock failed");
            }
            if (cmd == "screen off" || cmd == "monitor off" || cmd == "monitors off" || cmd == "display off" || cmd == "اطفاء الشاشة")
            {
                RunDelayed(delegate { PowerManager.TurnMonitorsOff(); }, 250);
                return MakeMsg("success", "🖥️ Monitors powered off.");
            }
            if (cmd == "screen on" || cmd == "monitor on" || cmd == "monitors on" || cmd == "display on" || cmd == "wake" || cmd == "تشغيل الشاشة")
            {
                PowerManager.TurnMonitorsOn();
                return MakeMsg("success", "☀️ Monitors woken up!");
            }

            if (cmd == "dnd" || cmd == "focus" || cmd == "quiet")
            {
                bool next = !(Program.Settings != null && Program.Settings.silent_mode);
                Program.SetDndMode(next, "Phone command");
                Dictionary<string, object> r = MakeMsg("success", next
                    ? "🌙 Focus Mode (DND) ON — all PC sounds & popups silenced."
                    : "🔔 Focus Mode (DND) OFF — PC notifications resumed.");
                r["dnd"] = next;
                return r;
            }
            if (cmd == "dnd on" || cmd == "focus on" || cmd == "quiet on" || cmd == "do not disturb on")
            {
                Program.SetDndMode(true, "Phone command");
                Dictionary<string, object> r = MakeMsg("success", "🌙 Focus Mode (DND) ON — all PC sounds & popups silenced.");
                r["dnd"] = true;
                return r;
            }
            if (cmd == "dnd off" || cmd == "focus off" || cmd == "quiet off" || cmd == "do not disturb off")
            {
                Program.SetDndMode(false, "Phone command");
                Dictionary<string, object> r = MakeMsg("success", "🔔 Focus Mode (DND) OFF — PC notifications resumed.");
                r["dnd"] = false;
                return r;
            }

            if (cmd == "mute" || cmd == "صامت" || cmd == "كتم")
            {
                int v; bool m; AudioEngine.ToggleMute(out v, out m);
                Dictionary<string, object> r = MakeMsg("success", m ? "🔇 PC audio muted." : "🔊 PC audio unmuted.");
                r["type"] = "volume"; r["volume"] = v; r["muted"] = m;
                return r;
            }
            if (cmd == "+" || cmd == "++" || cmd == "vol+" || cmd == "sound+" || cmd.StartsWith("s +") || cmd.StartsWith("vol +") ||
                cmd == "-" || cmd == "--" || cmd == "vol-" || cmd == "sound-" || cmd.StartsWith("s -") || cmd.StartsWith("vol -"))
            {
                int delta = 5;
                Match m = Regex.Match(cmd, @"\d+");
                if (m.Success) int.TryParse(m.Value, out delta);
                if (cmd.Contains("-")) delta = -delta;
                int cur; bool mut; AudioEngine.GetState(out cur, out mut);
                int nv = Math.Max(0, Math.Min(100, cur + delta));
                AudioEngine.SetVolume(nv);
                Dictionary<string, object> r = MakeMsg("success", string.Format("🔊 PC volume: {0}%", nv));
                r["type"] = "volume"; r["volume"] = nv;
                return r;
            }
            if (cmd.StartsWith("sound") || cmd.StartsWith("vol") || cmd.StartsWith("volume") || cmd.StartsWith("صوت") ||
                cmd.StartsWith("s ") || cmd == "s" || Regex.IsMatch(cmd, @"^s\d+$"))
            {
                Match m = Regex.Match(cmd, @"\d+");
                if (m.Success)
                {
                    int val = Math.Max(0, Math.Min(100, int.Parse(m.Value)));
                    AudioEngine.SetVolume(val);
                    Dictionary<string, object> r = MakeMsg("success", string.Format("🔊 PC volume set to {0}%.", val));
                    r["type"] = "volume"; r["volume"] = val;
                    return r;
                }
                int cur; bool mut; AudioEngine.GetState(out cur, out mut);
                Dictionary<string, object> r2 = MakeMsg("success", string.Format("🔊 PC volume: {0}%", cur));
                r2["type"] = "volume"; r2["volume"] = cur;
                return r2;
            }

            if (cmd == "tiktok" || cmd.StartsWith("tiktok ") || cmd == "تيكتوك" || cmd == "تيك توك")
            {
                string sub = cmd.Contains(" ") ? cmd.Substring(cmd.IndexOf(' ') + 1).Trim() : "launch";
                Dictionary<string, object> tr = TikTokEngine.ExecuteAction(sub, sub == "liked");
                string msg = tr.ContainsKey("message") && tr["message"] != null ? tr["message"].ToString() : "TikTok";
                tr["message"] = "🎵 " + msg;
                return tr;
            }

            if (cmd == "status" || cmd == "حالة" || cmd == "info" || cmd == "ping" || cmd == "test")
            {
                Dictionary<string, object> st = TelemetryEngine.GetStats();
                string extra = "";
                Dictionary<string, object> pt = st["power_timer"] as Dictionary<string, object>;
                if (pt != null) extra = string.Format("\n\n⏱️ Active Timer: {0} in {1}", pt["action"], pt["remaining_human"]);
                Dictionary<string, object> bat = st["battery"] as Dictionary<string, object>;
                string batLine = bat != null ? string.Format("\n🔋 Battery: {0}%{1}", bat["percent"], Convert.ToBoolean(bat["plugged"]) ? " ⚡" : "") : "";
                string msg = string.Format(
                    "🟢 PC Controller Desktop v{0} — Online!\n\n💻 {1}\n⚡ CPU: {2}%  |  🧠 RAM: {3}/{4} GB ({5}%)\n💾 Disk Free: {6} / {7} GB\n🔊 Volume: {8}%{9}\n🕒 Uptime: {10}\n🌐 IP: {11}{12}",
                    AppPaths.Version, st["hostname"], st["cpu_percent"], st["ram_used_gb"], st["ram_total_gb"],
                    st["ram_percent"], st["disk_free_gb"], st["disk_total_gb"], st["volume"], batLine, st["uptime_human"], st["primary_ip"], extra);
                return MakeMsg("success", msg);
            }

            if (cmd.StartsWith("cmd "))
            {
                string sc = actionType.Substring(4).Trim();
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c " + sc);
                    psi.CreateNoWindow = true; psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    using (Process p = Process.Start(psi))
                    {
                        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                        p.WaitForExit(10000);
                        if (string.IsNullOrEmpty(o)) o = "(No text output)";
                        if (o.Length > 1500) o = o.Substring(0, 1500) + "\n...(Truncated)";
                        return MakeMsg(p.ExitCode == 0 ? "success" : "error", "💻 Output:\n" + o);
                    }
                }
                catch (Exception ex) { return MakeMsg("error", "❌ " + ex.Message); }
            }

            if (cmd.StartsWith("open "))
            {
                string target = actionType.Substring(5).Trim();
                try
                {
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "open_" + Environment.TickCount, kind = "info", title = "Opened on PC",
                        subtitle = Path.GetFileName(target), badge = "Launched", duration_ms = 2600, sound = "clip"
                    });
                    return MakeMsg("success", "🚀 Opening on PC: " + target);
                }
                catch (Exception ex) { return MakeMsg("error", "❌ Could not open: " + ex.Message); }
            }

            if (cmd.StartsWith("type "))
            {
                string txt = actionType.Substring(5);
                InputEngine.SendUnicodeText(txt);
                return MakeMsg("success", "⌨️ Typed on PC (" + txt.Length + " chars)");
            }

            if (cmd.StartsWith("screenshot") || cmd.StartsWith("ss") || cmd.StartsWith("screen") || cmd.StartsWith("شاشة") || cmd.StartsWith("لقطة"))
            {
                string target = "all";
                if (cmd.Contains("1") || cmd.Contains("واحد")) target = "1";
                else if (cmd.Contains("2") || cmd.Contains("اثنين")) target = "2";
                int[] bounds, cursor;
                byte[] jpg = ScreenCaptureEngine.CaptureJpegBytes(target, 82, out bounds, out cursor);
                if (jpg == null) return MakeMsg("error", "❌ Could not capture screenshot.");
                string fname = "ss_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".jpg";
                string fpath = Path.Combine(AppPaths.ScreenshotsDir, fname);
                File.WriteAllBytes(fpath, jpg);
                CleanupOldScreenshots();
                Dictionary<string, object> r = MakeMsg("success", string.Format("📸 Screenshot captured ({0})", FileBrowserEngine.FormatSize(jpg.Length)));
                r["type"] = "image"; r["image_url"] = "/screenshot/" + fname; r["filename"] = fname;
                r["bounds"] = bounds; r["cursor"] = cursor; r["screen"] = target;
                return r;
            }

            if (cmd == "clip" || cmd == "clipboard" || cmd == "حافظة" || cmd == "getclip")
            {
                string c = ClipboardManagerService.GetCurrentTextDirect();
                return string.IsNullOrEmpty(c)
                    ? MakeMsg("info", "📋 PC clipboard is empty.")
                    : MakeMsg("success", "📋 PC Clipboard:\n\n" + (c.Length > 500 ? c.Substring(0, 500) + "..." : c));
            }
            if (cmd.StartsWith("setclip ") || cmd.StartsWith("copy ") || cmd.StartsWith("clip ") || cmd.StartsWith("paste "))
            {
                string txt = actionType.Contains(" ") ? actionType.Substring(actionType.IndexOf(' ') + 1) : "";
                bool ok = ClipboardManagerService.SetWindowsClipboard(txt);
                if (ok)
                {
                    string prev = txt.Length > 48 ? txt.Substring(0, 48).Replace("\n", " ") : txt.Replace("\n", " ");
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = "clip_sync", kind = "clipboard", title = "Clipboard Synced from Phone",
                        subtitle = prev, badge = "Ctrl+V", duration_ms = 2600, sound = "clip"
                    });
                }
                return MakeMsg(ok ? "success" : "error", ok ? "📋 Copied to PC clipboard!" : "❌ Failed to set clipboard.");
            }

            return MakeMsg("unknown", "❓ Unknown command: " + actionType);
        }

        private static Dictionary<string, object> MakeMsg(string status, string msg)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["status"] = status; d["message"] = msg;
            return d;
        }

        private static void RunDelayed(Action act, int ms)
        {
            Thread t = new Thread(delegate() { Thread.Sleep(ms); try { act(); } catch { } });
            t.IsBackground = true;
            t.Start();
        }

        private static void CleanupOldScreenshots()
        {
            try
            {
                FileInfo[] fis = new DirectoryInfo(AppPaths.ScreenshotsDir).GetFiles("ss_*.jpg");
                Array.Sort(fis, delegate(FileInfo a, FileInfo b) { return a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc); });
                for (int i = 0; i < fis.Length - 8; i++) { try { fis[i].Delete(); } catch { } }
            }
            catch { }
        }
    }

    internal static class HttpServerEngine
    {
        private static readonly object StateLock = new object();
        private static TcpListener _listener;
        private static Thread _acceptThread;
        private static int _generation = 0;
        private static volatile bool _running = false;
        private static volatile bool _bound = false;
        public static bool IsRunning { get { return _running && _bound; } }
        public static event Action OnServerStateChanged;

        public static void Start(int port)
        {
            int myGen;
            Thread oldThread;
            Thread t;
            lock (StateLock)
            {
                oldThread = StopLocked();
            }
            if (oldThread != null && oldThread != Thread.CurrentThread)
            {
                try { oldThread.Join(1500); } catch { }
            }
            lock (StateLock)
            {
                _running = true;
                _bound = false;
                myGen = Interlocked.Increment(ref _generation);
                try { ThreadPool.SetMinThreads(16, 16); } catch { }
                t = new Thread(delegate() { ListenLoop(port, myGen); });
                t.IsBackground = true;
                t.Name = "HttpServerAccept";
                _acceptThread = t;
            }
            t.Start();
            RaiseState();
        }

        public static void Stop()
        {
            Thread threadToJoin;
            lock (StateLock)
            {
                threadToJoin = StopLocked();
            }
            if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
            {
                try { threadToJoin.Join(1500); } catch { }
            }
            RaiseState();
        }

        private static Thread StopLocked()
        {
            _running = false;
            _bound = false;
            Interlocked.Increment(ref _generation);
            OutboxManager.WakeWaiters();
            TcpListener listenerToClose = _listener;
            _listener = null;
            Thread threadToJoin = _acceptThread;
            _acceptThread = null;
            try { if (listenerToClose != null) listenerToClose.Stop(); } catch { }
            return threadToJoin;
        }

        private static void RaiseState()
        {
            Action cb = OnServerStateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        private static void ListenLoop(int port, int myGen)
        {
            bool alertedPortBusy = false;
            int bindFailures = 0;
            while (_running && Thread.VolatileRead(ref _generation) == myGen)
            {
                TcpListener localListener = null;
                try
                {
                    localListener = new TcpListener(IPAddress.Any, port);
                    localListener.ExclusiveAddressUse = true;
                    localListener.Start();
                    // Prevent any child process (cmd/powershell/ssh/updater) from inheriting port 5050
                    try { NativeHandleUtils.DisableHandleInheritance(localListener.Server.Handle); } catch { }

                    lock (StateLock)
                    {
                        if (!_running || Thread.VolatileRead(ref _generation) != myGen)
                        {
                            try { localListener.Stop(); } catch { }
                            break;
                        }
                        _listener = localListener;
                    }

                    _bound = true;
                    bindFailures = 0;
                    if (alertedPortBusy)
                    {
                        alertedPortBusy = false;
                        ToastManager.DismissById("port_busy");
                    }
                    RaiseState();
                    AppLogger.Info("HTTP", string.Format("Server v{0} listening on port {1}", AppPaths.Version, port));
                    while (_running && Thread.VolatileRead(ref _generation) == myGen)
                    {
                        TcpClient client = localListener.AcceptTcpClient();
                        try { NativeHandleUtils.DisableHandleInheritance(client.Client.Handle); } catch { }
                        ThreadPool.QueueUserWorkItem(delegate { HandleConnection(client); });
                    }
                }
                catch (Exception ex)
                {
                    _bound = false;
                    if (!_running || Thread.VolatileRead(ref _generation) != myGen) break;
                    RaiseState();
                    bindFailures++;
                    // Silent grace window for 1-3 quick retries while previous instance/updater releases port 5050
                    if (bindFailures <= 4)
                    {
                        Thread.Sleep(750);
                        continue;
                    }
                    AppLogger.Info("HTTP", string.Format("Port {0} bind error: {1}", port, ex.Message));
                    if (!alertedPortBusy)
                    {
                        alertedPortBusy = true;
                        ToastManager.ShowOrUpdate(new ToastPayload
                        {
                            id = "port_busy",
                            kind = "error",
                            title = string.Format("Port {0} Already In Use", port),
                            subtitle = "Close older Python server.py / PCController instance.",
                            badge = "PORT BUSY",
                            duration_ms = 7000,
                            sound = "error"
                        });
                    }
                    Thread.Sleep(2000);
                }
                finally
                {
                    try { if (localListener != null) localListener.Stop(); } catch { }
                    lock (StateLock)
                    {
                        if (object.ReferenceEquals(_listener, localListener)) _listener = null;
                    }
                }
            }
        }

        private static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i <= len - 4; i++)
                if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10) return i;
            return -1;
        }

        private static void HandleConnection(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = 135000;
                    client.SendTimeout = 135000;
                    NetworkStream ns = client.GetStream();
                    string remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                    HandleClientStream(ns, remoteIp);
                }
                catch { }
            }
        }

        public static void HandleClientStream(Stream ns, string remoteIp)
        {
            try
            {
                    byte[] carry = new byte[0];

                    while (_running)
                    {
                        byte[] headerBuf = new byte[32768];
                        int totalRead = 0;
                        if (carry.Length > 0)
                        {
                            int copy = Math.Min(carry.Length, headerBuf.Length);
                            Buffer.BlockCopy(carry, 0, headerBuf, 0, copy);
                            totalRead = copy;
                            carry = new byte[0];
                        }

                        int headerEnd = totalRead > 0 ? FindHeaderEnd(headerBuf, totalRead) : -1;
                        while (headerEnd < 0 && totalRead < headerBuf.Length)
                        {
                            int n = ns.Read(headerBuf, totalRead, headerBuf.Length - totalRead);
                            if (n <= 0) break;
                            totalRead += n;
                            headerEnd = FindHeaderEnd(headerBuf, totalRead);
                        }
                        if (headerEnd < 0) break;

                        string headText = Encoding.UTF8.GetString(headerBuf, 0, headerEnd);
                        string[] lines = headText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                        if (lines.Length == 0) break;
                        string[] reqParts = lines[0].Split(' ');
                        string method = reqParts.Length > 0 ? reqParts[0].ToUpper() : "GET";
                        string rawUrl = reqParts.Length > 1 ? reqParts[1] : "/";

                        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int colon = lines[i].IndexOf(':');
                            if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                        }

                        if (headers.ContainsKey("Expect") && headers["Expect"].ToLower().Contains("100-continue"))
                        {
                            byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                            ns.Write(cont, 0, cont.Length);
                            ns.Flush();
                        }

                        long contentLen = 0;
                        if (headers.ContainsKey("Content-Length")) long.TryParse(headers["Content-Length"], out contentLen);

                        int bodyStart = headerEnd + 4;
                        int alreadyBytes = Math.Max(0, totalRead - bodyStart);

                        string pathOnly = rawUrl;
                        string queryStr = "";
                        int qIdx = rawUrl.IndexOf('?');
                        if (qIdx >= 0) { pathOnly = rawUrl.Substring(0, qIdx); queryStr = rawUrl.Substring(qIdx + 1); }

                        bool closeConn = headers.ContainsKey("Connection") && headers["Connection"].Equals("close", StringComparison.OrdinalIgnoreCase);

                        if (method == "GET" && pathOnly == "/api/screen/stream")
                        {
                            if (!CheckAuth(headers, queryStr)) { SendUnauthorized(ns); break; }
                            ServeScreenStream(ns, ParseQuery(queryStr));
                            break;
                        }
                        if (method == "POST" && (pathOnly == "/upload" || pathOnly == "/api/upload"))
                        {
                            if (!CheckAuth(headers, queryStr)) { SendUnauthorized(ns); break; }
                            HandleStreamingUpload(ns, headers, headerBuf, bodyStart, alreadyBytes, contentLen, remoteIp);
                            break;
                        }
                        if (method == "POST" && pathOnly == "/api/vault/upload")
                        {
                            if (!CheckAuth(headers, queryStr)) { SendUnauthorized(ns); break; }
                            HandleVaultStreamingUpload(ns, headers, headerBuf, bodyStart, alreadyBytes, contentLen, remoteIp);
                            break;
                        }
                        if (method == "POST" && pathOnly == "/api/vault/local/upload")
                        {
                            if (!CheckLocalGalleryAuth(headers, queryStr, remoteIp)) { SendUnauthorized(ns); break; }
                            HandleVaultLocalStreamingUpload(ns, headers, headerBuf, bodyStart, alreadyBytes, contentLen, remoteIp);
                            break;
                        }

                        if (contentLen > 16 * 1024 * 1024)
                        {
                            SendJson(ns, 413, MakeStatus("error", "Payload too large for JSON endpoint"), new JavaScriptSerializer());
                            break;
                        }
                        byte[] bodyBytes = new byte[contentLen];
                        int copied = Math.Min(alreadyBytes, bodyBytes.Length);
                        if (copied > 0) Buffer.BlockCopy(headerBuf, bodyStart, bodyBytes, 0, copied);
                        if (alreadyBytes > bodyBytes.Length)
                        {
                            carry = new byte[alreadyBytes - bodyBytes.Length];
                            Buffer.BlockCopy(headerBuf, bodyStart + bodyBytes.Length, carry, 0, carry.Length);
                        }
                        int offset = copied;
                        while (offset < bodyBytes.Length)
                        {
                            int n = ns.Read(bodyBytes, offset, bodyBytes.Length - offset);
                            if (n <= 0) break;
                            offset += n;
                        }
                        string bodyText = Encoding.UTF8.GetString(bodyBytes, 0, offset);

                        if (method == "OPTIONS")
                        {
                            SendResponseBytes(ns, 204, "text/plain", new byte[0], null);
                        }
                        else
                        {
                            ProcessStandardRequest(ns, method, pathOnly, queryStr, headers, bodyText, remoteIp);
                        }

                        if (closeConn) break;
                    }
            }
            catch { }
        }

        private static Dictionary<string, string> ParseQuery(string qs)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(qs)) return d;
            string[] parts = qs.Split('&');
            for (int i = 0; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq > 0) d[Uri.UnescapeDataString(parts[i].Substring(0, eq))] = Uri.UnescapeDataString(parts[i].Substring(eq + 1).Replace("+", " "));
            }
            return d;
        }

        private static bool CheckAuth(Dictionary<string, string> headers, string queryStr)
        {
            string tok = "";
            if (headers.ContainsKey("X-Auth-Token")) tok = headers["X-Auth-Token"].Trim();
            return AuthManager.IsTokenAuthorized(tok);
        }

        private static bool CheckLocalGalleryAuth(Dictionary<string, string> headers, string queryStr, string remoteIp)
        {
            bool isLoopback = remoteIp == "127.0.0.1" || remoteIp == "::1" || remoteIp == "::ffff:127.0.0.1";
            if (!isLoopback) return false;
            string expected = Program.Settings != null ? Program.Settings.GetOrCreateVaultLocalKey() : "";
            if (string.IsNullOrEmpty(expected)) return false;
            string provided = "";
            if (headers.ContainsKey("X-Vault-Local-Key")) provided = headers["X-Vault-Local-Key"].Trim();
            if (string.IsNullOrEmpty(provided))
            {
                Dictionary<string, string> q = ParseQuery(queryStr);
                if (q.ContainsKey("local_key")) provided = q["local_key"].Trim();
            }
            return string.Equals(provided, expected, StringComparison.Ordinal);
        }

        private static void ProcessStandardRequest(Stream ns, string method, string path, string queryStr,
            Dictionary<string, string> headers, string bodyText, string remoteIp)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 32 * 1024 * 1024;
            Dictionary<string, string> q = ParseQuery(queryStr);

            if (path == "/ping" && method == "GET")
            {
                Dictionary<string, object> r = new Dictionary<string, object>();
                r["status"] = "success"; r["message"] = "pong"; r["version"] = AppPaths.Version; r["hostname"] = Environment.MachineName;
                r["bluetooth_listening"] = BluetoothServerEngine.IsListening;
                r["bluetooth_uuid"] = BluetoothServerEngine.ServiceUuidString;
                r["bluetooth_channel"] = BluetoothServerEngine.AssignedChannel;
                r["transport"] = (!string.IsNullOrEmpty(remoteIp) && remoteIp.StartsWith("bt://")) ? "bluetooth" : "wifi";
                SendJson(ns, 200, r, ser);
                return;
            }
            if (path == "/api/auth/pair_status" && method == "GET")
            {
                string devId = q.ContainsKey("device_id") ? q["device_id"].Trim() : "";
                string pairNonce = q.ContainsKey("nonce") ? q["nonce"].Trim() : "";
                SendJson(ns, 200, AuthManager.GetPairStatus(devId, pairNonce), ser);
                return;
            }
            if (path == "/api/auth/pair_request" && method == "POST")
            {
                Dictionary<string, object> p = SafeJson(ser, bodyText);
                string devId = GetStr(p, "device_id", "");
                string devName = GetStr(p, "device_name", "Mobile Device");
                string providedTok = headers.ContainsKey("X-Auth-Token") ? headers["X-Auth-Token"].Trim() : "";
                Dictionary<string, object> existing = AuthManager.GetById(devId);
                if (existing != null && existing.ContainsKey("auth_token") && !string.IsNullOrEmpty(providedTok) &&
                    AuthManager.IsTokenAuthorized(providedTok))
                {
                    Dictionary<string, object> ok = new Dictionary<string, object>();
                    ok["status"] = "approved";
                    ok["auth_token"] = existing["auth_token"];
                    SendJson(ns, 200, ok, ser);
                }
                else
                {
                    string pairNonce;
                    bool started = AuthManager.RequestPairing(devId, devName, remoteIp, out pairNonce);
                    Dictionary<string, object> pend = new Dictionary<string, object>();
                    pend["status"] = started ? "pending" : "busy";
                    pend["message"] = started ? "Pairing prompt displayed on PC" : "Pairing prompt already active on PC";
                    if (started) pend["pair_nonce"] = pairNonce;
                    SendJson(ns, started ? 200 : 429, pend, ser);
                }
                return;
            }
            if (path == "/api/auth/unpair" && method == "POST")
            {
                if (!CheckAuth(headers, queryStr)) { SendUnauthorized(ns); return; }
                Dictionary<string, object> p = SafeJson(ser, bodyText);
                string devId = GetStr(p, "device_id", "");
                string tok = headers.ContainsKey("X-Auth-Token") ? headers["X-Auth-Token"].Trim() : "";
                AuthManager.RevokeDevice(devId, tok);
                Dictionary<string, object> r = new Dictionary<string, object>();
                r["status"] = "success";
                SendJson(ns, 200, r, ser);
                return;
            }

            // Local loopback Gallery.html 2-way sync endpoints (requires 127.0.0.1 + X-Vault-Local-Key)
            if (path.StartsWith("/api/vault/local/"))
            {
                if (!CheckLocalGalleryAuth(headers, queryStr, remoteIp)) { SendUnauthorized(ns); return; }
                if (method == "GET" && path == "/api/vault/local/status")
                {
                    VaultStats st = PhotoVaultEngine.GetStats();
                    Dictionary<string, object> r = st.ToApiDict();
                    r["status"] = "success";
                    r["online"] = true;
                    r["pending_ops"] = PhotoVaultEngine.GetPendingOpsCount();
                    r["trash_count"] = PhotoVaultEngine.GetTrashCount();
                    r["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                    SendJson(ns, 200, r, ser);
                }
                else if (method == "GET" && path == "/api/vault/local/catalog")
                {
                    SendJson(ns, 200, PhotoVaultEngine.BuildCatalogPayloadDict(PhotoVaultEngine.GetEffectiveVaultPath()), ser);
                }
                else if (method == "POST" && path == "/api/vault/local/delete")
                {
                    Dictionary<string, object> p = SafeJson(ser, bodyText);
                    bool permanent = p.ContainsKey("permanent") && Convert.ToBoolean(p["permanent"]);
                    List<string> ids = new List<string>();
                    if (p.ContainsKey("ids") && p["ids"] is System.Collections.ArrayList)
                    {
                        System.Collections.ArrayList al = (System.Collections.ArrayList)p["ids"];
                        for (int i = 0; i < al.Count; i++) if (al[i] != null) ids.Add(al[i].ToString());
                    }
                    else if (p.ContainsKey("sha256") && p["sha256"] != null)
                    {
                        ids.Add(p["sha256"].ToString());
                    }

                    List<string> deleted = new List<string>();
                    List<string> failed = new List<string>();
                    for (int i = 0; i < ids.Count; i++)
                    {
                        string err;
                        VaultMediaEntry rem;
                        if (PhotoVaultEngine.DeleteBySha256(ids[i], permanent, out err, out rem) && rem != null)
                            deleted.Add(rem.sha256);
                        else
                            failed.Add(ids[i]);
                    }
                    Dictionary<string, object> r = MakeStatus("success", string.Format("Deleted {0} item(s)", deleted.Count));
                    r["deleted"] = deleted;
                    r["failed"] = failed;
                    r["pending_ops"] = PhotoVaultEngine.GetPendingOpsCount();
                    r["trash_count"] = PhotoVaultEngine.GetTrashCount();
                    SendJson(ns, 200, r, ser);
                }
                else if (method == "POST" && path == "/api/vault/local/trash/empty")
                {
                    int removed = PhotoVaultEngine.EmptyTrash();
                    PhotoVaultEngine.FlushCatalogNow();
                    Dictionary<string, object> r = MakeStatus("success", "Trash emptied");
                    r["removed"] = removed;
                    r["trash_count"] = PhotoVaultEngine.GetTrashCount();
                    SendJson(ns, 200, r, ser);
                }
                else SendJson(ns, 404, MakeStatus("error", "Not found"), ser);
                return;
            }

            if (!CheckAuth(headers, queryStr)) { SendUnauthorized(ns); return; }

            if (method == "GET")
            {
                if (path == "/" || path == "/status") SendJson(ns, 200, CommandDispatcher.Execute("status"), ser);
                else if (path == "/api/system/stats") SendJson(ns, 200, TelemetryEngine.GetStats(), ser);
                else if (path == "/api/vault/status")
                {
                    Dictionary<string, object> vr = PhotoVaultEngine.GetStats().ToApiDict();
                    vr["status"] = "success";
                    vr["pending_ops"] = PhotoVaultEngine.GetPendingOpsCount();
                    SendJson(ns, 200, vr, ser);
                }
                else if (path == "/api/vault/ops")
                {
                    List<Dictionary<string, object>> ops = PhotoVaultEngine.GetPendingOpsDicts();
                    Dictionary<string, object> r = MakeStatus("success", "OK");
                    r["pending_count"] = ops.Count;
                    r["ops"] = ops;
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/vault/file")
                {
                    string sha = q.ContainsKey("sha256") ? q["sha256"].Trim() : "";
                    VaultMediaEntry entry = PhotoVaultEngine.GetEntryBySha256(sha);
                    string full = entry != null ? PhotoVaultEngine.ResolveEntryFullPath(entry) : null;
                    if (full == null || !File.Exists(full))
                    {
                        SendJson(ns, 404, MakeStatus("error", "Vault file not found"), ser);
                        return;
                    }
                    FileInfo fi = new FileInfo(full);
                    string ext = fi.Extension.ToLowerInvariant();
                    string mime = "application/octet-stream";
                    if (ext == ".jpg" || ext == ".jpeg") mime = "image/jpeg";
                    else if (ext == ".png") mime = "image/png";
                    else if (ext == ".webp") mime = "image/webp";
                    else if (ext == ".gif") mime = "image/gif";
                    else if (ext == ".mp4" || ext == ".m4v") mime = "video/mp4";
                    else if (ext == ".mov") mime = "video/quicktime";
                    else if (ext == ".mkv") mime = "video/x-matroska";
                    else if (ext == ".webm") mime = "video/webm";

                    StringBuilder hdr = new StringBuilder();
                    hdr.Append("HTTP/1.1 200 OK\r\n");
                    hdr.Append("Access-Control-Allow-Origin: *\r\n");
                    hdr.Append("Cache-Control: no-cache\r\n");
                    hdr.AppendFormat("Content-Type: {0}\r\nContent-Length: {1}\r\n\r\n", mime, fi.Length);
                    byte[] hb = Encoding.ASCII.GetBytes(hdr.ToString());
                    ns.Write(hb, 0, hb.Length);
                    using (FileStream fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 262144))
                    {
                        byte[] buf = new byte[262144];
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            ns.Write(buf, 0, n);
                        }
                    }
                    ns.Flush();
                }
                else if (path == "/api/browse" || path == "/browse") SendJson(ns, 200, FileBrowserEngine.Browse(q.ContainsKey("path") ? q["path"] : ""), ser);
                else if (path == "/api/files/folder_info" || path == "/api/folder_info") SendJson(ns, 200, FileBrowserEngine.CheckFolderSizeSafe(q.ContainsKey("path") ? q["path"] : ""), ser);
                else if (path == "/api/files/manifest") SendJson(ns, 200, FileBrowserEngine.BuildManifest(q.ContainsKey("path") ? q["path"] : ""), ser);
                else if (path == "/api/outbox")
                {
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    r["status"] = "success";
                    r["items"] = OutboxManager.GetPendingList();
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/outbox/wait")
                {
                    long ver = 0; long opsVer = -1; int wait = 20;
                    if (q.ContainsKey("version")) long.TryParse(q["version"], out ver);
                    if (q.ContainsKey("vault_ops_ver")) long.TryParse(q["vault_ops_ver"], out opsVer);
                    if (q.ContainsKey("wait")) int.TryParse(q["wait"], out wait);
                    SendJson(ns, 200, OutboxManager.WaitAndGetPending(ver, opsVer, wait), ser);
                }
                else if (path == "/api/transfers")
                {
                    string id = q.ContainsKey("id") ? q["id"] : "";
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(id))
                    {
                        TransferJob j = TransferRegistry.GetById(id);
                        r["status"] = j != null ? "success" : "not_found";
                        if (j != null) r["job"] = j.ToDict();
                    }
                    else
                    {
                        List<Dictionary<string, object>> arr = new List<Dictionary<string, object>>();
                        List<TransferJob> list = TransferRegistry.GetRecentCopy();
                        for (int i = 0; i < list.Count && i < 20; i++) arr.Add(list[i].ToDict());
                        r["status"] = "success"; r["jobs"] = arr;
                    }
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/screen/frame")
                {
                    string sc = q.ContainsKey("screen") ? q["screen"] : "all";
                    int qual = 70; if (q.ContainsKey("q")) int.TryParse(q["q"], out qual);
                    int maxW = 0; if (q.ContainsKey("max_w")) int.TryParse(q["max_w"], out maxW);
                    ServeScreenFrame(ns, sc, qual, maxW);
                }
                else if (path.StartsWith("/screenshot/"))
                {
                    string fn = Path.GetFileName(path.Replace("/screenshot/", ""));
                    string fp = Path.Combine(AppPaths.ScreenshotsDir, fn);
                    if (File.Exists(fp)) SendResponseBytes(ns, 200, "image/jpeg", File.ReadAllBytes(fp), null);
                    else SendJson(ns, 404, MakeStatus("error", "Screenshot not found"), ser);
                }
                else if (path == "/api/download" || path == "/download")
                {
                    ServeFileDownload(ns, headers, q);
                }
                else if (path == "/api/clipboard" || path == "/clipboard")
                {
                    int ver = 0, wait = 0;
                    if (q.ContainsKey("version")) int.TryParse(q["version"], out ver);
                    if (q.ContainsKey("wait")) int.TryParse(q["wait"], out wait);
                    SendJson(ns, 200, ClipboardManagerService.WaitAndGetState(ver, wait), ser);
                }
                else if (path == "/api/clipboard/history" || path == "/clipboard/history")
                {
                    List<Dictionary<string, object>> hist = ClipboardManagerService.GetHistoryCopy();
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    r["status"] = "success"; r["count"] = hist.Count;
                    r["current"] = ClipboardManagerService.GetCurrentTextDirect();
                    r["has_image"] = ClipboardManagerService.HasImage();
                    r["history"] = hist;
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/clipboard/image")
                {
                    byte[] png = ClipboardManagerService.GetImagePng();
                    if (png != null) SendResponseBytes(ns, 200, "image/png", png, null);
                    else SendJson(ns, 404, MakeStatus("empty", "No image in clipboard"), ser);
                }
                else if (path == "/api/dnd")
                {
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    bool on = Program.Settings != null && Program.Settings.silent_mode;
                    r["status"] = "success";
                    r["enabled"] = on;
                    r["dnd"] = on;
                    r["silent_mode"] = on;
                    r["allow_errors"] = Program.Settings != null && Program.Settings.dnd_allow_errors;
                    r["suppressed_count"] = ToastManager.SuppressedCount;
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/bt_speaker")
                {
                    SendJson(ns, 200, BluetoothSpeakerEngine.GetStatusDict(), ser);
                }
                else if (path == "/api/unlock/status")
                {
                    SendJson(ns, 200, UnlockPipeServer.GetStatusDict(), ser);
                }
                else if (path == "/api/tiktok/status")
                {
                    SendJson(ns, 200, TikTokEngine.GetStatus(), ser);
                }
                else if (path == "/api/tiktok/collections")
                {
                    SendJson(ns, 200, TikTokEngine.GetCollectionsStatus(), ser);
                }
                else if (path == "/api/volume" || path == "/volume")
                {
                    int vol; bool mut; AudioEngine.GetState(out vol, out mut);
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    r["status"] = "success"; r["type"] = "volume"; r["volume"] = vol; r["muted"] = mut;
                    SendJson(ns, 200, r, ser);
                }
                else SendJson(ns, 404, MakeStatus("error", "Not found"), ser);
            }
            else if (method == "POST")
            {
                Dictionary<string, object> p = SafeJson(ser, bodyText);
                if (path == "/command" || path == "/api/command" || path == "/")
                {
                    string cmd = GetStr(p, "command", GetStr(p, "action", GetStr(p, "msg", GetStr(p, "text", bodyText))));
                    bool confirmed = p.ContainsKey("confirmed") && GetBool(p, "confirmed", false);
                    AppLogger.Info("CMD", cmd + (confirmed ? " [confirmed]" : "") + " (from " + remoteIp + ")");
                    SendJson(ns, 200, CommandDispatcher.Execute(cmd, confirmed), ser);
                }
                else if (path == "/api/clipboard" || path == "/clipboard")
                {
                    string txt = p.ContainsKey("text") ? GetStr(p, "text", "") : (p.ContainsKey("clip") ? GetStr(p, "clip", "") : bodyText);
                    bool ok = ClipboardManagerService.SetWindowsClipboard(txt);
                    if (ok)
                    {
                        string prev = txt.Length > 48 ? txt.Substring(0, 48).Replace("\n", " ") : txt.Replace("\n", " ");
                        ToastManager.ShowOrUpdate(new ToastPayload
                        {
                            id = "clip_sync", kind = "clipboard", title = "Clipboard Synced from Phone",
                            subtitle = prev, badge = "Ctrl+V", duration_ms = 2600, sound = "clip"
                        });
                    }
                    SendJson(ns, ok ? 200 : 500, MakeStatus(ok ? "success" : "error", ok ? "📋 Copied to PC clipboard!" : "❌ Failed"), ser);
                }
                else if (path == "/api/clipboard/pin")
                {
                    bool pinned = ClipboardManagerService.TogglePin(GetStr(p, "id", ""), GetStr(p, "text", ""));
                    Dictionary<string, object> r = MakeStatus("success", "OK"); r["pinned"] = pinned;
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/clipboard/delete")
                {
                    ClipboardManagerService.DeleteItem(GetStr(p, "id", ""), GetStr(p, "text", ""));
                    SendJson(ns, 200, MakeStatus("success", "Deleted"), ser);
                }
                else if (path == "/api/clipboard/clear" || path == "/clipboard/clear")
                {
                    bool all = q.ContainsKey("all") && q["all"] == "1";
                    ClipboardManagerService.ClearHistory(all);
                    SendJson(ns, 200, MakeStatus("success", "Cleared"), ser);
                }
                else if (path == "/api/volume" || path == "/volume")
                {
                    if (p.ContainsKey("mute") && Convert.ToBoolean(p["mute"])) { int v; bool m; AudioEngine.ToggleMute(out v, out m); }
                    else if (p.ContainsKey("delta")) { int c; bool m; AudioEngine.GetState(out c, out m); AudioEngine.SetVolume(c + Convert.ToInt32(p["delta"])); }
                    else if (p.ContainsKey("volume") || p.ContainsKey("val")) { int target = Convert.ToInt32(p.ContainsKey("volume") ? p["volume"] : p["val"]); AudioEngine.SetVolume(target); }
                    int vol; bool mut; AudioEngine.GetState(out vol, out mut);
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    r["status"] = "success"; r["type"] = "volume"; r["volume"] = vol; r["muted"] = mut;
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/media")
                {
                    string act = GetStr(p, "action", "").ToLower();
                    if (act == "mute") { int v; bool m; AudioEngine.ToggleMute(out v, out m); }
                    else if (act == "play_pause" || act == "play" || act == "pause") InputEngine.SendCombo(0xB3);
                    else if (act == "next") InputEngine.SendCombo(0xB0);
                    else if (act == "prev" || act == "previous") InputEngine.SendCombo(0xB1);
                    else if (act == "stop") InputEngine.SendCombo(0xB2);
                    else if (act == "vol_up") InputEngine.SendCombo(0xAF);
                    else if (act == "vol_down") InputEngine.SendCombo(0xAE);
                    int vol; bool mut; AudioEngine.GetState(out vol, out mut);
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    r["status"] = "success"; r["volume"] = vol; r["muted"] = mut;
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/tiktok/action")
                {
                    string act = GetStr(p, "action", "launch").ToLower();
                    bool reopenLiked = p.ContainsKey("reopen_liked") && GetBool(p, "reopen_liked", false);
                    string colName = GetStr(p, "collection_name", "");
                    string colHref = GetStr(p, "collection_href", "");
                    Dictionary<string, object> r = TikTokEngine.ExecuteAction(act, reopenLiked, colName, colHref);
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/input/mouse")
                {
                    bool ok = InputEngine.HandleMouse(GetStr(p, "action", "move").ToLower(),
                        p.ContainsKey("dx") ? Convert.ToInt32(p["dx"]) : 0,
                        p.ContainsKey("dy") ? Convert.ToInt32(p["dy"]) : 0,
                        p.ContainsKey("delta") ? Convert.ToInt32(p["delta"]) : 0);
                    SendJson(ns, ok ? 200 : 400, MakeStatus(ok ? "success" : "error", ""), ser);
                }
                else if (path == "/api/input/click_at")
                {
                    double nx = p.ContainsKey("norm_x") ? Convert.ToDouble(p["norm_x"]) : 0.5;
                    double ny = p.ContainsKey("norm_y") ? Convert.ToDouble(p["norm_y"]) : 0.5;
                    string act = GetStr(p, "action", "left_click").ToLower();
                    string sc = GetStr(p, "screen", "all").ToLower();
                    int delta = p.ContainsKey("delta") ? Convert.ToInt32(p["delta"]) : 240;
                    bool refresh = !p.ContainsKey("refresh") || Convert.ToBoolean(p["refresh"]);
                    int delayMs = p.ContainsKey("delay_ms") ? Math.Max(50, Math.Min(1500, Convert.ToInt32(p["delay_ms"]))) : 350;
                    int qual = p.ContainsKey("q") ? Math.Max(25, Math.Min(95, Convert.ToInt32(p["q"]))) : 70;
                    int[] bArr = null;
                    if (p.ContainsKey("bounds") && p["bounds"] is System.Collections.ArrayList)
                    {
                        System.Collections.ArrayList al = (System.Collections.ArrayList)p["bounds"];
                        if (al.Count == 4) bArr = new int[] { Convert.ToInt32(al[0]), Convert.ToInt32(al[1]), Convert.ToInt32(al[2]), Convert.ToInt32(al[3]) };
                    }
                    int ax, ay;
                    bool ok = InputEngine.ClickAtNormalized(nx, ny, act, sc, bArr, delta, out ax, out ay);
                    if (!ok) { SendJson(ns, 400, MakeStatus("error", "Invalid click"), ser); return; }
                    if (refresh)
                    {
                        Thread.Sleep(delayMs);
                        ServeScreenFrame(ns, sc, qual);
                    }
                    else
                    {
                        Dictionary<string, object> r = MakeStatus("success", "Clicked");
                        r["x"] = ax; r["y"] = ay;
                        SendJson(ns, 200, r, ser);
                    }
                }
                else if (path == "/api/input/key")
                {
                    string txt = GetStr(p, "text", "");
                    string sc = GetStr(p, "shortcut", "");
                    if (!string.IsNullOrEmpty(txt)) { InputEngine.SendUnicodeText(txt); SendJson(ns, 200, MakeStatus("success", "Typed"), ser); }
                    else if (InputEngine.SendShortcut(sc)) SendJson(ns, 200, MakeStatus("success", "Sent"), ser);
                    else SendJson(ns, 400, MakeStatus("error", "Missing text or shortcut"), ser);
                }
                else if (path == "/api/screen/off")
                {
                    ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(200); PowerManager.TurnMonitorsOff(); });
                    SendJson(ns, 200, MakeStatus("success", "🖥️ Monitors powered off."), ser);
                }
                else if (path == "/api/screen/on")
                {
                    PowerManager.TurnMonitorsOn();
                    SendJson(ns, 200, MakeStatus("success", "☀️ Monitors woken up!"), ser);
                }
                else if (path == "/api/dnd")
                {
                    bool next;
                    if (p.ContainsKey("enabled")) next = Convert.ToBoolean(p["enabled"]);
                    else if (p.ContainsKey("dnd")) next = Convert.ToBoolean(p["dnd"]);
                    else if (p.ContainsKey("silent_mode")) next = Convert.ToBoolean(p["silent_mode"]);
                    else next = !(Program.Settings != null && Program.Settings.silent_mode);
                    if (p.ContainsKey("allow_errors") && Program.Settings != null)
                    {
                        Program.Settings.dnd_allow_errors = Convert.ToBoolean(p["allow_errors"]);
                        Program.Settings.Save();
                    }
                    Program.SetDndMode(next, "Android app");
                    Dictionary<string, object> r = new Dictionary<string, object>();
                    r["status"] = "success";
                    r["enabled"] = next;
                    r["dnd"] = next;
                    r["silent_mode"] = next;
                    r["message"] = next ? "PC Focus Mode (DND) ON" : "PC Focus Mode (DND) OFF";
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/unlock/request")
                {
                    string tok = "";
                    if (headers.ContainsKey("X-Auth-Token")) tok = headers["X-Auth-Token"].Trim();

                    string nonce = GetStr(p, "nonce", "");
                    long ts = 0;
                    if (p.ContainsKey("timestamp")) long.TryParse(p["timestamp"].ToString(), out ts);
                    string sig = GetStr(p, "signature", "");
                    string sigErr;
                    if (!UnlockPipeServer.VerifySignedChallenge(tok, nonce, ts, sig, out sigErr))
                    {
                        Dictionary<string, object> errR = MakeStatus("error", sigErr);
                        errR["unlocked"] = false;
                        SendJson(ns, 403, errR, ser);
                        return;
                    }
                    string oneTimePass = GetStr(p, "password", "");
                    string optUser = GetStr(p, "username", "");
                    string optDom = GetStr(p, "domain", "");
                    Dictionary<string, object> ur = UnlockPipeServer.ExecuteUnlock(
                        string.IsNullOrEmpty(oneTimePass) ? null : oneTimePass,
                        string.IsNullOrEmpty(optUser) ? null : optUser,
                        string.IsNullOrEmpty(optDom) ? null : optDom);
                    int code = (ur.ContainsKey("unlocked") && Convert.ToBoolean(ur["unlocked"])) ? 200 : 400;
                    SendJson(ns, code, ur, ser);
                }
                else if (path == "/api/bt_speaker")
                {
                    string btMac = GetStr(p, "bt_mac", "");
                    if (string.IsNullOrEmpty(btMac) && !string.IsNullOrEmpty(remoteIp) && remoteIp.StartsWith("bt://"))
                    {
                        btMac = remoteIp.Substring(5);
                    }
                    string devName = GetStr(p, "device_name", "");
                    Dictionary<string, object> r;
                    if (p.ContainsKey("enabled"))
                    {
                        bool want = Convert.ToBoolean(p["enabled"]);
                        r = want ? BluetoothSpeakerEngine.Enable(btMac, devName) : BluetoothSpeakerEngine.Disable("Android app");
                    }
                    else
                    {
                        r = BluetoothSpeakerEngine.Toggle(btMac, devName);
                    }
                    int code = r.ContainsKey("status") && r["status"] != null && r["status"].ToString() == "error" ? 500 : 200;
                    SendJson(ns, code, r, ser);
                }
                else if (path == "/api/notify/test")
                {
                    bool inDnd = Program.Settings != null && Program.Settings.silent_mode;
                    if (inDnd)
                    {
                        Dictionary<string, object> r = MakeStatus("success", "🌙 PC is in Focus Mode (DND) — popup silenced.");
                        r["suppressed"] = true;
                        SendJson(ns, 200, r, ser);
                    }
                    else
                    {
                        ToastManager.ShowOrUpdate(new ToastPayload
                        {
                            id = "test_" + Environment.TickCount, kind = "success",
                            title = "PC Controller v" + AppPaths.Version + " Connected",
                            subtitle = "Smooth Windows glass notifications & studio chimes active!",
                            badge = "100%", progress = 100, duration_ms = 4000, sound = "done"
                        });
                        Dictionary<string, object> r = MakeStatus("success", "✨ Notification displayed on PC!");
                        r["suppressed"] = false;
                        SendJson(ns, 200, r, ser);
                    }
                }
                else if (path == "/api/transfers/cancel")
                {
                    string jid = GetStr(p, "job_id", "");
                    TransferRegistry.Cancel(jid);
                    SendJson(ns, 200, MakeStatus("success", "Cancelled"), ser);
                }
                else if (path == "/api/transfers/http_notify")
                {
                    string tid = GetStr(p, "id", "http_folder");
                    string st = GetStr(p, "state", "progress");
                    string title = GetStr(p, "title", "Transferring to Phone");
                    string sub = GetStr(p, "subtitle", "");
                    int pct = p.ContainsKey("progress") ? Convert.ToInt32(p["progress"]) : 0;
                    if (st == "done")
                    {
                        AppLogger.Info("TRANSFER", "Folder sent: " + sub);
                        ToastManager.ShowOrUpdate(new ToastPayload { id = tid, kind = "success", title = title, subtitle = sub, progress = 100, badge = "100%", duration_ms = 4200, sound = "done" });
                    }
                    else if (st == "error")
                    {
                        AppLogger.Info("TRANSFER", "Folder transfer error: " + sub);
                        ToastManager.ShowOrUpdate(new ToastPayload { id = tid, kind = "error", title = title, subtitle = sub, progress = -1, badge = "Failed", duration_ms = 4500, sound = "error" });
                    }
                    else
                    {
                        if (st == "start") AppLogger.Info("TRANSFER", title + " (" + sub + ")");
                        ToastManager.ShowOrUpdate(new ToastPayload { id = tid, kind = "transfer_out", title = title, subtitle = sub, progress = pct, badge = pct + "%", duration_ms = 0, sound = st == "start" ? "start" : "" });
                    }
                    SendJson(ns, 200, MakeStatus("ok", ""), ser);
                }
                else if (path == "/api/outbox/ack")
                {
                    string oid = GetStr(p, "id", "");
                    string st = GetStr(p, "status", "delivered");
                    OutboxManager.Ack(oid, st);
                    SendJson(ns, 200, MakeStatus("success", "Acknowledged"), ser);
                }
                else if (path == "/api/vault/ops/ack")
                {
                    string opId = GetStr(p, "op_id", "");
                    string st = GetStr(p, "status", "done");
                    bool ok = PhotoVaultEngine.AckSyncOp(opId, st);
                    Dictionary<string, object> r = MakeStatus(ok ? "success" : "not_found", ok ? "Acknowledged" : "Op not found");
                    r["pending_ops"] = PhotoVaultEngine.GetPendingOpsCount();
                    SendJson(ns, ok ? 200 : 404, r, ser);
                }
                else if (path == "/api/vault/check_hashes")
                {
                    List<string> candidates = new List<string>();
                    if (p.ContainsKey("hashes") && p["hashes"] is System.Collections.ArrayList)
                    {
                        System.Collections.ArrayList al = (System.Collections.ArrayList)p["hashes"];
                        for (int i = 0; i < al.Count; i++)
                        {
                            if (al[i] != null) candidates.Add(al[i].ToString());
                        }
                    }
                    List<string> existing = PhotoVaultEngine.FilterExistingHashes(candidates);
                    Dictionary<string, object> r = MakeStatus("success", "OK");
                    r["enabled"] = Program.Settings != null && Program.Settings.vault_enabled;
                    r["sync_videos"] = Program.Settings != null && Program.Settings.vault_sync_videos;
                    r["drive_letter"] = PhotoVaultEngine.GetEffectiveDriveLetter();
                    r["existing"] = existing;
                    SendJson(ns, 200, r, ser);
                }
                else if (path == "/api/files/send_ssh" || path == "/api/send_ssh" || path == "/send_ssh")
                {
                    string src = GetStr(p, "path", "");
                    string rawDest = GetStr(p, "dest", "");
                    string phoneIp = GetStr(p, "phone_ip", "");
                    if (string.IsNullOrEmpty(phoneIp)) phoneIp = remoteIp;
                    bool isFolder = (p.ContainsKey("is_folder") && Convert.ToBoolean(p["is_folder"])) || (!string.IsNullOrEmpty(src) && Directory.Exists(src));

                    if (string.IsNullOrEmpty(src) || (!File.Exists(src) && !Directory.Exists(src)))
                    {
                        SendJson(ns, 400, MakeStatus("error", "❌ Path not found on PC"), ser); return;
                    }
                    if (FileBrowserEngine.IsDriveRoot(src))
                    {
                        SendJson(ns, 400, MakeStatus("error", "❌ Drive root blocked"), ser); return;
                    }

                    string itemName = Path.GetFileName(src.TrimEnd('\\', '/')) ?? (isFolder ? "Folder" : "File");
                    long totalBytes = 0; int fileCount = 1; string sizeStr = "File";
                    if (isFolder)
                    {
                        Dictionary<string, object> sz = FileBrowserEngine.CheckFolderSizeSafe(src);
                        sizeStr = GetStr(sz, "size_str", "Folder");
                        totalBytes = sz.ContainsKey("size_bytes") ? Convert.ToInt64(sz["size_bytes"]) : 0;
                        fileCount = sz.ContainsKey("file_count") ? Convert.ToInt32(sz["file_count"]) : 0;
                    }
                    else
                    {
                        try { totalBytes = new FileInfo(src).Length; sizeStr = FileBrowserEngine.FormatSize(totalBytes); } catch { }
                    }

                    string destDir = !string.IsNullOrEmpty(rawDest) ? rawDest : "/sdcard/Download/";
                    if (!destDir.EndsWith("/")) destDir += "/";

                    string jid = TransferRegistry.Create("ssh_out", itemName, sizeStr, destDir, totalBytes, isFolder, src);
                    string keyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".ssh\id_ed25519");
                    ConPtyTransferEngine.StartTransfer(jid, Path.GetFullPath(src), destDir, phoneIp, itemName, sizeStr, keyPath, isFolder, totalBytes, fileCount);

                    Dictionary<string, object> r = MakeStatus("success", string.Format("🚀 Silent transfer started: {0} ({1})", itemName, sizeStr));
                    r["job_id"] = jid; r["filename"] = itemName; r["size"] = sizeStr; r["dest"] = destDir;
                    SendJson(ns, 200, r, ser);
                }
                else SendJson(ns, 404, MakeStatus("error", "Endpoint not found"), ser);
            }
        }

        private static int _activeStreamGen = 0;

        private static void ServeScreenFrame(Stream ns, string screenTarget, int quality)
        {
            ServeScreenFrame(ns, screenTarget, quality, 0);
        }

        private static void ServeScreenFrame(Stream ns, string screenTarget, int quality, int maxWidth)
        {
            int[] bounds, cursor;
            byte[] jpg = ScreenCaptureEngine.CaptureJpegBytes(screenTarget, quality, maxWidth, out bounds, out cursor);
            if (jpg == null) { SendJson(ns, 500, MakeStatus("error", "Capture failed"), new JavaScriptSerializer()); return; }
            Dictionary<string, string> extra = new Dictionary<string, string>();
            extra["Cache-Control"] = "no-cache";
            extra["X-Screen-Target"] = screenTarget;
            if (bounds != null && bounds.Length == 4) extra["X-Screen-Bounds"] = string.Format("{0},{1},{2},{3}", bounds[0], bounds[1], bounds[2], bounds[3]);
            if (cursor != null && cursor.Length == 2) extra["X-Cursor-Pos"] = string.Format("{0},{1}", cursor[0], cursor[1]);
            SendResponseBytes(ns, 200, "image/jpeg", jpg, extra);
        }

        private static void ServeScreenStream(Stream ns, Dictionary<string, string> q)
        {
            string screenTarget = q.ContainsKey("screen") ? q["screen"] : "all";
            int qual = 60; if (q.ContainsKey("q")) int.TryParse(q["q"], out qual);
            qual = Math.Max(25, Math.Min(88, qual));
            int fps = 18; if (q.ContainsKey("fps")) int.TryParse(q["fps"], out fps);
            fps = Math.Max(1, Math.Min(30, fps));
            int maxW = 1280; if (q.ContainsKey("max_w")) int.TryParse(q["max_w"], out maxW);
            if (maxW < 0) maxW = 0;
            if (maxW > 3840) maxW = 3840;

            int myGen = Interlocked.Increment(ref _activeStreamGen);
            byte[] crlf = Encoding.ASCII.GetBytes("\r\n");

            try
            {
                string hdr =
                    "HTTP/1.1 200 OK\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "Content-Type: multipart/x-mixed-replace; boundary=frame\r\n" +
                    "Cache-Control: no-store, no-cache, must-revalidate\r\n" +
                    "Pragma: no-cache\r\n" +
                    "X-Accel-Buffering: no\r\n" +
                    "Connection: close\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(hdr);
                ns.Write(hb, 0, hb.Length);
                ns.Flush();
            }
            catch
            {
                return;
            }

            Func<bool> shouldContinue = delegate
            {
                return _running && Thread.VolatileRead(ref _activeStreamGen) == myGen;
            };

            Func<int[], int[], byte[], int, bool> writeFrame = delegate(int[] bounds, int[] cursor, byte[] jpgBuf, int jpgLen)
            {
                if (!shouldContinue()) return false;
                try
                {
                    StringBuilder part = new StringBuilder(160);
                    part.Append("--frame\r\n");
                    part.Append("Content-Type: image/jpeg\r\n");
                    part.Append("Content-Length: ").Append(jpgLen).Append("\r\n");
                    if (bounds != null && bounds.Length == 4)
                        part.AppendFormat("X-Screen-Bounds: {0},{1},{2},{3}\r\n", bounds[0], bounds[1], bounds[2], bounds[3]);
                    if (cursor != null && cursor.Length == 2)
                        part.AppendFormat("X-Cursor-Pos: {0},{1}\r\n", cursor[0], cursor[1]);
                    part.Append("\r\n");
                    byte[] pb = Encoding.ASCII.GetBytes(part.ToString());
                    ns.Write(pb, 0, pb.Length);
                    ns.Write(jpgBuf, 0, jpgLen);
                    ns.Write(crlf, 0, crlf.Length);
                    ns.Flush();
                    return true;
                }
                catch
                {
                    return false;
                }
            };

#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                WinlogonHelper.StreamDesktopMjpeg(screenTarget, qual, fps, maxW, shouldContinue, writeFrame);
                return;
            }
#endif
            int targetIntervalMs = Math.Max(33, 1000 / fps);
            Stopwatch sw = Stopwatch.StartNew();
            long lastSentMs = -10000;
            using (ScreenCaptureEngine.CaptureSession session = new ScreenCaptureEngine.CaptureSession())
            {
                while (shouldContinue())
                {
                    long frameStartMs = sw.ElapsedMilliseconds;
                    bool forceSend = (frameStartMs - lastSentMs) >= 600;
                    int[] bounds, cursor;
                    byte[] jpgBuf;
                    int jpgLen;
                    bool gotFrame = session.CaptureFrame(screenTarget, qual, maxW, !forceSend, out bounds, out cursor, out jpgBuf, out jpgLen);
                    if (gotFrame && jpgBuf != null && jpgLen > 0)
                    {
                        if (!writeFrame(bounds, cursor, jpgBuf, jpgLen)) break;
                        lastSentMs = sw.ElapsedMilliseconds;
                    }
                    long elapsedMs = sw.ElapsedMilliseconds - frameStartMs;
                    int sleepMs = gotFrame ? (int)(targetIntervalMs - elapsedMs) : Math.Min(25, targetIntervalMs);
                    if (sleepMs > 0) Thread.Sleep(sleepMs);
                }
            }
        }

        private static void ServeFileDownload(Stream ns, Dictionary<string, string> headers, Dictionary<string, string> q)
        {
            string filePath = q.ContainsKey("path") ? q["path"] : (q.ContainsKey("file") ? q["file"] : "");
            bool showToast = !(q.ContainsKey("toast") && q["toast"] == "0");
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) { SendJson(ns, 404, MakeStatus("error", "File not found"), new JavaScriptSerializer()); return; }

            FileInfo fi = new FileInfo(filePath);
            long fileSize = fi.Length, start = 0, end = fileSize - 1;
            bool isPartial = false;
            if (fileSize > 0 && headers.ContainsKey("Range") && headers["Range"].StartsWith("bytes="))
            {
                try
                {
                    string[] sp = headers["Range"].Substring(6).Split('-');
                    if (!string.IsNullOrEmpty(sp[0])) start = long.Parse(sp[0]);
                    if (sp.Length > 1 && !string.IsNullOrEmpty(sp[1])) end = Math.Min(fileSize - 1, long.Parse(sp[1]));
                    if (start >= 0 && start <= end && end < fileSize) isPartial = true;
                    else { start = 0; end = fileSize - 1; }
                }
                catch { start = 0; end = fileSize - 1; }
            }

            long sendLen = fileSize > 0 ? Math.Max(0, end - start + 1) : 0;
            string enc = Uri.EscapeDataString(fi.Name);
            StringBuilder hdr = new StringBuilder();
            hdr.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            hdr.Append("Access-Control-Allow-Origin: *\r\n");
            hdr.Append("Content-Type: application/octet-stream\r\nAccept-Ranges: bytes\r\n");
            hdr.Append("Content-Length: ").Append(sendLen).Append("\r\n");
            if (isPartial) hdr.AppendFormat("Content-Range: bytes {0}-{1}/{2}\r\n", start, end, fileSize);
            hdr.AppendFormat("Content-Disposition: attachment; filename=\"{0}\"; filename*=UTF-8''{0}\r\n\r\n", enc);
            byte[] hb = Encoding.ASCII.GetBytes(hdr.ToString());
            ns.Write(hb, 0, hb.Length);

            bool notify = showToast && !isPartial && fileSize >= 512 * 1024;
            string tid = "http_dl_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            if (notify)
            {
                AppLogger.Info("TRANSFER", string.Format("Sending '{0}' ({1}) via HTTP", fi.Name, FileBrowserEngine.FormatSize(fileSize)));
                ToastManager.ShowOrUpdate(new ToastPayload { id = tid, kind = "transfer_out", title = "Sending " + fi.Name, subtitle = FileBrowserEngine.FormatSize(fileSize) + " • HTTP Direct", progress = 0, badge = "0%", duration_ms = 0, sound = "start" });
            }

            long sent = 0;
            long t0 = DateTime.UtcNow.Ticks;
            long lastUi = 0;
            try
            {
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (start > 0) fs.Seek(start, SeekOrigin.Begin);
                    byte[] buf = new byte[262144];
                    long rem = sendLen;
                    while (rem > 0)
                    {
                        int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, rem));
                        if (n <= 0) break;
                        ns.Write(buf, 0, n);
                        sent += n; rem -= n;
                        long nowMs = (DateTime.UtcNow.Ticks - t0) / TimeSpan.TicksPerMillisecond;
                        if (notify && (nowMs - lastUi >= 120 || rem == 0))
                        {
                            lastUi = nowMs;
                            int pct = sendLen > 0 ? (int)((sent * 100L) / sendLen) : 100;
                            double sec = Math.Max(0.05, nowMs / 1000.0);
                            string spd = FileBrowserEngine.FormatSize((long)(sent / sec)) + "/s";
                            ToastManager.ShowOrUpdate(new ToastPayload { id = tid, kind = "transfer_out", title = "Sending " + fi.Name, subtitle = FileBrowserEngine.FormatSize(sent) + " / " + FileBrowserEngine.FormatSize(sendLen) + " • " + spd, progress = pct, badge = pct + "%", duration_ms = 0 });
                        }
                    }
                }
                if (notify)
                    ToastManager.ShowOrUpdate(new ToastPayload { id = tid, kind = "success", title = "Sent to Phone", subtitle = fi.Name + " (" + FileBrowserEngine.FormatSize(sendLen) + ")", progress = 100, badge = "100%", duration_ms = 4000, sound = "done" });
            }
            catch
            {
                if (notify)
                    ToastManager.ShowOrUpdate(new ToastPayload { id = tid, kind = "warning", title = "Transfer Interrupted", subtitle = fi.Name + " (connection closed)", progress = -1, badge = "STOPPED", duration_ms = 3200 });
            }
        }

        private static void HandleVaultLocalStreamingUpload(Stream ns, Dictionary<string, string> headers, byte[] initialBuf,
            int bodyStart, int alreadyBytes, long contentLen, string remoteIp)
        {
            if (contentLen <= 0)
            {
                SendJson(ns, 400, MakeStatus("error", "Empty upload body"), new JavaScriptSerializer());
                return;
            }
            string rawName = "";
            if (headers.ContainsKey("X-Filename-B64"))
            {
                try { rawName = Encoding.UTF8.GetString(Convert.FromBase64String(headers["X-Filename-B64"])); } catch { }
            }
            if (string.IsNullOrWhiteSpace(rawName)) rawName = "pc_upload_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".jpg";
            string safeName = Path.GetFileName(rawName.Trim()).Replace("/", "").Replace("\\", "");
            if (string.IsNullOrEmpty(safeName)) safeName = "pc_upload_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".jpg";

            string album = "From PC";
            if (headers.ContainsKey("X-Vault-Album-B64"))
            {
                try { string a = Encoding.UTF8.GetString(Convert.FromBase64String(headers["X-Vault-Album-B64"])); if (!string.IsNullOrWhiteSpace(a)) album = a.Trim(); } catch { }
            }
            bool isVideoHint = headers.ContainsKey("X-Vault-Media-Type") && headers["X-Vault-Media-Type"].Trim().Equals("video", StringComparison.OrdinalIgnoreCase);

            string tempPath = "";
            try
            {
                tempPath = PhotoVaultEngine.CreateTempPartFile(Path.GetExtension(safeName));
                string computedSha = "";
                long received = 0;
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                using (FileStream fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
                {
                    int firstChunk = (int)Math.Min(alreadyBytes, contentLen);
                    if (firstChunk > 0)
                    {
                        fs.Write(initialBuf, bodyStart, firstChunk);
                        sha.TransformBlock(initialBuf, bodyStart, firstChunk, null, 0);
                        received += firstChunk;
                    }
                    byte[] buf = new byte[262144];
                    while (received < contentLen)
                    {
                        int toRead = (int)Math.Min(buf.Length, contentLen - received);
                        int n = ns.Read(buf, 0, toRead);
                        if (n <= 0) break;
                        fs.Write(buf, 0, n);
                        sha.TransformBlock(buf, 0, n, null, 0);
                        received += n;
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    computedSha = PhotoVaultEngine.BytesToHex(sha.Hash);
                }
                if (received < contentLen)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    SendJson(ns, 400, MakeStatus("error", "Incomplete upload stream"), new JavaScriptSerializer());
                    return;
                }
                bool wasDup;
                VaultMediaEntry entry = PhotoVaultEngine.IngestFile(
                    tempPath, true, safeName, album, computedSha, DateTime.Now, "PC Gallery", isVideoHint, 0, 0, true, out wasDup);
                if (!wasDup && entry != null)
                {
                    PhotoVaultEngine.EnqueueSyncOp("add", entry);
                }
                PhotoVaultEngine.FlushCatalogNow();

                Dictionary<string, object> resp = MakeStatus("success", wasDup ? "Already exists in Vault" : "Added to PC Vault & queued to Phone");
                resp["duplicate"] = wasDup;
                if (entry != null) resp["item"] = PhotoVaultEngine.BuildCatalogItemDict(entry);
                resp["pending_ops"] = PhotoVaultEngine.GetPendingOpsCount();
                SendJson(ns, 200, resp, new JavaScriptSerializer());
            }
            catch (Exception ex)
            {
                try { if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                AppLogger.Info("Vault", "Local upload error: " + ex.Message);
                SendJson(ns, 500, MakeStatus("error", ex.Message), new JavaScriptSerializer());
            }
        }

        private static void HandleVaultStreamingUpload(Stream ns, Dictionary<string, string> headers, byte[] initialBuf,
            int bodyStart, int alreadyBytes, long contentLen, string remoteIp)
        {
            if (contentLen <= 0)
            {
                SendJson(ns, 400, MakeStatus("error", "Empty upload body"), new JavaScriptSerializer());
                return;
            }

            string rawName = "";
            if (headers.ContainsKey("X-Filename-B64"))
            {
                try { rawName = Encoding.UTF8.GetString(Convert.FromBase64String(headers["X-Filename-B64"])); } catch { }
            }
            if (string.IsNullOrEmpty(rawName) && headers.ContainsKey("X-Filename")) rawName = Uri.UnescapeDataString(headers["X-Filename"]);
            if (string.IsNullOrWhiteSpace(rawName)) rawName = "photo_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".jpg";
            string safeName = Path.GetFileName(rawName.Trim()).Replace("/", "").Replace("\\", "");
            if (string.IsNullOrEmpty(safeName)) safeName = "photo_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".jpg";

            string album = "Camera";
            if (headers.ContainsKey("X-Vault-Album-B64"))
            {
                try { album = Encoding.UTF8.GetString(Convert.FromBase64String(headers["X-Vault-Album-B64"])); } catch { }
            }

            string deviceName = "Android Phone";
            if (headers.ContainsKey("X-Vault-Device-B64"))
            {
                try { deviceName = Encoding.UTF8.GetString(Convert.FromBase64String(headers["X-Vault-Device-B64"])); } catch { }
            }

            string hintSha = headers.ContainsKey("X-Vault-Sha256") ? headers["X-Vault-Sha256"].Trim().ToLowerInvariant() : "";
            string mediaType = headers.ContainsKey("X-Vault-Media-Type") ? headers["X-Vault-Media-Type"].Trim().ToLowerInvariant() : "";
            bool isVideoHint = mediaType == "video" || PhotoVaultEngine.IsVideoExtension(Path.GetExtension(safeName));

            int hintW = 0, hintH = 0;
            if (headers.ContainsKey("X-Vault-Width")) int.TryParse(headers["X-Vault-Width"], out hintW);
            if (headers.ContainsKey("X-Vault-Height")) int.TryParse(headers["X-Vault-Height"], out hintH);

            DateTime? hintDate = null;
            if (headers.ContainsKey("X-Vault-Date-Taken"))
            {
                string rawDt = headers["X-Vault-Date-Taken"].Trim();
                long epochMs;
                DateTime parsedDt;
                if (long.TryParse(rawDt, out epochMs) && epochMs > 946684800000L)
                {
                    hintDate = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(epochMs).ToLocalTime();
                }
                else if (DateTime.TryParse(rawDt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out parsedDt))
                {
                    hintDate = parsedDt;
                }
            }

            string tempPath = "";
            try
            {
                tempPath = PhotoVaultEngine.CreateTempPartFile(Path.GetExtension(safeName));
                string computedSha = "";
                long received = 0;
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                using (FileStream fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
                {
                    int firstChunk = (int)Math.Min(alreadyBytes, contentLen);
                    if (firstChunk > 0)
                    {
                        fs.Write(initialBuf, bodyStart, firstChunk);
                        sha.TransformBlock(initialBuf, bodyStart, firstChunk, null, 0);
                        received += firstChunk;
                    }

                    byte[] buf = new byte[262144];
                    while (received < contentLen)
                    {
                        int toRead = (int)Math.Min(buf.Length, contentLen - received);
                        int n = ns.Read(buf, 0, toRead);
                        if (n <= 0) break;
                        fs.Write(buf, 0, n);
                        sha.TransformBlock(buf, 0, n, null, 0);
                        received += n;
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    computedSha = PhotoVaultEngine.BytesToHex(sha.Hash);
                }

                if (received < contentLen)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    SendJson(ns, 400, MakeStatus("error", "Incomplete upload stream"), new JavaScriptSerializer());
                    return;
                }

                string finalSha = !string.IsNullOrEmpty(computedSha) ? computedSha : hintSha;
                bool wasDup;
                VaultMediaEntry entry = PhotoVaultEngine.IngestFile(
                    tempPath, true, safeName, album, finalSha, hintDate, deviceName, isVideoHint, hintW, hintH, true, out wasDup);

                Dictionary<string, object> resp = MakeStatus("success", wasDup ? "Duplicate skipped" : "Saved to Phone Photos Vault");
                resp["duplicate"] = wasDup;
                resp["sha256"] = entry != null ? entry.sha256 : finalSha;
                resp["rel_path"] = entry != null ? entry.rel_path : "";
                resp["drive_letter"] = PhotoVaultEngine.GetEffectiveDriveLetter();
                SendJson(ns, 200, resp, new JavaScriptSerializer());
            }
            catch (Exception ex)
            {
                try { if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                AppLogger.Info("Vault", "Upload error from " + remoteIp + ": " + ex.Message);
                SendJson(ns, 500, MakeStatus("error", ex.Message), new JavaScriptSerializer());
            }
        }

        private static void HandleStreamingUpload(Stream ns, Dictionary<string, string> headers, byte[] initialBuf,
            int bodyStart, int alreadyBytes, long contentLen, string remoteIp)
        {
            if (headers.ContainsKey("Transfer-Encoding") && headers["Transfer-Encoding"].IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                SendJson(ns, 411, MakeStatus("error", "Content-Length header is required for uploads"), new JavaScriptSerializer());
                return;
            }
            string uploadDir = Program.Settings.GetEffectiveUploadDir();
            string rawName = "";
            if (headers.ContainsKey("X-Filename-B64"))
            {
                try { rawName = Encoding.UTF8.GetString(Convert.FromBase64String(headers["X-Filename-B64"])); } catch { }
            }
            if (string.IsNullOrEmpty(rawName) && headers.ContainsKey("X-Filename")) rawName = Uri.UnescapeDataString(headers["X-Filename"]);
            if (string.IsNullOrWhiteSpace(rawName)) rawName = "upload_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".bin";

            string safeName = Path.GetFileName(rawName.Trim()).Replace("/", "").Replace("\\", "");
            if (string.IsNullOrEmpty(safeName)) safeName = "upload_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ".bin";

            string baseN = Path.GetFileNameWithoutExtension(safeName);
            string ext = Path.GetExtension(safeName);
            string targetPath = Path.Combine(uploadDir, safeName);
            int counter = 1;
            while (File.Exists(targetPath))
            {
                safeName = string.Format("{0} ({1}){2}", baseN, counter, ext);
                targetPath = Path.Combine(uploadDir, safeName);
                counter++;
            }

            string totalStr = contentLen > 0 ? FileBrowserEngine.FormatSize(contentLen) : "Streaming";
            string jid = TransferRegistry.Create("upload_in", safeName, totalStr, uploadDir, contentLen, false, targetPath);

            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = jid, kind = "transfer_in", title = "Receiving " + safeName,
                subtitle = "From Phone • " + totalStr, progress = contentLen > 0 ? 0 : -2, badge = "0%",
                can_cancel = true, duration_ms = 0, sound = "start"
            });

            long received = 0;
            long t0 = DateTime.UtcNow.Ticks;
            long lastUi = 0;
            try
            {
                using (FileStream fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
                {
                    int firstChunk = (int)Math.Min(alreadyBytes, contentLen);
                    if (firstChunk > 0) { fs.Write(initialBuf, bodyStart, firstChunk); received += firstChunk; }

                    byte[] buf = new byte[262144];
                    while (received < contentLen)
                    {
                        if (TransferRegistry.IsCancelled(jid)) throw new Exception("Upload cancelled on PC");
                        int toRead = (int)Math.Min(buf.Length, contentLen - received);
                        int n = ns.Read(buf, 0, toRead);
                        if (n <= 0) break;
                        fs.Write(buf, 0, n);
                        received += n;

                        long nowMs = (DateTime.UtcNow.Ticks - t0) / TimeSpan.TicksPerMillisecond;
                        if (nowMs - lastUi >= 110 || received == contentLen)
                        {
                            lastUi = nowMs;
                            int pct = contentLen > 0 ? (int)((received * 100L) / contentLen) : -2;
                            string spd = FileBrowserEngine.FormatSize((long)(received / Math.Max(0.05, nowMs / 1000.0))) + "/s";
                            string sub = FileBrowserEngine.FormatSize(received) + " / " + totalStr + " • " + spd;
                            TransferRegistry.Update(jid, "running", Math.Max(0, pct), received, spd, "", sub);
                            ToastManager.ShowOrUpdate(new ToastPayload
                            {
                                id = jid, kind = "transfer_in", title = "Receiving " + safeName,
                                subtitle = sub, progress = pct, badge = pct >= 0 ? pct + "%" : "...", can_cancel = true, duration_ms = 0
                            });
                        }
                    }
                }

                if (contentLen > 0 && received < contentLen)
                {
                    throw new IOException(string.Format("Upload incomplete ({0} / {1})", FileBrowserEngine.FormatSize(received), totalStr));
                }

                string sizeStr = FileBrowserEngine.FormatSize(received);
                TransferRegistry.Update(jid, "completed", 100, received, "", "", "Saved to " + uploadDir);
                AppLogger.Info("UPLOAD", string.Format("Received '{0}' ({1}) from {2}", safeName, sizeStr, remoteIp));

                bool playLoop = headers.ContainsKey("X-Play-Loop") && headers["X-Play-Loop"].ToLower() == "true";
                if (playLoop) VideoLooperEngine.PlayLoop(targetPath);

                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = jid, kind = "success", title = "Received from Phone",
                    subtitle = string.Format("{0} ({1})", safeName, sizeStr),
                    badge = "Saved", progress = 100, file_path = targetPath, folder_path = uploadDir,
                    duration_ms = 5200, sound = "received"
                });

                Dictionary<string, object> resp = MakeStatus("success", "📥 Saved: " + safeName + " (" + sizeStr + ")");
                resp["job_id"] = jid; resp["filename"] = safeName; resp["size"] = received; resp["path"] = targetPath;
                SendJson(ns, 200, resp, new JavaScriptSerializer());
            }
            catch (Exception ex)
            {
                try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                bool cancelled = TransferRegistry.IsCancelled(jid);
                TransferRegistry.Update(jid, cancelled ? "cancelled" : "failed", 0, -1, "", "", ex.Message);
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = jid, kind = cancelled ? "warning" : "error",
                    title = cancelled ? "Upload Cancelled" : "Upload Failed",
                    subtitle = ex.Message, progress = -1, duration_ms = 3800, sound = "error"
                });
                SendJson(ns, 500, MakeStatus("error", ex.Message), new JavaScriptSerializer());
            }
        }

        private static void SendUnauthorized(Stream ns)
        {
            SendJson(ns, 401, MakeStatus("error", "🔒 Unauthorized. Please pair device first."), new JavaScriptSerializer());
        }

        private static void SendJson(Stream ns, int code, object obj, JavaScriptSerializer ser)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(ser.Serialize(obj));
            SendResponseBytes(ns, code, "application/json; charset=utf-8", bytes, null);
        }

        private static void SendResponseBytes(Stream ns, int code, string contentType, byte[] body, Dictionary<string, string> extraHeaders)
        {
            string reason = code == 200 ? "OK" : (code == 204 ? "No Content" : (code == 400 ? "Bad Request" : (code == 401 ? "Unauthorized" : (code == 403 ? "Forbidden" : (code == 404 ? "Not Found" : (code == 411 ? "Length Required" : (code == 413 ? "Payload Too Large" : "Error")))))));
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("HTTP/1.1 {0} {1}\r\n", code, reason);
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Access-Control-Allow-Private-Network: true\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Content-Type, X-Filename, X-Filename-B64, X-Auth-Token, X-Play-Loop, Range, X-Vault-Sha256, X-Vault-Album-B64, X-Vault-Date-Taken, X-Vault-Device-B64, X-Vault-Media-Type, X-Vault-Width, X-Vault-Height, X-Vault-Local-Key\r\n");
            sb.Append("Access-Control-Expose-Headers: X-Screen-Bounds, X-Cursor-Pos, X-Screen-Target\r\n");
            if (extraHeaders != null)
            {
                foreach (KeyValuePair<string, string> kv in extraHeaders) sb.AppendFormat("{0}: {1}\r\n", kv.Key, kv.Value);
            }
            sb.AppendFormat("Content-Type: {0}\r\nContent-Length: {1}\r\n\r\n", contentType, body.Length);
            byte[] hdr = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(hdr, 0, hdr.Length);
            if (body.Length > 0) ns.Write(body, 0, body.Length);
            ns.Flush();
        }

        private static Dictionary<string, object> SafeJson(JavaScriptSerializer ser, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, object>();
            try { return ser.Deserialize<Dictionary<string, object>>(text) ?? new Dictionary<string, object>(); }
            catch { return new Dictionary<string, object>(); }
        }

        private static string GetStr(Dictionary<string, object> d, string k, string defVal)
        {
            return (d != null && d.ContainsKey(k) && d[k] != null) ? d[k].ToString() : defVal;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool defVal)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return defVal;
            object v = d[k];
            if (v is bool) return (bool)v;
            string s = v.ToString().Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "yes") return true;
            if (s == "false" || s == "0" || s == "no") return false;
            return defVal;
        }

        private static Dictionary<string, object> MakeStatus(string st, string msg)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["status"] = st; d["message"] = msg;
            return d;
        }
    }

    internal static class UdpDiscoveryEngine
    {
        private static readonly object StateLock = new object();
        private static UdpClient _udp;
        private static Thread _udpThread;
        private static int _generation = 0;
        private static volatile bool _running = false;

        public static void Start(int port)
        {
            Thread oldThread;
            int myGen;
            Thread t;
            lock (StateLock)
            {
                oldThread = StopLocked();
            }
            if (oldThread != null && oldThread != Thread.CurrentThread)
            {
                try { oldThread.Join(1000); } catch { }
            }
            lock (StateLock)
            {
                _running = true;
                myGen = Interlocked.Increment(ref _generation);
                t = new Thread(delegate() { ListenLoop(port, myGen); });
                t.IsBackground = true;
                t.Name = "UdpDiscovery";
                _udpThread = t;
            }
            t.Start();
        }

        public static void Stop()
        {
            Thread threadToJoin;
            lock (StateLock)
            {
                threadToJoin = StopLocked();
            }
            if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
            {
                try { threadToJoin.Join(1000); } catch { }
            }
        }

        private static Thread StopLocked()
        {
            _running = false;
            Interlocked.Increment(ref _generation);
            UdpClient udpToClose = _udp;
            _udp = null;
            Thread threadToJoin = _udpThread;
            _udpThread = null;
            try { if (udpToClose != null) udpToClose.Close(); } catch { }
            return threadToJoin;
        }

        private static void ListenLoop(int port, int myGen)
        {
            while (_running && Thread.VolatileRead(ref _generation) == myGen)
            {
                UdpClient localUdp = null;
                try
                {
                    localUdp = new UdpClient(port);
                    try { NativeHandleUtils.DisableHandleInheritance(localUdp.Client.Handle); } catch { }
                    lock (StateLock)
                    {
                        if (!_running || Thread.VolatileRead(ref _generation) != myGen)
                        {
                            try { localUdp.Close(); } catch { }
                            break;
                        }
                        _udp = localUdp;
                    }
                    while (_running && Thread.VolatileRead(ref _generation) == myGen)
                    {
                        IPEndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data = localUdp.Receive(ref ep);
                        string msg = Encoding.UTF8.GetString(data);
                        if (msg.Contains("PC_REMOTE_DISCOVER") || msg.Contains("PING") || msg.Contains("DISCOVER"))
                        {
                            string resp = string.Format(
                                "{{\"service\":\"pc-remote-controller\",\"version\":\"{0}\",\"port\":{1},\"hostname\":\"{2}\",\"os\":\"Windows\",\"status\":\"ready\"}}",
                                AppPaths.Version, Program.Settings.port, Environment.MachineName.Replace("\"", ""));
                            byte[] rb = Encoding.UTF8.GetBytes(resp);
                            localUdp.Send(rb, rb.Length, ep);
                        }
                    }
                }
                catch
                {
                    if (!_running || Thread.VolatileRead(ref _generation) != myGen) break;
                    Thread.Sleep(1500);
                }
                finally
                {
                    try { if (localUdp != null) localUdp.Close(); } catch { }
                    lock (StateLock)
                    {
                        if (object.ReferenceEquals(_udp, localUdp)) _udp = null;
                    }
                }
            }
        }
    }
}
