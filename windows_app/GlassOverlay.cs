using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PCControllerApp
{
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
            Play(kind, false);
        }

        public static void Play(string kind, bool force)
        {
            if (string.IsNullOrEmpty(kind) || kind == "none") return;
            if (!force && (Program.Settings == null || !Program.Settings.sounds_enabled || Program.Settings.silent_mode)) return;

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

    internal class ToastPayload
    {
        public string id = "";
        public string kind = "info";       // transfer_out, transfer_in, clipboard, success, warning, error, info
        public string title = "";
        public string subtitle = "";
        public string badge = "";
        public string meta = "";
        public int progress = -1;          // -1 = hidden, -2 = shimmer, 0..100 = bar
        public bool can_cancel = false;
        public string file_path = "";
        public string folder_path = "";
        public int duration_ms = 4200;
        public string sound = "";
        public bool force_show = false;    // true ONLY for explicit user-clicked preview/status buttons
        public Action onActionClick = null;
        public string actionLabel = "";
    }

    internal static class ToastManager
    {
        private static readonly List<GlassToastForm> Active = new List<GlassToastForm>();
        private static readonly HashSet<string> SuppressedIds = new HashSet<string>();
        private static int _suppressedUnnamed = 0;
        private static readonly object _suppressedLock = new object();

        public static event Action OnSuppressedCountChanged;

        public static int SuppressedCount
        {
            get
            {
                lock (_suppressedLock) { return SuppressedIds.Count + _suppressedUnnamed; }
            }
        }

        public static void ResetSuppressedCount()
        {
            bool changed;
            lock (_suppressedLock)
            {
                changed = (SuppressedIds.Count > 0 || _suppressedUnnamed > 0);
                SuppressedIds.Clear();
                _suppressedUnnamed = 0;
            }
            if (changed) RaiseSuppressedChanged();
        }

        private static void RecordSuppressed(ToastPayload payload)
        {
            bool changed = false;
            lock (_suppressedLock)
            {
                if (!string.IsNullOrEmpty(payload.id))
                {
                    if (SuppressedIds.Add(payload.id)) changed = true;
                }
                else
                {
                    _suppressedUnnamed++;
                    changed = true;
                }
            }
            if (changed) RaiseSuppressedChanged();
        }

        private static void RaiseSuppressedChanged()
        {
            Action cb = OnSuppressedCountChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        public static void DismissAll()
        {
            if (Program.UiHost == null || Program.UiHost.IsDisposed) return;
            Action act = delegate
            {
                GlassToastForm[] snapshot = Active.ToArray();
                Active.Clear();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    try { snapshot[i].DismissImmediate(); } catch { }
                }
            };
            try
            {
                if (Program.UiHost.InvokeRequired) Program.UiHost.BeginInvoke((MethodInvoker)delegate { act(); });
                else act();
            }
            catch { }
        }

        public static void DismissById(string toastId)
        {
            if (string.IsNullOrEmpty(toastId) || Program.UiHost == null || Program.UiHost.IsDisposed) return;
            Action act = delegate
            {
                for (int i = Active.Count - 1; i >= 0; i--)
                {
                    if (Active[i].ToastId == toastId)
                    {
                        GlassToastForm f = Active[i];
                        Active.RemoveAt(i);
                        try { f.DismissImmediate(); } catch { }
                    }
                }
                RepositionAll();
            };
            try
            {
                if (Program.UiHost.InvokeRequired) Program.UiHost.BeginInvoke((MethodInvoker)delegate { act(); });
                else act();
            }
            catch { }
        }

        public static int ActiveCount
        {
            get { return Active.Count; }
        }

        public static void ShowOrUpdate(ToastPayload payload)
        {
            if (payload == null) return;

            bool dndOn = Program.Settings != null && Program.Settings.silent_mode;
            bool allowErrors = Program.Settings != null && Program.Settings.dnd_allow_errors;
            bool isAllowedError = allowErrors && string.Equals(payload.kind, "error", StringComparison.OrdinalIgnoreCase);

            // TRUE Focus / DND Mode: suppress ALL popups (including sync/transfer_out/transfer_in/clipboard/info/warnings)
            // and ALL sounds unless explicitly requested by user button (force_show) or optional error override.
            if (dndOn && !payload.force_show && !isAllowedError)
            {
                RecordSuppressed(payload);
                return;
            }

            if (Program.UiHost == null || Program.UiHost.IsDisposed) return;
            try
            {
                Program.UiHost.BeginInvoke((MethodInvoker)delegate
                {
                    // Re-check inside UI thread in case DND toggled between enqueue and invoke
                    bool nowDnd = Program.Settings != null && Program.Settings.silent_mode;
                    bool nowAllowErr = Program.Settings != null && Program.Settings.dnd_allow_errors &&
                        string.Equals(payload.kind, "error", StringComparison.OrdinalIgnoreCase);
                    if (nowDnd && !payload.force_show && !nowAllowErr)
                    {
                        RecordSuppressed(payload);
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
                        SoundEngine.Play(payload.sound, payload.force_show && Program.Settings != null && Program.Settings.sounds_enabled);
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
            Screen primary = Screen.PrimaryScreen;
            Rectangle wa = primary != null ? primary.WorkingArea : new Rectangle(0, 0, 1280, 720);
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
                    return Math.Max(1.0f, Math.Min(2.5f, g.DpiX / 96.0f));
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
        private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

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
        private int _hoverBtn = 0; // 1=close, 2=cancel, 3=openFile, 4=openFolder, 5=customAction
        private int _shimmerTick = 0;
        private long _autoDismissAtMs = 0;

        private Rectangle _rectClose = Rectangle.Empty;
        private Rectangle _rectCancel = Rectangle.Empty;
        private Rectangle _rectOpenFile = Rectangle.Empty;
        private Rectangle _rectOpenFolder = Rectangle.Empty;
        private Rectangle _rectCustomAction = Rectangle.Empty;
        private System.Windows.Forms.Timer _animTimer;

        private static long NowMs() { return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond; }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x00000008;
                return cp;
            }
        }

        public GlassToastForm(ToastPayload payload)
        {
            _payload = payload;
            ToastId = payload.id ?? "";
            _scale = ToastManager.GetDpiScale();
            _shadowPad = (int)(14 * _scale);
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

        protected override void Dispose(bool disposing)
        {
            if (disposing && _animTimer != null)
            {
                try { _animTimer.Stop(); _animTimer.Dispose(); } catch { }
                _animTimer = null;
            }
            base.Dispose(disposing);
        }

        private void ComputeCardSize()
        {
            bool hasProgress = _payload.progress >= 0 || _payload.progress == -2;
            bool hasActions = _payload.can_cancel || !string.IsNullOrEmpty(_payload.file_path) ||
                              !string.IsNullOrEmpty(_payload.folder_path) || !string.IsNullOrEmpty(_payload.actionLabel);
            bool hasMeta = !string.IsNullOrEmpty(_payload.meta);

            int innerW = (int)(394 * _scale);
            int innerH = (int)(78 * _scale);
            if (hasProgress) innerH += (int)(22 * _scale);
            if (hasMeta) innerH += (int)(18 * _scale);
            if (hasActions) innerH += (int)(36 * _scale);

            CardWidth = innerW + _shadowPad * 2;
            CardHeight = innerH + _shadowPad * 2;
        }

        public void SetTargetPosition(int x, int y)
        {
            _targetX = x;
            _targetY = y;
            if (_entering && _animStep <= 0.01)
            {
                _currentX = x + (int)(48 * _scale);
                _currentY = y;
                Location = new Point((int)_currentX, (int)_currentY);
            }
        }

        public void StartEntryAnimation()
        {
            _entering = true;
            _exiting = false;
            _animStep = 0.0;
            if (_animTimer != null) _animTimer.Start();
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
                _animStep = 0.35;
                if (_animTimer != null) _animTimer.Start();
            }
            ResetDismissTimer();
            RenderFrame();
        }

        private void ResetDismissTimer()
        {
            _autoDismissAtMs = _payload.duration_ms > 0 ? (NowMs() + _payload.duration_ms) : 0;
        }

        public void DismissImmediate()
        {
            if (_animTimer != null) _animTimer.Stop();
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
            if (_animTimer != null) _animTimer.Start();
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            bool needRedraw = false;
            if (_entering)
            {
                _animStep = Math.Min(1.0, _animStep + 0.09);
                double ease = 1.0 - Math.Pow(1.0 - _animStep, 3.0);
                _opacity = ease;
                _currentX = (_targetX + (48 * _scale)) * (1.0 - ease) + _targetX * ease;
                _currentY = _currentY + (_targetY - _currentY) * 0.28;
                needRedraw = true;
                if (_animStep >= 1.0)
                {
                    _entering = false;
                    _currentX = _targetX; _currentY = _targetY; _opacity = 1.0;
                }
            }
            else if (_exiting)
            {
                _animStep = Math.Min(1.0, _animStep + 0.12);
                double ease = _animStep * _animStep;
                _opacity = 1.0 - ease;
                _currentX = _targetX + (42 * _scale) * ease;
                needRedraw = true;
                if (_animStep >= 1.0)
                {
                    if (_animTimer != null) _animTimer.Stop();
                    ToastManager.RemoveToast(this);
                    try { Close(); } catch { }
                    return;
                }
            }
            else
            {
                if (Math.Abs(_currentY - _targetY) > 0.6 || Math.Abs(_currentX - _targetX) > 0.6)
                {
                    _currentX += (_targetX - _currentX) * 0.26;
                    _currentY += (_targetY - _currentY) * 0.26;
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
            if (needRedraw) RenderFrame();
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
            else if (_rectCustomAction.Contains(e.Location)) _hoverBtn = 5;
            else _hoverBtn = 0;

            Cursor = _hoverBtn > 0 ? Cursors.Hand : Cursors.Default;
            if (prev != _hoverBtn) RenderFrame();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            if (_payload.duration_ms > 0) _autoDismissAtMs = Math.Max(_autoDismissAtMs, NowMs() + 1800);
            if (_hoverBtn != 0) { _hoverBtn = 0; Cursor = Cursors.Default; RenderFrame(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            if (_rectClose.Contains(e.Location)) { BeginExit(); return; }
            if (_rectCancel.Contains(e.Location) && _payload.can_cancel)
            {
                ConPtyTransferEngine.CancelJob(_payload.id);
                TransferRegistry.Cancel(_payload.id);
                return;
            }
            if (_rectCustomAction.Contains(e.Location) && _payload.onActionClick != null)
            {
                try { _payload.onActionClick(); } catch { }
                BeginExit();
                return;
            }
            if (_rectOpenFile.Contains(e.Location) && !string.IsNullOrEmpty(_payload.file_path))
            {
                try { if (File.Exists(_payload.file_path)) Process.Start(new ProcessStartInfo(_payload.file_path) { UseShellExecute = true }); } catch { }
                BeginExit();
                return;
            }
            if (_rectOpenFolder.Contains(e.Location))
            {
                try
                {
                    if (!string.IsNullOrEmpty(_payload.file_path) && File.Exists(_payload.file_path))
                        Process.Start("explorer.exe", "/select,\"" + _payload.file_path + "\"");
                    else if (!string.IsNullOrEmpty(_payload.folder_path) && Directory.Exists(_payload.folder_path))
                        Process.Start("explorer.exe", "\"" + _payload.folder_path + "\"");
                }
                catch { }
                BeginExit();
                return;
            }
        }

        private Color GetAccentColor()
        {
            string k = (_payload.kind ?? "info").ToLower();
            if (k == "success" || k == "done") return Color.FromArgb(16, 185, 129);
            if (k == "transfer_in") return Color.FromArgb(34, 211, 238);
            if (k == "transfer_out") return Color.FromArgb(59, 130, 246);
            if (k == "clipboard") return Color.FromArgb(139, 92, 246);
            if (k == "warning") return Color.FromArgb(245, 158, 11);
            if (k == "error") return Color.FromArgb(244, 63, 94);
            return Color.FromArgb(59, 130, 246);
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

                        // Layered soft ambient shadow
                        for (int s = 6; s >= 1; s--)
                        {
                            int pad = (int)(s * 1.7f * _scale);
                            Rectangle sr = new Rectangle(x - pad / 2, y + (int)(3 * _scale) - pad / 3, w + pad, h + pad);
                            using (GraphicsPath sp = CreateRoundedPath(sr, radius + pad / 2))
                            using (SolidBrush sb = new SolidBrush(Color.FromArgb(16 - s * 2, 0, 0, 0)))
                                g.FillPath(sb, sp);
                        }

                        // Frosted Obsidian Acrylic surface
                        Rectangle cardRect = new Rectangle(x, y, w, h);
                        using (GraphicsPath cardPath = CreateRoundedPath(cardRect, radius))
                        {
                            using (LinearGradientBrush bgBrush = new LinearGradientBrush(cardRect,
                                Color.FromArgb(248, 19, 27, 42), Color.FromArgb(248, 10, 14, 23), 90f))
                                g.FillPath(bgBrush, cardPath);

                            g.SetClip(cardPath);
                            // Soft top specular highlight
                            Rectangle sheenRect = new Rectangle(x, y, w, (int)(34 * _scale));
                            using (LinearGradientBrush sheen = new LinearGradientBrush(sheenRect,
                                Color.FromArgb(20, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                                g.FillRectangle(sheen, sheenRect);

                            // Subtle left accent rail
                            using (SolidBrush rail = new SolidBrush(Color.FromArgb(215, accent.R, accent.G, accent.B)))
                                g.FillRectangle(rail, x, y + (int)(14 * _scale), (int)(3.5f * _scale), h - (int)(28 * _scale));
                            g.ResetClip();

                            // Crisp thin border
                            using (Pen borderPen = new Pen(Color.FromArgb(95, accent.R, accent.G, accent.B), 1.15f * _scale))
                                g.DrawPath(borderPen, cardPath);
                        }

                        // Rounded square icon container
                        int padSide = (int)(16 * _scale);
                        int padTop = (int)(15 * _scale);
                        int iconSize = (int)(38 * _scale);
                        Rectangle iconRect = new Rectangle(x + padSide, y + padTop, iconSize, iconSize);
                        using (GraphicsPath iconPath = CreateRoundedPath(iconRect, (int)(11 * _scale)))
                        using (SolidBrush iconBg = new SolidBrush(Color.FromArgb(34, accent.R, accent.G, accent.B)))
                        using (Pen iconBorder = new Pen(Color.FromArgb(95, accent.R, accent.G, accent.B), 1.0f * _scale))
                        {
                            g.FillPath(iconBg, iconPath);
                            g.DrawPath(iconBorder, iconPath);
                        }
                        DrawVectorGlyph(g, iconRect, _payload.kind, accent);

                        // Close button
                        int closeSize = (int)(22 * _scale);
                        _rectClose = new Rectangle(x + w - padSide + (int)(2 * _scale) - closeSize, y + (int)(12 * _scale), closeSize, closeSize);
                        if (_hoverBtn == 1)
                        {
                            using (SolidBrush hb = new SolidBrush(Color.FromArgb(48, 255, 255, 255)))
                                g.FillEllipse(hb, _rectClose);
                        }
                        using (Pen cp = new Pen(_hoverBtn == 1 ? Color.White : Color.FromArgb(170, 148, 163, 184), 1.5f * _scale))
                        {
                            int m = (int)(6.5f * _scale);
                            g.DrawLine(cp, _rectClose.Left + m, _rectClose.Top + m, _rectClose.Right - m, _rectClose.Bottom - m);
                            g.DrawLine(cp, _rectClose.Right - m, _rectClose.Top + m, _rectClose.Left + m, _rectClose.Bottom - m);
                        }

                        using (Font titleFont = new Font("Segoe UI", 13.0f * _scale, FontStyle.Bold, GraphicsUnit.Pixel))
                        using (Font subFont = new Font("Segoe UI", 11.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel))
                        using (Font metaFont = new Font("Segoe UI", 10.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel))
                        using (Font badgeFont = new Font("Segoe UI", 9.8f * _scale, FontStyle.Bold, GraphicsUnit.Pixel))
                        using (SolidBrush titleBrush = new SolidBrush(Color.FromArgb(241, 245, 249)))
                        using (SolidBrush subBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
                        using (SolidBrush metaBrush = new SolidBrush(Color.FromArgb(100, 116, 139)))
                        using (StringFormat sf = new StringFormat())
                        {
                            sf.Trimming = StringTrimming.EllipsisCharacter;
                            sf.FormatFlags = StringFormatFlags.NoWrap;

                            int textX = iconRect.Right + (int)(12 * _scale);
                            int rightEdge = _rectClose.Left - (int)(8 * _scale);

                            // Dynamic badge pill
                            if (!string.IsNullOrEmpty(_payload.badge))
                            {
                                SizeF bsz = g.MeasureString(_payload.badge, badgeFont);
                                int bw = Math.Min((int)(108 * _scale), (int)Math.Ceiling(bsz.Width) + (int)(14 * _scale));
                                int bh = (int)(20 * _scale);
                                Rectangle br = new Rectangle(rightEdge - bw, y + padTop, bw, bh);
                                using (GraphicsPath bp = CreateRoundedPath(br, bh / 2))
                                using (SolidBrush bFill = new SolidBrush(Color.FromArgb(30, accent.R, accent.G, accent.B)))
                                using (Pen bPen = new Pen(Color.FromArgb(85, accent.R, accent.G, accent.B), 1f))
                                using (SolidBrush bTxt = new SolidBrush(accent))
                                using (StringFormat csf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                                {
                                    g.FillPath(bFill, bp);
                                    g.DrawPath(bPen, bp);
                                    g.DrawString(_payload.badge, badgeFont, bTxt, br, csf);
                                }
                                rightEdge = br.Left - (int)(8 * _scale);
                            }

                            int titleW = Math.Max(48, rightEdge - textX);
                            RectangleF titleR = new RectangleF(textX, y + padTop, titleW, (int)(20 * _scale));
                            g.DrawString(_payload.title ?? "PC Controller", titleFont, titleBrush, titleR, sf);

                            RectangleF subR = new RectangleF(textX, y + padTop + (int)(21 * _scale), (x + w - padSide) - textX, (int)(18 * _scale));
                            g.DrawString(_payload.subtitle ?? "", subFont, subBrush, subR, sf);

                            int nextY = y + padTop + (int)(45 * _scale);

                            if (_payload.progress >= 0 || _payload.progress == -2)
                            {
                                int barH = (int)(6 * _scale);
                                int barW = w - padSide * 2;
                                Rectangle barRect = new Rectangle(x + padSide, nextY + (int)(3 * _scale), barW, barH);
                                using (GraphicsPath trackPath = CreateRoundedPath(barRect, barH / 2))
                                using (SolidBrush trackBrush = new SolidBrush(Color.FromArgb(200, 30, 41, 59)))
                                    g.FillPath(trackBrush, trackPath);

                                if (_payload.progress == -2)
                                {
                                    int segW = Math.Max((int)(64 * _scale), barW / 3);
                                    double frac = (_shimmerTick % 80) / 80.0;
                                    int segX = x + padSide + (int)((barW - segW) * frac);
                                    Rectangle segRect = new Rectangle(segX, barRect.Y, segW, barH);
                                    using (GraphicsPath segPath = CreateRoundedPath(segRect, barH / 2))
                                    using (LinearGradientBrush segBrush = new LinearGradientBrush(segRect, accent, Color.FromArgb(34, 211, 238), 0f))
                                        g.FillPath(segBrush, segPath);
                                }
                                else if (_payload.progress > 0)
                                {
                                    int fillW = Math.Max(barH, (int)(barW * Math.Min(100, _payload.progress) / 100.0));
                                    Rectangle fillRect = new Rectangle(barRect.X, barRect.Y, fillW, barH);
                                    using (GraphicsPath fillPath = CreateRoundedPath(fillRect, barH / 2))
                                    using (LinearGradientBrush fillBrush = new LinearGradientBrush(fillRect, accent, Color.FromArgb(16, 185, 129), 0f))
                                        g.FillPath(fillBrush, fillPath);
                                }
                                nextY += (int)(17 * _scale);
                            }

                            if (!string.IsNullOrEmpty(_payload.meta))
                            {
                                RectangleF metaR = new RectangleF(x + padSide, nextY, w - padSide * 2, (int)(17 * _scale));
                                g.DrawString(_payload.meta, metaFont, metaBrush, metaR, sf);
                            }

                            _rectCancel = Rectangle.Empty;
                            _rectOpenFile = Rectangle.Empty;
                            _rectOpenFolder = Rectangle.Empty;
                            _rectCustomAction = Rectangle.Empty;

                            int btnY = y + h - (int)(36 * _scale);
                            int btnH = (int)(25 * _scale);
                            int btnRight = x + w - padSide;

                            using (Font pillFont = new Font("Segoe UI", 11.0f * _scale, FontStyle.Bold, GraphicsUnit.Pixel))
                            {
                                if (_payload.can_cancel)
                                {
                                    int bw = MeasurePillWidth(g, "Cancel", pillFont);
                                    _rectCancel = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                    DrawPillButton(g, _rectCancel, "Cancel", pillFont, Color.FromArgb(244, 63, 94), _hoverBtn == 2);
                                }
                                else
                                {
                                    if (!string.IsNullOrEmpty(_payload.actionLabel) && _payload.onActionClick != null)
                                    {
                                        int bw = MeasurePillWidth(g, _payload.actionLabel, pillFont);
                                        _rectCustomAction = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                        DrawPillButton(g, _rectCustomAction, _payload.actionLabel, pillFont, accent, _hoverBtn == 5);
                                        btnRight = _rectCustomAction.Left - (int)(8 * _scale);
                                    }
                                    if (!string.IsNullOrEmpty(_payload.folder_path) || !string.IsNullOrEmpty(_payload.file_path))
                                    {
                                        int bw = MeasurePillWidth(g, "Open Folder", pillFont);
                                        _rectOpenFolder = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                        DrawPillButton(g, _rectOpenFolder, "Open Folder", pillFont, Color.FromArgb(148, 163, 184), _hoverBtn == 4);
                                        btnRight = _rectOpenFolder.Left - (int)(8 * _scale);
                                    }
                                    if (!string.IsNullOrEmpty(_payload.file_path) && File.Exists(_payload.file_path))
                                    {
                                        int bw = MeasurePillWidth(g, "Open File", pillFont);
                                        _rectOpenFile = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                        DrawPillButton(g, _rectOpenFile, "Open File", pillFont, accent, _hoverBtn == 3);
                                    }
                                }
                            }
                        }
                    }
                    ApplyBitmapToLayeredWindow(bmp);
                }
            }
            catch { }
        }

        private int MeasurePillWidth(Graphics g, string text, Font font)
        {
            SizeF sz = g.MeasureString(text, font);
            return Math.Max((int)(68 * _scale), (int)Math.Ceiling(sz.Width) + (int)(22 * _scale));
        }

        private void DrawPillButton(Graphics g, Rectangle rect, string text, Font font, Color tint, bool hovered)
        {
            using (GraphicsPath p = CreateRoundedPath(rect, rect.Height / 2))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(hovered ? 78 : 34, tint.R, tint.G, tint.B)))
            using (Pen border = new Pen(Color.FromArgb(hovered ? 210 : 115, tint.R, tint.G, tint.B), 1.0f * _scale))
            using (SolidBrush tb = new SolidBrush(hovered ? Color.White : Color.FromArgb(242, tint.R, tint.G, tint.B)))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.FillPath(bg, p);
                g.DrawPath(border, p);
                g.DrawString(text, font, tb, rect, sf);
            }
        }

        private void DrawVectorGlyph(Graphics g, Rectangle r, string kind, Color c)
        {
            string k = (kind ?? "info").ToLower();
            using (Pen pen = new Pen(c, 2.1f * _scale))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                int cx = r.Left + r.Width / 2;
                int cy = r.Top + r.Height / 2;
                int u = (int)(7 * _scale);

                if (k == "success" || k == "done")
                {
                    g.DrawLines(pen, new Point[] { new Point(cx - u, cy), new Point(cx - u / 4, cy + u / 2 + 1), new Point(cx + u, cy - u / 2) });
                }
                else if (k == "transfer_out")
                {
                    g.DrawLine(pen, cx, cy + u, cx, cy - u);
                    g.DrawLines(pen, new Point[] { new Point(cx - u / 2 - 1, cy - u / 3), new Point(cx, cy - u), new Point(cx + u / 2 + 1, cy - u / 3) });
                }
                else if (k == "transfer_in")
                {
                    g.DrawLine(pen, cx, cy - u, cx, cy + u);
                    g.DrawLines(pen, new Point[] { new Point(cx - u / 2 - 1, cy + u / 3), new Point(cx, cy + u), new Point(cx + u / 2 + 1, cy + u / 3) });
                }
                else if (k == "clipboard")
                {
                    Rectangle cr = new Rectangle(cx - u + 2, cy - u + 3, u * 2 - 4, u * 2 - 3);
                    using (GraphicsPath cp = CreateRoundedPath(cr, (int)(2 * _scale)))
                        g.DrawPath(pen, cp);
                    g.DrawLine(pen, cx - u / 2 + 1, cy - u + 2, cx + u / 2 - 1, cy - u + 2);
                }
                else if (k == "error" || k == "warning")
                {
                    g.DrawLine(pen, cx, cy - u, cx, cy + u / 3);
                    using (SolidBrush dot = new SolidBrush(c))
                        g.FillEllipse(dot, cx - 1.5f * _scale, cy + u - 2.5f * _scale, 3f * _scale, 3f * _scale);
                }
                else
                {
                    g.DrawLine(pen, cx, cy - u / 3 + 1, cx, cy + u);
                    using (SolidBrush dot = new SolidBrush(c))
                        g.FillEllipse(dot, cx - 1.5f * _scale, cy - u, 3f * _scale, 3f * _scale);
                }
            }
        }

        private static GraphicsPath CreateRoundedPath(Rectangle bounds, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = Math.Max(2, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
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
                    BlendOp = 0, BlendFlags = 0,
                    SourceConstantAlpha = (byte)Math.Max(0, Math.Min(255, (int)(_opacity * 255.0))),
                    AlphaFormat = 1
                };
                UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, memDc, ref pointSource, 0, ref blend, 2);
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

    internal class PairingDialogForm : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        private readonly string _deviceId;
        private readonly float _s;
        private System.Windows.Forms.Timer _countdown;
        private int _secondsLeft = 60;
        private Label _lblTimer;
        private ProgressStrip _bar;
        private bool _decided = false;

        private int S(int px) { return (int)Math.Round(px * _s); }

        public PairingDialogForm(string deviceId, string deviceName, string clientIp)
        {
            _deviceId = deviceId;
            _s = ToastManager.GetDpiScale();
            Text = "PC Controller — Device Pairing Request";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = true;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(13, 19, 32);
            Size = new Size(S(468), S(308));

            CreateHandle();
            try
            {
                int pref = 2; // DWMWCP_ROUND on Windows 11
                DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
            }
            catch { }

            // Fallback rounded Region for Windows 10
            using (GraphicsPath rp = GdiHelpers.CreateRoundedRect(new Rectangle(0, 0, Width, Height), S(14)))
            {
                Region = new Region(rp);
            }

            Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = GdiHelpers.CreateRoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), S(14)))
                using (Pen border = new Pen(Color.FromArgb(56, 189, 248), Math.Max(1.5f, 1.5f * _s)))
                {
                    e.Graphics.DrawPath(border, p);
                }
                // Icon badge
                Rectangle iconBox = new Rectangle(S(24), S(24), S(42), S(42));
                using (GraphicsPath ip = GdiHelpers.CreateRoundedRect(iconBox, S(12)))
                using (SolidBrush ib = new SolidBrush(Color.FromArgb(32, 56, 189, 248)))
                using (Pen ipen = new Pen(Color.FromArgb(100, 56, 189, 248), 1f))
                {
                    e.Graphics.FillPath(ib, ip);
                    e.Graphics.DrawPath(ipen, ip);
                }
                VectorIcons.DrawShield(e.Graphics, new Rectangle(iconBox.X + S(10), iconBox.Y + S(10), S(22), S(22)), Color.FromArgb(56, 189, 248));
            };

            MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(Handle, 0xA1, 0x2, 0); }
            };

            Label lblTitle = new Label();
            lblTitle.Text = "Device Pairing Request";
            lblTitle.Font = new Font("Segoe UI", 13.5f, FontStyle.Bold);
            lblTitle.ForeColor = Color.FromArgb(241, 245, 249);
            lblTitle.Location = new Point(S(78), S(22));
            lblTitle.Size = new Size(S(360), S(26));
            lblTitle.BackColor = Color.Transparent;
            Controls.Add(lblTitle);

            Label lblSub = new Label();
            lblSub.Text = "Allow this mobile device to connect and control your PC?";
            lblSub.Font = new Font("Segoe UI", 9.0f);
            lblSub.ForeColor = Color.FromArgb(148, 163, 184);
            lblSub.Location = new Point(S(78), S(48));
            lblSub.Size = new Size(S(364), S(20));
            lblSub.BackColor = Color.Transparent;
            Controls.Add(lblSub);

            ObsidianCard card = new ObsidianCard();
            card.BackColor = BackColor;
            card.CardFill = Color.FromArgb(19, 27, 42);
            card.BorderColor = Color.FromArgb(35, 50, 76);
            card.CornerRadius = S(10);
            card.Location = new Point(S(24), S(84));
            card.Size = new Size(Width - S(48), S(104));
            Controls.Add(card);

            string shortId = deviceId.Length > 16 ? deviceId.Substring(0, 16) + "..." : deviceId;
            AddInfoRow(card, "DEVICE", deviceName, S(16));
            AddInfoRow(card, "IP ADDRESS", clientIp, S(44));
            AddInfoRow(card, "DEVICE ID", shortId, S(72));

            _lblTimer = new Label();
            _lblTimer.Text = "Request expires in 60s";
            _lblTimer.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _lblTimer.ForeColor = Color.FromArgb(148, 163, 184);
            _lblTimer.Location = new Point(S(24), S(204));
            _lblTimer.Size = new Size(Width - S(48), S(18));
            Controls.Add(_lblTimer);

            _bar = new ProgressStrip();
            _bar.Location = new Point(S(24), S(226));
            _bar.Size = new Size(Width - S(48), S(6));
            _bar.FillColor = Color.FromArgb(56, 189, 248);
            _bar.Value = 100;
            Controls.Add(_bar);

            AccentButton btnDeny = new AccentButton();
            btnDeny.Text = "Block";
            btnDeny.NormalColor = Color.FromArgb(44, 22, 34);
            btnDeny.HoverColor = Color.FromArgb(66, 26, 42);
            btnDeny.BorderColor = Color.FromArgb(244, 63, 94);
            btnDeny.TextColor = Color.FromArgb(253, 164, 175);
            btnDeny.CornerRadius = S(9);
            btnDeny.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            btnDeny.Location = new Point(Width - S(24) - S(136) - S(10) - S(110), S(248));
            btnDeny.Size = new Size(S(110), S(38));
            btnDeny.Click += delegate { Decide(false); };
            Controls.Add(btnDeny);

            AccentButton btnAllow = new AccentButton();
            btnAllow.Text = "Allow Device";
            btnAllow.NormalColor = Color.FromArgb(16, 185, 129);
            btnAllow.HoverColor = Color.FromArgb(5, 150, 105);
            btnAllow.TextColor = Color.White;
            btnAllow.CornerRadius = S(9);
            btnAllow.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            btnAllow.Location = new Point(Width - S(24) - S(136), S(248));
            btnAllow.Size = new Size(S(136), S(38));
            btnAllow.Click += delegate { Decide(true); };
            Controls.Add(btnAllow);

            _countdown = new System.Windows.Forms.Timer();
            _countdown.Interval = 1000;
            _countdown.Tick += delegate
            {
                _secondsLeft--;
                if (_secondsLeft <= 0)
                {
                    Decide(false);
                }
                else
                {
                    _lblTimer.Text = "Request expires in " + _secondsLeft + "s";
                    _bar.Value = Math.Max(0, (_secondsLeft * 100) / 60);
                    if (_secondsLeft <= 12) _bar.FillColor = Color.FromArgb(244, 63, 94);
                }
            };
            _countdown.Start();
            // Always alert on explicit new device pairing security prompt
            SoundEngine.Play("pair", Program.Settings != null && Program.Settings.sounds_enabled && !Program.Settings.silent_mode);
        }

        private void AddInfoRow(Control parent, string label, string value, int y)
        {
            Label lk = new Label();
            lk.Text = label;
            lk.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            lk.ForeColor = Color.FromArgb(100, 116, 139);
            lk.Location = new Point(S(16), y);
            lk.Size = new Size(S(92), S(20));
            lk.TextAlign = ContentAlignment.MiddleLeft;
            parent.Controls.Add(lk);

            Label lv = new Label();
            lv.Text = value;
            lv.Font = new Font("Consolas", 9.5f, FontStyle.Bold);
            lv.ForeColor = Color.FromArgb(226, 232, 240);
            lv.Location = new Point(S(110), y - S(1));
            lv.Size = new Size(parent.Width - S(126), S(20));
            lv.AutoEllipsis = true;
            lv.TextAlign = ContentAlignment.MiddleLeft;
            parent.Controls.Add(lv);
        }

        private void Decide(bool approved)
        {
            if (_decided) return;
            _decided = true;
            if (_countdown != null) _countdown.Stop();
            AuthManager.ApplyPairDecision(_deviceId, approved);
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _countdown != null)
            {
                try { _countdown.Stop(); _countdown.Dispose(); } catch { }
                _countdown = null;
            }
            base.Dispose(disposing);
        }
    }
}
