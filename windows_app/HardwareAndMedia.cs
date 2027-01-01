using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PCControllerApp
{
    internal static class AudioEngine
    {
        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int GetChannelCount(out uint pnChannelCount);
            [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid id, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object aev);
        }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        private static readonly object AudioLock = new object();

        public static void WarmUp()
        {
            try { int v; bool m; GetState(out v, out m); } catch { }
        }

        private static bool WithEndpoint(Action<IAudioEndpointVolume> action)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice dev = null;
            object obj = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
                int hr = enumerator.GetDefaultAudioEndpoint(0, 1, out dev);
                if (hr != 0 || dev == null) return false;
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                hr = dev.Activate(ref iid, 23, IntPtr.Zero, out obj);
                if (hr != 0 || obj == null) return false;
                action((IAudioEndpointVolume)obj);
                return true;
            }
            catch { return false; }
            finally
            {
                try { if (obj != null) Marshal.ReleaseComObject(obj); } catch { }
                try { if (dev != null) Marshal.ReleaseComObject(dev); } catch { }
                try { if (enumerator != null) Marshal.ReleaseComObject(enumerator); } catch { }
            }
        }

        public static bool GetState(out int volume, out bool muted)
        {
            int v = 50;
            bool m = false;
            bool ok;
            lock (AudioLock)
            {
                ok = WithEndpoint(delegate(IAudioEndpointVolume epv)
                {
                    float level;
                    epv.GetMasterVolumeLevelScalar(out level);
                    epv.GetMute(out m);
                    v = (int)Math.Round(level * 100.0f);
                });
            }
            volume = v;
            muted = m;
            return ok;
        }

        public static bool SetVolume(int level)
        {
            lock (AudioLock)
            {
                return WithEndpoint(delegate(IAudioEndpointVolume epv)
                {
                    float scalar = Math.Max(0.0f, Math.Min(1.0f, level / 100.0f));
                    Guid ctx = Guid.Empty;
                    epv.SetMasterVolumeLevelScalar(scalar, ref ctx);
                    epv.SetMute(false, ref ctx);
                });
            }
        }

        public static bool SetMute(bool muted)
        {
            lock (AudioLock)
            {
                return WithEndpoint(delegate(IAudioEndpointVolume epv)
                {
                    Guid ctx = Guid.Empty;
                    epv.SetMute(muted, ref ctx);
                });
            }
        }

        public static bool ToggleMute(out int volume, out bool muted)
        {
            int v = 50;
            bool m = false;
            bool ok;
            lock (AudioLock)
            {
                ok = WithEndpoint(delegate(IAudioEndpointVolume epv)
                {
                    epv.GetMute(out m);
                    Guid ctx = Guid.Empty;
                    m = !m;
                    epv.SetMute(m, ref ctx);
                    float level;
                    epv.GetMasterVolumeLevelScalar(out level);
                    v = (int)Math.Round(level * 100.0f);
                });
            }
            volume = v;
            muted = m;
            return ok;
        }
    }

    internal static class InputEngine
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUT_UNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUT_UNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, int dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;

        private static readonly Dictionary<string, byte[]> Shortcuts = new Dictionary<string, byte[]>
        {
            { "esc", new byte[] { 0x1B } },
            { "space", new byte[] { 0x20 } },
            { "enter", new byte[] { 0x0D } },
            { "backspace", new byte[] { 0x08 } },
            { "tab", new byte[] { 0x09 } },
            { "delete", new byte[] { 0x2E } },
            { "win", new byte[] { 0x5B } },
            { "up", new byte[] { 0x26 } },
            { "down", new byte[] { 0x28 } },
            { "left", new byte[] { 0x25 } },
            { "right", new byte[] { 0x27 } },
            { "f5", new byte[] { 0x74 } },
            { "f11", new byte[] { 0x7A } },
            { "alt_tab", new byte[] { 0x12, 0x09 } },
            { "alt_f4", new byte[] { 0x12, 0x73 } },
            { "win_d", new byte[] { 0x5B, 0x44 } },
            { "ctrl_c", new byte[] { 0x11, 0x43 } },
            { "ctrl_v", new byte[] { 0x11, 0x56 } },
            { "ctrl_x", new byte[] { 0x11, 0x58 } },
            { "ctrl_z", new byte[] { 0x11, 0x5A } },
            { "ctrl_a", new byte[] { 0x11, 0x41 } },
            { "ctrl_w", new byte[] { 0x11, 0x57 } },
            { "ctrl_t", new byte[] { 0x11, 0x54 } },
        };

        public static bool HandleMouse(string action, int dx, int dy, int delta)
        {
#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                string payload = string.Format("M|{0}|{1}|{2}|{3}", action ?? "move", dx, dy, delta);
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
                return WinlogonHelper.RunInputActionOnActiveDesktop(b64, 2500);
            }
#endif
            if (action == "move") mouse_event(MOUSEEVENTF_MOVE, dx, dy, 0, 0);
            else if (action == "left_click") mouse_event(MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP, 0, 0, 0, 0);
            else if (action == "double_click")
            {
                mouse_event(MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP, 0, 0, 0, 0);
                Thread.Sleep(40);
                mouse_event(MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP, 0, 0, 0, 0);
            }
            else if (action == "right_click") mouse_event(MOUSEEVENTF_RIGHTDOWN | MOUSEEVENTF_RIGHTUP, 0, 0, 0, 0);
            else if (action == "middle_click") mouse_event(MOUSEEVENTF_MIDDLEDOWN | MOUSEEVENTF_MIDDLEUP, 0, 0, 0, 0);
            else if (action == "scroll") mouse_event(MOUSEEVENTF_WHEEL, 0, 0, delta, 0);
            else return false;
            return true;
        }

        public static bool ClickAtNormalized(double normX, double normY, string action, string screenTarget, int[] bounds, int delta, out int absX, out int absY)
        {
            int[] b = bounds;
            if (b == null || b.Length != 4 || b[2] <= 0 || b[3] <= 0)
            {
                b = ScreenCaptureEngine.GetCachedOrVirtualBounds(screenTarget);
            }
            double nx = Math.Max(0.0, Math.Min(1.0, normX));
            double ny = Math.Max(0.0, Math.Min(1.0, normY));
            absX = b[0] + (int)Math.Round(nx * (b[2] - 1));
            absY = b[1] + (int)Math.Round(ny * (b[3] - 1));

#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                string payload = string.Format("C|{0}|{1}|{2}|{3}", absX, absY, action ?? "left_click", delta);
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
                return WinlogonHelper.RunInputActionOnActiveDesktop(b64, 2500);
            }
#endif

            SetCursorPos(absX, absY);
            Thread.Sleep(18);

            if (action == "move" || action == "hover") return true;
            if (action == "scroll_up") return HandleMouse("scroll", 0, 0, Math.Abs(delta) > 0 ? Math.Abs(delta) : 240);
            if (action == "scroll_down") return HandleMouse("scroll", 0, 0, -(Math.Abs(delta) > 0 ? Math.Abs(delta) : 240));
            return HandleMouse(action, 0, 0, delta);
        }

        public static bool SendShortcut(string name)
        {
            byte[] keys;
            if (!Shortcuts.TryGetValue((name ?? "").ToLower().Trim(), out keys)) return false;
#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                string payload = "S|" + (name ?? "").ToLower().Trim();
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
                return WinlogonHelper.RunInputActionOnActiveDesktop(b64, 2500);
            }
#endif
            SendCombo(keys);
            return true;
        }

        public static void SendCombo(params byte[] vks)
        {
#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                StringBuilder sb = new StringBuilder("K|");
                for (int i = 0; i < vks.Length; i++) { if (i > 0) sb.Append(","); sb.Append(vks[i]); }
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));
                WinlogonHelper.RunInputActionOnActiveDesktop(b64, 2500);
                return;
            }
#endif
            for (int i = 0; i < vks.Length; i++) keybd_event(vks[i], 0, 0, 0);
            Thread.Sleep(20);
            for (int i = vks.Length - 1; i >= 0; i--) keybd_event(vks[i], 0, 2, 0);
        }

        public static void SendUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                string payload = "T|" + text;
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
                WinlogonHelper.RunInputActionOnActiveDesktop(b64, 3000);
                return;
            }
#endif
            List<INPUT> list = new List<INPUT>();
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    INPUT down = new INPUT { type = 1 };
                    down.u.ki = new KEYBDINPUT { wVk = 0x0D, wScan = 0, dwFlags = 0 };
                    INPUT up = new INPUT { type = 1 };
                    up.u.ki = new KEYBDINPUT { wVk = 0x0D, wScan = 0, dwFlags = 0x0002 };
                    list.Add(down);
                    list.Add(up);
                }
                else
                {
                    INPUT down = new INPUT { type = 1 };
                    down.u.ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = 0x0004 };
                    INPUT up = new INPUT { type = 1 };
                    up.u.ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = 0x0004 | 0x0002 };
                    list.Add(down);
                    list.Add(up);
                }
            }
            if (list.Count > 0)
            {
                SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf(typeof(INPUT)));
            }
        }
    }

    internal static class ScreenCaptureEngine
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetThreadDesktop(uint dwThreadId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        private static readonly Dictionary<string, int[]> LastBounds = new Dictionary<string, int[]>();
        private static readonly object BoundsLock = new object();
        private static ImageCodecInfo _cachedJpegCodec = null;
        private static bool _jpegCodecLookedUp = false;

        private const int PIPE_MAGIC_MJPG = 0x4D4A5047;

        public static ImageCodecInfo GetJpegCodec()
        {
            if (!_jpegCodecLookedUp)
            {
                _jpegCodecLookedUp = true;
                try
                {
                    ImageCodecInfo[] encoders = ImageCodecInfo.GetImageEncoders();
                    for (int i = 0; i < encoders.Length; i++)
                    {
                        if (encoders[i].MimeType == "image/jpeg")
                        {
                            _cachedJpegCodec = encoders[i];
                            break;
                        }
                    }
                }
                catch { }
            }
            return _cachedJpegCodec;
        }

        public static int[] GetCachedOrVirtualBounds(string target)
        {
            lock (BoundsLock)
            {
                int[] b;
                if (LastBounds.TryGetValue(target ?? "all", out b)) return b;
            }
            Rectangle r = GetBounds(target);
            return new int[] { r.Left, r.Top, r.Width, r.Height };
        }

        public static void UpdateCachedBounds(string target, int[] bounds)
        {
            if (bounds == null || bounds.Length != 4) return;
            lock (BoundsLock)
            {
                LastBounds[target ?? "all"] = bounds;
            }
        }

        private static Rectangle GetBounds(string target)
        {
            string t = (target ?? "all").ToLower().Trim();
            if (t == "1" || t == "primary" || t == "p") return Screen.PrimaryScreen.Bounds;
            if (t == "2" || t == "secondary" || t == "s")
            {
                Screen[] all = Screen.AllScreens;
                if (all.Length > 1) return all[0].Primary ? all[1].Bounds : all[0].Bounds;
                return Screen.PrimaryScreen.Bounds;
            }
            return SystemInformation.VirtualScreen;
        }

        public sealed class CaptureSession : IDisposable
        {
            private Bitmap _rawBmp;
            private Graphics _rawG;
            private Bitmap _scaledBmp;
            private Graphics _scaledG;
            private MemoryStream _ms = new MemoryStream(131072);
            private EncoderParameters _encParams;
            private long _lastQuality = -1;
            private ulong _lastSig = 0;
            private int _lastCurX = int.MinValue;
            private int _lastCurY = int.MinValue;
            private bool _hasLastFrame = false;
            private IntPtr _hInput = IntPtr.Zero;
            private IntPtr _hPrevDesktop = IntPtr.Zero;
            private long _lastDesktopAttachTick = 0;

            public void AttachDesktopIfNeeded(bool force)
            {
                long now = Environment.TickCount;
                if (!force && _hInput != IntPtr.Zero && unchecked(now - _lastDesktopAttachTick) < 1200) return;
                _lastDesktopAttachTick = now;
                DetachDesktop();
                try
                {
                    _hPrevDesktop = GetThreadDesktop(GetCurrentThreadId());
                    _hInput = OpenInputDesktop(0, false, 0x01FF);
                    if (_hInput != IntPtr.Zero) SetThreadDesktop(_hInput);
                }
                catch { }
            }

            private void DetachDesktop()
            {
                if (_hPrevDesktop != IntPtr.Zero)
                {
                    try { SetThreadDesktop(_hPrevDesktop); } catch { }
                    _hPrevDesktop = IntPtr.Zero;
                }
                if (_hInput != IntPtr.Zero)
                {
                    try { CloseDesktop(_hInput); } catch { }
                    _hInput = IntPtr.Zero;
                }
            }

            public bool CaptureFrame(
                string screenTarget,
                int quality,
                int maxWidth,
                bool skipIfUnchanged,
                out int[] bounds,
                out int[] cursor,
                out byte[] jpegBuffer,
                out int jpegLength)
            {
                bounds = null;
                cursor = null;
                jpegBuffer = null;
                jpegLength = 0;

                AttachDesktopIfNeeded(false);

                Rectangle r = GetBounds(screenTarget);
                if (r.Width < 16 || r.Height < 16) return false;

                bounds = new int[] { r.Left, r.Top, r.Width, r.Height };
                UpdateCachedBounds(screenTarget, bounds);

                Point cur = Cursor.Position;
                cursor = new int[] { cur.X, cur.Y };

                if (_rawBmp == null || _rawBmp.Width != r.Width || _rawBmp.Height != r.Height)
                {
                    DisposeBitmaps();
                    _rawBmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppPArgb);
                    _rawG = Graphics.FromImage(_rawBmp);
                    _rawG.CompositingMode = CompositingMode.SourceCopy;
                    _hasLastFrame = false;
                }

                try
                {
                    _rawG.CopyFromScreen(r.Location, Point.Empty, r.Size, CopyPixelOperation.SourceCopy);
                }
                catch
                {
                    AttachDesktopIfNeeded(true);
                    try
                    {
                        _rawG.CopyFromScreen(r.Location, Point.Empty, r.Size, CopyPixelOperation.SourceCopy);
                    }
                    catch
                    {
                        return false;
                    }
                }

                if (skipIfUnchanged && _hasLastFrame)
                {
                    ulong sig = ComputeQuickSignature(_rawBmp);
                    if (sig == _lastSig && cur.X == _lastCurX && cur.Y == _lastCurY)
                    {
                        return false; // unchanged
                    }
                    _lastSig = sig;
                }
                else
                {
                    _lastSig = ComputeQuickSignature(_rawBmp);
                }

                _lastCurX = cur.X;
                _lastCurY = cur.Y;
                _hasLastFrame = true;

                Bitmap encodeBmp = _rawBmp;
                if (maxWidth > 0 && r.Width > maxWidth)
                {
                    int outW = maxWidth;
                    int outH = Math.Max(16, (int)Math.Round((double)r.Height * maxWidth / r.Width));
                    if (_scaledBmp == null || _scaledBmp.Width != outW || _scaledBmp.Height != outH)
                    {
                        if (_scaledG != null) { _scaledG.Dispose(); _scaledG = null; }
                        if (_scaledBmp != null) { _scaledBmp.Dispose(); _scaledBmp = null; }
                        _scaledBmp = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
                        _scaledG = Graphics.FromImage(_scaledBmp);
                        _scaledG.CompositingMode = CompositingMode.SourceCopy;
                        _scaledG.CompositingQuality = CompositingQuality.HighSpeed;
                        _scaledG.InterpolationMode = InterpolationMode.Bilinear;
                        _scaledG.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                        _scaledG.SmoothingMode = SmoothingMode.None;
                    }
                    _scaledG.DrawImage(_rawBmp, 0, 0, outW, outH);
                    encodeBmp = _scaledBmp;
                }

                long q = Math.Max(25L, Math.Min(95L, quality));
                if (_encParams == null || _lastQuality != q)
                {
                    if (_encParams != null) _encParams.Dispose();
                    _encParams = new EncoderParameters(1);
                    _encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, q);
                    _lastQuality = q;
                }

                _ms.SetLength(0);
                _ms.Position = 0;
                ImageCodecInfo codec = GetJpegCodec();
                if (codec != null)
                {
                    encodeBmp.Save(_ms, codec, _encParams);
                }
                else
                {
                    encodeBmp.Save(_ms, ImageFormat.Jpeg);
                }

                jpegBuffer = _ms.GetBuffer();
                jpegLength = (int)_ms.Length;
                return jpegLength > 0;
            }

            private static ulong ComputeQuickSignature(Bitmap bmp)
            {
                ulong hash = 14695981039346656037UL;
                BitmapData data = null;
                try
                {
                    Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                    data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                    int stride = data.Stride;
                    int rows = 18;
                    int cols = 28;
                    int rowStep = Math.Max(1, bmp.Height / rows);
                    int colStep = Math.Max(1, bmp.Width / cols);
                    IntPtr scan0 = data.Scan0;
                    for (int y = rowStep / 2; y < bmp.Height; y += rowStep)
                    {
                        int rowOffset = y * stride;
                        for (int x = colStep / 2; x < bmp.Width; x += colStep)
                        {
                            int px = Marshal.ReadInt32(scan0, rowOffset + x * 4);
                            hash ^= (ulong)(uint)px;
                            hash *= 1099511628211UL;
                        }
                    }
                }
                catch { }
                finally
                {
                    if (data != null) try { bmp.UnlockBits(data); } catch { }
                }
                return hash;
            }

            private void DisposeBitmaps()
            {
                if (_scaledG != null) { try { _scaledG.Dispose(); } catch { } _scaledG = null; }
                if (_scaledBmp != null) { try { _scaledBmp.Dispose(); } catch { } _scaledBmp = null; }
                if (_rawG != null) { try { _rawG.Dispose(); } catch { } _rawG = null; }
                if (_rawBmp != null) { try { _rawBmp.Dispose(); } catch { } _rawBmp = null; }
            }

            public void Dispose()
            {
                DisposeBitmaps();
                if (_encParams != null) { try { _encParams.Dispose(); } catch { } _encParams = null; }
                if (_ms != null) { try { _ms.Dispose(); } catch { } _ms = null; }
                DetachDesktop();
            }
        }

        public static void RunPipeStreamLoop(string pipeName, string screenTarget, int quality, int fps, int maxWidth)
        {
            if (string.IsNullOrEmpty(pipeName)) return;
            fps = Math.Max(1, Math.Min(30, fps));
            quality = Math.Max(25, Math.Min(88, quality));
            int targetIntervalMs = Math.Max(33, 1000 / fps);

            NamedPipeClientStream pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None);
                pipe.Connect(4000);

                byte[] hdr = new byte[32];
                Stopwatch sw = Stopwatch.StartNew();
                long lastSentMs = -10000;

                using (CaptureSession session = new CaptureSession())
                {
                    while (pipe.IsConnected)
                    {
                        long frameStartMs = sw.ElapsedMilliseconds;
                        bool forceSend = (frameStartMs - lastSentMs) >= 600;
                        int[] bounds, cursor;
                        byte[] jpgBuf;
                        int jpgLen;

                        bool gotFrame = session.CaptureFrame(screenTarget, quality, maxWidth, !forceSend, out bounds, out cursor, out jpgBuf, out jpgLen);
                        if (gotFrame && jpgBuf != null && jpgLen > 0)
                        {
                            WriteInt32LE(hdr, 0, PIPE_MAGIC_MJPG);
                            WriteInt32LE(hdr, 4, bounds[0]);
                            WriteInt32LE(hdr, 8, bounds[1]);
                            WriteInt32LE(hdr, 12, bounds[2]);
                            WriteInt32LE(hdr, 16, bounds[3]);
                            WriteInt32LE(hdr, 20, cursor[0]);
                            WriteInt32LE(hdr, 24, cursor[1]);
                            WriteInt32LE(hdr, 28, jpgLen);

                            pipe.Write(hdr, 0, 32);
                            pipe.Write(jpgBuf, 0, jpgLen);
                            pipe.Flush();
                            lastSentMs = sw.ElapsedMilliseconds;
                        }

                        long elapsedMs = sw.ElapsedMilliseconds - frameStartMs;
                        int sleepMs = gotFrame ? (int)(targetIntervalMs - elapsedMs) : Math.Min(25, targetIntervalMs);
                        if (sleepMs > 0) Thread.Sleep(sleepMs);
                    }
                }
            }
            catch { }
            finally
            {
                if (pipe != null) try { pipe.Dispose(); } catch { }
            }
        }

        private static void WriteInt32LE(byte[] buf, int offset, int val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = (byte)((val >> 16) & 0xFF);
            buf[offset + 3] = (byte)((val >> 24) & 0xFF);
        }

        public static byte[] CaptureJpegBytes(string screenTarget, int quality, out int[] bounds, out int[] cursor)
        {
            return CaptureJpegBytes(screenTarget, quality, 0, out bounds, out cursor);
        }

        public static byte[] CaptureJpegBytes(string screenTarget, int quality, int maxWidth, out int[] bounds, out int[] cursor)
        {
            bounds = null;
            cursor = null;
#if SERVICE_HOST
            if (MachinePaths.IsRunningAsSystem())
            {
                return WinlogonHelper.CaptureWinlogonJpeg(screenTarget, quality, out bounds, out cursor);
            }
#endif
            try
            {
                using (CaptureSession session = new CaptureSession())
                {
                    byte[] jpgBuf;
                    int jpgLen;
                    if (!session.CaptureFrame(screenTarget, quality, maxWidth, false, out bounds, out cursor, out jpgBuf, out jpgLen))
                        return null;
                    byte[] result = new byte[jpgLen];
                    Buffer.BlockCopy(jpgBuf, 0, result, 0, jpgLen);
                    return result;
                }
            }
            catch { return null; }
        }
    }

    internal static class TelemetryEngine
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength; public uint dwMemoryLoad;
            public ulong ullTotalPhys; public ulong ullAvailPhys;
            public ulong ullTotalPageFile; public ulong ullAvailPageFile;
            public ulong ullTotalVirtual; public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus; public byte BatteryFlag; public byte BatteryLifePercent;
            public byte SystemStatusFlag; public uint BatteryLifeTime; public uint BatteryFullLifeTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        public static double CpuPercent = 0.0;
        private static volatile bool _running = false;
        private static readonly AutoResetEvent _wakeSignal = new AutoResetEvent(false);
        private static readonly object _sampleLock = new object();
        private static readonly object _historyLock = new object();
        private static readonly List<float> _cpuHistory = new List<float>();
        private static readonly List<float> _ramHistory = new List<float>();
        private static long _lastRequestUtcTicks = 0;
        private static long _lastSampleUtcTicks = 0;
        private static ulong _prevI = 0, _prevK = 0, _prevU = 0;

        public static float[] GetCpuHistory()
        {
            lock (_historyLock) { return _cpuHistory.ToArray(); }
        }

        public static float[] GetRamHistory()
        {
            lock (_historyLock) { return _ramHistory.ToArray(); }
        }

        private static void RecordHistory(float cpu, float ram)
        {
            lock (_historyLock)
            {
                _cpuHistory.Add(cpu);
                _ramHistory.Add(ram);
                if (_cpuHistory.Count > 40) _cpuHistory.RemoveAt(0);
                if (_ramHistory.Count > 40) _ramHistory.RemoveAt(0);
            }
        }

        public static void Start()
        {
            _running = true;
            Thread t = new Thread(SamplerLoop);
            t.IsBackground = true;
            t.Name = "TelemetryOnDemand";
            t.Start();
        }

        public static void Stop()
        {
            _running = false;
            try { _wakeSignal.Set(); } catch { }
        }

        private static ulong ToUInt64(FILETIME ft) { return ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime; }

        private static void SampleCpuOnce()
        {
            lock (_sampleLock)
            {
                FILETIME fi, fk, fu;
                if (GetSystemTimes(out fi, out fk, out fu))
                {
                    ulong iNow = ToUInt64(fi), kNow = ToUInt64(fk), uNow = ToUInt64(fu);
                    if (_prevK > 0)
                    {
                        ulong di = iNow - _prevI;
                        ulong dk = kNow - _prevK;
                        ulong du = uNow - _prevU;
                        ulong total = dk + du;
                        if (total > 0)
                        {
                            CpuPercent = Math.Round(Math.Max(0.0, Math.Min(100.0, ((total - di) / (double)total) * 100.0)), 1);
                        }
                    }
                    _prevI = iNow; _prevK = kNow; _prevU = uNow;
                    Interlocked.Exchange(ref _lastSampleUtcTicks, DateTime.UtcNow.Ticks);
                }
            }
        }

        private static void EnsureFreshCpuOnDemand(bool allowSleep)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            Interlocked.Exchange(ref _lastRequestUtcTicks, nowTicks);
            long lastSample = Interlocked.Read(ref _lastSampleUtcTicks);
            if (allowSleep && (lastSample == 0 || (nowTicks - lastSample) > TimeSpan.FromSeconds(5).Ticks))
            {
                // Cold wake after idle: baseline + brief 120ms sample once on HTTP thread so initial readout is live
                lock (_sampleLock) { _prevK = 0; }
                SampleCpuOnce();
                Thread.Sleep(120);
                SampleCpuOnce();
            }
            try { _wakeSignal.Set(); } catch { }
        }

        private static void SamplerLoop()
        {
            while (_running)
            {
                // Block with 0 CPU wakeups until an active UI or Android client requests stats
                _wakeSignal.WaitOne();
                while (_running)
                {
                    long elapsedTicks = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastRequestUtcTicks);
                    if (elapsedTicks > TimeSpan.FromSeconds(12).Ticks)
                    {
                        break;
                    }
                    try
                    {
                        SampleCpuOnce();
                        MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
                        ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                        float ramLoad = GlobalMemoryStatusEx(ref ms) ? (float)ms.dwMemoryLoad : 0f;
                        RecordHistory((float)CpuPercent, ramLoad);
                    }
                    catch { }
                    Thread.Sleep(1500);
                }
            }
        }

        public static string GetActiveWindowTitle()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return "";
                StringBuilder sb = new StringBuilder(256);
                GetWindowTextW(hwnd, sb, sb.Capacity);
                return sb.ToString().Trim();
            }
            catch { return ""; }
        }

        public static Dictionary<string, object> GetStats()
        {
            return GetStatsInternal(true);
        }

        public static Dictionary<string, object> GetStatsNonBlocking()
        {
            return GetStatsInternal(false);
        }

        private static Dictionary<string, object> GetStatsInternal(bool allowSleep)
        {
            EnsureFreshCpuOnDemand(allowSleep);
            double ramTot = 0, ramUsed = 0;
            int ramPct = 0;
            try
            {
                MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
                ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (GlobalMemoryStatusEx(ref ms))
                {
                    ramTot = Math.Round(ms.ullTotalPhys / (1024.0 * 1024 * 1024), 1);
                    ramUsed = Math.Round((ms.ullTotalPhys - ms.ullAvailPhys) / (1024.0 * 1024 * 1024), 1);
                    ramPct = (int)ms.dwMemoryLoad;
                }
            }
            catch { }

            double diskTot = 0, diskFree = 0;
            int diskPct = 0;
            try
            {
                string root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                DriveInfo di = new DriveInfo(root);
                if (di.IsReady)
                {
                    diskTot = Math.Round(di.TotalSize / (1024.0 * 1024 * 1024), 1);
                    diskFree = Math.Round(di.AvailableFreeSpace / (1024.0 * 1024 * 1024), 1);
                    diskPct = di.TotalSize > 0 ? (int)(((di.TotalSize - di.AvailableFreeSpace) * 100L) / di.TotalSize) : 0;
                }
            }
            catch { }

            Dictionary<string, object> battery = null;
            try
            {
                SYSTEM_POWER_STATUS sps;
                if (GetSystemPowerStatus(out sps) && sps.BatteryFlag != 128 && sps.BatteryLifePercent <= 100)
                {
                    battery = new Dictionary<string, object>();
                    battery["percent"] = (int)sps.BatteryLifePercent;
                    battery["plugged"] = sps.ACLineStatus == 1;
                }
            }
            catch { }

            int uptimeSec = 0;
            try { uptimeSec = (int)(GetTickCount64() / 1000UL); } catch { }

            int vol; bool muted;
            AudioEngine.GetState(out vol, out muted);
            List<string> ips = NetworkUtils.GetLocalIps();

            Dictionary<string, object> d = new Dictionary<string, object>();
            d["status"] = "success";
            d["version"] = AppPaths.Version;
            d["edition"] = "Desktop App";
            d["hostname"] = Environment.MachineName;
            d["os"] = Environment.OSVersion.VersionString;
            d["ips"] = ips;
            d["primary_ip"] = ips.Count > 0 ? ips[0] : "127.0.0.1";
            d["local_time"] = DateTime.Now.ToString("yyyy-MM-dd hh:mm:ss tt");
            d["uptime_sec"] = uptimeSec;
            d["uptime_human"] = uptimeSec > 0 ? PowerManager.FormatDuration(uptimeSec) : "Unknown";
            d["cpu_percent"] = CpuPercent;
            d["ram_used_gb"] = ramUsed;
            d["ram_total_gb"] = ramTot;
            d["ram_percent"] = ramPct;
            d["disk_free_gb"] = diskFree;
            d["disk_total_gb"] = diskTot;
            d["disk_percent"] = diskPct;
            d["battery"] = battery;
            d["volume"] = vol;
            d["muted"] = muted;
            d["active_window"] = GetActiveWindowTitle();
            d["power_timer"] = PowerManager.GetActiveStatus();
            d["active_transfers"] = TransferRegistry.GetActiveCount();
            d["outbox_pending"] = OutboxManager.GetPendingCount();
            d["silent_mode"] = Program.Settings != null && Program.Settings.silent_mode;
            d["dnd"] = Program.Settings != null && Program.Settings.silent_mode;
            d["dnd_allow_errors"] = Program.Settings != null && Program.Settings.dnd_allow_errors;
            string lockState = SessionStateHelper.GetSessionLockState();
            d["session_state"] = lockState;
            d["locked"] = (lockState == "locked" || lockState == "no_session");
            d["service_mode"] = MachinePaths.IsServiceModeEnabled();
            d["running_as_system"] = MachinePaths.IsRunningAsSystem();
            d["provider_installed"] = MachinePaths.IsCredentialProviderInstalled();
            d["provider_connected"] = UnlockPipeServer.IsProviderConnected;
            Dictionary<string, object> uMeta = UnlockVault.GetMetadata();
            d["unlock_configured"] = uMeta["configured"];
            return d;
        }
    }

    internal static class VideoLooperEngine
    {
        public const string MpvPath = @"C:\Apps\mpv\mpv.exe";
        public const string RainVideo = @"F:\ZPCController\Rain.mp4";
        public const string MessiVideo = @"F:\ZPCController\Messi.mp4";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        public static void KillMpv()
        {
            string[] names = new string[] { "mpv" };
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    Process[] procs = Process.GetProcessesByName(names[i]);
                    for (int j = 0; j < procs.Length; j++) { try { procs[j].Kill(); } catch { } }
                }
                catch { }
            }
        }

        public static void MinimizeAllWindows()
        {
            try
            {
                InputEngine.SendCombo(0x5B, 0x4D); // Win + M
                ProcessStartInfo psi = new ProcessStartInfo("powershell", "-NoProfile -Command \"(New-Object -ComObject Shell.Application).MinimizeAll()\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process p = Process.Start(psi)) { if (p != null) p.WaitForExit(1500); }
            }
            catch { }
        }

        public static void PinMpvTopmost()
        {
            Thread t = new Thread(delegate()
            {
                for (int i = 0; i < 12; i++)
                {
                    Thread.Sleep(150);
                    IntPtr hwnd = FindWindowW("mpv", null);
                    if (hwnd != IntPtr.Zero)
                    {
                        try
                        {
                            ShowWindow(hwnd, 3);
                            SetForegroundWindow(hwnd);
                            SetWindowPos(hwnd, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040);
                        }
                        catch { }
                        break;
                    }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public static string GetLastLoopVideo()
        {
            try
            {
                if (File.Exists(AppPaths.LastLoopFile))
                {
                    string p = File.ReadAllText(AppPaths.LastLoopFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                }
            }
            catch { }
            return File.Exists(MessiVideo) ? MessiVideo : null;
        }

        public static Dictionary<string, object> PlayLoop(string videoPath)
        {
            Dictionary<string, object> res = new Dictionary<string, object>();
            if (string.IsNullOrWhiteSpace(videoPath))
            {
                res["status"] = "error"; res["message"] = "No video file specified."; return res;
            }

            string raw = videoPath.Trim().Trim('"', '\'');
            string target = raw;
            if (!File.Exists(target))
            {
                string[] dirs = new string[] {
                    Program.Settings.GetEffectiveUploadDir(),
                    @"F:\ZPCController",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos")
                };
                bool found = false;
                for (int i = 0; i < dirs.Length; i++)
                {
                    string c = Path.Combine(dirs[i], raw);
                    if (File.Exists(c)) { target = c; found = true; break; }
                }
                if (!found)
                {
                    res["status"] = "error"; res["message"] = "Video file not found: " + raw; return res;
                }
            }

            string mpvExec = File.Exists(MpvPath) ? MpvPath : "mpv";
            KillMpv();
            MinimizeAllWindows();
            AudioEngine.SetVolume(16);

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = mpvExec;
                psi.Arguments = string.Format("--fs --ontop --ontop-level=system --focus-on=all --no-border --loop-file=inf \"{0}\"", target);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
                PinMpvTopmost();
                try { File.WriteAllText(AppPaths.LastLoopFile, target, Encoding.UTF8); } catch { }

                res["status"] = "success";
                res["message"] = string.Format("🎬 Playing '{0}' in fullscreen loop at 16% volume! Send 'stop' to exit.", Path.GetFileName(target));
            }
            catch (Exception ex)
            {
                res["status"] = "error"; res["message"] = "Failed to launch mpv: " + ex.Message;
            }
            return res;
        }

        public static void PlayAmbientRain(bool minimized)
        {
            string mpvExec = File.Exists(MpvPath) ? MpvPath : "mpv";
            KillMpv();
            AudioEngine.SetVolume(28);
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = mpvExec;
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            if (minimized)
            {
                MinimizeAllWindows();
                psi.Arguments = string.Format("--window-minimized=yes --loop-file=inf \"{0}\"", RainVideo);
                Process.Start(psi);
                Thread t = new Thread(delegate() { Thread.Sleep(500); MinimizeAllWindows(); });
                t.IsBackground = true;
                t.Start();
            }
            else
            {
                psi.Arguments = string.Format("--fs --ontop --ontop-level=system --focus-on=all --no-border --loop-file=inf \"{0}\"", RainVideo);
                Process.Start(psi);
                PinMpvTopmost();
            }
        }
    }
}
