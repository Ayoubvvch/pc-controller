using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace PCControllerApp
{
    internal sealed class VaultMediaEntry
    {
        public string sha256 = "";
        public string rel_path = "";
        public string orig_name = "";
        public string album = "Camera";
        public string date_taken = "";
        public long size_bytes = 0;
        public int width = 0;
        public int height = 0;
        public string camera = "";
        public string device_name = "";
        public bool is_video = false;
        public string thumb_rel = "";
        public string synced_at = "";

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["sha256"] = sha256 ?? "";
            d["rel_path"] = rel_path ?? "";
            d["orig_name"] = orig_name ?? "";
            d["album"] = string.IsNullOrEmpty(album) ? "General" : album;
            d["date_taken"] = date_taken ?? "";
            d["size_bytes"] = size_bytes;
            d["width"] = width;
            d["height"] = height;
            d["camera"] = camera ?? "";
            d["device_name"] = device_name ?? "";
            d["is_video"] = is_video;
            d["thumb_rel"] = thumb_rel ?? "";
            d["synced_at"] = synced_at ?? "";
            return d;
        }

        public static VaultMediaEntry FromDict(Dictionary<string, object> d)
        {
            VaultMediaEntry e = new VaultMediaEntry();
            if (d == null) return e;
            e.sha256 = ReadStr(d, "sha256", "");
            e.rel_path = ReadStr(d, "rel_path", "");
            e.orig_name = ReadStr(d, "orig_name", "");
            e.album = ReadStr(d, "album", "General");
            e.date_taken = ReadStr(d, "date_taken", "");
            e.camera = ReadStr(d, "camera", "");
            e.device_name = ReadStr(d, "device_name", "");
            e.thumb_rel = ReadStr(d, "thumb_rel", "");
            e.synced_at = ReadStr(d, "synced_at", "");
            if (d.ContainsKey("size_bytes") && d["size_bytes"] != null) { try { e.size_bytes = Convert.ToInt64(d["size_bytes"]); } catch { } }
            if (d.ContainsKey("width") && d["width"] != null) { try { e.width = Convert.ToInt32(d["width"]); } catch { } }
            if (d.ContainsKey("height") && d["height"] != null) { try { e.height = Convert.ToInt32(d["height"]); } catch { } }
            if (d.ContainsKey("is_video") && d["is_video"] != null) { try { e.is_video = Convert.ToBoolean(d["is_video"]); } catch { } }
            return e;
        }

        private static string ReadStr(Dictionary<string, object> d, string key, string fallback)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null) return v.ToString();
            return fallback;
        }
    }

    internal sealed class VaultSyncOp
    {
        public long seq = 0;
        public string op_id = "";
        public string type = ""; // "delete" or "add"
        public string sha256 = "";
        public string orig_name = "";
        public string album = "Camera";
        public string rel_path = "";
        public bool is_video = false;
        public long size_bytes = 0;
        public string status = "pending"; // "pending", "done", "skipped", "failed"
        public string created_at = "";

        public Dictionary<string, object> ToDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["seq"] = seq;
            d["op_id"] = op_id ?? "";
            d["type"] = type ?? "";
            d["sha256"] = sha256 ?? "";
            d["orig_name"] = orig_name ?? "";
            d["album"] = string.IsNullOrEmpty(album) ? "Camera" : album;
            d["rel_path"] = rel_path ?? "";
            d["is_video"] = is_video;
            d["size_bytes"] = size_bytes;
            d["status"] = status ?? "pending";
            d["created_at"] = created_at ?? "";
            return d;
        }

        public static VaultSyncOp FromDict(Dictionary<string, object> d)
        {
            VaultSyncOp o = new VaultSyncOp();
            if (d == null) return o;
            if (d.ContainsKey("seq") && d["seq"] != null) { try { o.seq = Convert.ToInt64(d["seq"]); } catch { } }
            o.op_id = ReadS(d, "op_id", "");
            o.type = ReadS(d, "type", "");
            o.sha256 = ReadS(d, "sha256", "");
            o.orig_name = ReadS(d, "orig_name", "");
            o.album = ReadS(d, "album", "Camera");
            o.rel_path = ReadS(d, "rel_path", "");
            if (d.ContainsKey("is_video") && d["is_video"] != null) { try { o.is_video = Convert.ToBoolean(d["is_video"]); } catch { } }
            if (d.ContainsKey("size_bytes") && d["size_bytes"] != null) { try { o.size_bytes = Convert.ToInt64(d["size_bytes"]); } catch { } }
            o.status = ReadS(d, "status", "pending");
            o.created_at = ReadS(d, "created_at", "");
            return o;
        }

        private static string ReadS(Dictionary<string, object> d, string key, string fallback)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null) return v.ToString();
            return fallback;
        }
    }

    internal sealed class VaultStats
    {
        public bool Enabled = false;
        public bool IsMounted = false;
        public bool PersistEnabled = true;
        public bool IsSystemWidePersistent = false;
        public bool HardLinksSupported = true;
        public string DriveLetter = "P";
        public string VaultPath = "";
        public int PhotoCount = 0;
        public int VideoCount = 0;
        public long TotalBytes = 0;
        public long FreeBytes = 0;
        public long DiskTotalBytes = 0;
        public int DuplicatesSkipped = 0;
        public string LastSync = "";
        public List<KeyValuePair<string, int>> Albums = new List<KeyValuePair<string, int>>();
        public List<VaultMediaEntry> RecentItems = new List<VaultMediaEntry>();

        public Dictionary<string, object> ToApiDict()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["enabled"] = Enabled;
            d["mounted"] = IsMounted;
            d["drive_letter"] = DriveLetter;
            d["drive_root"] = DriveLetter + ":\\";
            d["vault_path"] = VaultPath;
            d["sync_videos"] = Program.Settings != null ? Program.Settings.vault_sync_videos : true;
            d["persist_on_boot"] = PersistEnabled;
            d["system_wide_persistent"] = IsSystemWidePersistent;
            d["hardlinks_supported"] = HardLinksSupported;
            d["photo_count"] = PhotoCount;
            d["video_count"] = VideoCount;
            d["total_count"] = PhotoCount + VideoCount;
            d["total_bytes"] = TotalBytes;
            d["total_size_str"] = FileBrowserEngine.FormatSize(TotalBytes);
            d["free_bytes"] = FreeBytes;
            d["free_size_str"] = FileBrowserEngine.FormatSize(FreeBytes);
            d["duplicates_skipped"] = DuplicatesSkipped;
            d["last_sync"] = LastSync;
            Dictionary<string, int> albumMap = new Dictionary<string, int>();
            for (int i = 0; i < Albums.Count; i++) albumMap[Albums[i].Key] = Albums[i].Value;
            d["albums"] = albumMap;
            return d;
        }
    }

    internal static class PhotoVaultEngine
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchMax);

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        private const string IndependentRunKeyName = "PhonePhotosVaultDrive";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string DosDevicesRegPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\DOS Devices";
        private const int RecentMaxItems = 120;
        private const int ThumbMaxSide = 360;

        private static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".heic", ".heif", ".dng", ".tif", ".tiff", ".avif"
        };

        private static readonly HashSet<string> VideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mov", ".mkv", ".avi", ".webm", ".3gp", ".m4v", ".wmv", ".mts", ".ts"
        };

        private static readonly object VaultLock = new object();
        private static Dictionary<string, VaultMediaEntry> _indexByHash = new Dictionary<string, VaultMediaEntry>(StringComparer.OrdinalIgnoreCase);
        private static List<VaultSyncOp> _syncOps = new List<VaultSyncOp>();
        private static string _loadedOpsVaultPath = "";
        private static long _nextOpSeq = 1;
        private static long _opsVersion = 0;
        private static string _loadedVaultPath = "";
        private static bool _galleryDirty = false;
        private static bool _galleryRebuildScheduled = false;
        private static bool _hardLinksSupported = true;
        private static int _batchNewCount = 0;
        private static int _batchDupCount = 0;
        private static string _batchLastAlbum = "";
        private static long _batchLastToastTicks = 0;
        private static System.Threading.Timer _batchFinishTimer;

        public static event Action OnVaultChanged;

        private static void RaiseChanged()
        {
            Action cb = OnVaultChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        public static bool IsImageExtension(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            return ImageExts.Contains(ext.StartsWith(".") ? ext : ("." + ext));
        }

        public static bool IsVideoExtension(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            return VideoExts.Contains(ext.StartsWith(".") ? ext : ("." + ext));
        }

        public static bool IsSupportedMediaFile(string filePath)
        {
            string ext = Path.GetExtension(filePath);
            return IsImageExtension(ext) || IsVideoExtension(ext);
        }

        public static string NormalizeDriveLetter(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "P";
            string s = raw.Trim().ToUpperInvariant();
            char ch = s[0];
            if (ch >= 'D' && ch <= 'Z') return ch.ToString();
            return "P";
        }

        public static string GetSuggestedDefaultVaultPath()
        {
            string bestRoot = null;
            long bestFree = 0;
            try
            {
                DriveInfo[] drives = DriveInfo.GetDrives();
                for (int i = 0; i < drives.Length; i++)
                {
                    DriveInfo di = drives[i];
                    if (di.DriveType != DriveType.Fixed || !di.IsReady) continue;
                    string letter = di.Name.Substring(0, 1).ToUpperInvariant();
                    if (letter == "C") continue;
                    if (letter == NormalizeDriveLetter(Program.Settings != null ? Program.Settings.vault_drive_letter : "P")) continue;
                    if (IsSubstDrive(letter)) continue;
                    if (di.AvailableFreeSpace > bestFree && di.AvailableFreeSpace > 5L * 1024 * 1024 * 1024)
                    {
                        bestFree = di.AvailableFreeSpace;
                        bestRoot = di.Name;
                    }
                }
            }
            catch { }

            if (!string.IsNullOrEmpty(bestRoot))
            {
                return Path.Combine(bestRoot, "PhonePhotosVault");
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PhonePhotosVault");
        }

        public static string GetEffectiveVaultPath()
        {
            if (Program.Settings != null && !string.IsNullOrWhiteSpace(Program.Settings.vault_path))
            {
                return Program.Settings.vault_path.Trim();
            }
            string fallback = GetSuggestedDefaultVaultPath();
            if (Program.Settings != null)
            {
                Program.Settings.vault_path = fallback;
                Program.Settings.Save();
            }
            return fallback;
        }

        public static string GetEffectiveDriveLetter()
        {
            return NormalizeDriveLetter(Program.Settings != null ? Program.Settings.vault_drive_letter : "P");
        }

        public static string GetDriveRoot()
        {
            return GetEffectiveDriveLetter() + ":\\";
        }

        public static string GetSubstTarget(string letter)
        {
            letter = NormalizeDriveLetter(letter);
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                uint len = QueryDosDevice(letter + ":", sb, sb.Capacity);
                if (len == 0) return "";
                string raw = sb.ToString();
                if (raw.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
                {
                    return raw.Substring(4).TrimEnd('\\');
                }
            }
            catch { }
            return "";
        }

        public static bool IsSubstDrive(string letter)
        {
            return !string.IsNullOrEmpty(GetSubstTarget(letter));
        }

        public static bool IsVaultMountedAt(string letter, string vaultPath)
        {
            letter = NormalizeDriveLetter(letter);
            if (string.IsNullOrWhiteSpace(vaultPath)) return false;
            string expected = "";
            try { expected = Path.GetFullPath(vaultPath).TrimEnd('\\'); } catch { expected = vaultPath.TrimEnd('\\'); }
            string target = GetSubstTarget(letter);
            if (!string.IsNullOrEmpty(target))
            {
                return string.Equals(target.TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        public static bool IsDriveLetterInUseByOther(string letter, string expectedVaultPath)
        {
            letter = NormalizeDriveLetter(letter);
            string target = GetSubstTarget(letter);
            if (!string.IsNullOrEmpty(target))
            {
                string expected = "";
                try { expected = Path.GetFullPath(expectedVaultPath).TrimEnd('\\'); } catch { expected = expectedVaultPath.TrimEnd('\\'); }
                return !string.Equals(target.TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase);
            }
            try
            {
                if (Directory.Exists(letter + ":\\")) return true;
                StringBuilder sb = new StringBuilder(1024);
                if (QueryDosDevice(letter + ":", sb, sb.Capacity) > 0) return true;
            }
            catch { }
            return false;
        }

        public static List<string> GetAvailableDriveLetters(string currentLetter)
        {
            string cur = NormalizeDriveLetter(currentLetter);
            string curVault = GetEffectiveVaultPath();
            List<string> preferred = new List<string>(new string[] { "P", "O", "Q", "V", "W", "R", "S", "T", "U", "X", "Y", "Z", "M", "N", "L", "K" });
            List<string> result = new List<string>();
            for (int i = 0; i < preferred.Count; i++)
            {
                string l = preferred[i];
                if (string.Equals(l, cur, StringComparison.OrdinalIgnoreCase) || !IsDriveLetterInUseByOther(l, curVault))
                {
                    result.Add(l);
                }
            }
            if (!result.Contains(cur)) result.Insert(0, cur);
            return result;
        }

        public static bool IsIndependentPersistenceEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(IndependentRunKeyName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch { return false; }
        }

        public static bool IsSystemWideDosDeviceEnabled(string letter, string vaultPath)
        {
            letter = NormalizeDriveLetter(letter);
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(DosDevicesRegPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(letter + ":");
                    if (val == null) return false;
                    string s = val.ToString();
                    string expected = @"\??\" + Path.GetFullPath(vaultPath).TrimEnd('\\');
                    return string.Equals(s.TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        private static string GetMetaDir(string vaultPath) { return Path.Combine(vaultPath, ".vault"); }
        private static string GetThumbsDir(string vaultPath) { return Path.Combine(vaultPath, ".vault", "thumbs"); }
        private static string GetTempDir(string vaultPath) { return Path.Combine(vaultPath, ".vault", "tmp"); }
        private static string GetTrashDir(string vaultPath) { return Path.Combine(vaultPath, ".vault", "trash"); }
        private static string GetOpsFile(string vaultPath) { return Path.Combine(vaultPath, ".vault", "sync_ops.json"); }
        private static string GetIndexFile(string vaultPath) { return Path.Combine(vaultPath, ".vault", "index.json"); }
        private static string GetCatalogJsFile(string vaultPath) { return Path.Combine(vaultPath, ".vault", "catalog.js"); }
        private static string GetConfigFile(string vaultPath) { return Path.Combine(vaultPath, ".vault", "config.json"); }
        private static string GetMountVbsFile(string vaultPath) { return Path.Combine(vaultPath, ".vault", "mount_vault.vbs"); }
        private static string GetGalleryFile(string vaultPath) { return Path.Combine(vaultPath, "Gallery.html"); }
        private static string GetReadmeFile(string vaultPath) { return Path.Combine(vaultPath, "README.txt"); }
        private static string GetTimelineDir(string vaultPath) { return Path.Combine(vaultPath, "Timeline"); }
        private static string GetAlbumsDir(string vaultPath) { return Path.Combine(vaultPath, "Albums"); }
        private static string GetRecentDir(string vaultPath) { return Path.Combine(vaultPath, "Recent"); }
        private static string GetVideosDir(string vaultPath) { return Path.Combine(vaultPath, "Videos"); }
        private static string GetInboxDir(string vaultPath) { return Path.Combine(vaultPath, "Inbox"); }

        public static void EnsureVaultStructure(string vaultPath)
        {
            Directory.CreateDirectory(vaultPath);
            string metaDir = GetMetaDir(vaultPath);
            Directory.CreateDirectory(metaDir);
            Directory.CreateDirectory(GetThumbsDir(vaultPath));
            Directory.CreateDirectory(GetTempDir(vaultPath));
            Directory.CreateDirectory(GetTimelineDir(vaultPath));
            Directory.CreateDirectory(GetAlbumsDir(vaultPath));
            Directory.CreateDirectory(GetRecentDir(vaultPath));
            Directory.CreateDirectory(GetVideosDir(vaultPath));
            Directory.CreateDirectory(GetInboxDir(vaultPath));

            try
            {
                DirectoryInfo di = new DirectoryInfo(metaDir);
                di.Attributes = di.Attributes | FileAttributes.Hidden;
            }
            catch { }

            WriteVaultReadme(vaultPath);
            WriteGalleryHtmlShell(vaultPath);
            WriteCatalogJs(vaultPath);
            WriteAutorunLabel(vaultPath);
        }

        private static void WriteVaultReadme(string vaultPath)
        {
            try
            {
                string letter = GetEffectiveDriveLetter();
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Phone Photos Vault (" + letter + ":\\)");
                sb.AppendLine("========================================");
                sb.AppendLine("");
                sb.AppendLine("This drive stores your synced phone photos and videos locally on your PC.");
                sb.AppendLine("It is completely INDEPENDENT of the PC Controller application:");
                sb.AppendLine("  - Uninstalling PC Controller will NEVER delete your photos or unlink " + letter + ":\\");
                sb.AppendLine("  - Every photo works completely offline without connecting your phone.");
                sb.AppendLine("");
                sb.AppendLine("Structure:");
                sb.AppendLine("  Gallery.html  -> Double-click to browse like Google Photos (offline, fast!)");
                sb.AppendLine("  Timeline\\     -> Master files organized by Year \\ Month (EXIF date taken)");
                sb.AppendLine("  Albums\\       -> Zero-space NTFS hard links grouped by phone album");
                sb.AppendLine("  Recent\\       -> Zero-space hard links to your latest 120 photos/videos");
                sb.AppendLine("  Videos\\       -> Zero-space hard links to videos grouped by Year \\ Month");
                sb.AppendLine("  Inbox\\        -> Drop any PC photo here and click 'Rebuild & Organize' in app");
                sb.AppendLine("");
                sb.AppendLine("Real Folder Path: " + vaultPath);
                sb.AppendLine("Created by PC Controller v" + AppPaths.Version);
                string rp = GetReadmeFile(vaultPath);
                if (!File.Exists(rp)) File.WriteAllText(rp, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        private static void WriteAutorunLabel(string vaultPath)
        {
            try
            {
                string p = Path.Combine(vaultPath, "autorun.inf");
                string content = "[autorun]\r\nlabel=Phone Photos\r\n";
                File.WriteAllText(p, content, Encoding.ASCII);
                try { File.SetAttributes(p, FileAttributes.Hidden | FileAttributes.System); } catch { }
            }
            catch { }
        }

        private static void WriteExplorerDriveLabel(string letter, string label)
        {
            letter = NormalizeDriveLetter(letter);
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\DriveIcons\" + letter + @"\DefaultLabel"))
                {
                    if (k != null) k.SetValue("", label, RegistryValueKind.String);
                }
            }
            catch { }
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\DriveIcons\" + letter + @"\DefaultIcon"))
                {
                    if (k != null) k.SetValue("", @"%SystemRoot%\System32\imageres.dll,-1008", RegistryValueKind.ExpandString);
                }
            }
            catch { }
        }

        private static void WriteIndependentMountScript(string letter, string vaultPath)
        {
            letter = NormalizeDriveLetter(letter);
            string full = Path.GetFullPath(vaultPath).TrimEnd('\\');
            string vbsPath = GetMountVbsFile(full);
            string escapedPath = full.Replace("\"", "\"\"");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Option Explicit");
            sb.AppendLine("Dim sh, fso, target");
            sb.AppendLine("Set fso = CreateObject(\"Scripting.FileSystemObject\")");
            sb.AppendLine("target = \"" + escapedPath + "\"");
            sb.AppendLine("If fso.FolderExists(target) And Not fso.DriveExists(\"" + letter + ":\") Then");
            sb.AppendLine("  Set sh = CreateObject(\"WScript.Shell\")");
            sb.AppendLine("  sh.Run \"subst.exe " + letter + ": \"\"\" & target & \"\"\"\", 0, True");
            sb.AppendLine("End If");
            File.WriteAllText(vbsPath, sb.ToString(), Encoding.ASCII);

            string cfgPath = GetConfigFile(full);
            Dictionary<string, object> cfg = new Dictionary<string, object>();
            cfg["drive_letter"] = letter;
            cfg["vault_path"] = full;
            cfg["label"] = "Phone Photos";
            cfg["updated_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            JavaScriptSerializer ser = new JavaScriptSerializer();
            File.WriteAllText(cfgPath, ser.Serialize(cfg), Encoding.UTF8);
        }

        private static void SetIndependentRunPersistence(bool enabled, string letter, string vaultPath)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return;
                    if (enabled)
                    {
                        WriteIndependentMountScript(letter, vaultPath);
                        string vbs = GetMountVbsFile(Path.GetFullPath(vaultPath));
                        key.SetValue(IndependentRunKeyName, "wscript.exe //B //NoLogo \"" + vbs + "\"", RegistryValueKind.String);
                    }
                    else
                    {
                        try { key.DeleteValue(IndependentRunKeyName, false); } catch { }
                    }
                }
            }
            catch { }
        }

        private static bool RunSubst(string args, out string stderr)
        {
            stderr = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("subst.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) { stderr = "Failed to launch subst.exe"; return false; }
                    string err = p.StandardError.ReadToEnd();
                    string outp = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(8000);
                    if (p.ExitCode != 0)
                    {
                        stderr = !string.IsNullOrWhiteSpace(err) ? err.Trim() : outp.Trim();
                        if (string.IsNullOrEmpty(stderr)) stderr = "subst exited with code " + p.ExitCode;
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                stderr = ex.Message;
                return false;
            }
        }

        private static void NotifyShellDriveChanged()
        {
            try { SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); } catch { }
        }

        public static void EnsureMountedOnStartup()
        {
            try
            {
                if (Program.Settings == null || !Program.Settings.vault_enabled) return;
                string letter = GetEffectiveDriveLetter();
                string vaultPath = GetEffectiveVaultPath();
                if (!Directory.Exists(vaultPath))
                {
                    try { Directory.CreateDirectory(vaultPath); } catch { return; }
                }
                EnsureIndexLoaded(vaultPath);
                try
                {
                    WriteCatalogJs(vaultPath);
                    WriteGalleryHtmlShell(vaultPath);
                }
                catch { }
                if (!IsVaultMountedAt(letter, vaultPath))
                {
                    string err;
                    EnableDrive(letter, vaultPath, Program.Settings.vault_persist_on_boot, out err);
                }
                else
                {
                    WriteExplorerDriveLabel(letter, "Phone Photos");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Info("Vault", "Startup mount check failed: " + ex.Message);
            }
        }

        public static bool EnableDrive(string letter, string vaultPath, bool persistOnBoot, out string error)
        {
            error = "";
            letter = NormalizeDriveLetter(letter);
            if (string.IsNullOrWhiteSpace(vaultPath))
            {
                vaultPath = GetSuggestedDefaultVaultPath();
            }

            string fullPath;
            try { fullPath = Path.GetFullPath(vaultPath).TrimEnd('\\'); }
            catch (Exception ex) { error = "Invalid folder path: " + ex.Message; return false; }

            if (fullPath.Length <= 2 && fullPath.EndsWith(":"))
            {
                error = "Please pick a dedicated folder (e.g. D:\\PhonePhotosVault) instead of a whole drive root.";
                return false;
            }

            string appDir = "";
            try { appDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\'); } catch { }
            if (!string.IsNullOrEmpty(appDir) && fullPath.StartsWith(appDir, StringComparison.OrdinalIgnoreCase))
            {
                error = "Choose a folder outside the PC Controller installation directory so uninstalling never removes your photos.";
                return false;
            }

            try
            {
                EnsureVaultStructure(fullPath);
            }
            catch (Exception ex)
            {
                error = "Could not create vault folder: " + ex.Message;
                return false;
            }

            if (IsDriveLetterInUseByOther(letter, fullPath))
            {
                string otherTarget = GetSubstTarget(letter);
                error = !string.IsNullOrEmpty(otherTarget)
                    ? string.Format("Drive {0}: is already mapped to {1}. Pick another letter.", letter, otherTarget)
                    : string.Format("Drive {0}: is already in use by Windows. Pick another letter.", letter);
                return false;
            }

            if (!IsVaultMountedAt(letter, fullPath))
            {
                string substErr;
                if (!RunSubst(string.Format("{0}: \"{1}\"", letter, fullPath), out substErr))
                {
                    error = string.Format("Failed to mount {0}: ({1})", letter, substErr);
                    return false;
                }
            }

            WriteExplorerDriveLabel(letter, "Phone Photos");
            SetIndependentRunPersistence(persistOnBoot, letter, fullPath);
            NotifyShellDriveChanged();

            string oldLetter = Program.Settings.vault_drive_letter;
            if (!string.IsNullOrEmpty(oldLetter) && !string.Equals(oldLetter, letter, StringComparison.OrdinalIgnoreCase) &&
                IsVaultMountedAt(oldLetter, Program.Settings.vault_path))
            {
                string ignored;
                RunSubst(oldLetter + ": /D", out ignored);
            }

            Program.Settings.vault_enabled = true;
            Program.Settings.vault_drive_letter = letter;
            Program.Settings.vault_path = fullPath;
            Program.Settings.vault_persist_on_boot = persistOnBoot;
            Program.Settings.Save();

            lock (VaultLock)
            {
                EnsureIndexLoadedLocked(fullPath);
            }

            AppLogger.Info("Vault", string.Format("Mounted Phone Photos Vault at {0}:\\ -> {1} (persist={2})", letter, fullPath, persistOnBoot));
            RaiseChanged();
            return true;
        }

        public static bool DisableDrive(bool removeBootPersistence, out string error)
        {
            error = "";
            string letter = GetEffectiveDriveLetter();
            string vaultPath = GetEffectiveVaultPath();

            if (IsVaultMountedAt(letter, vaultPath))
            {
                string substErr;
                if (!RunSubst(letter + ": /D", out substErr))
                {
                    error = "Could not unmount " + letter + ": (" + substErr + ")";
                    return false;
                }
            }

            if (removeBootPersistence)
            {
                SetIndependentRunPersistence(false, letter, vaultPath);
            }

            NotifyShellDriveChanged();
            Program.Settings.vault_enabled = false;
            if (removeBootPersistence) Program.Settings.vault_persist_on_boot = false;
            Program.Settings.Save();

            AppLogger.Info("Vault", string.Format("Unmounted {0}:\\ (all photos kept safely in {1})", letter, vaultPath));
            RaiseChanged();
            return true;
        }

        public static bool EnableSystemWideDosDevice(out string error)
        {
            error = "";
            string letter = GetEffectiveDriveLetter();
            string vaultPath = Path.GetFullPath(GetEffectiveVaultPath()).TrimEnd('\\');
            try
            {
                string targetVal = @"\??\" + vaultPath;
                string ps = string.Format(
                    "$ErrorActionPreference='Stop'; " +
                    "Set-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\DOS Devices' -Name '{0}:' -Value '{1}' -Type String; " +
                    "New-Item -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\DriveIcons\\{0}\\DefaultLabel' -Force | Out-Null; " +
                    "Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\DriveIcons\\{0}\\DefaultLabel' -Name '(default)' -Value 'Phone Photos' -Type String; " +
                    "New-Item -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\DriveIcons\\{0}\\DefaultIcon' -Force | Out-Null; " +
                    "Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\DriveIcons\\{0}\\DefaultIcon' -Name '(default)' -Value '%SystemRoot%\\System32\\imageres.dll,-1008' -Type ExpandString",
                    letter, targetVal.Replace("'", "''"));

                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"");
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) { error = "Elevation cancelled."; return false; }
                    p.WaitForExit(20000);
                    if (p.ExitCode != 0)
                    {
                        error = "Administrator command returned code " + p.ExitCode;
                        return false;
                    }
                }
                AppLogger.Info("Vault", string.Format("Registered system-wide DOS device {0}: -> {1}", letter, targetVal));
                RaiseChanged();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static void SetPersistOnBoot(bool enabled)
        {
            string letter = GetEffectiveDriveLetter();
            string vaultPath = GetEffectiveVaultPath();
            Program.Settings.vault_persist_on_boot = enabled;
            Program.Settings.Save();
            if (Directory.Exists(vaultPath))
            {
                SetIndependentRunPersistence(enabled, letter, vaultPath);
            }
            RaiseChanged();
        }

        private static void EnsureIndexLoaded(string vaultPath)
        {
            lock (VaultLock)
            {
                EnsureIndexLoadedLocked(vaultPath);
            }
        }

        private static void EnsureIndexLoadedLocked(string vaultPath)
        {
            if (string.IsNullOrWhiteSpace(vaultPath)) return;
            string norm = "";
            try { norm = Path.GetFullPath(vaultPath).TrimEnd('\\'); } catch { norm = vaultPath.TrimEnd('\\'); }
            if (string.Equals(_loadedVaultPath, norm, StringComparison.OrdinalIgnoreCase)) return;

            _indexByHash = new Dictionary<string, VaultMediaEntry>(StringComparer.OrdinalIgnoreCase);
            _loadedVaultPath = norm;
            string idxFile = GetIndexFile(norm);
            if (!File.Exists(idxFile)) return;
            try
            {
                string raw = File.ReadAllText(idxFile, Encoding.UTF8);
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 64 * 1024 * 1024;
                System.Collections.ArrayList arr = ser.Deserialize<System.Collections.ArrayList>(raw);
                if (arr != null)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        Dictionary<string, object> d = arr[i] as Dictionary<string, object>;
                        if (d == null) continue;
                        VaultMediaEntry e = VaultMediaEntry.FromDict(d);
                        if (!string.IsNullOrEmpty(e.sha256))
                        {
                            _indexByHash[e.sha256] = e;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Info("Vault", "Index load warning: " + ex.Message);
            }
        }

        private static void SaveIndexLocked(string vaultPath)
        {
            try
            {
                Directory.CreateDirectory(GetMetaDir(vaultPath));
                List<Dictionary<string, object>> list = new List<Dictionary<string, object>>(_indexByHash.Count);
                foreach (VaultMediaEntry e in _indexByHash.Values)
                {
                    list.Add(e.ToDict());
                }
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 64 * 1024 * 1024;
                string json = ser.Serialize(list);
                string tmp = GetIndexFile(vaultPath) + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                string target = GetIndexFile(vaultPath);
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
            }
            catch (Exception ex)
            {
                AppLogger.Info("Vault", "Index save error: " + ex.Message);
            }
        }

        public static List<string> FilterExistingHashes(List<string> candidateHashes)
        {
            List<string> existing = new List<string>();
            if (candidateHashes == null || candidateHashes.Count == 0) return existing;
            string vaultPath = GetEffectiveVaultPath();
            lock (VaultLock)
            {
                EnsureIndexLoadedLocked(vaultPath);
                for (int i = 0; i < candidateHashes.Count; i++)
                {
                    string h = candidateHashes[i];
                    if (string.IsNullOrWhiteSpace(h)) continue;
                    h = h.Trim().ToLowerInvariant();
                    VaultMediaEntry entry;
                    if (_indexByHash.TryGetValue(h, out entry))
                    {
                        string full = Path.Combine(vaultPath, entry.rel_path.Replace('/', '\\'));
                        if (File.Exists(full)) existing.Add(h);
                    }
                }
            }
            return existing;
        }

        public static string CreateTempPartFile(string originalExtension)
        {
            string vaultPath = GetEffectiveVaultPath();
            EnsureVaultStructure(vaultPath);
            string ext = string.IsNullOrWhiteSpace(originalExtension) ? ".bin" : originalExtension;
            if (!ext.StartsWith(".")) ext = "." + ext;
            return Path.Combine(GetTempDir(vaultPath), Guid.NewGuid().ToString("N") + ext + ".part");
        }

        public static VaultMediaEntry IngestFile(
            string tempOrSourceFile,
            bool moveInsteadOfCopy,
            string origName,
            string album,
            string sha256Hex,
            DateTime? hintDateTaken,
            string deviceName,
            bool isVideoHint,
            int hintWidth,
            int hintHeight,
            bool showBatchToast,
            out bool wasDuplicate)
        {
            wasDuplicate = false;
            string vaultPath = GetEffectiveVaultPath();
            EnsureVaultStructure(vaultPath);

            if (string.IsNullOrEmpty(sha256Hex))
            {
                sha256Hex = ComputeSha256(tempOrSourceFile);
            }
            sha256Hex = sha256Hex.Trim().ToLowerInvariant();

            if (string.IsNullOrWhiteSpace(origName)) origName = Path.GetFileName(tempOrSourceFile);
            string ext = Path.GetExtension(origName);
            if (string.IsNullOrEmpty(ext)) ext = Path.GetExtension(tempOrSourceFile);
            if (ext.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) ext = Path.GetExtension(ext.Substring(0, ext.Length - 5));
            if (string.IsNullOrEmpty(ext)) ext = isVideoHint ? ".mp4" : ".jpg";
            ext = ext.ToLowerInvariant();
            bool isVideo = isVideoHint || IsVideoExtension(ext);

            string cleanAlbum = SanitizeAlbumName(album);
            long fileSize = 0;
            try { fileSize = new FileInfo(tempOrSourceFile).Length; } catch { }

            lock (VaultLock)
            {
                EnsureIndexLoadedLocked(vaultPath);
                VaultMediaEntry existing;
                if (_indexByHash.TryGetValue(sha256Hex, out existing))
                {
                    string existingFull = Path.Combine(vaultPath, existing.rel_path.Replace('/', '\\'));
                    if (File.Exists(existingFull))
                    {
                        wasDuplicate = true;
                        if (moveInsteadOfCopy)
                        {
                            try { File.Delete(tempOrSourceFile); } catch { }
                        }
                        if (Program.Settings != null)
                        {
                            Program.Settings.vault_duplicates_skipped++;
                            Program.Settings.Save();
                        }
                        if (showBatchToast) RecordBatchProgress(false, cleanAlbum);
                        return existing;
                    }
                    else
                    {
                        _indexByHash.Remove(sha256Hex);
                    }
                }
            }

            // Extract real EXIF Date, Camera, Orientation & Dimensions for images
            DateTime dateTaken = hintDateTaken.HasValue ? hintDateTaken.Value : DateTime.Now;
            string camera = "";
            int width = hintWidth;
            int height = hintHeight;
            int orientation = 1;
            if (!isVideo)
            {
                ExtractImageMetadata(tempOrSourceFile, ref dateTaken, ref camera, ref width, ref height, ref orientation);
            }
            else if (!hintDateTaken.HasValue)
            {
                try { dateTaken = File.GetLastWriteTime(tempOrSourceFile); } catch { }
            }

            if (dateTaken.Year < 1995 || dateTaken.Year > DateTime.Now.Year + 2)
            {
                dateTaken = DateTime.Now;
            }

            string yearFolder = dateTaken.ToString("yyyy", CultureInfo.InvariantCulture);
            string monthFolder = dateTaken.ToString("yyyy-MM MMM", CultureInfo.InvariantCulture);
            string baseClean = SanitizeBaseFileName(Path.GetFileNameWithoutExtension(origName));
            string stampedName = string.Format("{0}_{1}{2}", dateTaken.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture), baseClean, ext);

            string timelineFolder = Path.Combine(GetTimelineDir(vaultPath), yearFolder, monthFolder);
            Directory.CreateDirectory(timelineFolder);
            string destFull = MakeUniquePath(timelineFolder, stampedName, sha256Hex.Substring(0, 6));

            if (moveInsteadOfCopy)
            {
                try
                {
                    File.Move(tempOrSourceFile, destFull);
                }
                catch
                {
                    File.Copy(tempOrSourceFile, destFull, true);
                    try { File.Delete(tempOrSourceFile); } catch { }
                }
            }
            else
            {
                File.Copy(tempOrSourceFile, destFull, true);
            }

            try
            {
                File.SetLastWriteTime(destFull, dateTaken);
            }
            catch { }

            string relPath = MakeRelativePath(vaultPath, destFull);

            // Generate zero-byte NTFS hard links for Albums & Videos
            TryCreateHardLink(destFull, Path.Combine(GetAlbumsDir(vaultPath), cleanAlbum, Path.GetFileName(destFull)));
            if (isVideo)
            {
                TryCreateHardLink(destFull, Path.Combine(GetVideosDir(vaultPath), yearFolder, monthFolder, Path.GetFileName(destFull)));
            }

            // Generate lightweight thumbnail for Gallery.html
            string thumbRel = "";
            if (!isVideo)
            {
                string thumbName = sha256Hex.Substring(0, Math.Min(16, sha256Hex.Length)) + ".jpg";
                string thumbFull = Path.Combine(GetThumbsDir(vaultPath), thumbName);
                if (GenerateThumbnail(destFull, thumbFull, orientation))
                {
                    thumbRel = ".vault/thumbs/" + thumbName;
                }
            }

            VaultMediaEntry entry = new VaultMediaEntry();
            entry.sha256 = sha256Hex;
            entry.rel_path = relPath;
            entry.orig_name = origName;
            entry.album = cleanAlbum;
            entry.date_taken = dateTaken.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            entry.size_bytes = fileSize;
            entry.width = width;
            entry.height = height;
            entry.camera = camera;
            entry.device_name = deviceName ?? "";
            entry.is_video = isVideo;
            entry.thumb_rel = thumbRel;
            entry.synced_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            lock (VaultLock)
            {
                _indexByHash[sha256Hex] = entry;
                SaveIndexLocked(vaultPath);
                _galleryDirty = true;
            }

            if (Program.Settings != null)
            {
                Program.Settings.vault_last_sync = entry.synced_at;
                Program.Settings.Save();
            }

            ScheduleDebouncedMaintenance(vaultPath);
            if (showBatchToast) RecordBatchProgress(true, cleanAlbum);
            RaiseChanged();
            return entry;
        }

        private static void RecordBatchProgress(bool isNew, string album)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            bool shouldShow = false;
            int nCount, dCount;
            lock (VaultLock)
            {
                if (isNew) _batchNewCount++;
                else _batchDupCount++;
                _batchLastAlbum = album;
                if ((nowTicks - _batchLastToastTicks) >= TimeSpan.TicksPerMillisecond * 600 || _batchNewCount == 1)
                {
                    _batchLastToastTicks = nowTicks;
                    shouldShow = true;
                }
                nCount = _batchNewCount;
                dCount = _batchDupCount;
                if (_batchFinishTimer == null)
                {
                    _batchFinishTimer = new System.Threading.Timer(OnBatchIdleFinished, null, 3800, Timeout.Infinite);
                }
                else
                {
                    _batchFinishTimer.Change(3800, Timeout.Infinite);
                }
            }

            if (shouldShow && nCount > 0)
            {
                string sub = string.Format("{0} new saved to {1}:\\  •  {2}", nCount, GetEffectiveDriveLetter(), _batchLastAlbum);
                if (dCount > 0) sub += string.Format("  ({0} skipped)", dCount);
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "vault_sync_batch",
                    kind = "transfer_in",
                    title = "Photo Vault Syncing",
                    subtitle = sub,
                    badge = GetEffectiveDriveLetter() + ":",
                    progress = -2,
                    duration_ms = 0
                });
            }
        }

        private static void OnBatchIdleFinished(object state)
        {
            int nCount, dCount;
            lock (VaultLock)
            {
                nCount = _batchNewCount;
                dCount = _batchDupCount;
                _batchNewCount = 0;
                _batchDupCount = 0;
            }
            if (nCount > 0)
            {
                string sub = dCount > 0
                    ? string.Format("{0} new item(s) organized in {1}:\\  •  {2} duplicate(s) skipped", nCount, GetEffectiveDriveLetter(), dCount)
                    : string.Format("{0} new item(s) organized in {1}:\\Timeline & Albums", nCount, GetEffectiveDriveLetter());
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "vault_sync_batch",
                    kind = "success",
                    title = "Photo Vault Updated",
                    subtitle = sub,
                    badge = "SYNCED",
                    progress = 100,
                    duration_ms = 4500,
                    sound = "received"
                });
            }
        }

        private static void ScheduleDebouncedMaintenance(string vaultPath)
        {
            lock (VaultLock)
            {
                if (_galleryRebuildScheduled) return;
                _galleryRebuildScheduled = true;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(2000);
                try
                {
                    lock (VaultLock)
                    {
                        _galleryRebuildScheduled = false;
                        if (!_galleryDirty) return;
                        _galleryDirty = false;
                    }
                    RefreshRecentHardLinks(vaultPath);
                    WriteCatalogJs(vaultPath);
                    WriteGalleryHtmlShell(vaultPath);
                }
                catch { }
            });
        }

        private static void TryCreateHardLink(string existingCanonical, string linkPath)
        {
            try
            {
                if (!File.Exists(existingCanonical)) return;
                string dir = Path.GetDirectoryName(linkPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(linkPath)) return;
                bool ok = CreateHardLink(linkPath, existingCanonical, IntPtr.Zero);
                if (!ok)
                {
                    _hardLinksSupported = false;
                }
            }
            catch
            {
                _hardLinksSupported = false;
            }
        }

        private static void RefreshRecentHardLinks(string vaultPath)
        {
            try
            {
                string recentDir = GetRecentDir(vaultPath);
                Directory.CreateDirectory(recentDir);
                List<VaultMediaEntry> sorted = GetSortedEntriesCopy(vaultPath);

                HashSet<string> keepNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int limit = Math.Min(RecentMaxItems, sorted.Count);
                for (int i = 0; i < limit; i++)
                {
                    VaultMediaEntry e = sorted[i];
                    string src = Path.Combine(vaultPath, e.rel_path.Replace('/', '\\'));
                    if (!File.Exists(src)) continue;
                    string fn = Path.GetFileName(src);
                    keepNames.Add(fn);
                    TryCreateHardLink(src, Path.Combine(recentDir, fn));
                }

                // Prune older links from Recent\ ONLY (never touches Timeline\!)
                string[] existing = Directory.GetFiles(recentDir);
                for (int i = 0; i < existing.Length; i++)
                {
                    string fn = Path.GetFileName(existing[i]);
                    if (!keepNames.Contains(fn))
                    {
                        try { File.Delete(existing[i]); } catch { }
                    }
                }
            }
            catch { }
        }

        private static List<VaultMediaEntry> GetSortedEntriesCopy(string vaultPath)
        {
            List<VaultMediaEntry> list = new List<VaultMediaEntry>();
            lock (VaultLock)
            {
                EnsureIndexLoadedLocked(vaultPath);
                foreach (VaultMediaEntry e in _indexByHash.Values) list.Add(e);
            }
            list.Sort(delegate(VaultMediaEntry a, VaultMediaEntry b)
            {
                return string.Compare(b.date_taken, a.date_taken, StringComparison.Ordinal);
            });
            return list;
        }

        public static VaultStats GetStats()
        {
            VaultStats st = new VaultStats();
            st.DriveLetter = GetEffectiveDriveLetter();
            st.VaultPath = GetEffectiveVaultPath();
            st.Enabled = Program.Settings != null && Program.Settings.vault_enabled;
            st.IsMounted = IsVaultMountedAt(st.DriveLetter, st.VaultPath);
            st.PersistEnabled = IsIndependentPersistenceEnabled();
            st.IsSystemWidePersistent = IsSystemWideDosDeviceEnabled(st.DriveLetter, st.VaultPath);
            st.HardLinksSupported = _hardLinksSupported;
            st.DuplicatesSkipped = Program.Settings != null ? Program.Settings.vault_duplicates_skipped : 0;
            st.LastSync = Program.Settings != null ? Program.Settings.vault_last_sync : "";

            try
            {
                if (Directory.Exists(st.VaultPath))
                {
                    string root = Path.GetPathRoot(Path.GetFullPath(st.VaultPath));
                    if (!string.IsNullOrEmpty(root))
                    {
                        DriveInfo di = new DriveInfo(root);
                        if (di.IsReady)
                        {
                            st.FreeBytes = di.AvailableFreeSpace;
                            st.DiskTotalBytes = di.TotalSize;
                        }
                    }
                }
            }
            catch { }

            Dictionary<string, int> albumCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            List<VaultMediaEntry> sorted = new List<VaultMediaEntry>();
            lock (VaultLock)
            {
                if (Directory.Exists(st.VaultPath))
                {
                    EnsureIndexLoadedLocked(st.VaultPath);
                    foreach (VaultMediaEntry e in _indexByHash.Values)
                    {
                        if (e.is_video) st.VideoCount++;
                        else st.PhotoCount++;
                        st.TotalBytes += e.size_bytes;
                        string al = string.IsNullOrEmpty(e.album) ? "General" : e.album;
                        int cur;
                        albumCounts.TryGetValue(al, out cur);
                        albumCounts[al] = cur + 1;
                        sorted.Add(e);
                    }
                }
            }

            sorted.Sort(delegate(VaultMediaEntry a, VaultMediaEntry b)
            {
                return string.Compare(b.date_taken, a.date_taken, StringComparison.Ordinal);
            });
            for (int i = 0; i < sorted.Count && i < 12; i++) st.RecentItems.Add(sorted[i]);

            foreach (KeyValuePair<string, int> kv in albumCounts)
            {
                st.Albums.Add(kv);
            }
            st.Albums.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
            {
                return b.Value.CompareTo(a.Value);
            });
            return st;
        }

        public static void ImportFolderAsync(string sourceFolder, Action<int, int, string> onProgress, Action<int, int> onDone)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                int added = 0;
                int skipped = 0;
                try
                {
                    if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
                    {
                        if (onDone != null) onDone(0, 0);
                        return;
                    }
                    string[] allFiles = Directory.GetFiles(sourceFolder, "*.*", SearchOption.AllDirectories);
                    List<string> media = new List<string>();
                    for (int i = 0; i < allFiles.Length; i++)
                    {
                        if (IsSupportedMediaFile(allFiles[i])) media.Add(allFiles[i]);
                    }
                    string rootTrim = Path.GetFullPath(sourceFolder).TrimEnd('\\');
                    string rootName = SanitizeAlbumName(Path.GetFileName(rootTrim));
                    if (string.IsNullOrEmpty(rootName)) rootName = "Imported";

                    for (int i = 0; i < media.Count; i++)
                    {
                        string fp = media[i];
                        string album = rootName;
                        try
                        {
                            string dir = Path.GetDirectoryName(Path.GetFullPath(fp));
                            if (!string.IsNullOrEmpty(dir) && dir.Length > rootTrim.Length + 1)
                            {
                                string sub = dir.Substring(rootTrim.Length + 1);
                                string[] parts = sub.Split(new char[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length > 0) album = SanitizeAlbumName(parts[parts.Length - 1]);
                            }
                        }
                        catch { }

                        bool dup;
                        IngestFile(fp, false, Path.GetFileName(fp), album, "", null, "PC Import", IsVideoExtension(Path.GetExtension(fp)), 0, 0, false, out dup);
                        if (dup) skipped++;
                        else added++;
                        if (onProgress != null && (i % 3 == 0 || i == media.Count - 1))
                        {
                            onProgress(i + 1, media.Count, Path.GetFileName(fp));
                        }
                    }

                    string vaultPath = GetEffectiveVaultPath();
                    RefreshRecentHardLinks(vaultPath);
                    WriteCatalogJs(vaultPath);
                    WriteGalleryHtmlShell(vaultPath);
                }
                catch (Exception ex)
                {
                    AppLogger.Info("Vault", "Folder import error: " + ex.Message);
                }
                RaiseChanged();
                if (onDone != null) onDone(added, skipped);
            });
        }

        public static void RebuildAndOrganizeAsync(Action<string> onStatus, Action<VaultStats> onDone)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string vaultPath = GetEffectiveVaultPath();
                    EnsureVaultStructure(vaultPath);

                    // 1. Ingest loose files placed inside P:\Inbox\
                    if (onStatus != null) onStatus("Scanning Inbox folder...");
                    string inbox = GetInboxDir(vaultPath);
                    if (Directory.Exists(inbox))
                    {
                        string[] inboxFiles = Directory.GetFiles(inbox, "*.*", SearchOption.AllDirectories);
                        for (int i = 0; i < inboxFiles.Length; i++)
                        {
                            string fp = inboxFiles[i];
                            if (!IsSupportedMediaFile(fp)) continue;
                            string album = "Inbox";
                            string dir = Path.GetDirectoryName(fp);
                            if (!string.IsNullOrEmpty(dir) && !string.Equals(dir.TrimEnd('\\'), inbox.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            {
                                album = SanitizeAlbumName(Path.GetFileName(dir));
                            }
                            bool dup;
                            IngestFile(fp, true, Path.GetFileName(fp), album, "", null, "Vault Inbox", IsVideoExtension(Path.GetExtension(fp)), 0, 0, false, out dup);
                        }
                    }

                    // 2. Clean dead entries & repair missing hard links / thumbnails
                    if (onStatus != null) onStatus("Verifying index, hard links & thumbnails...");
                    List<string> toRemove = new List<string>();
                    List<VaultMediaEntry> allEntries = new List<VaultMediaEntry>();
                    lock (VaultLock)
                    {
                        EnsureIndexLoadedLocked(vaultPath);
                        foreach (KeyValuePair<string, VaultMediaEntry> kv in _indexByHash)
                        {
                            string full = Path.Combine(vaultPath, kv.Value.rel_path.Replace('/', '\\'));
                            if (!File.Exists(full)) toRemove.Add(kv.Key);
                            else allEntries.Add(kv.Value);
                        }
                        for (int i = 0; i < toRemove.Count; i++) _indexByHash.Remove(toRemove[i]);
                    }

                    for (int i = 0; i < allEntries.Count; i++)
                    {
                        VaultMediaEntry e = allEntries[i];
                        string full = Path.Combine(vaultPath, e.rel_path.Replace('/', '\\'));
                        string album = SanitizeAlbumName(e.album);
                        TryCreateHardLink(full, Path.Combine(GetAlbumsDir(vaultPath), album, Path.GetFileName(full)));
                        if (e.is_video)
                        {
                            DateTime dt;
                            if (DateTime.TryParse(e.date_taken, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                            {
                                TryCreateHardLink(full, Path.Combine(GetVideosDir(vaultPath), dt.ToString("yyyy", CultureInfo.InvariantCulture), dt.ToString("yyyy-MM MMM", CultureInfo.InvariantCulture), Path.GetFileName(full)));
                            }
                        }
                        else if (string.IsNullOrEmpty(e.thumb_rel) || !File.Exists(Path.Combine(vaultPath, e.thumb_rel.Replace('/', '\\'))))
                        {
                            string thumbName = e.sha256.Substring(0, Math.Min(16, e.sha256.Length)) + ".jpg";
                            string thumbFull = Path.Combine(GetThumbsDir(vaultPath), thumbName);
                            if (GenerateThumbnail(full, thumbFull, 1))
                            {
                                e.thumb_rel = ".vault/thumbs/" + thumbName;
                            }
                        }
                    }

                    lock (VaultLock) { SaveIndexLocked(vaultPath); }
                    if (onStatus != null) onStatus("Updating Recent links & Gallery.html...");
                    RefreshRecentHardLinks(vaultPath);
                    WriteCatalogJs(vaultPath);
                    WriteGalleryHtmlShell(vaultPath);
                    WriteAutorunLabel(vaultPath);
                    WriteExplorerDriveLabel(GetEffectiveDriveLetter(), "Phone Photos");
                    AppLogger.Info("Vault", string.Format("Rebuilt vault: {0} item(s), {1} dead entry(ies) pruned", allEntries.Count, toRemove.Count));
                }
                catch (Exception ex)
                {
                    AppLogger.Info("Vault", "Rebuild error: " + ex.Message);
                }
                RaiseChanged();
                if (onDone != null) onDone(GetStats());
            });
        }

        public static void OpenDriveInExplorer()
        {
            try
            {
                string target = IsVaultMountedAt(GetEffectiveDriveLetter(), GetEffectiveVaultPath())
                    ? GetDriveRoot()
                    : GetEffectiveVaultPath();
                if (!Directory.Exists(target)) EnsureVaultStructure(GetEffectiveVaultPath());
                Process.Start("explorer.exe", "\"" + target + "\"");
            }
            catch { }
        }

        public static void OpenSmartGallery()
        {
            try
            {
                string vaultPath = GetEffectiveVaultPath();
                EnsureVaultStructure(vaultPath);
                WriteCatalogJs(vaultPath);
                WriteGalleryHtmlShell(vaultPath);
                string root = IsVaultMountedAt(GetEffectiveDriveLetter(), vaultPath) ? GetDriveRoot() : vaultPath;
                string gPath = Path.Combine(root, "Gallery.html");
                Process.Start(gPath);
            }
            catch (Exception ex)
            {
                AppLogger.Info("Vault", "Failed to open Gallery: " + ex.Message);
            }
        }

        private static void EnsureOpsLoadedLocked(string vaultPath)
        {
            if (string.Equals(_loadedOpsVaultPath, vaultPath, StringComparison.OrdinalIgnoreCase)) return;
            _syncOps = new List<VaultSyncOp>();
            _nextOpSeq = 1;
            _loadedOpsVaultPath = vaultPath;
            try
            {
                string file = GetOpsFile(vaultPath);
                if (File.Exists(file))
                {
                    string raw = File.ReadAllText(file, Encoding.UTF8);
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    ser.MaxJsonLength = 32 * 1024 * 1024;
                    List<Dictionary<string, object>> arr = ser.Deserialize<List<Dictionary<string, object>>>(raw);
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Count; i++)
                        {
                            VaultSyncOp op = VaultSyncOp.FromDict(arr[i]);
                            if (!string.IsNullOrEmpty(op.op_id) && !string.IsNullOrEmpty(op.type))
                            {
                                _syncOps.Add(op);
                                if (op.seq >= _nextOpSeq) _nextOpSeq = op.seq + 1;
                                if (op.status == "pending" && op.seq > _opsVersion) _opsVersion = op.seq;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static void SaveOpsLocked(string vaultPath)
        {
            try
            {
                Directory.CreateDirectory(GetMetaDir(vaultPath));
                // Keep all pending ops plus latest 200 completed ops
                if (_syncOps.Count > 400)
                {
                    List<VaultSyncOp> pending = new List<VaultSyncOp>();
                    List<VaultSyncOp> finished = new List<VaultSyncOp>();
                    for (int i = 0; i < _syncOps.Count; i++)
                    {
                        if (_syncOps[i].status == "pending") pending.Add(_syncOps[i]);
                        else finished.Add(_syncOps[i]);
                    }
                    int keepDone = Math.Max(0, 200);
                    if (finished.Count > keepDone) finished.RemoveRange(0, finished.Count - keepDone);
                    _syncOps.Clear();
                    _syncOps.AddRange(finished);
                    _syncOps.AddRange(pending);
                }
                List<Dictionary<string, object>> list = new List<Dictionary<string, object>>(_syncOps.Count);
                for (int i = 0; i < _syncOps.Count; i++) list.Add(_syncOps[i].ToDict());
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 32 * 1024 * 1024;
                string tmp = GetOpsFile(vaultPath) + ".tmp";
                File.WriteAllText(tmp, ser.Serialize(list), Encoding.UTF8);
                string dest = GetOpsFile(vaultPath);
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
            }
            catch (Exception ex)
            {
                AppLogger.Info("Vault", "Save sync_ops failed: " + ex.Message);
            }
        }

        public static VaultSyncOp EnqueueSyncOp(string type, VaultMediaEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.sha256)) return null;
            string vaultPath = GetEffectiveVaultPath();
            VaultSyncOp op = new VaultSyncOp();
            lock (VaultLock)
            {
                EnsureOpsLoadedLocked(vaultPath);
                // Cancel redundant pending opposite ops for the same SHA-256
                for (int i = _syncOps.Count - 1; i >= 0; i--)
                {
                    VaultSyncOp ex = _syncOps[i];
                    if (ex.status == "pending" && string.Equals(ex.sha256, entry.sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (type == "delete" && ex.type == "add") _syncOps.RemoveAt(i);
                        else if (type == "delete" && ex.type == "delete") return ex;
                        else if (type == "add" && ex.type == "add") return ex;
                    }
                }
                op.seq = _nextOpSeq++;
                _opsVersion = Math.Max(_opsVersion + 1, op.seq);
                op.op_id = Guid.NewGuid().ToString("N").Substring(0, 12);
                op.type = type;
                op.sha256 = entry.sha256;
                op.orig_name = entry.orig_name;
                op.album = string.IsNullOrEmpty(entry.album) ? "From PC" : entry.album;
                op.rel_path = entry.rel_path;
                op.is_video = entry.is_video;
                op.size_bytes = entry.size_bytes;
                op.status = "pending";
                op.created_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                _syncOps.Add(op);
                _opsVersion++;
                SaveOpsLocked(vaultPath);
            }
            OutboxManager.WakeWaiters();
            RaiseChanged();
            return op;
        }

        public static long GetOpsVersion()
        {
            string vaultPath = GetEffectiveVaultPath();
            lock (VaultLock)
            {
                EnsureOpsLoadedLocked(vaultPath);
                return _opsVersion;
            }
        }

        public static int GetPendingOpsCount()
        {
            string vaultPath = GetEffectiveVaultPath();
            lock (VaultLock)
            {
                EnsureOpsLoadedLocked(vaultPath);
                int c = 0;
                for (int i = 0; i < _syncOps.Count; i++) if (_syncOps[i].status == "pending") c++;
                return c;
            }
        }

        public static List<Dictionary<string, object>> GetPendingOpsDicts()
        {
            string vaultPath = GetEffectiveVaultPath();
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            lock (VaultLock)
            {
                EnsureOpsLoadedLocked(vaultPath);
                for (int i = 0; i < _syncOps.Count; i++)
                {
                    if (_syncOps[i].status == "pending") list.Add(_syncOps[i].ToDict());
                }
            }
            return list;
        }

        public static bool AckSyncOp(string opId, string status)
        {
            if (string.IsNullOrEmpty(opId)) return false;
            string vaultPath = GetEffectiveVaultPath();
            bool found = false;
            lock (VaultLock)
            {
                EnsureOpsLoadedLocked(vaultPath);
                for (int i = 0; i < _syncOps.Count; i++)
                {
                    if (_syncOps[i].op_id == opId)
                    {
                        _syncOps[i].status = string.IsNullOrEmpty(status) ? "done" : status;
                        found = true;
                        break;
                    }
                }
                if (found)
                {
                    _opsVersion++;
                    SaveOpsLocked(vaultPath);
                }
            }
            if (found)
            {
                OutboxManager.WakeWaiters();
                RaiseChanged();
            }
            return found;
        }

        public static VaultMediaEntry GetEntryBySha256(string sha256)
        {
            if (string.IsNullOrEmpty(sha256)) return null;
            string vaultPath = GetEffectiveVaultPath();
            lock (VaultLock)
            {
                EnsureIndexLoadedLocked(vaultPath);
                VaultMediaEntry exact;
                if (_indexByHash.TryGetValue(sha256, out exact)) return exact;
                foreach (KeyValuePair<string, VaultMediaEntry> kv in _indexByHash)
                {
                    if (kv.Key.StartsWith(sha256, StringComparison.OrdinalIgnoreCase)) return kv.Value;
                }
            }
            return null;
        }

        public static string ResolveEntryFullPath(VaultMediaEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.rel_path)) return null;
            string vaultPath = Path.GetFullPath(GetEffectiveVaultPath()).TrimEnd('\\') + "\\";
            string full = Path.GetFullPath(Path.Combine(vaultPath, entry.rel_path.Replace('/', '\\')));
            if (!full.StartsWith(vaultPath, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }

        public static int GetTrashCount()
        {
            try
            {
                string trash = GetTrashDir(GetEffectiveVaultPath());
                if (!Directory.Exists(trash)) return 0;
                return Directory.GetFiles(trash).Length;
            }
            catch { return 0; }
        }

        public static int EmptyTrash()
        {
            int removed = 0;
            try
            {
                string trash = GetTrashDir(GetEffectiveVaultPath());
                if (!Directory.Exists(trash)) return 0;
                string[] files = Directory.GetFiles(trash);
                for (int i = 0; i < files.Length; i++)
                {
                    try { File.Delete(files[i]); removed++; } catch { }
                }
            }
            catch { }
            return removed;
        }

        public static bool DeleteBySha256(string idOrHash, bool permanent, out string error, out VaultMediaEntry removed)
        {
            error = "";
            removed = null;
            if (string.IsNullOrWhiteSpace(idOrHash)) { error = "Empty ID"; return false; }

            string vaultPath = GetEffectiveVaultPath();
            string vaultRoot = Path.GetFullPath(vaultPath).TrimEnd('\\') + "\\";
            string matchedKey = null;

            lock (VaultLock)
            {
                EnsureIndexLoadedLocked(vaultPath);
                if (_indexByHash.ContainsKey(idOrHash))
                {
                    matchedKey = idOrHash;
                }
                else
                {
                    foreach (KeyValuePair<string, VaultMediaEntry> kv in _indexByHash)
                    {
                        if (kv.Key.StartsWith(idOrHash, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedKey = kv.Key;
                            break;
                        }
                    }
                }
                if (matchedKey == null)
                {
                    error = "Item not found in vault index";
                    return false;
                }
                removed = _indexByHash[matchedKey];
                _indexByHash.Remove(matchedKey);
                SaveIndexLocked(vaultPath);
            }

            try
            {
                if (!string.IsNullOrEmpty(removed.rel_path))
                {
                    string masterFull = Path.GetFullPath(Path.Combine(vaultRoot, removed.rel_path.Replace('/', '\\')));
                    if (masterFull.StartsWith(vaultRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(masterFull))
                    {
                        string fileName = Path.GetFileName(masterFull);
                        if (permanent)
                        {
                            try { File.Delete(masterFull); } catch { }
                        }
                        else
                        {
                            string trashDir = GetTrashDir(vaultPath);
                            Directory.CreateDirectory(trashDir);
                            string destTrash = MakeUniquePath(trashDir, fileName, DateTime.Now.ToString("HHmmss"));
                            try { File.Move(masterFull, destTrash); }
                            catch { try { File.Delete(masterFull); } catch { } }
                        }

                        // Clean up hard links in Albums\, Videos\, and Recent\
                        string cleanAlbum = SanitizeAlbumName(removed.album);
                        try
                        {
                            string albumLink = Path.Combine(GetAlbumsDir(vaultPath), cleanAlbum, fileName);
                            if (File.Exists(albumLink)) File.Delete(albumLink);
                        }
                        catch { }

                        try
                        {
                            string recentLink = Path.Combine(GetRecentDir(vaultPath), fileName);
                            if (File.Exists(recentLink)) File.Delete(recentLink);
                        }
                        catch { }

                        if (removed.is_video)
                        {
                            string[] parts = removed.rel_path.Split('/');
                            if (parts.Length >= 4)
                            {
                                try
                                {
                                    string videoLink = Path.Combine(GetVideosDir(vaultPath), parts[1], parts[2], fileName);
                                    if (File.Exists(videoLink)) File.Delete(videoLink);
                                }
                                catch { }
                            }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(removed.thumb_rel))
                {
                    try
                    {
                        string thumbFull = Path.GetFullPath(Path.Combine(vaultRoot, removed.thumb_rel.Replace('/', '\\')));
                        if (thumbFull.StartsWith(vaultRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(thumbFull))
                            File.Delete(thumbFull);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Info("Vault", "File cleanup warning during delete: " + ex.Message);
            }

            EnqueueSyncOp("delete", removed);
            WriteCatalogJs(vaultPath);
            AppLogger.Info("Vault", string.Format("Deleted '{0}' from PC Vault & queued phone deletion", removed.orig_name));
            return true;
        }

        public static Dictionary<string, object> BuildCatalogItemDict(VaultMediaEntry e)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["p"] = e.rel_path;
            d["t"] = string.IsNullOrEmpty(e.thumb_rel) ? e.rel_path : e.thumb_rel;
            d["n"] = e.orig_name;
            d["a"] = string.IsNullOrEmpty(e.album) ? "General" : e.album;
            d["d"] = e.date_taken;
            d["s"] = e.size_bytes;
            d["w"] = e.width;
            d["h"] = e.height;
            d["c"] = e.camera;
            d["dv"] = e.device_name;
            d["v"] = e.is_video ? 1 : 0;
            d["id"] = e.sha256.Length >= 10 ? e.sha256.Substring(0, 10) : e.sha256;
            d["sha"] = e.sha256;
            return d;
        }

        public static Dictionary<string, object> BuildCatalogPayloadDict(string vaultPath)
        {
            List<VaultMediaEntry> sorted = GetSortedEntriesCopy(vaultPath);
            List<Dictionary<string, object>> items = new List<Dictionary<string, object>>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++) items.Add(BuildCatalogItemDict(sorted[i]));

            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["letter"] = GetEffectiveDriveLetter();
            payload["vaultPath"] = vaultPath;
            payload["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            payload["apiPort"] = Program.Settings != null ? Program.Settings.port : 5050;
            payload["localKey"] = Program.Settings != null ? Program.Settings.GetOrCreateVaultLocalKey() : "";
            payload["pendingOps"] = GetPendingOpsCount();
            payload["trashCount"] = GetTrashCount();
            payload["items"] = items;
            return payload;
        }

        public static void FlushCatalogNow()
        {
            WriteCatalogJs(GetEffectiveVaultPath());
        }

        public static string ComputeSha256(string filePath)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072))
            {
                byte[] hash = sha.ComputeHash(fs);
                return BytesToHex(hash);
            }
        }

        public static string BytesToHex(byte[] bytes)
        {
            StringBuilder sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        private static void ExtractImageMetadata(string filePath, ref DateTime dateTaken, ref string camera, ref int width, ref int height, ref int orientation)
        {
            try
            {
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (Image img = Image.FromStream(fs, false, false))
                {
                    if (width <= 0) width = img.Width;
                    if (height <= 0) height = img.Height;

                    string dtRaw = ReadAsciiProp(img, 0x9003); // DateTimeOriginal
                    if (string.IsNullOrEmpty(dtRaw)) dtRaw = ReadAsciiProp(img, 0x9004); // DateTimeDigitized
                    if (string.IsNullOrEmpty(dtRaw)) dtRaw = ReadAsciiProp(img, 0x0132); // DateTime
                    if (!string.IsNullOrEmpty(dtRaw))
                    {
                        DateTime parsed;
                        if (DateTime.TryParseExact(dtRaw.Trim(), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                        {
                            dateTaken = parsed;
                        }
                    }

                    string make = ReadAsciiProp(img, 0x010F);
                    string model = ReadAsciiProp(img, 0x0110);
                    if (!string.IsNullOrEmpty(model))
                    {
                        if (!string.IsNullOrEmpty(make) && !model.StartsWith(make, StringComparison.OrdinalIgnoreCase))
                            camera = (make + " " + model).Trim();
                        else
                            camera = model.Trim();
                    }

                    try
                    {
                        PropertyItem pi = img.GetPropertyItem(0x0112);
                        if (pi != null && pi.Value != null && pi.Value.Length >= 2)
                        {
                            orientation = BitConverter.ToUInt16(pi.Value, 0);
                        }
                    }
                    catch { }
                }
            }
            catch
            {
                try
                {
                    DateTime lwt = File.GetLastWriteTime(filePath);
                    if (lwt.Year >= 1995 && lwt.Year <= DateTime.Now.Year + 1) dateTaken = lwt;
                }
                catch { }
            }
        }

        private static string ReadAsciiProp(Image img, int propId)
        {
            try
            {
                PropertyItem pi = img.GetPropertyItem(propId);
                if (pi == null || pi.Value == null) return "";
                return Encoding.ASCII.GetString(pi.Value).Trim('\0', ' ', '\r', '\n');
            }
            catch { return ""; }
        }

        private static bool GenerateThumbnail(string srcPath, string thumbPath, int orientation)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(thumbPath));
                using (FileStream fs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (Image src = Image.FromStream(fs, false, true))
                {
                    if (orientation == 1)
                    {
                        try
                        {
                            PropertyItem pi = src.GetPropertyItem(0x0112);
                            if (pi != null && pi.Value != null && pi.Value.Length >= 2)
                                orientation = BitConverter.ToUInt16(pi.Value, 0);
                        }
                        catch { }
                    }

                    RotateFlipType rft = RotateFlipType.RotateNoneFlipNone;
                    if (orientation == 3) rft = RotateFlipType.Rotate180FlipNone;
                    else if (orientation == 6) rft = RotateFlipType.Rotate90FlipNone;
                    else if (orientation == 8) rft = RotateFlipType.Rotate270FlipNone;
                    if (rft != RotateFlipType.RotateNoneFlipNone) src.RotateFlip(rft);

                    int w = src.Width;
                    int h = src.Height;
                    if (w <= 0 || h <= 0) return false;
                    double scale = Math.Min(1.0, ThumbMaxSide / (double)Math.Max(w, h));
                    int tw = Math.Max(1, (int)Math.Round(w * scale));
                    int th = Math.Max(1, (int)Math.Round(h * scale));

                    using (Bitmap bmp = new Bitmap(tw, th))
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(src, 0, 0, tw, th);

                        ImageCodecInfo jpeg = GetJpegCodec();
                        if (jpeg != null)
                        {
                            using (EncoderParameters ep = new EncoderParameters(1))
                            {
                                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
                                bmp.Save(thumbPath, jpeg, ep);
                            }
                        }
                        else
                        {
                            bmp.Save(thumbPath, ImageFormat.Jpeg);
                        }
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static ImageCodecInfo GetJpegCodec()
        {
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid) return codecs[i];
            }
            return null;
        }

        private static string SanitizeAlbumName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "Camera";
            string s = Regex.Replace(raw.Trim(), @"[<>:""/\\|?*\x00-\x1F]+", "_").Trim(' ', '.');
            if (string.IsNullOrEmpty(s)) return "Camera";
            if (s.Length > 48) s = s.Substring(0, 48).Trim();
            return s;
        }

        private static string SanitizeBaseFileName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "PHOTO";
            string s = Regex.Replace(raw.Trim(), @"[<>:""/\\|?*\x00-\x1F]+", "_").Trim(' ', '.');
            s = Regex.Replace(s, @"\s+", "_");
            if (string.IsNullOrEmpty(s)) return "PHOTO";
            if (s.Length > 44) s = s.Substring(0, 44).Trim('_');
            return s;
        }

        private static string MakeUniquePath(string dir, string fileName, string hashTag)
        {
            string candidate = Path.Combine(dir, fileName);
            if (!File.Exists(candidate)) return candidate;
            string b = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            candidate = Path.Combine(dir, string.Format("{0}_{1}{2}", b, hashTag, ext));
            int n = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(dir, string.Format("{0}_{1}_{2}{3}", b, hashTag, n, ext));
                n++;
            }
            return candidate;
        }

        private static string MakeRelativePath(string root, string fullPath)
        {
            string r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            string f = Path.GetFullPath(fullPath);
            if (f.StartsWith(r, StringComparison.OrdinalIgnoreCase))
            {
                return f.Substring(r.Length).Replace('\\', '/');
            }
            return f.Replace('\\', '/');
        }

        private static void WriteCatalogJs(string vaultPath)
        {
            try
            {
                Directory.CreateDirectory(GetMetaDir(vaultPath));
                Dictionary<string, object> payload = BuildCatalogPayloadDict(vaultPath);

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 64 * 1024 * 1024;
                string js = "window.VAULT_CATALOG = " + ser.Serialize(payload) + ";\n";
                string tmp = GetCatalogJsFile(vaultPath) + ".tmp";
                File.WriteAllText(tmp, js, Encoding.UTF8);
                string dest = GetCatalogJsFile(vaultPath);
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
            }
            catch (Exception ex)
            {
                AppLogger.Info("Vault", "Catalog JS write failed: " + ex.Message);
            }
        }

        private static void WriteGalleryHtmlShell(string vaultPath)
        {
            try
            {
                string html = GetGalleryHtmlTemplate();
                File.WriteAllText(GetGalleryFile(vaultPath), html, Encoding.UTF8);
            }
            catch { }
        }

        private static string GetGalleryHtmlTemplate()
        {
            return
@"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>Phone Photos Vault — Live 2-Way Gallery</title>
<style>
:root{--bg:#070b13;--surf:#0f1726;--surf2:#162034;--line:#21304b;--txt:#f1f5f9;--sub:#94a3b8;--mut:#64748b;--acc:#3b82f6;--acc2:#2563eb;--em:#10b981;--cy:#22d3ee;--rd:#f43f5e;--am:#f59e0b;--vi:#8b5cf6;}
*{box-sizing:border-box;margin:0;padding:0;}
body{background:var(--bg);color:var(--txt);font-family:'Segoe UI',system-ui,-apple-system,sans-serif;min-height:100vh;}
header{position:sticky;top:0;z-index:30;background:rgba(7,11,19,.9);backdrop-filter:blur(18px);border-bottom:1px solid var(--line);padding:12px 22px;display:flex;flex-wrap:wrap;gap:12px;align-items:center;justify-content:space-between;}
.brand{display:flex;align-items:center;gap:12px;}
.badge{background:linear-gradient(135deg,var(--acc),var(--cy));color:#fff;font-weight:800;font-size:15px;width:40px;height:40px;border-radius:12px;display:flex;align-items:center;justify-content:center;box-shadow:0 6px 22px rgba(59,130,246,.32);}
.brand h1{font-size:17px;font-weight:700;letter-spacing:-.2px;display:flex;align-items:center;gap:8px;flex-wrap:wrap;}
.brand p{font-size:12px;color:var(--sub);margin-top:2px;}
.sync-pill{display:inline-flex;align-items:center;gap:5px;font-size:11px;font-weight:700;padding:3px 9px;border-radius:999px;border:1px solid var(--line);background:var(--surf);color:var(--sub);vertical-align:middle;}
.sync-pill.live{color:var(--em);border-color:rgba(16,185,129,.45);background:rgba(16,185,129,.12);}
.sync-pill.pending{color:var(--am);border-color:rgba(245,158,11,.45);background:rgba(245,158,11,.12);cursor:pointer;}
.controls{display:flex;flex-wrap:wrap;gap:8px;align-items:center;flex:1;justify-content:flex-end;min-width:280px;}
input[type=search],select,input[type=text]{background:var(--surf);border:1px solid var(--line);color:var(--txt);padding:8px 12px;border-radius:10px;font-size:13px;outline:none;}
input[type=search]{min-width:190px;flex:0 1 250px;}
input[type=search]:focus,select:focus,input[type=text]:focus{border-color:var(--acc);}
.chip{background:var(--surf);border:1px solid var(--line);color:var(--sub);padding:7px 13px;border-radius:999px;font-size:12.5px;font-weight:600;cursor:pointer;transition:.15s;}
.chip:hover{background:var(--surf2);color:var(--txt);}
.chip.active{background:var(--acc);border-color:var(--acc);color:#fff;}
.add-btn{background:linear-gradient(135deg,var(--acc),var(--acc2));border:none;color:#fff;padding:8px 14px;border-radius:10px;font-size:12.5px;font-weight:700;cursor:pointer;display:inline-flex;align-items:center;gap:6px;box-shadow:0 4px 16px rgba(59,130,246,.3);transition:.15s;}
.add-btn:hover{filter:brightness(1.1);transform:translateY(-1px);}
.add-btn:disabled{opacity:.42;cursor:not-allowed;transform:none;box-shadow:none;}
.sel-toggle{background:var(--surf);border:1px solid var(--line);color:var(--txt);padding:8px 12px;border-radius:10px;font-size:12.5px;font-weight:600;cursor:pointer;}
.sel-toggle.active{border-color:var(--cy);color:var(--cy);background:rgba(34,211,238,.12);}
main{max-width:1540px;margin:0 auto;padding:20px 22px 100px;}
.stats{display:flex;flex-wrap:wrap;gap:9px;margin-bottom:20px;align-items:center;}
.stat{background:var(--surf);border:1px solid var(--line);padding:8px 13px;border-radius:11px;font-size:12.2px;color:var(--sub);}
.stat b{color:var(--txt);margin-right:4px;}
.stat.trash-btn{cursor:pointer;border-color:rgba(244,63,94,.3);color:#fda4af;}
.stat.trash-btn:hover{background:rgba(244,63,94,.12);}
.group{margin-bottom:28px;}
.group-hdr{display:flex;align-items:baseline;gap:10px;margin-bottom:11px;position:sticky;top:65px;z-index:10;background:rgba(7,11,19,.86);backdrop-filter:blur(8px);padding:6px 0;}
.group-hdr h2{font-size:16.5px;font-weight:700;}
.group-hdr span{font-size:12px;color:var(--mut);}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(182px,1fr));gap:9px;}
.tile{position:relative;aspect-ratio:1/1;background:var(--surf);border-radius:11px;overflow:hidden;cursor:pointer;border:2px solid rgba(255,255,255,.04);transition:transform .15s ease,border-color .15s ease,box-shadow .15s ease;}
.tile:hover{transform:translateY(-2px);border-color:rgba(59,130,246,.55);}
.tile.selected{border-color:var(--cy);box-shadow:0 0 0 3px rgba(34,211,238,.22);transform:scale(.97);}
.tile img,.tile video{width:100%;height:100%;object-fit:cover;display:block;}
.chk{position:absolute;top:8px;left:8px;width:24px;height:24px;border-radius:50%;border:2px solid rgba(255,255,255,.8);background:rgba(8,12,20,.55);display:flex;align-items:center;justify-content:center;color:transparent;font-size:13px;font-weight:800;opacity:0;transition:.14s;z-index:3;}
.tile:hover .chk,body.select-mode .chk,.tile.selected .chk{opacity:1;}
.tile.selected .chk{background:var(--cy);border-color:var(--cy);color:#04111c;}
.del-mini{position:absolute;top:8px;right:8px;width:26px;height:26px;border-radius:8px;border:1px solid rgba(244,63,94,.45);background:rgba(15,23,38,.82);color:#fda4af;font-size:13px;display:flex;align-items:center;justify-content:center;opacity:0;transition:.14s;z-index:3;cursor:pointer;}
.tile:hover .del-mini{opacity:1;}
.del-mini:hover{background:var(--rd);color:#fff;border-color:var(--rd);}
body.offline .chk,body.offline .del-mini{display:none!important;}
.vbadge{position:absolute;bottom:32px;right:8px;background:rgba(0,0,0,.74);color:#fff;font-size:10.5px;font-weight:700;padding:3px 7px;border-radius:6px;pointer-events:none;}
.overlay{position:absolute;left:0;right:0;bottom:0;padding:20px 9px 7px;background:linear-gradient(transparent,rgba(0,0,0,.82));opacity:0;transition:.14s;font-size:11px;color:#e2e8f0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;pointer-events:none;}
.tile:hover .overlay{opacity:1;}
.empty{text-align:center;padding:84px 20px;color:var(--sub);}
.empty h2{color:var(--txt);margin-bottom:8px;}
.sel-bar{position:fixed;left:50%;bottom:22px;transform:translateX(-50%) translateY(120px);z-index:60;background:rgba(15,23,38,.96);backdrop-filter:blur(16px);border:1px solid var(--cy);border-radius:16px;padding:10px 16px;display:flex;align-items:center;gap:12px;box-shadow:0 16px 48px rgba(0,0,0,.6);transition:transform .2s ease;}
.sel-bar.show{transform:translateX(-50%) translateY(0);}
.sel-bar .count{font-size:13px;font-weight:700;color:var(--txt);}
.btn{background:var(--surf2);border:1px solid var(--line);color:var(--txt);padding:7px 12px;border-radius:9px;font-size:12.5px;font-weight:600;cursor:pointer;text-decoration:none;transition:.14s;}
.btn:hover{border-color:var(--acc);}
.btn.danger{background:rgba(244,63,94,.18);border-color:rgba(244,63,94,.55);color:#fda4af;}
.btn.danger:hover{background:var(--rd);color:#fff;border-color:var(--rd);}
.lb{position:fixed;inset:0;z-index:100;background:rgba(3,6,12,.96);display:none;flex-direction:column;}
.lb.open{display:flex;}
.lb-top{display:flex;align-items:center;justify-content:space-between;padding:12px 20px;border-bottom:1px solid var(--line);gap:10px;}
.lb-top .meta-t{font-size:14px;font-weight:600;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;}
.lb-btns{display:flex;gap:8px;flex-shrink:0;flex-wrap:wrap;}
.lb-body{flex:1;display:flex;min-height:0;position:relative;}
.lb-stage{flex:1;display:flex;align-items:center;justify-content:center;padding:16px;position:relative;overflow:hidden;}
.lb-stage img,.lb-stage video{max-width:100%;max-height:100%;object-fit:contain;border-radius:6px;box-shadow:0 20px 60px rgba(0,0,0,.6);}
.nav{position:absolute;top:50%;transform:translateY(-50%);width:44px;height:44px;border-radius:50%;border:1px solid var(--line);background:rgba(16,24,39,.78);color:#fff;font-size:20px;cursor:pointer;display:flex;align-items:center;justify-content:center;}
.nav:hover{background:var(--acc);border-color:var(--acc);}
.nav.prev{left:14px;}.nav.next{right:14px;}
.info{width:292px;background:var(--surf);border-left:1px solid var(--line);padding:18px;overflow-y:auto;display:none;}
.info.open{display:block;}
.info h3{font-size:14px;margin-bottom:14px;color:var(--cy);}
.kv{margin-bottom:12px;}
.kv label{display:block;font-size:11px;color:var(--mut);text-transform:uppercase;letter-spacing:.4px;margin-bottom:2px;}
.kv div{font-size:13px;word-break:break-all;}
.drop-overlay{position:fixed;inset:0;z-index:120;background:rgba(6,16,32,.88);backdrop-filter:blur(10px);border:3px dashed var(--cy);display:none;align-items:center;justify-content:center;flex-direction:column;gap:12px;text-align:center;pointer-events:none;}
.drop-overlay.show{display:flex;}
.drop-overlay h2{font-size:24px;color:#fff;}
.drop-overlay p{font-size:14px;color:var(--cy);}
.modal-bg{position:fixed;inset:0;z-index:140;background:rgba(3,6,12,.76);backdrop-filter:blur(6px);display:none;align-items:center;justify-content:center;padding:20px;}
.modal-bg.open{display:flex;}
.modal{background:var(--surf);border:1px solid var(--line);border-radius:16px;padding:22px;max-width:440px;width:100%;box-shadow:0 24px 64px rgba(0,0,0,.6);}
.modal h3{font-size:16.5px;margin-bottom:8px;}
.modal p{font-size:13px;color:var(--sub);line-height:1.5;margin-bottom:16px;}
.modal .row{display:flex;gap:8px;justify-content:flex-end;margin-top:16px;}
.modal input[type=text]{width:100%;margin-top:6px;}
.toast-wrap{position:fixed;right:20px;bottom:22px;z-index:160;display:flex;flex-direction:column;gap:8px;max-width:360px;}
.toast{background:rgba(15,23,38,.96);border:1px solid var(--line);border-left:3px solid var(--cy);padding:11px 14px;border-radius:12px;font-size:12.5px;color:var(--txt);box-shadow:0 12px 32px rgba(0,0,0,.45);}
.toast.ok{border-left-color:var(--em);}
.toast.err{border-left-color:var(--rd);}
.upload-hud{position:fixed;left:20px;bottom:22px;z-index:150;width:320px;background:rgba(15,23,38,.96);border:1px solid var(--cy);border-radius:14px;padding:12px 14px;display:none;box-shadow:0 14px 40px rgba(0,0,0,.55);}
.upload-hud.show{display:block;}
.upload-hud .uh-t{font-size:12.5px;font-weight:700;margin-bottom:4px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}
.upload-hud .uh-s{font-size:11.5px;color:var(--sub);margin-bottom:8px;}
.bar{height:6px;background:var(--surf2);border-radius:99px;overflow:hidden;}
.bar>i{display:block;height:100%;background:linear-gradient(90deg,var(--acc),var(--em));width:0%;transition:width .12s;}
@media(max-width:780px){.info{position:fixed;bottom:0;left:0;right:0;width:auto;max-height:46vh;border-left:none;border-top:1px solid var(--line);}.grid{grid-template-columns:repeat(auto-fill,minmax(122px,1fr));}}
</style>
</head>
<body class=""offline"">
<header>
  <div class=""brand"">
    <div class=""badge"" id=""driveBadge"">P:</div>
    <div>
      <h1>
        <span>Phone Photos Vault</span>
        <span class=""sync-pill"" id=""syncPill"">&#9679; Checking...</span>
        <span class=""sync-pill pending"" id=""pendingPill"" style=""display:none""></span>
      </h1>
      <p id=""subtitle"">2-Way Sync with Phone &bull; Drop files or press Ctrl+V to add</p>
    </div>
  </div>
  <div class=""controls"">
    <input type=""search"" id=""search"" placeholder=""Search name, album, camera, date..."">
    <select id=""albumSel""><option value="""">All Albums</option></select>
    <select id=""yearSel""><option value="""">All Years</option></select>
    <button class=""chip active"" data-mode=""all"">All</button>
    <button class=""chip"" data-mode=""photos"">Photos</button>
    <button class=""chip"" data-mode=""videos"">Videos</button>
    <button class=""chip"" data-mode=""recent"">Recent 100</button>
    <button class=""sel-toggle"" id=""btnSelectMode"" title=""Select multiple to delete"">Select</button>
    <button class=""add-btn"" id=""btnAdd"" disabled>+ Add to PC &amp; Phone</button>
    <input type=""file"" id=""fileInput"" multiple accept=""image/*,video/*"" style=""display:none"">
  </div>
</header>
<main>
  <div class=""stats"" id=""stats""></div>
  <div id=""timeline""></div>
</main>

<div class=""sel-bar"" id=""selBar"">
  <span class=""count"" id=""selCount"">0 selected</span>
  <button class=""btn"" id=""btnSelAll"">Select All</button>
  <button class=""btn danger"" id=""btnDelSel"">Delete on PC &amp; Phone</button>
  <button class=""btn"" id=""btnSelClear"">Clear</button>
</div>

<div class=""lb"" id=""lb"">
  <div class=""lb-top"">
    <div class=""meta-t"" id=""lbTitle""></div>
    <div class=""lb-btns"">
      <button class=""btn"" id=""btnSlide"">Slideshow</button>
      <button class=""btn"" id=""btnInfo"">Info</button>
      <button class=""btn danger"" id=""btnLbDelete"" style=""display:none"">Delete (PC &amp; Phone)</button>
      <a class=""btn"" id=""btnOpen"" target=""_blank"" rel=""noopener"">Open File</a>
      <button class=""btn"" id=""btnClose"">Close</button>
    </div>
  </div>
  <div class=""lb-body"">
    <div class=""lb-stage"" id=""lbStage"">
      <button class=""nav prev"" id=""btnPrev"">&#8249;</button>
      <div id=""lbMedia"" style=""width:100%;height:100%;display:flex;align-items:center;justify-content:center;""></div>
      <button class=""nav next"" id=""btnNext"">&#8250;</button>
    </div>
    <aside class=""info"" id=""lbInfo""></aside>
  </div>
</div>

<div class=""drop-overlay"" id=""dropOverlay"">
  <h2>Drop photos or videos here</h2>
  <p>Saves into Vault (P:\) and automatically sends them straight to your Android phone!</p>
</div>

<div class=""modal-bg"" id=""uploadModal"">
  <div class=""modal"">
    <h3>Add to PC Vault &amp; Phone</h3>
    <p id=""uploadModalDesc"">Choose an album folder. Files will be organized in P:\ and pushed straight to your phone.</p>
    <label style=""font-size:11.5px;color:var(--sub);text-transform:uppercase;font-weight:700;"">Target Album</label>
    <input type=""text"" id=""uploadAlbumInput"" value=""From PC"" list=""albumDatalist"" placeholder=""e.g. From PC, Camera, Study..."">
    <datalist id=""albumDatalist""></datalist>
    <div class=""row"">
      <button class=""btn"" id=""btnUploadCancel"">Cancel</button>
      <button class=""add-btn"" id=""btnUploadGo"">Upload &amp; Sync</button>
    </div>
  </div>
</div>

<div class=""modal-bg"" id=""deleteModal"">
  <div class=""modal"">
    <h3 id=""delTitle"">Delete from PC &amp; Phone?</h3>
    <p id=""delDesc"">This moves the file to <b>.vault/trash</b> on PC and queues deletion on your Android phone automatically.</p>
    <label style=""display:flex;align-items:center;gap:8px;font-size:12.5px;color:var(--sub);cursor:pointer;"">
      <input type=""checkbox"" id=""delPermCheck""> Permanently delete on PC (skip .vault/trash)
    </label>
    <div class=""row"">
      <button class=""btn"" id=""btnDelCancel"">Cancel</button>
      <button class=""btn danger"" id=""btnDelConfirm"">Delete on PC &amp; Phone</button>
    </div>
  </div>
</div>

<div class=""upload-hud"" id=""uploadHud"">
  <div class=""uh-t"" id=""uhTitle"">Uploading...</div>
  <div class=""uh-s"" id=""uhSub"">0%</div>
  <div class=""bar""><i id=""uhBar""></i></div>
</div>

<div class=""toast-wrap"" id=""toastWrap""></div>

<script src="".vault/catalog.js""></script>
<script>
(function(){
  var cat = window.VAULT_CATALOG || {letter:'P',updated:'',apiPort:5050,localKey:'',pendingOps:0,trashCount:0,items:[]};
  var items = cat.items || [];
  var apiPort = cat.apiPort || 5050;
  var localKey = cat.localKey || '';
  var apiBase = 'http://127.0.0.1:' + apiPort;
  var isLive = false, pendingOps = cat.pendingOps || 0, trashCount = cat.trashCount || 0;
  var mode='all', q='', album='', year='', filtered=[], curIdx=0, slideTimer=null;
  var selectMode = false, selected = {}, lastClickedIdx = -1;
  var pendingUploadFiles = [], pendingDeleteIds = [];
  var lastKnownCount = items.length, lastKnownUpdated = cat.updated || '';
  var months=['January','February','March','April','May','June','July','August','September','October','November','December'];

  document.getElementById('driveBadge').textContent = (cat.letter||'P') + ':';

  function fmtSize(b){if(!b)return'0 B';if(b>1073741824)return(b/1073741824).toFixed(2)+' GB';if(b>1048576)return(b/1048576).toFixed(1)+' MB';if(b>1024)return(b/1024).toFixed(1)+' KB';return b+' B';}
  function esc(s){return String(s==null?'':s).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/""/g,'&quot;');}
  function enc(p){return p.split('/').map(encodeURIComponent).join('/');}
  function keyOf(it){return it.sha || it.id || '';}
  function b64Utf8(str){
    var bytes = new TextEncoder().encode(str), bin = '';
    for(var i=0;i<bytes.length;i++) bin += String.fromCharCode(bytes[i]);
    return btoa(bin);
  }
  function toast(msg, kind){
    var w = document.getElementById('toastWrap');
    var el = document.createElement('div');
    el.className = 'toast ' + (kind||'');
    el.textContent = msg;
    w.appendChild(el);
    setTimeout(function(){el.style.opacity='0';el.style.transition='.25s';setTimeout(function(){if(el.parentNode)el.parentNode.removeChild(el);},260);},3800);
  }
  function authHeaders(extra){
    var h = {'X-Vault-Local-Key': localKey};
    if(extra){Object.keys(extra).forEach(function(k){h[k]=extra[k];});}
    return h;
  }
  function setLiveState(live){
    isLive = live;
    document.body.classList.toggle('offline', !live);
    var pill = document.getElementById('syncPill');
    var btnAdd = document.getElementById('btnAdd');
    var btnSel = document.getElementById('btnSelectMode');
    var lbDel = document.getElementById('btnLbDelete');
    if(live){
      pill.className = 'sync-pill live';
      pill.innerHTML = '&#9679; Live 2-Way Sync';
      btnAdd.disabled = false;
      btnSel.style.display = '';
      lbDel.style.display = '';
      document.getElementById('subtitle').textContent = 'Connected to PC Controller • Deletes & uploads mirror to your phone automatically';
    }else{
      pill.className = 'sync-pill';
      pill.innerHTML = '&#9679; Offline Archive';
      btnAdd.disabled = true;
      btnSel.style.display = 'none';
      lbDel.style.display = 'none';
      document.getElementById('subtitle').textContent = 'Read-only offline gallery • Open PC Controller to enable 2-way phone sync';
    }
    updatePendingBadge();
  }
  function updatePendingBadge(){
    var pp = document.getElementById('pendingPill');
    if(isLive && pendingOps > 0){
      pp.style.display = 'inline-flex';
      pp.textContent = pendingOps + ' pending → Phone';
    }else{
      pp.style.display = 'none';
    }
  }
  function checkLiveServer(allowReload){
    if(!localKey){setLiveState(false);return;}
    fetch(apiBase + '/api/vault/local/status', {headers: authHeaders()})
      .then(function(r){if(!r.ok)throw new Error('HTTP '+r.status);return r.json();})
      .then(function(d){
        pendingOps = d.pending_ops || 0;
        trashCount = d.trash_count || 0;
        setLiveState(true);
        if(allowReload && (d.total_count !== lastKnownCount || (d.updated && d.updated !== lastKnownUpdated))){
          refreshLiveCatalog();
        }else{
          renderStatsOnly();
        }
      })
      .catch(function(){setLiveState(false);});
  }
  function refreshLiveCatalog(){
    fetch(apiBase + '/api/vault/local/catalog', {headers: authHeaders()})
      .then(function(r){if(!r.ok)throw new Error();return r.json();})
      .then(function(d){
        cat = d;
        items = d.items || [];
        pendingOps = d.pendingOps || 0;
        trashCount = d.trashCount || 0;
        lastKnownCount = items.length;
        lastKnownUpdated = d.updated || '';
        updatePendingBadge();
        populateFilters();
        render();
      })
      .catch(function(){});
  }

  function populateFilters(){
    var am={}, ym={};
    items.forEach(function(it){am[it.a]=(am[it.a]||0)+1;var y=(it.d||'').slice(0,4);if(y)ym[y]=(ym[y]||0)+1;});
    var as=document.getElementById('albumSel'), prevA=as.value;
    as.innerHTML='<option value="""">All Albums</option>';
    var dl=document.getElementById('albumDatalist');
    dl.innerHTML='<option value=""From PC"">';
    Object.keys(am).sort().forEach(function(k){
      var o=document.createElement('option');o.value=k;o.textContent=k+' ('+am[k]+')';as.appendChild(o);
      if(k!=='From PC'){var dlo=document.createElement('option');dlo.value=k;dl.appendChild(dlo);}
    });
    if(prevA && am[prevA]) as.value = prevA; else album = '';
    var ys=document.getElementById('yearSel'), prevY=ys.value;
    ys.innerHTML='<option value="""">All Years</option>';
    Object.keys(ym).sort().reverse().forEach(function(k){var o=document.createElement('option');o.value=k;o.textContent=k+' ('+ym[k]+')';ys.appendChild(o);});
    if(prevY && ym[prevY]) ys.value = prevY; else year = '';
  }

  function renderStatsOnly(){
    var pCnt=0,vCnt=0,totB=0;
    filtered.forEach(function(it){if(it.v)vCnt++;else pCnt++;totB+=it.s||0;});
    var html =
      '<div class=""stat""><b>'+pCnt+'</b>Photos</div>'+
      '<div class=""stat""><b>'+vCnt+'</b>Videos</div>'+
      '<div class=""stat""><b>'+fmtSize(totB)+'</b>Stored Offline</div>'+
      '<div class=""stat""><b>'+esc(cat.updated||'Just now')+'</b>Last Sync</div>';
    if(isLive && trashCount > 0){
      html += '<div class=""stat trash-btn"" id=""btnEmptyTrash"" title=""Click to permanently empty .vault/trash""><b>'+trashCount+'</b>in Trash &bull; Empty</div>';
    }
    document.getElementById('stats').innerHTML = html;
    var et = document.getElementById('btnEmptyTrash');
    if(et){
      et.onclick = function(){
        if(!confirm('Permanently delete '+trashCount+' file(s) from .vault/trash on PC?')) return;
        fetch(apiBase + '/api/vault/local/trash/empty', {method:'POST', headers: authHeaders()})
          .then(function(r){return r.json();})
          .then(function(d){trashCount=0;renderStatsOnly();toast('Emptied '+((d&&d.removed)||0)+' file(s) from Trash','ok');})
          .catch(function(){toast('Failed to empty trash','err');});
      };
    }
  }

  function updateSelBar(){
    var keys = Object.keys(selected);
    var bar = document.getElementById('selBar');
    document.getElementById('selCount').textContent = keys.length + ' selected';
    bar.classList.toggle('show', isLive && keys.length > 0);
    document.body.classList.toggle('select-mode', selectMode || keys.length > 0);
    document.getElementById('btnSelectMode').classList.toggle('active', selectMode);
  }

  function render(){
    var ql=q.toLowerCase();
    filtered=items.filter(function(it){
      if(mode==='photos'&&it.v)return false;
      if(mode==='videos'&&!it.v)return false;
      if(album&&it.a!==album)return false;
      if(year&&!(it.d||'').startsWith(year))return false;
      if(ql&&((it.n+' '+it.a+' '+it.c+' '+it.d+' '+it.dv).toLowerCase().indexOf(ql)<0))return false;
      return true;
    });
    if(mode==='recent')filtered=filtered.slice(0,100);
    renderStatsOnly();
    updateSelBar();

    var root=document.getElementById('timeline');
    root.innerHTML='';
    if(!filtered.length){
      root.innerHTML='<div class=""empty""><h2>No matching items yet</h2><p>'+(isLive?'Drag &amp; drop photos/videos anywhere here, or click <b>+ Add to PC &amp; Phone</b>.':'Connect your phone on Wi-Fi or start PC Controller to add/sync items.')+'</p></div>';
      return;
    }
    var groups={},order=[];
    filtered.forEach(function(it,idx){
      var d=it.d||'Unknown';
      var ym=d.slice(0,7);
      if(!groups[ym]){groups[ym]=[];order.push(ym);}
      groups[ym].push({it:it,idx:idx});
    });
    order.forEach(function(ym){
      var sec=document.createElement('section');sec.className='group';
      var label=ym;
      if(/^\d{4}-\d{2}$/.test(ym)){var m=parseInt(ym.slice(5,7),10)-1;label=(months[m]||ym.slice(5,7))+' '+ym.slice(0,4);}
      sec.innerHTML='<div class=""group-hdr""><h2>'+label+'</h2><span>'+groups[ym].length+' item(s)</span></div>';
      var grid=document.createElement('div');grid.className='grid';
      groups[ym].forEach(function(pair){
        var it=pair.it, k=keyOf(it);
        var tile=document.createElement('div');
        tile.className='tile'+(selected[k]?' selected':'');
        if(it.v){
          tile.innerHTML='<video muted preload=""metadata"" src=""'+enc(it.p)+'#t=0.5""></video><div class=""vbadge"">&#9654; VIDEO</div>';
        }else{
          var img=document.createElement('img');img.loading='lazy';img.src=enc(it.t||it.p);img.alt=it.n;
          img.onerror=function(){if(img.dataset.fb)return;img.dataset.fb='1';img.src=enc(it.p);};
          tile.appendChild(img);
        }
        var ov=document.createElement('div');ov.className='overlay';ov.textContent=it.a+' • '+it.n;tile.appendChild(ov);

        var chk=document.createElement('div');chk.className='chk';chk.innerHTML='&#10003;';
        chk.onclick=function(ev){
          ev.stopPropagation();
          toggleSelect(pair.idx, ev.shiftKey);
        };
        tile.appendChild(chk);

        var dm=document.createElement('button');dm.className='del-mini';dm.title='Delete on PC & Phone';dm.innerHTML='&#128465;';
        dm.onclick=function(ev){
          ev.stopPropagation();
          openDeleteModal([k], it.n);
        };
        tile.appendChild(dm);

        tile.onclick=function(ev){
          if(selectMode || Object.keys(selected).length > 0){
            toggleSelect(pair.idx, ev.shiftKey);
          }else{
            openLb(pair.idx);
          }
        };
        grid.appendChild(tile);
      });
      sec.appendChild(grid);root.appendChild(sec);
    });
  }

  function toggleSelect(idx, isShift){
    if(!isLive)return;
    if(isShift && lastClickedIdx >= 0){
      var lo = Math.min(lastClickedIdx, idx), hi = Math.max(lastClickedIdx, idx);
      for(var i=lo;i<=hi;i++) selected[keyOf(filtered[i])] = true;
    }else{
      var k = keyOf(filtered[idx]);
      if(selected[k]) delete selected[k]; else selected[k] = true;
    }
    lastClickedIdx = idx;
    render();
  }

  function openLb(idx){
    if(!filtered.length)return;
    curIdx=(idx+filtered.length)%filtered.length;
    var it=filtered[curIdx];
    document.getElementById('lb').classList.add('open');
    document.getElementById('lbTitle').textContent=it.n+'  —  '+it.a;
    document.getElementById('btnOpen').href=enc(it.p);
    var stage=document.getElementById('lbMedia');
    stage.innerHTML=it.v
      ?'<video controls autoplay src=""'+enc(it.p)+'""></video>'
      :'<img src=""'+enc(it.p)+'"" alt=""'+esc(it.n)+'"">';
    document.getElementById('lbInfo').innerHTML=
      '<h3>Details</h3>'+
      '<div class=""kv""><label>Original Name</label><div>'+esc(it.n)+'</div></div>'+
      '<div class=""kv""><label>Date Taken</label><div>'+esc(it.d||'--')+'</div></div>'+
      '<div class=""kv""><label>Album</label><div>'+esc(it.a)+'</div></div>'+
      '<div class=""kv""><label>Size</label><div>'+fmtSize(it.s)+'</div></div>'+
      (it.w?'<div class=""kv""><label>Resolution</label><div>'+it.w+' &times; '+it.h+'</div></div>':'')+
      (it.c?'<div class=""kv""><label>Camera</label><div>'+esc(it.c)+'</div></div>':'')+
      (it.dv?'<div class=""kv""><label>Device</label><div>'+esc(it.dv)+'</div></div>':'')+
      '<div class=""kv""><label>Vault Path</label><div>'+esc(it.p)+'</div></div>'+
      '<div class=""kv""><label>SHA-256 ID</label><div>'+esc(it.id)+'</div></div>';
  }
  function closeLb(){stopSlide();document.getElementById('lb').classList.remove('open');document.getElementById('lbMedia').innerHTML='';}
  function stopSlide(){if(slideTimer){clearInterval(slideTimer);slideTimer=null;}document.getElementById('btnSlide').textContent='Slideshow';}

  // Delete workflow
  function openDeleteModal(ids, singleName){
    if(!isLive || !ids.length)return;
    pendingDeleteIds = ids.slice();
    document.getElementById('delPermCheck').checked = false;
    document.getElementById('delTitle').textContent = ids.length===1
      ? ('Delete ""' + (singleName||'this item') + '""?')
      : ('Delete ' + ids.length + ' items on PC & Phone?');
    document.getElementById('deleteModal').classList.add('open');
  }
  document.getElementById('btnDelCancel').onclick = function(){document.getElementById('deleteModal').classList.remove('open');};
  document.getElementById('btnDelConfirm').onclick = function(){
    var ids = pendingDeleteIds.slice();
    var perm = document.getElementById('delPermCheck').checked;
    document.getElementById('deleteModal').classList.remove('open');
    if(!ids.length)return;
    fetch(apiBase + '/api/vault/local/delete', {
      method: 'POST',
      headers: authHeaders({'Content-Type':'application/json'}),
      body: JSON.stringify({ids: ids, permanent: perm})
    })
    .then(function(r){return r.json().then(function(j){return {ok:r.ok,j:j};});})
    .then(function(res){
      if(!res.ok){toast((res.j&&res.j.message)||'Delete failed','err');return;}
      var removedSet = {};
      (res.j.deleted||[]).forEach(function(h){removedSet[h]=true;removedSet[h.slice(0,10)]=true;});
      items = items.filter(function(it){return !removedSet[it.sha] && !removedSet[it.id];});
      selected = {};
      selectMode = false;
      pendingOps = res.j.pending_ops || 0;
      trashCount = res.j.trash_count || 0;
      lastKnownCount = items.length;
      updatePendingBadge();
      if(document.getElementById('lb').classList.contains('open')){
        if(items.length===0) closeLb();
        else { render(); if(filtered.length) openLb(Math.min(curIdx, filtered.length-1)); else closeLb(); return; }
      }
      populateFilters();
      render();
      toast('Deleted '+(res.j.deleted||[]).length+' item(s) on PC & queued phone deletion','ok');
    })
    .catch(function(){toast('PC Controller unreachable','err');});
  };

  // Upload workflow (button + drag&drop + Ctrl+V paste)
  function promptUploadFiles(fileList){
    if(!isLive){toast('Start PC Controller to upload & sync to phone','err');return;}
    var arr = [];
    for(var i=0;i<fileList.length;i++){
      var f = fileList[i];
      if(!f) continue;
      if((f.type && (f.type.indexOf('image/')===0 || f.type.indexOf('video/')===0)) || /\.(jpg|jpeg|png|webp|gif|bmp|heic|heif|dng|tif|tiff|avif|mp4|mov|mkv|avi|webm|3gp|m4v|wmv|mts|ts)$/i.test(f.name||'')){
        arr.push(f);
      }
    }
    if(!arr.length){toast('Only image and video files are supported','err');return;}
    pendingUploadFiles = arr;
    document.getElementById('uploadModalDesc').textContent = 'Adding ' + arr.length + ' file(s) to PC Vault (P:\\) and syncing straight to your phone.';
    document.getElementById('uploadModal').classList.add('open');
  }
  document.getElementById('btnUploadCancel').onclick = function(){document.getElementById('uploadModal').classList.remove('open');pendingUploadFiles=[];};
  document.getElementById('btnUploadGo').onclick = function(){
    var targetAlbum = (document.getElementById('uploadAlbumInput').value || 'From PC').trim();
    var files = pendingUploadFiles.slice();
    pendingUploadFiles = [];
    document.getElementById('uploadModal').classList.remove('open');
    if(!files.length)return;
    runSequentialUpload(files, targetAlbum);
  };

  function runSequentialUpload(files, targetAlbum){
    var hud = document.getElementById('uploadHud');
    var uhT = document.getElementById('uhTitle');
    var uhS = document.getElementById('uhSub');
    var uhB = document.getElementById('uhBar');
    hud.classList.add('show');
    var idx = 0, added = 0, dups = 0;

    function next(){
      if(idx >= files.length){
        hud.classList.remove('show');
        populateFilters();
        render();
        updatePendingBadge();
        toast(added > 0
          ? ('Added '+added+' item(s) to P:\\ & queued to phone'+(dups?' ('+dups+' duplicate skipped)':''))
          : ('All '+dups+' file(s) already exist in Vault'), added > 0 ? 'ok' : '');
        return;
      }
      var f = files[idx];
      var fname = f.name || ('pasted_' + Date.now() + '.png');
      uhT.textContent = 'Uploading ('+(idx+1)+'/'+files.length+'): ' + fname;
      uhS.textContent = fmtSize(f.size) + ' • 0%';
      uhB.style.width = '0%';

      var xhr = new XMLHttpRequest();
      xhr.open('POST', apiBase + '/api/vault/local/upload', true);
      xhr.setRequestHeader('X-Vault-Local-Key', localKey);
      xhr.setRequestHeader('X-Filename-B64', b64Utf8(fname));
      xhr.setRequestHeader('X-Vault-Album-B64', b64Utf8(targetAlbum));
      xhr.setRequestHeader('X-Vault-Media-Type', (f.type && f.type.indexOf('video/')===0) ? 'video' : 'image');

      xhr.upload.onprogress = function(ev){
        if(ev.lengthComputable){
          var pct = Math.round((ev.loaded * 100) / ev.total);
          uhB.style.width = pct + '%';
          uhS.textContent = fmtSize(ev.loaded) + ' / ' + fmtSize(ev.total) + ' • ' + pct + '%';
        }
      };
      xhr.onload = function(){
        try{
          var j = JSON.parse(xhr.responseText || '{}');
          if(xhr.status >= 200 && xhr.status < 300){
            if(j.duplicate){ dups++; }
            else if(j.item){
              items.unshift(j.item);
              lastKnownCount = items.length;
              added++;
            }
            if(typeof j.pending_ops === 'number') pendingOps = j.pending_ops;
          }else{
            toast((j && j.message) || ('Failed: ' + fname), 'err');
          }
        }catch(e){ toast('Upload parse error: ' + fname, 'err'); }
        idx++;
        next();
      };
      xhr.onerror = function(){ toast('Network error uploading ' + fname, 'err'); idx++; next(); };
      xhr.send(f);
    }
    next();
  }

  // Event wiring
  document.getElementById('btnAdd').onclick = function(){document.getElementById('fileInput').click();};
  document.getElementById('fileInput').onchange = function(e){
    if(e.target.files && e.target.files.length) promptUploadFiles(e.target.files);
    e.target.value = '';
  };
  document.getElementById('btnSelectMode').onclick = function(){
    if(!isLive)return;
    selectMode = !selectMode;
    if(!selectMode) selected = {};
    updateSelBar();
    render();
  };
  document.getElementById('btnSelAll').onclick = function(){filtered.forEach(function(it){selected[keyOf(it)]=true;});render();};
  document.getElementById('btnSelClear').onclick = function(){selected={};selectMode=false;render();};
  document.getElementById('btnDelSel').onclick = function(){openDeleteModal(Object.keys(selected));};
  document.getElementById('btnLbDelete').onclick = function(){
    if(!filtered.length)return;
    var it = filtered[curIdx];
    openDeleteModal([keyOf(it)], it.n);
  };
  document.getElementById('btnClose').onclick=closeLb;
  document.getElementById('btnPrev').onclick=function(){openLb(curIdx-1);};
  document.getElementById('btnNext').onclick=function(){openLb(curIdx+1);};
  document.getElementById('btnInfo').onclick=function(){document.getElementById('lbInfo').classList.toggle('open');};
  document.getElementById('btnSlide').onclick=function(){
    if(slideTimer){stopSlide();return;}
    document.getElementById('btnSlide').textContent='Pause';
    slideTimer=setInterval(function(){openLb(curIdx+1);},3000);
  };
  document.addEventListener('keydown',function(e){
    if(document.getElementById('uploadModal').classList.contains('open') || document.getElementById('deleteModal').classList.contains('open')){
      if(e.key==='Escape'){
        document.getElementById('uploadModal').classList.remove('open');
        document.getElementById('deleteModal').classList.remove('open');
      }
      return;
    }
    if(!document.getElementById('lb').classList.contains('open'))return;
    if(e.key==='Escape')closeLb();
    if(e.key==='ArrowLeft')openLb(curIdx-1);
    if(e.key==='ArrowRight')openLb(curIdx+1);
    if(e.key==='Delete' && isLive && filtered.length){
      var it = filtered[curIdx];
      openDeleteModal([keyOf(it)], it.n);
    }
  });
  document.getElementById('search').oninput=function(e){q=e.target.value;render();};
  document.getElementById('albumSel').onchange=function(e){album=e.target.value;render();};
  document.getElementById('yearSel').onchange=function(e){year=e.target.value;render();};
  document.querySelectorAll('.chip').forEach(function(ch){
    ch.onclick=function(){
      document.querySelectorAll('.chip').forEach(function(c){c.classList.remove('active');});
      ch.classList.add('active');mode=ch.dataset.mode;render();
    };
  });

  // Full-window Drag & Drop
  var dragDepth = 0;
  window.addEventListener('dragenter', function(e){
    if(!isLive)return;
    if(e.dataTransfer && e.dataTransfer.types && Array.prototype.indexOf.call(e.dataTransfer.types,'Files')>=0){
      dragDepth++;
      document.getElementById('dropOverlay').classList.add('show');
    }
  });
  window.addEventListener('dragover', function(e){if(isLive){e.preventDefault();}});
  window.addEventListener('dragleave', function(){
    dragDepth = Math.max(0, dragDepth-1);
    if(dragDepth===0) document.getElementById('dropOverlay').classList.remove('show');
  });
  window.addEventListener('drop', function(e){
    if(!isLive)return;
    e.preventDefault();
    dragDepth = 0;
    document.getElementById('dropOverlay').classList.remove('show');
    if(e.dataTransfer && e.dataTransfer.files && e.dataTransfer.files.length){
      promptUploadFiles(e.dataTransfer.files);
    }
  });

  // Ctrl+V paste images directly from clipboard
  window.addEventListener('paste', function(e){
    if(!isLive || !e.clipboardData || !e.clipboardData.items)return;
    var tag = (e.target && e.target.tagName) ? e.target.tagName.toLowerCase() : '';
    if(tag==='input' || tag==='textarea')return;
    var pasted = [];
    for(var i=0;i<e.clipboardData.items.length;i++){
      var it = e.clipboardData.items[i];
      if(it.kind==='file' && it.type && it.type.indexOf('image/')===0){
        var blob = it.getAsFile();
        if(blob) pasted.push(new File([blob], 'pasted_'+Date.now()+'_'+(i+1)+'.png', {type:blob.type}));
      }
    }
    if(pasted.length) promptUploadFiles(pasted);
  });

  populateFilters();
  render();
  checkLiveServer(false);
  // Light local loopback check only while tab is visible (0 impact when minimized/closed)
  setInterval(function(){if(!document.hidden) checkLiveServer(true);}, 8000);
})();
</script>
</body>
</html>";
        }
    }
}
