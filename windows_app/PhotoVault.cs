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
                List<VaultMediaEntry> sorted = GetSortedEntriesCopy(vaultPath);
                List<Dictionary<string, object>> items = new List<Dictionary<string, object>>(sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                {
                    VaultMediaEntry e = sorted[i];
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
                    items.Add(d);
                }

                Dictionary<string, object> payload = new Dictionary<string, object>();
                payload["letter"] = GetEffectiveDriveLetter();
                payload["vaultPath"] = vaultPath;
                payload["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                payload["items"] = items;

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
<title>Phone Photos Vault</title>
<style>
:root{--bg:#080c14;--surf:#101827;--surf2:#172236;--line:#24334d;--txt:#f1f5f9;--sub:#94a3b8;--mut:#64748b;--acc:#3b82f6;--em:#10b981;--cy:#06b6d4;}
*{box-sizing:border-box;margin:0;padding:0;}
body{background:var(--bg);color:var(--txt);font-family:'Segoe UI',system-ui,-apple-system,sans-serif;min-height:100vh;}
header{position:sticky;top:0;z-index:20;background:rgba(8,12,20,.88);backdrop-filter:blur(16px);border-bottom:1px solid var(--line);padding:14px 24px;display:flex;flex-wrap:wrap;gap:12px;align-items:center;justify-content:space-between;}
.brand{display:flex;align-items:center;gap:12px;}
.badge{background:linear-gradient(135deg,var(--acc),var(--cy));color:#fff;font-weight:800;font-size:15px;width:38px;height:38px;border-radius:11px;display:flex;align-items:center;justify-content:center;box-shadow:0 6px 20px rgba(59,130,246,.35);}
.brand h1{font-size:18px;font-weight:700;letter-spacing:-.2px;}
.brand p{font-size:12px;color:var(--sub);}
.controls{display:flex;flex-wrap:wrap;gap:8px;align-items:center;flex:1;justify-content:flex-end;min-width:260px;}
input[type=search],select{background:var(--surf);border:1px solid var(--line);color:var(--txt);padding:8px 13px;border-radius:10px;font-size:13px;outline:none;}
input[type=search]{min-width:210px;flex:0 1 280px;}
input[type=search]:focus,select:focus{border-color:var(--acc);}
.chip{background:var(--surf);border:1px solid var(--line);color:var(--sub);padding:7px 14px;border-radius:999px;font-size:12.5px;font-weight:600;cursor:pointer;transition:.15s;}
.chip:hover{background:var(--surf2);color:var(--txt);}
.chip.active{background:var(--acc);border-color:var(--acc);color:#fff;}
main{max-width:1520px;margin:0 auto;padding:22px 24px 64px;}
.stats{display:flex;flex-wrap:wrap;gap:10px;margin-bottom:20px;}
.stat{background:var(--surf);border:1px solid var(--line);padding:9px 14px;border-radius:11px;font-size:12.5px;color:var(--sub);}
.stat b{color:var(--txt);margin-right:4px;}
.group{margin-bottom:30px;}
.group-hdr{display:flex;align-items:baseline;gap:10px;margin-bottom:12px;position:sticky;top:67px;z-index:10;background:rgba(8,12,20,.82);backdrop-filter:blur(8px);padding:6px 0;}
.group-hdr h2{font-size:17px;font-weight:700;}
.group-hdr span{font-size:12px;color:var(--mut);}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(178px,1fr));gap:8px;}
.tile{position:relative;aspect-ratio:1/1;background:var(--surf);border-radius:10px;overflow:hidden;cursor:pointer;border:1px solid rgba(255,255,255,.04);transition:transform .16s ease,border-color .16s ease;}
.tile:hover{transform:translateY(-2px);border-color:rgba(59,130,246,.55);}
.tile img,.tile video{width:100%;height:100%;object-fit:cover;display:block;}
.vbadge{position:absolute;top:8px;right:8px;background:rgba(0,0,0,.72);color:#fff;font-size:11px;font-weight:700;padding:3px 7px;border-radius:6px;}
.overlay{position:absolute;left:0;right:0;bottom:0;padding:20px 8px 7px;background:linear-gradient(transparent,rgba(0,0,0,.78));opacity:0;transition:.15s;font-size:11px;color:#e2e8f0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}
.tile:hover .overlay{opacity:1;}
.empty{text-align:center;padding:80px 20px;color:var(--sub);}
.empty h2{color:var(--txt);margin-bottom:8px;}
.lb{position:fixed;inset:0;z-index:100;background:rgba(3,6,12,.96);display:none;flex-direction:column;}
.lb.open{display:flex;}
.lb-top{display:flex;align-items:center;justify-content:space-between;padding:12px 20px;border-bottom:1px solid var(--line);gap:10px;}
.lb-top .meta-t{font-size:14px;font-weight:600;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;}
.lb-btns{display:flex;gap:8px;flex-shrink:0;}
.btn{background:var(--surf2);border:1px solid var(--line);color:var(--txt);padding:7px 12px;border-radius:8px;font-size:12.5px;font-weight:600;cursor:pointer;text-decoration:none;}
.btn:hover{border-color:var(--acc);}
.lb-body{flex:1;display:flex;min-height:0;position:relative;}
.lb-stage{flex:1;display:flex;align-items:center;justify-content:center;padding:16px;position:relative;overflow:hidden;}
.lb-stage img,.lb-stage video{max-width:100%;max-height:100%;object-fit:contain;border-radius:6px;box-shadow:0 20px 60px rgba(0,0,0,.6);}
.nav{position:absolute;top:50%;transform:translateY(-50%);width:44px;height:44px;border-radius:50%;border:1px solid var(--line);background:rgba(16,24,39,.75);color:#fff;font-size:20px;cursor:pointer;display:flex;align-items:center;justify-content:center;}
.nav:hover{background:var(--acc);border-color:var(--acc);}
.nav.prev{left:14px;}.nav.next{right:14px;}
.info{width:290px;background:var(--surf);border-left:1px solid var(--line);padding:18px;overflow-y:auto;display:none;}
.info.open{display:block;}
.info h3{font-size:14px;margin-bottom:14px;color:var(--cy);}
.kv{margin-bottom:12px;}
.kv label{display:block;font-size:11px;color:var(--mut);text-transform:uppercase;letter-spacing:.4px;margin-bottom:2px;}
.kv div{font-size:13px;word-break:break-all;}
@media(max-width:780px){.info{position:fixed;bottom:0;left:0;right:0;width:auto;max-height:46vh;border-left:none;border-top:1px solid var(--line);}.grid{grid-template-columns:repeat(auto-fill,minmax(120px,1fr));}}
</style>
</head>
<body>
<header>
  <div class=""brand"">
    <div class=""badge"" id=""driveBadge"">P:</div>
    <div>
      <h1>Phone Photos Vault</h1>
      <p id=""subtitle"">Offline local library &bull; Always available without phone</p>
    </div>
  </div>
  <div class=""controls"">
    <input type=""search"" id=""search"" placeholder=""Search filename, album, camera, date..."">
    <select id=""albumSel""><option value="""">All Albums</option></select>
    <select id=""yearSel""><option value="""">All Years</option></select>
    <button class=""chip active"" data-mode=""all"">All</button>
    <button class=""chip"" data-mode=""photos"">Photos</button>
    <button class=""chip"" data-mode=""videos"">Videos</button>
    <button class=""chip"" data-mode=""recent"">Recent 100</button>
  </div>
</header>
<main>
  <div class=""stats"" id=""stats""></div>
  <div id=""timeline""></div>
</main>
<div class=""lb"" id=""lb"">
  <div class=""lb-top"">
    <div class=""meta-t"" id=""lbTitle""></div>
    <div class=""lb-btns"">
      <button class=""btn"" id=""btnSlide"">Slideshow</button>
      <button class=""btn"" id=""btnInfo"">Info</button>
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
<script src="".vault/catalog.js""></script>
<script>
(function(){
  var cat = window.VAULT_CATALOG || {letter:'P',updated:'',items:[]};
  var items = cat.items || [];
  document.getElementById('driveBadge').textContent = (cat.letter||'P') + ':';
  var mode='all', q='', album='', year='', filtered=[], curIdx=0, slideTimer=null;
  var months=['January','February','March','April','May','June','July','August','September','October','November','December'];
  function fmtSize(b){if(!b)return'0 B';if(b>1073741824)return(b/1073741824).toFixed(2)+' GB';if(b>1048576)return(b/1048576).toFixed(1)+' MB';if(b>1024)return(b/1024).toFixed(1)+' KB';return b+' B';}
  function esc(s){return String(s==null?'':s).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/""/g,'&quot;');}
  function enc(p){return p.split('/').map(encodeURIComponent).join('/');}
  function populateFilters(){
    var am={}, ym={};
    items.forEach(function(it){am[it.a]=(am[it.a]||0)+1;var y=(it.d||'').slice(0,4);if(y)ym[y]=(ym[y]||0)+1;});
    var as=document.getElementById('albumSel');
    Object.keys(am).sort().forEach(function(k){var o=document.createElement('option');o.value=k;o.textContent=k+' ('+am[k]+')';as.appendChild(o);});
    var ys=document.getElementById('yearSel');
    Object.keys(ym).sort().reverse().forEach(function(k){var o=document.createElement('option');o.value=k;o.textContent=k+' ('+ym[k]+')';ys.appendChild(o);});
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
    var pCnt=0,vCnt=0,totB=0;filtered.forEach(function(it){if(it.v)vCnt++;else pCnt++;totB+=it.s||0;});
    document.getElementById('stats').innerHTML=
      '<div class=""stat""><b>'+pCnt+'</b>Photos</div>'+
      '<div class=""stat""><b>'+vCnt+'</b>Videos</div>'+
      '<div class=""stat""><b>'+fmtSize(totB)+'</b>Stored Offline</div>'+
      '<div class=""stat""><b>'+(cat.updated||'Just now')+'</b>Last Sync</div>';
    var root=document.getElementById('timeline');
    root.innerHTML='';
    if(!filtered.length){
      root.innerHTML='<div class=""empty""><h2>No matching items yet</h2><p>Connect your phone on Wi-Fi and enable Auto Backup, or drop photos into Inbox\\ and click Rebuild &amp; Organize.</p></div>';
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
        var it=pair.it, tile=document.createElement('div');tile.className='tile';
        if(it.v){
          tile.innerHTML='<video muted preload=""metadata"" src=""'+enc(it.p)+'#t=0.5""></video><div class=""vbadge"">&#9654; VIDEO</div><div class=""overlay"">'+esc(it.n)+'</div>';
        }else{
          var img=document.createElement('img');img.loading='lazy';img.src=enc(it.t||it.p);img.alt=it.n;
          img.onerror=function(){if(img.dataset.fb)return;img.dataset.fb='1';img.src=enc(it.p);};
          tile.appendChild(img);
          var ov=document.createElement('div');ov.className='overlay';ov.textContent=it.a+' • '+it.n;tile.appendChild(ov);
        }
        tile.onclick=function(){openLb(pair.idx);};
        grid.appendChild(tile);
      });
      sec.appendChild(grid);root.appendChild(sec);
    });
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
    if(!document.getElementById('lb').classList.contains('open'))return;
    if(e.key==='Escape')closeLb();
    if(e.key==='ArrowLeft')openLb(curIdx-1);
    if(e.key==='ArrowRight')openLb(curIdx+1);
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
  populateFilters();render();
})();
</script>
</body>
</html>";
        }
    }
}
