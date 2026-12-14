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
        public Action onActionClick = null;
        public string actionLabel = "";
    }

    internal static class ToastManager
    {
        private static readonly List<GlassToastForm> Active = new List<GlassToastForm>();

        public static void ShowOrUpdate(ToastPayload payload)
        {
            if (Program.UiHost == null || Program.UiHost.IsDisposed) return;
            try
            {
                Program.UiHost.BeginInvoke((MethodInvoker)delegate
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
        private readonly System.Windows.Forms.Timer _animTimer;

        private static long NowMs() { return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond; }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x00000008;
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
            bool hasActions = _payload.can_cancel || !string.IsNullOrEmpty(_payload.file_path) ||
                              !string.IsNullOrEmpty(_payload.folder_path) || !string.IsNullOrEmpty(_payload.actionLabel);
            bool hasMeta = !string.IsNullOrEmpty(_payload.meta);

            int innerW = (int)(386 * _scale);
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
            _autoDismissAtMs = _payload.duration_ms > 0 ? (NowMs() + _payload.duration_ms) : 0;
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
                    _currentX = _targetX; _currentY = _targetY; _opacity = 1.0;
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

                        for (int s = 5; s >= 1; s--)
                        {
                            int pad = (int)(s * 1.6f * _scale);
                            Rectangle sr = new Rectangle(x - pad / 2, y + (int)(2 * _scale) - pad / 4, w + pad, h + pad);
                            using (GraphicsPath sp = CreateRoundedPath(sr, radius + pad / 2))
                            using (SolidBrush sb = new SolidBrush(Color.FromArgb(14 - s * 2, 0, 0, 0)))
                                g.FillPath(sb, sp);
                        }

                        Rectangle cardRect = new Rectangle(x, y, w, h);
                        using (GraphicsPath cardPath = CreateRoundedPath(cardRect, radius))
                        {
                            using (LinearGradientBrush bgBrush = new LinearGradientBrush(cardRect,
                                Color.FromArgb(246, 17, 24, 39), Color.FromArgb(244, 11, 16, 28), 90f))
                                g.FillPath(bgBrush, cardPath);

                            Rectangle sheenRect = new Rectangle(x, y, w, h / 2);
                            using (LinearGradientBrush sheen = new LinearGradientBrush(sheenRect,
                                Color.FromArgb(18, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                            {
                                g.SetClip(cardPath);
                                g.FillRectangle(sheen, sheenRect);
                                g.ResetClip();
                            }

                            using (Pen borderPen = new Pen(Color.FromArgb(115, accent.R, accent.G, accent.B), 1.3f * _scale))
                                g.DrawPath(borderPen, cardPath);
                        }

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

                        int closeSize = (int)(22 * _scale);
                        _rectClose = new Rectangle(x + w - padSide - closeSize, y + (int)(11 * _scale), closeSize, closeSize);
                        if (_hoverBtn == 1)
                        {
                            using (SolidBrush hb = new SolidBrush(Color.FromArgb(55, 255, 255, 255)))
                                g.FillEllipse(hb, _rectClose);
                        }
                        using (Pen cp = new Pen(_hoverBtn == 1 ? Color.White : Color.FromArgb(160, 148, 163, 184), 1.6f * _scale))
                        {
                            int m = (int)(6 * _scale);
                            g.DrawLine(cp, _rectClose.Left + m, _rectClose.Top + m, _rectClose.Right - m, _rectClose.Bottom - m);
                            g.DrawLine(cp, _rectClose.Right - m, _rectClose.Top + m, _rectClose.Left + m, _rectClose.Bottom - m);
                        }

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

                            if (_payload.progress >= 0 || _payload.progress == -2)
                            {
                                int barH = (int)(7 * _scale);
                                int barW = w - padSide * 2;
                                Rectangle barRect = new Rectangle(x + padSide, nextY + (int)(2 * _scale), barW, barH);
                                using (GraphicsPath trackPath = CreateRoundedPath(barRect, barH / 2))
                                using (SolidBrush trackBrush = new SolidBrush(Color.FromArgb(45, 51, 65, 85)))
                                    g.FillPath(trackBrush, trackPath);

                                if (_payload.progress == -2)
                                {
                                    int segW = Math.Max((int)(60 * _scale), barW / 3);
                                    double frac = (_shimmerTick % 80) / 80.0;
                                    int segX = x + padSide + (int)((barW - segW) * frac);
                                    Rectangle segRect = new Rectangle(segX, barRect.Y, segW, barH);
                                    using (GraphicsPath segPath = CreateRoundedPath(segRect, barH / 2))
                                    using (LinearGradientBrush segBrush = new LinearGradientBrush(segRect, accent, Color.FromArgb(13, 148, 136), 0f))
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
                                nextY += (int)(16 * _scale);
                            }

                            if (!string.IsNullOrEmpty(_payload.meta))
                            {
                                RectangleF metaR = new RectangleF(x + padSide, nextY, w - padSide * 2, (int)(16 * _scale));
                                using (Font metaFont = new Font("Segoe UI", 10.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel))
                                    g.DrawString(_payload.meta, metaFont, subBrush, metaR, sf);
                            }

                            _rectCancel = Rectangle.Empty;
                            _rectOpenFile = Rectangle.Empty;
                            _rectOpenFolder = Rectangle.Empty;
                            _rectCustomAction = Rectangle.Empty;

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
                                if (!string.IsNullOrEmpty(_payload.actionLabel) && _payload.onActionClick != null)
                                {
                                    int bw = (int)(108 * _scale);
                                    _rectCustomAction = new Rectangle(btnRight - bw, btnY, bw, btnH);
                                    DrawPillButton(g, _rectCustomAction, _payload.actionLabel, accent, _hoverBtn == 5);
                                    btnRight = _rectCustomAction.Left - (int)(8 * _scale);
                                }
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
            using (StringFormat sf = new StringFormat())
            {
                g.FillPath(bg, p);
                g.DrawPath(border, p);
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(text, f, tb, rect, sf);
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
            Size = new Size(430, 276);

            Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Color.FromArgb(56, 189, 248), 2))
                    e.Graphics.DrawRectangle(p, 1, 1, Width - 3, Height - 3);
            };

            Label lblTitle = new Label();
            lblTitle.Text = "Device Pairing Request";
            lblTitle.Font = new Font("Segoe UI", 13.5f, FontStyle.Bold);
            lblTitle.ForeColor = Color.FromArgb(248, 250, 252);
            lblTitle.Location = new Point(22, 18);
            lblTitle.AutoSize = true;
            Controls.Add(lblTitle);

            Label lblSub = new Label();
            lblSub.Text = "A mobile device is requesting permission to control this PC:";
            lblSub.Font = new Font("Segoe UI", 9.5f);
            lblSub.ForeColor = Color.FromArgb(148, 163, 184);
            lblSub.Location = new Point(22, 48);
            lblSub.AutoSize = true;
            Controls.Add(lblSub);

            Panel card = new Panel();
            card.BackColor = Color.FromArgb(26, 36, 56);
            card.Location = new Point(22, 78);
            card.Size = new Size(386, 88);
            Controls.Add(card);

            Label lblInfo = new Label();
            string shortId = deviceId.Length > 10 ? deviceId.Substring(0, 10) + "..." : deviceId;
            lblInfo.Text = string.Format("Device:  {0}\r\nIP Addr: {1}\r\nID:      {2}", deviceName, clientIp, shortId);
            lblInfo.Font = new Font("Consolas", 9.5f);
            lblInfo.ForeColor = Color.FromArgb(226, 232, 240);
            lblInfo.Location = new Point(14, 14);
            lblInfo.Size = new Size(358, 62);
            card.Controls.Add(lblInfo);

            _lblTimer = new Label();
            _lblTimer.Text = "Expires in 60s";
            _lblTimer.Font = new Font("Segoe UI", 8.5f);
            _lblTimer.ForeColor = Color.FromArgb(148, 163, 184);
            _lblTimer.Location = new Point(22, 176);
            _lblTimer.AutoSize = true;
            Controls.Add(_lblTimer);

            _pb = new ProgressBar();
            _pb.Location = new Point(22, 198);
            _pb.Size = new Size(386, 6);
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
            btnDeny.Location = new Point(164, 220);
            btnDeny.Size = new Size(110, 36);
            btnDeny.Click += delegate { Decide(false); };
            Controls.Add(btnDeny);

            Button btnAllow = new Button();
            btnAllow.Text = "Allow Device";
            btnAllow.FlatStyle = FlatStyle.Flat;
            btnAllow.FlatAppearance.BorderSize = 0;
            btnAllow.BackColor = Color.FromArgb(13, 148, 136);
            btnAllow.ForeColor = Color.White;
            btnAllow.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            btnAllow.Location = new Point(284, 220);
            btnAllow.Size = new Size(124, 36);
            btnAllow.Click += delegate { Decide(true); };
            Controls.Add(btnAllow);

            _countdown = new System.Windows.Forms.Timer();
            _countdown.Interval = 1000;
            _countdown.Tick += delegate
            {
                _secondsLeft--;
                if (_secondsLeft <= 0) Decide(false);
                else { _lblTimer.Text = "Expires in " + _secondsLeft + "s"; _pb.Value = Math.Max(0, _secondsLeft); }
            };
            _countdown.Start();
            SoundEngine.Play("pair");
        }

        private void Decide(bool approved)
        {
            if (_decided) return;
            _decided = true;
            _countdown.Stop();
            AuthManager.ApplyPairDecision(_deviceId, approved);
            Close();
        }
    }
}
