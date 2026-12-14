using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Media;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PCRemoteUI
{
    internal static class Program
    {
        public static int ServerPort = 5050;
        public static int UiPort = 5052;
        public static string ServerDir = AppDomain.CurrentDomain.BaseDirectory;
        public static string SettingsPath;
        public static UiSettings Settings;
        public static TrayController Tray;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        private delegate bool SetProcessDpiAwarenessContextDelegate(IntPtr value);

        [STAThread]
        private static void Main(string[] args)
        {
            ParseArgs(args);
            InitDpi();

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\PCRemoteUI_SingleInstance_v3", out createdNew))
            {
                if (!createdNew)
                {
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                SettingsPath = Path.Combine(ServerDir, "ui_settings.json");
                Settings = UiSettings.Load(SettingsPath);

                SoundEngine.WarmUp();
                AudioEngine.WarmUp();

                Tray = new TrayController();
                IpcServer ipc = new IpcServer(UiPort);
                ipc.Start();

                Application.Run();
                ipc.Stop();
            }
        }

        private static void ParseArgs(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length)
                {
                    int p;
                    if (int.TryParse(args[i + 1], out p) && p > 0) ServerPort = p;
                }
                else if (args[i] == "--ui-port" && i + 1 < args.Length)
                {
                    int p;
                    if (int.TryParse(args[i + 1], out p) && p > 0) UiPort = p;
                }
                else if (args[i] == "--server-dir" && i + 1 < args.Length)
                {
                    if (Directory.Exists(args[i + 1])) ServerDir = args[i + 1];
                }
            }
        }

        private static void InitDpi()
        {
            try
            {
                IntPtr user32 = GetModuleHandle("user32.dll");
                IntPtr proc = GetProcAddress(user32, "SetProcessDpiAwarenessContext");
                if (proc != IntPtr.Zero)
                {
                    SetProcessDpiAwarenessContextDelegate fn =
                        (SetProcessDpiAwarenessContextDelegate)Marshal.GetDelegateForFunctionPointer(
                            proc, typeof(SetProcessDpiAwarenessContextDelegate));
                    if (fn(new IntPtr(-4))) return;
                }
            }
            catch { }
            try { SetProcessDPIAware(); } catch { }
        }
    }

    internal class UiSettings
    {
        public bool sounds_enabled = true;
        public bool silent_mode = false;
        public string ui_token = "";

        public static UiSettings Load(string path)
        {
            UiSettings s = new UiSettings();
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
                    if (d != null)
                    {
                        if (d.ContainsKey("sounds_enabled")) s.sounds_enabled = Convert.ToBoolean(d["sounds_enabled"]);
                        if (d.ContainsKey("silent_mode")) s.silent_mode = Convert.ToBoolean(d["silent_mode"]);
                        if (d.ContainsKey("ui_token") && d["ui_token"] != null) s.ui_token = d["ui_token"].ToString();
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save(string path)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["sounds_enabled"] = sounds_enabled;
                d["silent_mode"] = silent_mode;
                d["ui_token"] = ui_token;
                File.WriteAllText(path, ser.Serialize(d), Encoding.UTF8);
            }
            catch { }
        }
    }

    internal static class SoundEngine
    {
        private static readonly Dictionary<string, byte[]> Cache = new Dictionary<string, byte[]>();
        private static readonly object PlayLock = new object();

        public static void WarmUp()
        {
            try
            {
                Cache["start"] = BuildChordSequence(new double[][] {
                    new double[] { 587.33, 0.09, 0.22 },
                    new double[] { 880.00, 0.14, 0.24 }
                }, 0.045);

                Cache["done"] = BuildChordSequence(new double[][] {
                    new double[] { 523.25, 0.08, 0.24 },
                    new double[] { 659.25, 0.08, 0.24 },
                    new double[] { 783.99, 0.09, 0.25 },
                    new double[] { 1046.50, 0.22, 0.28 }
                }, 0.045);

                Cache["received"] = BuildChordSequence(new double[][] {
                    new double[] { 659.25, 0.09, 0.24 },
                    new double[] { 987.77, 0.09, 0.24 },
                    new double[] { 1318.51, 0.20, 0.24 }
                }, 0.045);

                Cache["clip"] = BuildChordSequence(new double[][] {
                    new double[] { 880.00, 0.075, 0.16 }
                }, 0.0);

                Cache["pair"] = BuildChordSequence(new double[][] {
                    new double[] { 587.33, 0.10, 0.26 },
                    new double[] { 880.00, 0.10, 0.26 },
                    new double[] { 1174.66, 0.22, 0.28 }
                }, 0.055);

                Cache["error"] = BuildChordSequence(new double[][] {
                    new double[] { 349.23, 0.12, 0.24 },
                    new double[] { 261.63, 0.20, 0.24 }
                }, 0.06);
            }
            catch { }
        }

        public static void Play(string kind)
        {
            if (string.IsNullOrEmpty(kind) || kind == "none") return;
            if (Program.Settings == null || !Program.Settings.sounds_enabled || Program.Settings.silent_mode) return;

            byte[] wav;
            if (!Cache.TryGetValue(kind.ToLower(), out wav))
            {
                if (!Cache.TryGetValue("start", out wav)) return;
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                lock (PlayLock)
                {
                    try
                    {
                        using (MemoryStream ms = new MemoryStream(wav))
                        using (SoundPlayer sp = new SoundPlayer(ms))
                        {
                            sp.Play();
                        }
                    }
                    catch { }
                }
            });
        }

        private static byte[] BuildChordSequence(double[][] notes, double gapSec)
        {
            int sampleRate = 44100;
            double totalSec = 0.06;
            for (int i = 0; i < notes.Length; i++)
            {
                totalSec += notes[i][1] + (i < notes.Length - 1 ? gapSec : 0.0);
            }
            int totalSamples = (int)(totalSec * sampleRate);
            double[] mix = new double[totalSamples];

            double cursorSec = 0.0;
            for (int n = 0; n < notes.Length; n++)
            {
                double freq = notes[n][0];
                double dur = notes[n][1];
                double amp = notes[n][2];
                int startSample = (int)(cursorSec * sampleRate);
                int noteSamples = (int)(dur * sampleRate);
                double tailDur = dur + 0.08;
                int tailSamples = (int)(tailDur * sampleRate);

                for (int i = 0; i < tailSamples && (startSample + i) < totalSamples; i++)
                {
                    double t = (double)i / sampleRate;
                    double envAttack = t < 0.012 ? (0.5 - 0.5 * Math.Cos(Math.PI * t / 0.012)) : 1.0;
                    double envDecay = Math.Exp(-t * (4.8 / tailDur));
                    double wave = Math.Sin(2.0 * Math.PI * freq * t) * 0.72
                                + Math.Sin(4.0 * Math.PI * freq * t) * 0.20
                                + Math.Sin(6.0 * Math.PI * freq * t) * 0.08;
                    mix[startSample + i] += wave * amp * envAttack * envDecay;
                }
                cursorSec += dur + gapSec;
            }

            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ms))
            {
                int dataBytes = totalSamples * 2;
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)1);
                bw.Write(sampleRate);
                bw.Write(sampleRate * 2);
                bw.Write((short)2);
                bw.Write((short)16);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);

                for (int i = 0; i < totalSamples; i++)
                {
                    double clamped = Math.Max(-0.95, Math.Min(0.95, mix[i]));
                    bw.Write((short)(clamped * 32767.0));
                }
                bw.Flush();
                return ms.ToArray();
            }
        }
    }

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

        private static IAudioEndpointVolume GetEndpoint()
        {
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
            IMMDevice dev;
            enumerator.GetDefaultAudioEndpoint(0, 1, out dev);
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            object obj;
            dev.Activate(ref iid, 23, IntPtr.Zero, out obj);
            return (IAudioEndpointVolume)obj;
        }

        public static bool GetState(out int volume, out bool muted)
        {
            volume = 50;
            muted = false;
            lock (AudioLock)
            {
                try
                {
                    IAudioEndpointVolume epv = GetEndpoint();
                    float level;
                    epv.GetMasterVolumeLevelScalar(out level);
                    epv.GetMute(out muted);
                    volume = (int)Math.Round(level * 100.0f);
                    return true;
                }
                catch { return false; }
            }
        }

        public static bool SetVolume(int level)
        {
            lock (AudioLock)
            {
                try
                {
                    IAudioEndpointVolume epv = GetEndpoint();
                    float scalar = Math.Max(0.0f, Math.Min(1.0f, level / 100.0f));
                    Guid ctx = Guid.Empty;
                    epv.SetMasterVolumeLevelScalar(scalar, ref ctx);
                    epv.SetMute(false, ref ctx);
                    return true;
                }
                catch { return false; }
            }
        }

        public static bool ToggleMute(out int volume, out bool muted)
        {
            volume = 50;
            muted = false;
            lock (AudioLock)
            {
                try
                {
                    IAudioEndpointVolume epv = GetEndpoint();
                    epv.GetMute(out muted);
                    Guid ctx = Guid.Empty;
                    muted = !muted;
                    epv.SetMute(muted, ref ctx);
                    float level;
                    epv.GetMasterVolumeLevelScalar(out level);
                    volume = (int)Math.Round(level * 100.0f);
                    return true;
                }
                catch { return false; }
            }
        }
    }

    internal class ToastPayload
    {
        public string id = "";
        public string kind = "info";       // transfer_out, transfer_in, clipboard, success, warning, error, info
        public string title = "";
        public string subtitle = "";
        public string badge = "";
        public string meta = "";
        public int progress = -1;          // -1 = no progress bar, -2 = indeterminate shimmer, 0..100 = bar
        public bool can_cancel = false;
        public string file_path = "";
        public string folder_path = "";
        public int duration_ms = 4200;     // 0 = sticky while running
        public string sound = "";
    }

    internal static class ToastManager
    {
        private static readonly List<GlassToastForm> Active = new List<GlassToastForm>();
        private static Control UiInvoker;

        public static void Init(Control invoker)
        {
            UiInvoker = invoker;
        }

        public static void ShowOrUpdate(ToastPayload payload)
        {
            if (UiInvoker == null || UiInvoker.IsDisposed) return;
            try
            {
                UiInvoker.BeginInvoke((MethodInvoker)delegate
                {
                    if (Program.Settings != null && Program.Settings.silent_mode &&
                        payload.kind != "error" && payload.kind != "transfer_out" && payload.kind != "transfer_in")
                    {
                        return;
                    }

                    GlassToastForm existing = null;
                    if (!string.IsNullOrEmpty(payload.id))
                    {
                        for (int i = 0; i < Active.Count; i++)
                        {
                            if (Active[i].ToastId == payload.id && !Active[i].IsClosingOut)
                            {
                                existing = Active[i];
                                break;
                            }
                        }
                    }

                    if (existing != null)
                    {
                        existing.UpdatePayload(payload);
                    }
                    else
                    {
                        while (Active.Count >= 4)
                        {
                            GlassToastForm oldest = Active[0];
                            Active.RemoveAt(0);
                            oldest.DismissImmediate();
                        }
                        GlassToastForm form = new GlassToastForm(payload);
                        Active.Add(form);
                        RepositionAll();
                        form.Show();
                        form.StartEntryAnimation();
                    }

                    if (!string.IsNullOrEmpty(payload.sound))
                    {
                        SoundEngine.Play(payload.sound);
                    }
                });
            }
            catch { }
        }

        public static void RemoveToast(GlassToastForm form)
        {
            Active.Remove(form);
            RepositionAll();
        }

        public static void RepositionAll()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            float scale = GetDpiScale();
            int marginRight = (int)(18 * scale);
            int marginBottom = (int)(18 * scale);
            int gap = (int)(10 * scale);
            int yCursor = wa.Bottom - marginBottom;

            for (int i = Active.Count - 1; i >= 0; i--)
            {
                GlassToastForm f = Active[i];
                int targetX = wa.Right - f.CardWidth - marginRight;
                int targetY = yCursor - f.CardHeight;
                f.SetTargetPosition(targetX, targetY);
                yCursor = targetY - gap;
            }
        }

        public static float GetDpiScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    return Math.Max(1.0f, g.DpiX / 96.0f);
                }
            }
            catch { return 1.0f; }
        }
    }

    internal class GlassToastForm : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx; public int cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        private const int WS_EX_LAYERED = 0x80000;
        private const int WS_EX_TOOLWINDOW = 0x80;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int ULW_ALPHA = 0x02;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;

        public string ToastId { get; private set; }
        public int CardWidth { get; private set; }
        public int CardHeight { get; private set; }
        public bool IsClosingOut { get; private set; }

        private ToastPayload _payload;
        private readonly float _scale;
        private readonly int _shadowPad;
        private int _targetX;
        private int _targetY;
        private double _currentX;
        private double _currentY;
        private double _opacity = 0.0;
        private double _animStep = 0.0;
        private bool _entering = true;
        private bool _exiting = false;
        private bool _hovered = false;
        private int _hoverBtn = 0; // 0=none, 1=close, 2=cancel, 3=openFile, 4=openFolder
        private int _shimmerTick = 0;
        private long _autoDismissAtMs = 0;

        private static long NowMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        private Rectangle _rectClose = Rectangle.Empty;
        private Rectangle _rectCancel = Rectangle.Empty;
        private Rectangle _rectOpenFile = Rectangle.Empty;
        private Rectangle _rectOpenFolder = Rectangle.Empty;

        private readonly System.Windows.Forms.Timer _animTimer;

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
                return cp;
            }
        }

        public GlassToastForm(ToastPayload payload)
        {
            _payload = payload;
            ToastId = payload.id ?? "";
            _scale = ToastManager.GetDpiScale();
            _shadowPad = (int)(12 * _scale);
            ComputeCardSize();

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            Width = CardWidth;
            Height = CardHeight;

            _animTimer = new System.Windows.Forms.Timer();
            _animTimer.Interval = 16;
            _animTimer.Tick += OnAnimTick;

            ResetDismissTimer();
        }

        private void ComputeCardSize()
        {
            bool hasProgress = _payload.progress >= 0 || _payload.progress == -2;
            bool hasActions = _payload.can_cancel || !string.IsNullOrEmpty(_payload.file_path) || !string.IsNullOrEmpty(_payload.folder_path);
            bool hasMeta = !string.IsNullOrEmpty(_payload.meta);

            int innerW = (int)(382 * _scale);
            int innerH = (int)(82 * _scale);
            if (hasProgress) innerH += (int)(22 * _scale);
            if (hasMeta && !hasProgress) innerH += (int)(16 * _scale);
            if (hasActions) innerH += (int)(34 * _scale);

            CardWidth = innerW + _shadowPad * 2;
            CardHeight = innerH + _shadowPad * 2;
        }

        public void SetTargetPosition(int x, int y)
        {
            _targetX = x;
            _targetY = y;
            if (_entering && _animStep <= 0.01)
            {
                _currentX = x + (int)(44 * _scale);
                _currentY = y;
                Location = new Point((int)_currentX, (int)_currentY);
            }
        }

        public void StartEntryAnimation()
        {
            _entering = true;
            _exiting = false;
            _animStep = 0.0;
            _animTimer.Start();
            RenderFrame();
        }

        public void UpdatePayload(ToastPayload payload)
        {
            _payload = payload;
            int oldH = CardHeight;
            ComputeCardSize();
            if (CardHeight != oldH)
            {
                Size = new Size(CardWidth, CardHeight);
                ToastManager.RepositionAll();
            }
            if (_exiting)
            {
                _exiting = false;
                IsClosingOut = false;
                _entering = true;
                _animStep = 0.3;
            }
            ResetDismissTimer();
            RenderFrame();
        }

        private void ResetDismissTimer()
        {
            if (_payload.duration_ms > 0)
            {
                _autoDismissAtMs = NowMs() + _payload.duration_ms;
            }
            else
            {
                _autoDismissAtMs = 0;
            }
        }

        public void DismissImmediate()
        {
            _animTimer.Stop();
            IsClosingOut = true;
            try { Close(); } catch { }
        }

        private void BeginExit()
        {
            if (_exiting) return;
            _exiting = true;
            _entering = false;
            IsClosingOut = true;
            _animStep = 0.0;
            _animTimer.Start();
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            bool needRedraw = false;

            if (_entering)
            {
                _animStep = Math.Min(1.0, _animStep + 0.085);
                double ease = 1.0 - Math.Pow(1.0 - _animStep, 3.0);
                _opacity = ease;
                _currentX = (_targetX + (44 * _scale)) * (1.0 - ease) + _targetX * ease;
                _currentY = _currentY + (_targetY - _currentY) * 0.28;
                needRedraw = true;
                if (_animStep >= 1.0)
                {
                    _entering = false;
                    _currentX = _targetX;
                    _currentY = _targetY;
                    _opacity = 1.0;
                }
            }
            else if (_exiting)
            {
                _animStep = Math.Min(1.0, _animStep + 0.11);
                double ease = _animStep * _animStep;
                _opacity = 1.0 - ease;
                _currentX = _targetX + (38 * _scale) * ease;
                needRedraw = true;
                if (_animStep >= 1.0)
                {
                    _animTimer.Stop();
                    ToastManager.RemoveToast(this);
                    try { Close(); } catch { }
                    return;
                }
            }
            else
            {
                if (Math.Abs(_currentY - _targetY) > 0.6 || Math.Abs(_currentX - _targetX) > 0.6)
                {
                    _currentX += (_targetX - _currentX) * 0.25;
                    _currentY += (_targetY - _currentY) * 0.25;
                    needRedraw = true;
                }

                if (_payload.progress == -2 || (_payload.progress >= 0 && _payload.progress < 100))
                {
                    _shimmerTick = (_shimmerTick + 1) % 120;
                    if (_shimmerTick % 2 == 0) needRedraw = true;
                }

                if (_autoDismissAtMs > 0 && !_hovered && NowMs() >= _autoDismissAtMs)
                {
                    BeginExit();
                    return;
                }
            }

            if (needRedraw)
            {
                RenderFrame();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _hovered = true;
            int prev = _hoverBtn;
            if (_rectClose.Contains(e.Location)) _hoverBtn = 1;
            else if (_rectCancel.Contains(e.Location)) _hoverBtn = 2;
            else if (_rectOpenFile.Contains(e.Location)) _hoverBtn = 3;
            else if (_rectOpenFolder.Contains(e.Location)) _hoverBtn = 4;
            else _hoverBtn = 0;

            Cursor = _hoverBtn > 0 ? Cursors.Hand : Cursors.Default;
            if (prev != _hoverBtn) RenderFrame();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            if (_payload.duration_ms > 0)
            {
                _autoDismissAtMs = Math.Max(_autoDismissAtMs, NowMs() + 1800);
            }
            if (_hoverBtn != 0)
            {
                _hoverBtn = 0;
                Cursor = Cursors.Default;
                RenderFrame();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            if (_rectClose.Contains(e.Location))
            {
                BeginExit();
                return;
            }
            if (_rectCancel.Contains(e.Location) && _payload.can_cancel)
            {
                SshTransferEngine.CancelJob(_payload.id);
                NotifyServerCancel(_payload.id);
                return;
            }
            if (_rectOpenFile.Contains(e.Location) && !string.IsNullOrEmpty(_payload.file_path))
            {
                try
                {
                    if (File.Exists(_payload.file_path))
                    {
                        Process.Start(new ProcessStartInfo(_payload.file_path) { UseShellExecute = true });
                    }
                }
                catch { }
                BeginExit();
                return;
            }
            if (_rectOpenFolder.Contains(e.Location))
            {
                try
                {
                    if (!string.IsNullOrEmpty(_payload.file_path) && File.Exists(_payload.file_path))
                    {
                        Process.Start("explorer.exe", "/select,\"" + _payload.file_path + "\"");
                    }
                    else if (!string.IsNullOrEmpty(_payload.folder_path) && Directory.Exists(_payload.folder_path))
                    {
                        Process.Start("explorer.exe", "\"" + _payload.folder_path + "\"");
                    }
                }
                catch { }
                BeginExit();
                return;
            }
        }

        private static void NotifyServerCancel(string jobId)
        {
            if (string.IsNullOrEmpty(jobId)) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    HttpClientMini.PostJson("http://127.0.0.1:" + Program.ServerPort + "/internal/transfer_cancel",
                        "{\"job_id\":\"" + EscapeJson(jobId) + "\"}");
                }
                catch { }
            });
        }

        private static string EscapeJson(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private Color GetAccentColor()
        {
            string k = (_payload.kind ?? "info").ToLower();
            if (k == "success" || k == "done") return Color.FromArgb(16, 185, 129);
            if (k == "transfer_in") return Color.FromArgb(20, 184, 166);
            if (k == "transfer_out") return Color.FromArgb(56, 189, 248);
            if (k == "clipboard") return Color.FromArgb(139, 92, 246);
            if (k == "warning") return Color.FromArgb(245, 158, 11);
            if (k == "error") return Color.FromArgb(244, 63, 94);
            return Color.FromArgb(56, 189, 248);
        }

        private void RenderFrame()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                using (Bitmap bmp = new Bitmap(CardWidth, CardHeight, PixelFormat.Format32bppArgb))
                {
                    bmp.SetResolution(96, 96);
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.Clear(Color.Transparent);

                        int x = _shadowPad;
                        int y = _shadowPad;
                        int w = CardWidth - _shadowPad * 2;
                        int h = CardHeight - _shadowPad * 2;
                        int radius = (int)(16 * _scale);
                        Color accent = GetAccentColor();

                        // Soft outer drop shadow
                        for (int s = 5; s >= 1; s--)
                        {
                            int pad = (int)(s * 1.6f * _scale);
                            Rectangle sr = new Rectangle(x - pad / 2, y + (int)(2 * _scale) - pad / 4, w + pad, h + pad);
                            using (GraphicsPath sp = CreateRoundedPath(sr, radius + pad / 2))
                            using (SolidBrush sb = new SolidBrush(Color.FromArgb(14 - s * 2, 0, 0, 0)))
                            {
                                g.FillPath(sb, sp);
                            }
                        }

                        // Glass card background
                        Rectangle cardRect = new Rectangle(x, y, w, h);
                        using (GraphicsPath cardPath = CreateRoundedPath(cardRect, radius))
                        {
                            using (LinearGradientBrush bgBrush = new LinearGradientBrush(
                                cardRect,
                                Color.FromArgb(246, 17, 24, 39),
                                Color.FromArgb(244, 11, 16, 28),
                                90f))
                            {
                                g.FillPath(bgBrush, cardPath);
                            }

                            // Subtle top sheen
                            Rectangle sheenRect = new Rectangle(x, y, w, h / 2);
                            using (LinearGradientBrush sheen = new LinearGradientBrush(
                                sheenRect,
                                Color.FromArgb(18, 255, 255, 255),
                                Color.FromArgb(0, 255, 255, 255),
                                90f))
                            {
                                g.SetClip(cardPath);
                                g.FillRectangle(sheen, sheenRect);
                                g.ResetClip();
                            }

                            // Glowing border
                            using (Pen borderPen = new Pen(Color.FromArgb(115, accent.R, accent.G, accent.B), 1.3f * _scale))
                            {
                                g.DrawPath(borderPen, cardPath);
                            }
                        }

                        // Left glowing icon badge
                        int badgeSize = (int)(38 * _scale);
                        int padSide = (int)(14 * _scale);
                        int padTop = (int)(14 * _scale);
                        Rectangle iconRect = new Rectangle(x + padSide, y + padTop, badgeSize, badgeSize);
                        using (SolidBrush iconBg = new SolidBrush(Color.FromArgb(38, accent.R, accent.G, accent.B)))
                        using (Pen iconBorder = new Pen(Color.FromArgb(110, accent.R, accent.G, accent.B), 1.0f * _scale))
                        {
                            g.FillEllipse(iconBg, iconRect);
                            g.DrawEllipse(iconBorder, iconRect);
                        }
                        DrawVectorGlyph(g, iconRect, _payload.kind, accent);

                        // Close button (top-right)
                        int closeSize = (int)(22 * _scale);
                        _rectClose = new Rectangle(x + w - padSide - closeSize, y + (int)(11 * _scale), closeSize, closeSize);
                        if (_hoverBtn == 1)
                        {
                            using (SolidBrush hb = new SolidBrush(Color.FromArgb(55, 255, 255, 255)))
                            {
                                g.FillEllipse(hb, _rectClose);
                            }
                        }
                        using (Pen cp = new Pen(_hoverBtn == 1 ? Color.White : Color.FromArgb(160, 148, 163, 184), 1.6f * _scale))
                        {
                            int m = (int)(6 * _scale);
                            g.DrawLine(cp, _rectClose.Left + m, _rectClose.Top + m, _rectClose.Right - m, _rectClose.Bottom - m);
                            g.DrawLine(cp, _rectClose.Right - m, _rectClose.Top + m, _rectClose.Left + m, _rectClose.Bottom - m);
                        }

                        // Text area
                        int textX = iconRect.Right + (int)(12 * _scale);
                        int badgeReserve = !string.IsNullOrEmpty(_payload.badge) ? (int)(78 * _scale) : (int)(28 * _scale);
                        int textW = w - (textX - x) - padSide - badgeReserve;
                        using (Font titleFont = new Font("Segoe UI", 13.5f * _scale, FontStyle.Bold, GraphicsUnit.Pixel))
                        using (Font subFont = new Font("Segoe UI", 11.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel))
                        using (Font badgeFont = new Font("Segoe UI", 11.5f * _scale, FontStyle.Bold, GraphicsUnit.Pixel))
                        using (SolidBrush titleBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
                        using (SolidBrush subBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
                        using (SolidBrush accentBrush = new SolidBrush(accent))
                        using (StringFormat sf = new StringFormat())
                        using (StringFormat rsf = new StringFormat())
                        {
                            sf.Trimming = StringTrimming.EllipsisCharacter;
                            sf.FormatFlags = StringFormatFlags.NoWrap;
                            rsf.Alignment = StringAlignment.Far;

                            RectangleF titleR = new RectangleF(textX, y + padTop - (int)(1 * _scale), Math.Max(40, textW), (int)(20 * _scale));
                            g.DrawString(_payload.title ?? "PC Controller", titleFont, titleBrush, titleR, sf);

                            if (!string.IsNullOrEmpty(_payload.badge))
                            {
                                RectangleF br = new RectangleF(_rectClose.Left - (int)(78 * _scale), y + padTop, (int)(72 * _scale), (int)(18 * _scale));
                                g.DrawString(_payload.badge, badgeFont, accentBrush, br, rsf);
                            }

                            RectangleF subR = new RectangleF(textX, y + padTop + (int)(21 * _scale), w - (textX - x) - padSide, (int)(18 * _scale));
                            g.DrawString(_payload.subtitle ?? "", subFont, subBrush, subR, sf);

                            int nextY = y + padTop + (int)(44 * _scale);

                            // Progress Bar
                            if (_payload.progress >= 0 || _payload.progress == -2)
                            {
                                int barH = (int)(7 * _scale);
                                int barW = w - padSide * 2;
                                Rectangle barRect = new Rectangle(x + padSide, nextY + (int)(2 * _scale), barW, barH);
                                using (GraphicsPath trackPath = CreateRoundedPath(barRect, barH / 2))
                                using (SolidBrush trackBrush = new SolidBrush(Color.FromArgb(45, 51, 65, 85)))
                                {
                                    g.FillPath(trackBrush, trackPath);
                                }

                                if (_payload.progress == -2)
                                {
                                    int segW = Math.Max((int)(60 * _scale), barW / 3);
                                    double frac = (_shimmerTick % 80) / 80.0;
                                    int segX = x + padSide + (int)((barW - segW) * frac);
                                    Rectangle segRect = new Rectangle(segX, barRect.Y, segW, barH);
                                    using (GraphicsPath segPath = CreateRoundedPath(segRect, barH / 2))
                                    using (LinearGradientBrush segBrush = new LinearGradientBrush(
                                        segRect, accent, Color.FromArgb(13, 148, 136), 0f))
                                    {
                                        g.FillPath(segBrush, segPath);
                                    }
                                }
                                else if (_payload.progress > 0)
                                {
                                    int fillW = Math.Max(barH, (int)(barW * Math.Min(100, _payload.progress) / 100.0));
                                    Rectangle fillRect = new Rectangle(barRect.X, barRect.Y, fillW, barH);
                                    using (GraphicsPath fillPath = CreateRoundedPath(fillRect, barH / 2))
                                    using (LinearGradientBrush fillBrush = new LinearGradientBrush(
                                        fillRect, accent, Color.FromArgb(16, 185, 129), 0f))
                                    {
                                        g.FillPath(fillBrush, fillPath);
                                    }
                                }
                                nextY += (int)(16 * _scale);
                            }

                            if (!string.IsNullOrEmpty(_payload.meta))
                            {
                                RectangleF metaR = new RectangleF(x + padSide, nextY, w - padSide * 2, (int)(16 * _scale));
                                using (Font metaFont = new Font("Segoe UI", 10.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel))
                                {
                                    g.DrawString(_payload.meta, metaFont, subBrush, metaR, sf);
                                }
                                nextY += (int)(18 * _scale);
                            }

                            // Action Pills
                            _rectCancel = Rectangle.Empty;
                            _rectOpenFile = Rectangle.Empty;
                            _rectOpenFolder = Rectangle.Empty;

                            int btnY = y + h - (int)(34 * _scale);
                            int btnH = (int)(24 * _scale);
                            int btnRight = x + w - padSide;

                            if (_payload.can_cancel)
                            {
                                int bw = (int)(78 * _scale);
                                _rectCancel = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                DrawPillButton(g, _rectCancel, "Cancel", Color.FromArgb(244, 63, 94), _hoverBtn == 2);
                            }
                            else
                            {
                                if (!string.IsNullOrEmpty(_payload.folder_path) || !string.IsNullOrEmpty(_payload.file_path))
                                {
                                    int bw = (int)(92 * _scale);
                                    _rectOpenFolder = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                    DrawPillButton(g, _rectOpenFolder, "Open Folder", Color.FromArgb(148, 163, 184), _hoverBtn == 4);
                                    btnRight = _rectOpenFolder.Left - (int)(8 * _scale);
                                }
                                if (!string.IsNullOrEmpty(_payload.file_path) && File.Exists(_payload.file_path))
                                {
                                    int bw = (int)(82 * _scale);
                                    _rectOpenFile = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                    DrawPillButton(g, _rectOpenFile, "Open File", accent, _hoverBtn == 3);
                                }
                            }
                        }
                    }

                    ApplyBitmapToLayeredWindow(bmp);
                }
            }
            catch { }
        }

        private void DrawPillButton(Graphics g, Rectangle rect, string text, Color tint, bool hovered)
        {
            using (GraphicsPath p = CreateRoundedPath(rect, rect.Height / 2))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(hovered ? 75 : 35, tint.R, tint.G, tint.B)))
            using (Pen border = new Pen(Color.FromArgb(hovered ? 210 : 120, tint.R, tint.G, tint.B), 1.0f * _scale))
            using (Font f = new Font("Segoe UI", 11.0f * _scale, FontStyle.Bold, GraphicsUnit.Pixel))
            using (SolidBrush tb = new SolidBrush(hovered ? Color.White : Color.FromArgb(240, tint.R, tint.G, tint.B)))
            {
                g.FillPath(bg, p);
                g.DrawPath(border, p);
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(text, f, tb, rect, sf);
                }
            }
        }

        private void DrawVectorGlyph(Graphics g, Rectangle r, string kind, Color c)
        {
            string k = (kind ?? "info").ToLower();
            using (Pen pen = new Pen(c, 2.2f * _scale))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                int cx = r.Left + r.Width / 2;
                int cy = r.Top + r.Height / 2;
                int u = (int)(7 * _scale);

                if (k == "success" || k == "done")
                {
                    g.DrawLines(pen, new Point[] {
                        new Point(cx - u, cy),
                        new Point(cx - u / 4, cy + u / 2 + 1),
                        new Point(cx + u, cy - u / 2)
                    });
                }
                else if (k == "transfer_out")
                {
                    g.DrawLine(pen, cx, cy + u, cx, cy - u);
                    g.DrawLines(pen, new Point[] {
                        new Point(cx - u / 2 - 1, cy - u / 3),
                        new Point(cx, cy - u),
                        new Point(cx + u / 2 + 1, cy - u / 3)
                    });
                }
                else if (k == "transfer_in")
                {
                    g.DrawLine(pen, cx, cy - u, cx, cy + u);
                    g.DrawLines(pen, new Point[] {
                        new Point(cx - u / 2 - 1, cy + u / 3),
                        new Point(cx, cy + u),
                        new Point(cx + u / 2 + 1, cy + u / 3)
                    });
                }
                else if (k == "clipboard")
                {
                    Rectangle cr = new Rectangle(cx - u + 1, cy - u + 2, u * 2 - 2, u * 2 - 2);
                    g.DrawRectangle(pen, cr);
                    g.DrawLine(pen, cx - u / 2, cy - u + 2, cx + u / 2, cy - u + 2);
                }
                else if (k == "error" || k == "warning")
                {
                    g.DrawLine(pen, cx, cy - u, cx, cy + u / 3);
                    g.DrawLine(pen, cx, cy + u - 1, cx, cy + u);
                }
                else
                {
                    g.DrawLine(pen, cx, cy - u / 3, cx, cy + u);
                    g.DrawLine(pen, cx, cy - u, cx, cy - u + 1);
                }
            }
        }

        private static GraphicsPath CreateRoundedPath(Rectangle bounds, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = Math.Max(2, radius * 2);
            Rectangle arc = new Rectangle(bounds.Location, new Size(d, d));
            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - d;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - d;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.Left;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void ApplyBitmapToLayeredWindow(Bitmap bitmap)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;

            try
            {
                hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);

                SIZE size = new SIZE { cx = bitmap.Width, cy = bitmap.Height };
                POINT pointSource = new POINT { x = 0, y = 0 };
                POINT topPos = new POINT { x = (int)_currentX, y = (int)_currentY };
                BLENDFUNCTION blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = (byte)Math.Max(0, Math.Min(255, (int)(_opacity * 255.0))),
                    AlphaFormat = AC_SRC_ALPHA
                };

                UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc, ref pointSource, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    internal static class SshTransferEngine
    {
        private class ActiveJob
        {
            public string JobId;
            public Process ProcessRef;
            public IntPtr ProcessHandle = IntPtr.Zero;
            public IntPtr PseudoConsole = IntPtr.Zero;
            public bool Cancelled = false;
        }

        private static readonly Dictionary<string, ActiveJob> Jobs = new Dictionary<string, ActiveJob>();
        private static readonly object JobsLock = new object();

        public static void StartTransfer(Dictionary<string, object> payload)
        {
            Thread t = new Thread(delegate() { RunTransfer(payload); });
            t.IsBackground = true;
            t.Start();
        }

        public static void CancelJob(string jobId)
        {
            if (string.IsNullOrEmpty(jobId)) return;
            ActiveJob job = null;
            lock (JobsLock)
            {
                Jobs.TryGetValue(jobId, out job);
            }
            if (job != null)
            {
                job.Cancelled = true;
                try
                {
                    if (job.ProcessRef != null && !job.ProcessRef.HasExited)
                    {
                        job.ProcessRef.Kill();
                    }
                }
                catch { }
                try
                {
                    if (job.ProcessHandle != IntPtr.Zero)
                    {
                        TerminateProcess(job.ProcessHandle, 1);
                    }
                }
                catch { }
            }
        }

        private static void ReportToServer(string jobId, string status, int progress, string speed, string eta, string message)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["job_id"] = jobId;
                body["status"] = status;
                body["progress"] = progress;
                body["speed"] = speed ?? "";
                body["eta"] = eta ?? "";
                body["message"] = message ?? "";
                HttpClientMini.PostJson("http://127.0.0.1:" + Program.ServerPort + "/internal/transfer_update", ser.Serialize(body));
            }
            catch { }
        }

        private static void RunTransfer(Dictionary<string, object> p)
        {
            string jobId = GetStr(p, "job_id", Guid.NewGuid().ToString("N"));
            string source = GetStr(p, "source", "");
            string dest = GetStr(p, "dest", "/sdcard/Download/");
            string phoneIp = GetStr(p, "phone_ip", "");
            string itemName = GetStr(p, "item_name", Path.GetFileName(source));
            string sizeStr = GetStr(p, "size_str", "");
            string keyPath = GetStr(p, "key_path", "");
            bool isFolder = p.ContainsKey("is_folder") && Convert.ToBoolean(p["is_folder"]);
            long totalBytes = p.ContainsKey("total_bytes") ? Convert.ToInt64(p["total_bytes"]) : 0L;
            int totalFiles = p.ContainsKey("file_count") ? Convert.ToInt32(p["file_count"]) : 0;

            ActiveJob job = new ActiveJob { JobId = jobId };
            lock (JobsLock) { Jobs[jobId] = job; }

            try
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = jobId,
                    kind = "transfer_out",
                    title = "Sending " + itemName,
                    subtitle = string.Format("Connecting to {0} • {1}", phoneIp, sizeStr),
                    badge = "0%",
                    progress = -2,
                    can_cancel = true,
                    duration_ms = 0,
                    sound = "start"
                });
                ReportToServer(jobId, "running", 0, "", "", "Connecting to phone...");

                string sshExe = FindExecutable("ssh.exe", @"C:\Windows\System32\OpenSSH\ssh.exe");
                string scpExe = FindExecutable("scp.exe", @"C:\Windows\System32\OpenSSH\scp.exe");

                if (string.IsNullOrEmpty(scpExe))
                {
                    FailJob(jobId, itemName, "OpenSSH client (scp.exe) not found on Windows.");
                    return;
                }

                string targetHost = string.IsNullOrEmpty(phoneIp) ? "phone" : ("root@" + phoneIp);
                bool ok = ExecuteTargetTransfer(job, sshExe, scpExe, targetHost, keyPath, source, dest, isFolder, itemName, sizeStr, totalBytes, totalFiles);

                if (!ok && !job.Cancelled && targetHost != "phone")
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = jobId,
                        kind = "transfer_out",
                        title = "Sending " + itemName,
                        subtitle = "Retrying via SSH alias 'phone'...",
                        badge = "...",
                        progress = -2,
                        can_cancel = true,
                        duration_ms = 0
                    });
                    ok = ExecuteTargetTransfer(job, sshExe, scpExe, "phone", "", source, dest, isFolder, itemName, sizeStr, totalBytes, totalFiles);
                }

                if (job.Cancelled)
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = jobId,
                        kind = "warning",
                        title = "Transfer Cancelled",
                        subtitle = itemName + " stopped by user",
                        badge = "Cancelled",
                        progress = -1,
                        can_cancel = false,
                        duration_ms = 3200,
                        sound = "error"
                    });
                    ReportToServer(jobId, "cancelled", 0, "", "", "Cancelled by user");
                }
                else if (ok)
                {
                    ToastManager.ShowOrUpdate(new ToastPayload
                    {
                        id = jobId,
                        kind = "success",
                        title = "Sent to Phone",
                        subtitle = string.Format("{0} ({1}) → {2}", itemName, sizeStr, dest),
                        badge = "100%",
                        progress = 100,
                        can_cancel = false,
                        duration_ms = 4500,
                        sound = "done"
                    });
                    ReportToServer(jobId, "completed", 100, "", "", "Transfer completed");
                }
                else
                {
                    FailJob(jobId, itemName, "Could not reach phone SSH daemon on " + targetHost);
                }
            }
            catch (Exception ex)
            {
                FailJob(jobId, itemName, ex.Message);
            }
            finally
            {
                lock (JobsLock) { Jobs.Remove(jobId); }
            }
        }

        private static void FailJob(string jobId, string itemName, string reason)
        {
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = jobId,
                kind = "error",
                title = "Transfer Failed: " + itemName,
                subtitle = reason,
                badge = "Failed",
                progress = -1,
                can_cancel = false,
                duration_ms = 5500,
                sound = "error"
            });
            ReportToServer(jobId, "failed", 0, "", "", reason);
        }

        private static bool ExecuteTargetTransfer(ActiveJob job, string sshExe, string scpExe, string host, string keyPath,
            string source, string dest, bool isFolder, string itemName, string sizeStr, long totalBytes, int totalFiles)
        {
            if (job.Cancelled) return false;

            string keyArg = (!string.IsNullOrEmpty(keyPath) && File.Exists(keyPath))
                ? string.Format("-i \"{0}\" ", keyPath)
                : "";

            // 1. Ensure destination directory exists silently
            if (!string.IsNullOrEmpty(sshExe))
            {
                try
                {
                    ProcessStartInfo psiMk = new ProcessStartInfo();
                    psiMk.FileName = sshExe;
                    psiMk.Arguments = string.Format("-o BatchMode=yes -o ConnectTimeout=4 -o StrictHostKeyChecking=no {0}{1} \"mkdir -p '{2}'\"",
                        keyArg, host, dest.Replace("'", "'\\''"));
                    psiMk.CreateNoWindow = true;
                    psiMk.UseShellExecute = false;
                    using (Process mk = Process.Start(psiMk))
                    {
                        if (mk != null) mk.WaitForExit(6000);
                    }
                }
                catch { }
            }

            if (job.Cancelled) return false;

            string rFlag = isFolder ? "-r " : "";
            string scpArgs = string.Format("{0}-o BatchMode=yes -o ConnectTimeout=5 -o StrictHostKeyChecking=no {1}\"{2}\" {3}:\"{4}\"",
                rFlag, keyArg, source, host, dest);

            int exitCode = RunScpWithConPty(job, scpExe, scpArgs, itemName, sizeStr, isFolder, totalBytes, totalFiles);
            if (exitCode == -999)
            {
                // ConPTY unavailable on this OS -> silent standard process fallback
                exitCode = RunScpSilentProcess(job, scpExe, scpArgs);
            }
            return exitCode == 0;
        }

        private static long ParseSizeToBytes(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            Match m = Regex.Match(s.Trim(), @"^([\d\.]+)\s*([KMGT]?B?)$", RegexOptions.IgnoreCase);
            if (!m.Success) return 0;
            double v = 0;
            double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
            string u = m.Groups[2].Value.ToUpper();
            if (u.StartsWith("G")) return (long)(v * 1024 * 1024 * 1024);
            if (u.StartsWith("M")) return (long)(v * 1024 * 1024);
            if (u.StartsWith("K")) return (long)(v * 1024);
            return (long)v;
        }

        private static int RunScpSilentProcess(ActiveJob job, string scpExe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = scpExe;
                psi.Arguments = args;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;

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

        private static int RunScpWithConPty(ActiveJob job, string scpExe, string args, string itemName, string sizeStr,
            bool isFolder, long totalBytes, int totalFiles)
        {
            IntPtr kernel = GetModuleHandle("kernel32.dll");
            if (GetProcAddress(kernel, "CreatePseudoConsole") == IntPtr.Zero)
            {
                return -999;
            }

            IntPtr inputReadSide = IntPtr.Zero, inputWriteSide = IntPtr.Zero;
            IntPtr outputReadSide = IntPtr.Zero, outputWriteSide = IntPtr.Zero;
            IntPtr hPC = IntPtr.Zero;
            IntPtr attrList = IntPtr.Zero;
            IntPtr hProcess = IntPtr.Zero;
            IntPtr hThread = IntPtr.Zero;

            try
            {
                SECURITY_ATTRIBUTES sa = new SECURITY_ATTRIBUTES();
                sa.nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES));
                sa.bInheritHandle = true;

                if (!CreatePipe(out inputReadSide, out inputWriteSide, ref sa, 0)) return -999;
                if (!CreatePipe(out outputReadSide, out outputWriteSide, ref sa, 0)) return -999;

                COORD size = new COORD { X = 120, Y = 30 };
                int hr = CreatePseudoConsole(size, inputReadSide, outputWriteSide, 0, out hPC);
                if (hr != 0 || hPC == IntPtr.Zero) return -999;

                job.PseudoConsole = hPC;

                // Close child pipe ends in parent immediately
                CloseHandle(inputReadSide); inputReadSide = IntPtr.Zero;
                CloseHandle(outputWriteSide); outputWriteSide = IntPtr.Zero;

                IntPtr lpSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
                attrList = Marshal.AllocHGlobal(lpSize);
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize)) return -999;

                if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)0x00020016, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    return -999;

                STARTUPINFOEX si = new STARTUPINFOEX();
                si.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
                si.lpAttributeList = attrList;

                PROCESS_INFORMATION pi;
                StringBuilder cmdLine = new StringBuilder("\"" + scpExe + "\" " + args);
                bool ok = CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false,
                    0x00080000 | 0x08000000, IntPtr.Zero, null, ref si, out pi);
                if (!ok) return -999;

                hProcess = pi.hProcess;
                hThread = pi.hThread;
                job.ProcessHandle = hProcess;

                long lastUiMs = 0;
                long completedFolderBytes = 0;
                long currentFileLastBytes = 0;
                int currentFileIdx = 0;
                string lastFileLabel = "";
                Regex ansiRx = new Regex(@"\x1B\[[0-9;?]*[A-Za-z]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)", RegexOptions.Compiled);
                Regex progRx = new Regex(@"(\d{1,3})%\s+([\d\.]+\s*[KMGT]?B)\s+([\d\.]+\s*[KMGT]?B/s)(?:\s+(\S+))?", RegexOptions.Compiled);

                Thread readerThread = new Thread(delegate()
                {
                    try
                    {
                        byte[] buf = new byte[4096];
                        StringBuilder lineBuf = new StringBuilder();
                        while (true)
                        {
                            uint readBytes;
                            if (!ReadFile(outputReadSide, buf, (uint)buf.Length, out readBytes, IntPtr.Zero) || readBytes == 0)
                                break;
                            string chunk = Encoding.UTF8.GetString(buf, 0, (int)readBytes);
                            string clean = ansiRx.Replace(chunk, "");
                            for (int i = 0; i < clean.Length; i++)
                            {
                                char ch = clean[i];
                                if (ch == '\r' || ch == '\n')
                                {
                                    string line = lineBuf.ToString().Trim();
                                    lineBuf.Length = 0;
                                    if (line.Length > 0)
                                    {
                                        Match m = progRx.Match(line);
                                        if (m.Success)
                                        {
                                            int filePct = 0;
                                            int.TryParse(m.Groups[1].Value, out filePct);
                                            filePct = Math.Max(0, Math.Min(100, filePct));
                                            string xfer = m.Groups[2].Value;
                                            string speed = m.Groups[3].Value;
                                            string eta = m.Groups[4].Success ? m.Groups[4].Value : "";
                                            string currentItem = line.Substring(0, m.Index).Trim();
                                            if (string.IsNullOrEmpty(currentItem)) currentItem = itemName;

                                            int overallPct = filePct;
                                            if (isFolder)
                                            {
                                                long parsedBytes = ParseSizeToBytes(xfer);
                                                if (currentItem != lastFileLabel)
                                                {
                                                    if (!string.IsNullOrEmpty(lastFileLabel))
                                                    {
                                                        completedFolderBytes += currentFileLastBytes;
                                                    }
                                                    lastFileLabel = currentItem;
                                                    currentFileIdx++;
                                                    currentFileLastBytes = 0;
                                                }
                                                if (parsedBytes > currentFileLastBytes) currentFileLastBytes = parsedBytes;
                                                if (totalBytes > 0)
                                                {
                                                    overallPct = (int)Math.Min(99, ((completedFolderBytes + currentFileLastBytes) * 100L) / totalBytes);
                                                }
                                                else if (totalFiles > 0)
                                                {
                                                    overallPct = (int)Math.Min(99, (currentFileIdx * 100L) / totalFiles);
                                                }
                                            }

                                            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                                            if (now - lastUiMs >= 90 || (!isFolder && overallPct == 100))
                                            {
                                                lastUiMs = now;
                                                string countTag = (isFolder && totalFiles > 0) ? string.Format("({0}/{1}) ", Math.Min(currentFileIdx, totalFiles), totalFiles) : "";
                                                string sub = string.Format("{0}{1} • {2} • {3}", countTag, currentItem, xfer, speed);
                                                if (!string.IsNullOrEmpty(eta) && eta != "ETA")
                                                {
                                                    sub += " • " + eta;
                                                }
                                                ToastManager.ShowOrUpdate(new ToastPayload
                                                {
                                                    id = job.JobId,
                                                    kind = "transfer_out",
                                                    title = "Sending " + itemName,
                                                    subtitle = sub,
                                                    badge = overallPct + "%",
                                                    progress = overallPct,
                                                    can_cancel = true,
                                                    duration_ms = 0
                                                });
                                                ReportToServer(job.JobId, "running", overallPct, speed, eta, sub);
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    lineBuf.Append(ch);
                                }
                            }
                        }
                    }
                    catch { }
                });
                readerThread.IsBackground = true;
                readerThread.Start();

                WaitForSingleObject(hProcess, 0xFFFFFFFF);
                uint exitCode = 1;
                GetExitCodeProcess(hProcess, out exitCode);

                ClosePseudoConsole(hPC);
                hPC = IntPtr.Zero;
                job.PseudoConsole = IntPtr.Zero;
                readerThread.Join(1000);

                return (int)exitCode;
            }
            catch
            {
                return -999;
            }
            finally
            {
                job.ProcessHandle = IntPtr.Zero;
                if (hThread != IntPtr.Zero) CloseHandle(hThread);
                if (hProcess != IntPtr.Zero) CloseHandle(hProcess);
                if (attrList != IntPtr.Zero)
                {
                    try { DeleteProcThreadAttributeList(attrList); } catch { }
                    Marshal.FreeHGlobal(attrList);
                }
                if (hPC != IntPtr.Zero) try { ClosePseudoConsole(hPC); } catch { }
                if (inputReadSide != IntPtr.Zero) CloseHandle(inputReadSide);
                if (inputWriteSide != IntPtr.Zero) CloseHandle(inputWriteSide);
                if (outputReadSide != IntPtr.Zero) CloseHandle(outputReadSide);
                if (outputWriteSide != IntPtr.Zero) CloseHandle(outputWriteSide);
            }
        }

        private static string FindExecutable(string name, string preferred)
        {
            if (File.Exists(preferred)) return preferred;
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] dirs = pathEnv.Split(';');
            for (int i = 0; i < dirs.Length; i++)
            {
                try
                {
                    string cand = Path.Combine(dirs[i].Trim(), name);
                    if (File.Exists(cand)) return cand;
                }
                catch { }
            }
            return "";
        }

        private static string GetStr(Dictionary<string, object> d, string k, string defVal)
        {
            if (d != null && d.ContainsKey(k) && d[k] != null) return d[k].ToString();
            return defVal;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COORD { public short X; public short Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public int dwX; public int dwY; public int dwXSize; public int dwYSize;
            public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute;
            public int dwFlags; public short wShowWindow; public short cbReserved2;
            public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void ClosePseudoConsole(IntPtr hPC);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessW(string lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
            bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    internal class PairingDialogForm : Form
    {
        private readonly string _deviceId;
        private readonly System.Windows.Forms.Timer _countdown;
        private int _secondsLeft = 60;
        private Label _lblTimer;
        private ProgressBar _pb;
        private bool _decided = false;

        public PairingDialogForm(string deviceId, string deviceName, string clientIp)
        {
            _deviceId = deviceId;
            Text = "PC Controller — Device Pairing Request";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = true;
            BackColor = Color.FromArgb(15, 23, 42);
            Size = new Size(420, 270);

            Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Color.FromArgb(56, 189, 248), 2))
                {
                    e.Graphics.DrawRectangle(p, 1, 1, Width - 3, Height - 3);
                }
            };

            Label lblTitle = new Label();
            lblTitle.Text = "Device Pairing Request";
            lblTitle.Font = new Font("Segoe UI", 13f, FontStyle.Bold);
            lblTitle.ForeColor = Color.FromArgb(248, 250, 252);
            lblTitle.Location = new Point(22, 18);
            lblTitle.AutoSize = true;
            Controls.Add(lblTitle);

            Label lblSub = new Label();
            lblSub.Text = "A mobile device wants to connect and control this PC:";
            lblSub.Font = new Font("Segoe UI", 9.5f);
            lblSub.ForeColor = Color.FromArgb(148, 163, 184);
            lblSub.Location = new Point(22, 48);
            lblSub.AutoSize = true;
            Controls.Add(lblSub);

            Panel card = new Panel();
            card.BackColor = Color.FromArgb(26, 36, 56);
            card.Location = new Point(22, 78);
            card.Size = new Size(376, 86);
            Controls.Add(card);

            Label lblInfo = new Label();
            string shortId = deviceId.Length > 10 ? deviceId.Substring(0, 10) + "..." : deviceId;
            lblInfo.Text = string.Format("Device:  {0}\r\nIP Addr: {1}\r\nID:      {2}", deviceName, clientIp, shortId);
            lblInfo.Font = new Font("Consolas", 9.5f);
            lblInfo.ForeColor = Color.FromArgb(226, 232, 240);
            lblInfo.Location = new Point(14, 14);
            lblInfo.Size = new Size(348, 60);
            card.Controls.Add(lblInfo);

            _lblTimer = new Label();
            _lblTimer.Text = "Expires in 60s";
            _lblTimer.Font = new Font("Segoe UI", 8.5f);
            _lblTimer.ForeColor = Color.FromArgb(148, 163, 184);
            _lblTimer.Location = new Point(22, 174);
            _lblTimer.AutoSize = true;
            Controls.Add(_lblTimer);

            _pb = new ProgressBar();
            _pb.Location = new Point(22, 194);
            _pb.Size = new Size(376, 6);
            _pb.Maximum = 60;
            _pb.Value = 60;
            Controls.Add(_pb);

            Button btnDeny = new Button();
            btnDeny.Text = "Block";
            btnDeny.FlatStyle = FlatStyle.Flat;
            btnDeny.FlatAppearance.BorderColor = Color.FromArgb(244, 63, 94);
            btnDeny.BackColor = Color.FromArgb(45, 22, 34);
            btnDeny.ForeColor = Color.FromArgb(251, 113, 133);
            btnDeny.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            btnDeny.Location = new Point(156, 214);
            btnDeny.Size = new Size(110, 36);
            btnDeny.Click += delegate { SendDecision(false); };
            Controls.Add(btnDeny);

            Button btnAllow = new Button();
            btnAllow.Text = "Allow Device";
            btnAllow.FlatStyle = FlatStyle.Flat;
            btnAllow.FlatAppearance.BorderSize = 0;
            btnAllow.BackColor = Color.FromArgb(13, 148, 136);
            btnAllow.ForeColor = Color.White;
            btnAllow.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            btnAllow.Location = new Point(276, 214);
            btnAllow.Size = new Size(122, 36);
            btnAllow.Click += delegate { SendDecision(true); };
            Controls.Add(btnAllow);

            _countdown = new System.Windows.Forms.Timer();
            _countdown.Interval = 1000;
            _countdown.Tick += delegate
            {
                _secondsLeft--;
                if (_secondsLeft <= 0)
                {
                    SendDecision(false);
                }
                else
                {
                    _lblTimer.Text = "Expires in " + _secondsLeft + "s";
                    _pb.Value = Math.Max(0, _secondsLeft);
                }
            };
            _countdown.Start();
            SoundEngine.Play("pair");
        }

        private void SendDecision(bool approved)
        {
            if (_decided) return;
            _decided = true;
            _countdown.Stop();

            string devId = _deviceId;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string json = string.Format("{{\"device_id\":\"{0}\",\"approved\":{1}}}",
                        devId.Replace("\"", ""), approved ? "true" : "false");
                    HttpClientMini.PostJson("http://127.0.0.1:" + Program.ServerPort + "/internal/pair_decision", json);
                }
                catch { }
            });
            Close();
        }
    }

    internal class TrayController : Control
    {
        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _soundItem;
        private readonly ToolStripMenuItem _silentItem;

        public TrayController()
        {
            CreateHandle();
            ToastManager.Init(this);

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Renderer = new DarkMenuRenderer();
            menu.ShowImageMargin = false;
            menu.BackColor = Color.FromArgb(19, 27, 42);
            menu.ForeColor = Color.FromArgb(248, 250, 252);

            ToolStripMenuItem header = new ToolStripMenuItem("PC Controller v3.0 — Active");
            header.Enabled = false;
            menu.Items.Add(header);
            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem openStatus = new ToolStripMenuItem("Status & Network Info");
            openStatus.Click += delegate { ShowStatusNotification(); };
            menu.Items.Add(openStatus);

            ToolStripMenuItem openDl = new ToolStripMenuItem("Open Downloads Folder");
            openDl.Click += delegate
            {
                try
                {
                    string dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    Process.Start("explorer.exe", dl);
                }
                catch { }
            };
            menu.Items.Add(openDl);

            ToolStripMenuItem testToast = new ToolStripMenuItem("Test Smooth Notification & Sound");
            testToast.Click += delegate
            {
                ToastManager.ShowOrUpdate(new ToastPayload
                {
                    id = "test_" + Environment.TickCount,
                    kind = "success",
                    title = "PC Controller v3.0 Active",
                    subtitle = "Smooth glass notifications & studio chimes ready!",
                    badge = "100%",
                    progress = 100,
                    duration_ms = 4000,
                    sound = "done"
                });
            };
            menu.Items.Add(testToast);

            menu.Items.Add(new ToolStripSeparator());

            _soundItem = new ToolStripMenuItem(Program.Settings.sounds_enabled ? "Notification Sounds: ON" : "Notification Sounds: OFF");
            _soundItem.Click += delegate
            {
                Program.Settings.sounds_enabled = !Program.Settings.sounds_enabled;
                Program.Settings.Save(Program.SettingsPath);
                _soundItem.Text = Program.Settings.sounds_enabled ? "Notification Sounds: ON" : "Notification Sounds: OFF";
                if (Program.Settings.sounds_enabled) SoundEngine.Play("clip");
            };
            menu.Items.Add(_soundItem);

            _silentItem = new ToolStripMenuItem(Program.Settings.silent_mode ? "Do Not Disturb: ON" : "Do Not Disturb: OFF");
            _silentItem.Click += delegate
            {
                Program.Settings.silent_mode = !Program.Settings.silent_mode;
                Program.Settings.Save(Program.SettingsPath);
                _silentItem.Text = Program.Settings.silent_mode ? "Do Not Disturb: ON" : "Do Not Disturb: OFF";
            };
            menu.Items.Add(_silentItem);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem restartServer = new ToolStripMenuItem("Restart PC Server");
            restartServer.Click += delegate
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    HttpClientMini.PostJson("http://127.0.0.1:" + Program.ServerPort + "/internal/restart_server", "{}");
                });
            };
            menu.Items.Add(restartServer);

            ToolStripMenuItem openLog = new ToolStripMenuItem("Open Server Log");
            openLog.Click += delegate
            {
                try
                {
                    string log = Path.Combine(Program.ServerDir, "server.log");
                    if (File.Exists(log)) Process.Start(new ProcessStartInfo(log) { UseShellExecute = true });
                }
                catch { }
            };
            menu.Items.Add(openLog);

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Stop UI Companion");
            exitItem.Click += delegate
            {
                _trayIcon.Visible = false;
                Application.Exit();
            };
            menu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = BuildTrayIcon();
            _trayIcon.Text = "PC Controller v3.0 (Port " + Program.ServerPort + ")";
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += delegate { ShowStatusNotification(); };
        }

        private void ShowStatusNotification()
        {
            string lanIp = GetPrimaryLanIp();
            ToastManager.ShowOrUpdate(new ToastPayload
            {
                id = "tray_status",
                kind = "info",
                title = Environment.MachineName + " — Online",
                subtitle = string.Format("LAN IP: {0}:{1} • Discovery UDP 5051", lanIp, Program.ServerPort),
                badge = "Ready",
                progress = -1,
                duration_ms = 4500,
                sound = "clip"
            });
        }

        private static string GetPrimaryLanIp()
        {
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    s.Connect("8.8.8.8", 65530);
                    IPEndPoint ep = s.LocalEndPoint as IPEndPoint;
                    if (ep != null) return ep.Address.ToString();
                }
            }
            catch { }
            return "127.0.0.1";
        }

        private static Icon BuildTrayIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (LinearGradientBrush bg = new LinearGradientBrush(
                    new Rectangle(2, 2, 28, 28),
                    Color.FromArgb(2, 132, 199),
                    Color.FromArgb(13, 148, 136), 45f))
                {
                    g.FillEllipse(bg, 2, 2, 28, 28);
                }
                using (Pen p = new Pen(Color.White, 2.2f))
                {
                    g.DrawRectangle(p, 8, 9, 16, 11);
                    g.DrawLine(p, 16, 20, 16, 23);
                    g.DrawLine(p, 11, 24, 21, 24);
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }
    }

    internal class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(Color.FromArgb(19, 27, 42)))
            {
                e.Graphics.FillRectangle(b, e.AffectedBounds);
            }
            using (Pen p = new Pen(Color.FromArgb(42, 58, 84)))
            {
                e.Graphics.DrawRectangle(p, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected && e.Item.Enabled)
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(36, 50, 71)))
                {
                    e.Graphics.FillRectangle(b, 4, 1, e.Item.Width - 8, e.Item.Height - 2);
                }
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Color.FromArgb(248, 250, 252) : Color.FromArgb(56, 189, 248);
            base.OnRenderItemText(e);
        }
    }

    internal class IpcServer
    {
        private readonly int _port;
        private TcpListener _listener;
        private volatile bool _running = false;

        public IpcServer(int port) { _port = port; }

        public void Start()
        {
            _running = true;
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Start();
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(delegate { HandleClient(client); });
                }
                catch { if (!_running) break; Thread.Sleep(50); }
            }
        }

        private static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i <= len - 4; i++)
            {
                if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                {
                    return i;
                }
            }
            return -1;
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 3000;
                    client.SendTimeout = 3000;
                    NetworkStream ns = client.GetStream();
                    byte[] headerBuf = new byte[16384];
                    int totalRead = 0;
                    int headerEnd = -1;

                    while (totalRead < headerBuf.Length)
                    {
                        int n = ns.Read(headerBuf, totalRead, headerBuf.Length - totalRead);
                        if (n <= 0) break;
                        totalRead += n;
                        headerEnd = FindHeaderEnd(headerBuf, totalRead);
                        if (headerEnd >= 0) break;
                    }
                    if (headerEnd < 0) return;

                    string headText = Encoding.UTF8.GetString(headerBuf, 0, headerEnd);
                    string[] lines = headText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    string[] reqParts = lines[0].Split(' ');
                    string method = reqParts.Length > 0 ? reqParts[0].ToUpper() : "GET";
                    string path = reqParts.Length > 1 ? reqParts[1] : "/";

                    int contentLength = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(lines[i].Substring(15).Trim(), out contentLength);
                        }
                    }

                    int bodyStartByte = headerEnd + 4;
                    byte[] bodyBytes = new byte[contentLength];
                    int already = Math.Max(0, totalRead - bodyStartByte);
                    if (already > 0)
                    {
                        Buffer.BlockCopy(headerBuf, bodyStartByte, bodyBytes, 0, Math.Min(already, contentLength));
                    }
                    int offset = Math.Min(already, contentLength);
                    while (offset < contentLength)
                    {
                        int n = ns.Read(bodyBytes, offset, contentLength - offset);
                        if (n <= 0) break;
                        offset += n;
                    }
                    string body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
                    string respJson = ProcessRoute(method, path, body);

                    byte[] respBytes = Encoding.UTF8.GetBytes(respJson);
                    string respHeader = "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: "
                        + respBytes.Length + "\r\nConnection: close\r\n\r\n";
                    byte[] hdrBytes = Encoding.ASCII.GetBytes(respHeader);
                    ns.Write(hdrBytes, 0, hdrBytes.Length);
                    ns.Write(respBytes, 0, respBytes.Length);
                    ns.Flush();
                }
                catch { }
            }
        }

        private string ProcessRoute(string method, string path, string body)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            if (path.StartsWith("/ping"))
            {
                return "{\"status\":\"ok\",\"ui\":\"v3.0\"}";
            }

            if (path.StartsWith("/audio"))
            {
                if (method == "POST" && !string.IsNullOrEmpty(body))
                {
                    Dictionary<string, object> p = ser.Deserialize<Dictionary<string, object>>(body);
                    if (p != null)
                    {
                        if (p.ContainsKey("mute") && Convert.ToBoolean(p["mute"]))
                        {
                            int v; bool m;
                            AudioEngine.ToggleMute(out v, out m);
                            return string.Format("{{\"status\":\"ok\",\"volume\":{0},\"muted\":{1}}}", v, m ? "true" : "false");
                        }
                        if (p.ContainsKey("volume"))
                        {
                            int target = Convert.ToInt32(p["volume"]);
                            AudioEngine.SetVolume(target);
                        }
                    }
                }
                int vol; bool isMuted;
                AudioEngine.GetState(out vol, out isMuted);
                return string.Format("{{\"status\":\"ok\",\"volume\":{0},\"muted\":{1}}}", vol, isMuted ? "true" : "false");
            }

            if (path.StartsWith("/event") && method == "POST")
            {
                Dictionary<string, object> p = ser.Deserialize<Dictionary<string, object>>(body);
                if (p == null) return "{\"status\":\"error\"}";
                string type = p.ContainsKey("type") && p["type"] != null ? p["type"].ToString() : "toast";

                if (type == "toast")
                {
                    ToastPayload tp = new ToastPayload();
                    if (p.ContainsKey("id") && p["id"] != null) tp.id = p["id"].ToString();
                    if (p.ContainsKey("kind") && p["kind"] != null) tp.kind = p["kind"].ToString();
                    if (p.ContainsKey("title") && p["title"] != null) tp.title = p["title"].ToString();
                    if (p.ContainsKey("subtitle") && p["subtitle"] != null) tp.subtitle = p["subtitle"].ToString();
                    if (p.ContainsKey("badge") && p["badge"] != null) tp.badge = p["badge"].ToString();
                    if (p.ContainsKey("meta") && p["meta"] != null) tp.meta = p["meta"].ToString();
                    if (p.ContainsKey("progress")) tp.progress = Convert.ToInt32(p["progress"]);
                    if (p.ContainsKey("can_cancel")) tp.can_cancel = Convert.ToBoolean(p["can_cancel"]);
                    if (p.ContainsKey("file_path") && p["file_path"] != null) tp.file_path = p["file_path"].ToString();
                    if (p.ContainsKey("folder_path") && p["folder_path"] != null) tp.folder_path = p["folder_path"].ToString();
                    if (p.ContainsKey("duration_ms")) tp.duration_ms = Convert.ToInt32(p["duration_ms"]);
                    if (p.ContainsKey("sound") && p["sound"] != null) tp.sound = p["sound"].ToString();
                    ToastManager.ShowOrUpdate(tp);
                }
                else if (type == "ssh_transfer")
                {
                    SshTransferEngine.StartTransfer(p);
                }
                else if (type == "cancel_job")
                {
                    string jobId = p.ContainsKey("job_id") && p["job_id"] != null ? p["job_id"].ToString() : "";
                    SshTransferEngine.CancelJob(jobId);
                }
                else if (type == "pair_request")
                {
                    string devId = p.ContainsKey("device_id") && p["device_id"] != null ? p["device_id"].ToString() : "";
                    string devName = p.ContainsKey("device_name") && p["device_name"] != null ? p["device_name"].ToString() : "Mobile Device";
                    string clientIp = p.ContainsKey("ip") && p["ip"] != null ? p["ip"].ToString() : "";
                    if (Program.Tray != null && !Program.Tray.IsDisposed)
                    {
                        Program.Tray.BeginInvoke((MethodInvoker)delegate
                        {
                            PairingDialogForm dlg = new PairingDialogForm(devId, devName, clientIp);
                            dlg.Show();
                            dlg.Activate();
                        });
                    }
                }
                else if (type == "clipboard_image")
                {
                    string outPath = p.ContainsKey("path") && p["path"] != null ? p["path"].ToString() : "";
                    bool saved = SaveClipboardImageToFile(outPath);
                    return saved ? "{\"status\":\"ok\",\"has_image\":true}" : "{\"status\":\"empty\",\"has_image\":false}";
                }
                return "{\"status\":\"ok\"}";
            }

            return "{\"status\":\"unknown\"}";
        }

        private static bool SaveClipboardImageToFile(string outPath)
        {
            if (string.IsNullOrEmpty(outPath) || Program.Tray == null) return false;
            bool ok = false;
            ManualResetEvent done = new ManualResetEvent(false);
            try
            {
                Program.Tray.BeginInvoke((MethodInvoker)delegate
                {
                    try
                    {
                        if (Clipboard.ContainsImage())
                        {
                            Image img = Clipboard.GetImage();
                            if (img != null)
                            {
                                img.Save(outPath, ImageFormat.Png);
                                img.Dispose();
                                ok = true;
                            }
                        }
                    }
                    catch { }
                    finally { done.Set(); }
                });
                done.WaitOne(1500);
            }
            catch { }
            return ok;
        }
    }

    internal static class HttpClientMini
    {
        public static void PostJson(string url, string json)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = 2000;
                byte[] data = Encoding.UTF8.GetBytes(json);
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(data, 0, data.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse()) { }
            }
            catch { }
        }
    }
}
