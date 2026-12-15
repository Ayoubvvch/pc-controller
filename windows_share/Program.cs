using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.ShareTarget;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PCControllerShareHost
{
    internal static class Program
    {
        private const string PipeName = "PCController_CmdPipe_v4";

        [STAThread]
        public static void Main(string[] args)
        {
            try
            {
                IActivatedEventArgs act = AppInstance.GetActivatedEventArgs();
                if (act != null && act.Kind == ActivationKind.ShareTarget)
                {
                    ShareTargetActivatedEventArgs shareArgs = act as ShareTargetActivatedEventArgs;
                    if (shareArgs != null && shareArgs.ShareOperation != null)
                    {
                        HandleShareAsync(shareArgs.ShareOperation).GetAwaiter().GetResult();
                        return;
                    }
                }
            }
            catch
            {
            }

            // Fallback: Launch or show PC Controller main Control Center
            EnsureMainAppRunning(waitForPipe: false, argsToLaunch: "");
            SendPipeLine("SHOW");
        }

        private static async Task HandleShareAsync(ShareOperation op)
        {
            List<string> paths = new List<string>();
            string textPayload = null;

            try
            {
                DataPackageView data = op.Data;

                if (data.Contains(StandardDataFormats.StorageItems))
                {
                    IReadOnlyList<IStorageItem> items = await data.GetStorageItemsAsync().AsTask().ConfigureAwait(false);
                    if (items != null)
                    {
                        for (int i = 0; i < items.Count; i++)
                        {
                            IStorageItem item = items[i];
                            if (item == null) continue;
                            if (!string.IsNullOrEmpty(item.Path) && (File.Exists(item.Path) || Directory.Exists(item.Path)))
                            {
                                paths.Add(item.Path);
                            }
                            else if (item is StorageFile sf)
                            {
                                string saved = await CopyStorageFileToTempAsync(sf).ConfigureAwait(false);
                                if (!string.IsNullOrEmpty(saved)) paths.Add(saved);
                            }
                        }
                    }
                }
                else if (data.Contains(StandardDataFormats.Bitmap))
                {
                    RandomAccessStreamReference bmpRef = await data.GetBitmapAsync().AsTask().ConfigureAwait(false);
                    if (bmpRef != null)
                    {
                        string saved = await SaveStreamRefToTempAsync(bmpRef, "SharedImage_" + DateTime.UtcNow.Ticks + ".png").ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(saved)) paths.Add(saved);
                    }
                }
                else if (data.Contains(StandardDataFormats.WebLink))
                {
                    Uri uri = await data.GetWebLinkAsync().AsTask().ConfigureAwait(false);
                    if (uri != null) textPayload = uri.AbsoluteUri;
                }
                else if (data.Contains(StandardDataFormats.ApplicationLink))
                {
                    Uri uri = await data.GetApplicationLinkAsync().AsTask().ConfigureAwait(false);
                    if (uri != null) textPayload = uri.AbsoluteUri;
                }
                else if (data.Contains(StandardDataFormats.Text))
                {
                    textPayload = await data.GetTextAsync().AsTask().ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                try { op.ReportDataRetrieved(); } catch { }
                try { op.ReportCompleted(); } catch { }
            }

            if (paths.Count > 0)
            {
                if (!SendPipePaths(paths))
                {
                    StringBuilder argSb = new StringBuilder("--send");
                    for (int i = 0; i < paths.Count; i++)
                    {
                        argSb.Append(" \"").Append(paths[i]).Append("\"");
                    }
                    if (!EnsureMainAppRunning(waitForPipe: true, argsToLaunch: argSb.ToString()))
                    {
                        return;
                    }
                    // Also nudge pipe once booted in case launched minimized without paths
                    Thread.Sleep(200);
                }
            }
            else if (!string.IsNullOrWhiteSpace(textPayload))
            {
                string line = "CLIP|" + Convert.ToBase64String(Encoding.UTF8.GetBytes(textPayload));
                if (!SendPipeLine(line))
                {
                    if (EnsureMainAppRunning(waitForPipe: true, argsToLaunch: "--minimized"))
                    {
                        SendPipeLine(line);
                    }
                }
            }
        }

        private static async Task<string> CopyStorageFileToTempAsync(StorageFile sf)
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "PCControllerShared");
                Directory.CreateDirectory(dir);
                string safeName = string.IsNullOrWhiteSpace(sf.Name) ? ("shared_" + DateTime.UtcNow.Ticks) : Path.GetFileName(sf.Name);
                string dest = Path.Combine(dir, safeName);
                using (IRandomAccessStreamWithContentType src = await sf.OpenReadAsync().AsTask().ConfigureAwait(false))
                using (Stream inStream = src.AsStreamForRead())
                using (FileStream outStream = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await inStream.CopyToAsync(outStream).ConfigureAwait(false);
                }
                return dest;
            }
            catch { return null; }
        }

        private static async Task<string> SaveStreamRefToTempAsync(RandomAccessStreamReference bmpRef, string fileName)
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "PCControllerShared");
                Directory.CreateDirectory(dir);
                string dest = Path.Combine(dir, fileName);
                using (IRandomAccessStreamWithContentType src = await bmpRef.OpenReadAsync().AsTask().ConfigureAwait(false))
                using (Stream inStream = src.AsStreamForRead())
                using (FileStream outStream = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await inStream.CopyToAsync(outStream).ConfigureAwait(false);
                }
                return dest;
            }
            catch { return null; }
        }

        private static bool SendPipePaths(List<string> paths)
        {
            StringBuilder sb = new StringBuilder("SEND");
            for (int i = 0; i < paths.Count; i++)
            {
                sb.Append("|").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(paths[i])));
            }
            return SendPipeLine(sb.ToString());
        }

        private static bool SendPipeLine(string line)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (NamedPipeClientStream cli = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                    {
                        cli.Connect(500);
                        using (StreamWriter sw = new StreamWriter(cli, Encoding.UTF8))
                        {
                            sw.WriteLine(line);
                            sw.Flush();
                        }
                        return true;
                    }
                }
                catch { Thread.Sleep(120); }
            }
            return false;
        }

        private static bool EnsureMainAppRunning(bool waitForPipe, string argsToLaunch)
        {
            string exe = FindMainExe();
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, argsToLaunch ?? "");
                psi.UseShellExecute = true;
                Process.Start(psi);
                if (waitForPipe)
                {
                    for (int i = 0; i < 20; i++)
                    {
                        Thread.Sleep(200);
                        try
                        {
                            using (NamedPipeClientStream probe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                            {
                                probe.Connect(150);
                                return true;
                            }
                        }
                        catch { }
                    }
                }
                return true;
            }
            catch { return false; }
        }

        private static string FindMainExe()
        {
            string std = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "PCController", "PCController.exe");
            if (File.Exists(std)) return std;

            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("PCControllerApp") ?? k.GetValue("PCController");
                        if (v != null)
                        {
                            string s = v.ToString().Trim();
                            if (s.StartsWith("\""))
                            {
                                int end = s.IndexOf('"', 1);
                                if (end > 1) s = s.Substring(1, end - 1);
                            }
                            if (File.Exists(s)) return s;
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\*\shell\PCControllerSend\command", false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("");
                        if (v != null)
                        {
                            string s = v.ToString().Trim();
                            if (s.StartsWith("\""))
                            {
                                int end = s.IndexOf('"', 1);
                                if (end > 1) s = s.Substring(1, end - 1);
                            }
                            if (File.Exists(s)) return s;
                        }
                    }
                }
            }
            catch { }

            return null;
        }
    }
}
