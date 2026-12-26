using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MusicRemoteGui
{
    public class MainForm : Form
    {
        public const string WindowTitle = "音乐遥控器";
        const string AppVersion = "1.4.0";
        const float BW = 500f;
        const float BH = 480f;

        static readonly Color ColBgTop = Color.FromArgb(0x15, 0x16, 0x30);
        static readonly Color ColBgBottom = Color.FromArgb(0x0B, 0x0C, 0x17);
        static readonly Color ColCard = Color.FromArgb(0x18, 0x1B, 0x30);
        static readonly Color ColCardBorder = Color.FromArgb(0x28, 0x2C, 0x4A);
        static readonly Color ColText = Color.FromArgb(0xF1, 0xF3, 0xFC);
        static readonly Color ColSub = Color.FromArgb(0x9B, 0xA2, 0xBC);
        static readonly Color ColMuted = Color.FromArgb(0x73, 0x7A, 0x96);
        static readonly Color ColAccent = Color.FromArgb(0x9A, 0x8C, 0xFF);
        static readonly Color ColAccent2 = Color.FromArgb(0x70, 0x8C, 0xFF);
        static readonly Color ColGreen = Color.FromArgb(0x45, 0xDD, 0xA2);
        static readonly Color ColAmber = Color.FromArgb(0xFF, 0xB8, 0x54);
        static readonly Color ColRed = Color.FromArgb(0xFF, 0x6E, 0x7D);
        static readonly Color ColGhost = Color.FromArgb(0x24, 0x28, 0x44);
        static readonly Color ColGhostHover = Color.FromArgb(0x2E, 0x33, 0x56);

        // ---------- layout state (client pixels) ----------
        float _scale = 1f;
        Rectangle _rcCopy, _rcOpen, _rcExit, _rcRestart, _rcClose, _rcMin;
        enum Btn1Mode { None, Copy, Retry }
        Btn1Mode _btn1Mode = Btn1Mode.None;
        bool _btn2Visible = false;
        string _hover = "";
        string _pressed = "";

        // ---------- runtime state ----------
        string _localDir, _appDir, _runtimeDir, _nodeExe;
        Process _node;
        int _port = 0;
        volatile bool _starting = true;
        volatile bool _restarting = false;
        volatile bool _exiting = false;
        volatile bool _polling = false;
        volatile bool _online = false;
        string _error = null;
        string _version = "";
        volatile List<string[]> _urls = new List<string[]>();
        bool _agentOnline = false;
        volatile bool _hasSession = false;
        volatile string _title = "", _artist = "", _appName = "", _playState = "";
        DateTime _copiedUntil = DateTime.MinValue;
        readonly object _logLock = new object();
        readonly Queue<string> _log = new Queue<string>();

        // ---------- ui objects ----------
        SynchronizationContext _sync;
        System.Windows.Forms.Timer _timer;
        NotifyIcon _tray;
        ContextMenuStrip _menu;
        bool _trayHintShown = false;
        Font _fTitle, _fSub, _fSmall, _fUrl, _fOther, _fBtn, _fCardTitle, _fCardEmpty, _fCardSub, _fFoot, _fLink, _fChip;
        Bitmap _iconBmp;
        Icon _appIcon;

        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        public MainForm()
        {
            Text = WindowTitle;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = ColBgBottom;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            ShowInTaskbar = true;
            AutoScaleMode = AutoScaleMode.None;
            try { _appIcon = new Icon(Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")); Icon = _appIcon; } catch { }
            try
            {
                using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.png"))
                {
                    if (st != null) { using (Bitmap b = new Bitmap(st)) { _iconBmp = new Bitmap(b); } }
                }
            }
            catch { }
            _sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            InitFonts();
        }

        void InitFonts()
        {
            _fTitle = new Font("Microsoft YaHei UI", 19.5f, FontStyle.Bold);
            _fSub = new Font("Microsoft YaHei UI", 9f);
            _fSmall = new Font("Microsoft YaHei UI", 9f);
            _fUrl = new Font("Segoe UI", 19f, FontStyle.Bold);
            _fOther = new Font("Microsoft YaHei UI", 8.25f);
            _fBtn = new Font("Microsoft YaHei UI", 9.75f, FontStyle.Bold);
            _fCardTitle = new Font("Microsoft YaHei UI", 15.5f, FontStyle.Bold);
            _fCardEmpty = new Font("Microsoft YaHei UI", 13.5f, FontStyle.Bold);
            _fCardSub = new Font("Microsoft YaHei UI", 9.5f);
            _fFoot = new Font("Microsoft YaHei UI", 8.25f);
            _fLink = new Font("Microsoft YaHei UI", 8.75f);
            _fChip = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Bold);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
                return cp;
            }
        }

        int I(float v) { return (int)Math.Round(v * _scale); }
        RectangleF R(float x, float y, float w, float h) { return new RectangleF(x * _scale, y * _scale, w * _scale, h * _scale); }
        Rectangle RI(float x, float y, float w, float h) { return new Rectangle(I(x), I(y), I(w), I(h)); }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            try { using (Graphics g = CreateGraphics()) _scale = Math.Max(1f, g.DpiX / 96f); } catch { }
            ClientSize = new Size(I(BW), I(BH));
            _localDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicRemote");
            _appDir = Path.Combine(_localDir, "server");
            _runtimeDir = Path.Combine(_localDir, "runtime");
            _nodeExe = Path.Combine(_runtimeDir, "node.exe");
            LayoutRects();
            InitTray();

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 1000;
            _timer.Tick += delegate { OnTimerTick(); };
            _timer.Start();

            _starting = true;
            Task.Run(delegate { StartAllCore(); });
        }

        void LayoutRects()
        {
            _rcClose = RI(BW - 46, 14, 30, 30);
            _rcMin = RI(BW - 80, 14, 30, 30);
            _rcCopy = RI(44, 228, 128, 38);
            _rcOpen = RI(184, 228, 118, 38);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            Rectangle cr = ClientRectangle;

            using (var bg = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, Width + 1), Math.Max(1, Height + 1)), ColBgTop, ColBgBottom, 90f))
                g.FillRectangle(bg, cr);
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(R(BW - 330, -190, 470, 360));
                using (var pgb = new PathGradientBrush(gp))
                {
                    pgb.CenterColor = Color.FromArgb(72, 0x70, 0x5C, 0xFF);
                    pgb.SurroundColors = new Color[] { Color.FromArgb(0, 0x70, 0x5C, 0xFF) };
                    g.FillPath(pgb, gp);
                }
            }

            // ---------- header ----------
            if (_iconBmp != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(_iconBmp, new Rectangle(I(26), I(20), I(50), I(50)));
            }
            Txt(g, WindowTitle, _fTitle, 90, 16, 280, 38, ColText);
            Txt(g, "电脑端 · v" + AppVersion, _fSub, 91, 51, 220, 18, ColSub);
            DrawChromeButton(g, _rcMin, false, _hover == "min");
            DrawChromeButton(g, _rcClose, true, _hover == "close");

            // ---------- status row ----------
            string statusText; Color statusColor;
            if (_starting) { statusText = "正在启动服务…"; statusColor = ColAmber; }
            else if (_error != null) { statusText = "服务启动失败"; statusColor = ColRed; }
            else if (_online) { statusText = "服务运行中"; statusColor = ColGreen; }
            else { statusText = "服务未响应，正在重试…"; statusColor = ColAmber; }
            using (var fb = new SolidBrush(statusColor)) g.FillEllipse(fb, R(31, 86, 9, 9));
            Txt(g, statusText, _fSmall, 46, 80, 280, 20, statusColor);
            if (_port > 0 && _error == null) TxtRight(g, "端口 " + _port, _fSmall, BW - 200, 80, 176, 20, ColMuted);

            // ---------- card 1: url ----------
            RectangleF c1 = R(24, 110, BW - 48, 174);
            DrawCard(g, c1);
            _btn1Mode = Btn1Mode.None;
            _btn2Visible = false;
            bool canUse = _error == null && !_starting && _urls.Count > 0;
            if (_error != null)
            {
                Txt(g, "服务未启动", _fCardTitle, 44, 137, 412, 30, ColText);
                Txt(g, _error, _fSmall, 44, 172, 412, 18, ColSub);
                Txt(g, "请检查防火墙或安全软件后重试。", _fSmall, 44, 194, 412, 18, ColMuted);
                _btn1Mode = Btn1Mode.Retry;
                DrawBtn(g, _rcCopy, "重新启动", true, true, _hover == "retry", _pressed == "retry");
            }
            else if (_starting)
            {
                Txt(g, "正在启动服务…", _fCardTitle, 44, 137, 412, 30, ColText);
                Txt(g, "首次启动需要解压运行环境，请稍候", _fSmall, 44, 172, 412, 18, ColSub);
                DrawBtn(g, _rcCopy, "复制地址", true, false, false, false);
                DrawBtn(g, _rcOpen, "打开网页", false, false, false, false);
            }
            else
            {
                Txt(g, "手机访问地址", _fSmall, 44, 120, 300, 18, ColSub);
                string url = _urls.Count > 0 ? _urls[0][0] : "—";
                Txt(g, url, _fUrl, 44, 139, 412, 32, ColText);
                Txt(g, "同一 Wi-Fi 下，用手机浏览器或 App 打开", _fSmall, 44, 173, 412, 18, ColSub);
                string others = "";
                for (int i = 1; i < _urls.Count; i++) { if (i > 1) others += "   "; others += _urls[i][0]; }
                if (others.Length > 0) Txt(g, "其他地址  " + others, _fOther, 44, 194, 412, 16, ColMuted);
                _btn1Mode = Btn1Mode.Copy;
                _btn2Visible = true;
                bool copied = DateTime.UtcNow < _copiedUntil;
                DrawBtn(g, _rcCopy, copied ? "已复制 ✓" : "复制地址", true, canUse, _hover == "copy", _pressed == "copy");
                DrawBtn(g, _rcOpen, "打开网页", false, canUse, _hover == "open", _pressed == "open");
            }

            // ---------- card 2: now playing ----------
            RectangleF c2 = R(24, 298, BW - 48, 124);
            DrawCard(g, c2);
            bool nowPlaying = _hasSession && _error == null && !_starting;
            Txt(g, nowPlaying ? "♪  正在播放" : "♪  未在播放", _fSmall, 44, 309, 180, 18, ColSub);
            if (nowPlaying)
            {
                bool playing = string.Equals(_playState, "playing", StringComparison.OrdinalIgnoreCase);
                TxtRight(g, playing ? "● 播放中" : "● 已暂停", _fChip, BW - 190, 309, 146, 18, playing ? ColGreen : ColAmber);
                Txt(g, _title.Length > 0 ? _title : "未知曲目", _fCardTitle, 44, 331, 412, 28, ColText);
                string sub = _artist.Length > 0 ? _artist : "未知艺术家";
                if (_appName.Length > 0) sub += "  ·  " + _appName;
                Txt(g, sub, _fCardSub, 44, 364, 412, 18, ColSub);
            }
            else if (_starting || _error != null)
            {
                Txt(g, "等待电脑端状态…", _fCardEmpty, 44, 340, 412, 26, ColSub);
                Txt(g, "服务就绪后会自动显示这里正在播放的歌曲", _fCardSub, 44, 374, 412, 18, ColMuted);
            }
            else
            {
                Txt(g, "播放列表里还没有音乐", _fCardEmpty, 44, 334, 412, 26, ColSub);
                Txt(g, "在网易云音乐（或其他播放器）里播放一首歌，这里就会显示", _fCardSub, 44, 370, 412, 18, ColMuted);
            }

            // ---------- footer ----------
            Txt(g, "关闭窗口后仍在托盘运行，服务不会中断", _fFoot, 30, 445, 300, 18, ColMuted);
            string sExit = "退出程序";
            Size szExit = Measure(g, sExit, _fLink);
            _rcExit = new Rectangle(I(BW - 28) - szExit.Width, I(446), szExit.Width, szExit.Height);
            string sRe = "重启服务";
            Size szRe = Measure(g, sRe, _fLink);
            _rcRestart = new Rectangle(_rcExit.Left - I(16) - szRe.Width, I(446), szRe.Width, szRe.Height);
            Color linkCol = _hover == "exit" ? Color.White : ColAccent;
            TextRenderer.DrawText(g, sExit, _fLink, _rcExit, linkCol, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (_hover == "exit") g.DrawLine(new Pen(linkCol), _rcExit.Left, _rcExit.Bottom - I(1), _rcExit.Right, _rcExit.Bottom - I(1));
            Color reCol = _hover == "restart" ? Color.White : ColSub;
            TextRenderer.DrawText(g, sRe, _fLink, _rcRestart, reCol, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (_hover == "restart") g.DrawLine(new Pen(reCol), _rcRestart.Left, _rcRestart.Bottom - I(1), _rcRestart.Right, _rcRestart.Bottom - I(1));
        }

        void Txt(Graphics g, string s, Font f, float x, float y, float w, float h, Color c)
        {
            TextRenderer.DrawText(g, s, f, RI(x, y, w, h), c,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        void TxtRight(Graphics g, string s, Font f, float x, float y, float w, float h, Color c)
        {
            TextRenderer.DrawText(g, s, f, RI(x, y, w, h), c,
                TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        static Size Measure(Graphics g, string s, Font f)
        {
            return TextRenderer.MeasureText(g, s, f, new Size(2000, 200), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        void DrawCard(Graphics g, RectangleF r)
        {
            using (var path = RoundRect(r, 16f * _scale))
            {
                using (var b = new SolidBrush(ColCard)) g.FillPath(b, path);
                using (var pen = new Pen(ColCardBorder, Math.Max(1f, _scale))) g.DrawPath(pen, path);
            }
        }

        void DrawChromeButton(Graphics g, Rectangle rc, bool isClose, bool hover)
        {
            if (hover)
            {
                Color hb = isClose ? Color.FromArgb(70, 0xFF, 0x5A, 0x69) : Color.FromArgb(34, 255, 255, 255);
                using (var p = RoundRect(rc, 8f * _scale))
                using (var b = new SolidBrush(hb)) g.FillPath(b, p);
            }
            Color c = hover ? Color.White : Color.FromArgb(0xA9, 0xAE, 0xC6);
            using (var pen = new Pen(c, Math.Max(1.4f, 1.4f * _scale)))
            {
                float cx = rc.Left + rc.Width / 2f, cy = rc.Top + rc.Height / 2f;
                float h = 5.5f * _scale;
                if (isClose)
                {
                    g.DrawLine(pen, cx - h, cy - h, cx + h, cy + h);
                    g.DrawLine(pen, cx - h, cy + h, cx + h, cy - h);
                }
                else
                {
                    g.DrawLine(pen, cx - h, cy, cx + h, cy);
                }
            }
        }

        void DrawBtn(Graphics g, Rectangle rc, string text, bool primary, bool enabled, bool hover, bool pressed)
        {
            RectangleF rf = new RectangleF(rc.Left, rc.Top, rc.Width, rc.Height);
            using (var path = RoundRect(rf, rc.Height / 2f))
            {
                if (!enabled)
                {
                    using (var b = new SolidBrush(Color.FromArgb(0x22, 0x25, 0x3B))) g.FillPath(b, path);
                }
                else if (primary)
                {
                    Color top = pressed ? Color.FromArgb(0x76, 0x66, 0xE8) : (hover ? Color.FromArgb(0xA9, 0x9C, 0xFF) : Color.FromArgb(0x96, 0x86, 0xFF));
                    Color bot = pressed ? Color.FromArgb(0x56, 0x6E, 0xE0) : (hover ? Color.FromArgb(0x84, 0x9C, 0xFF) : Color.FromArgb(0x6F, 0x8B, 0xFF));
                    using (var b = new LinearGradientBrush(new RectangleF(rc.Left, rc.Top - 1, rc.Width, rc.Height + 2), top, bot, 90f)) g.FillPath(b, path);
                }
                else
                {
                    using (var b = new SolidBrush(pressed ? ColGhost : (hover ? ColGhostHover : ColGhost))) g.FillPath(b, path);
                    using (var pen = new Pen(Color.FromArgb(0x3B, 0x41, 0x67), Math.Max(1f, _scale))) g.DrawPath(pen, path);
                }
            }
            Color tc = enabled ? (primary ? Color.White : Color.FromArgb(0xD8, 0xDB, 0xF0)) : Color.FromArgb(0x5E, 0x64, 0x80);
            TextRenderer.DrawText(g, text, _fBtn, rc, tc, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0.5f) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 0 && Height > 0)
            {
                using (var p = RoundRect(new RectangleF(0, 0, Width, Height), 14f * _scale)) Region = new Region(p);
                Invalidate();
            }
        }

        // ---------- mouse ----------
        string Hit(Point p)
        {
            if (_rcClose.Contains(p)) return "close";
            if (_rcMin.Contains(p)) return "min";
            if (_btn1Mode == Btn1Mode.Copy && _rcCopy.Contains(p)) return "copy";
            if (_btn1Mode == Btn1Mode.Retry && _rcCopy.Contains(p)) return "retry";
            if (_btn2Visible && _rcOpen.Contains(p)) return "open";
            if (_rcExit.Contains(p)) return "exit";
            if (_rcRestart.Contains(p)) return "restart";
            return "";
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string h = Hit(e.Location);
            if (h != _hover) { _hover = h; Invalidate(); }
            Cursor = h.Length > 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover.Length > 0) { _hover = ""; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            string h = Hit(e.Location);
            if (h.Length == 0)
            {
                // drag the borderless window
                ReleaseCapture();
                SendMessage(Handle, 0xA1, 0x2, 0);
                return;
            }
            _pressed = h;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            string was = _pressed;
            _pressed = "";
            string h = Hit(e.Location);
            Invalidate();
            if (was.Length > 0 && h == was) DoAction(h);
        }

        void DoAction(string id)
        {
            switch (id)
            {
                case "min":
                case "close":
                    HideToTray();
                    break;
                case "copy":
                    CopyUrl();
                    break;
                case "open":
                    OpenUrl();
                    break;
                case "retry":
                case "restart":
                    RestartAll();
                    break;
                case "exit":
                    ExitApp();
                    break;
            }
        }

        string PrimaryUrl()
        {
            List<string[]> u = _urls;
            if (u == null || u.Count == 0) return null;
            return u[0][0];
        }

        void CopyUrl()
        {
            string u = PrimaryUrl();
            if (u == null) return;
            try { Clipboard.SetText(u); _copiedUntil = DateTime.UtcNow.AddSeconds(1.6); Invalidate(); } catch { }
        }

        void OpenUrl()
        {
            string u = PrimaryUrl();
            if (u == null) return;
            try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); } catch { }
        }

        // ---------- tray / window ----------
        void InitTray()
        {
            _tray = new NotifyIcon();
            _tray.Icon = _appIcon;
            _tray.Text = "音乐遥控器 — 手机遥控电脑播放";
            _tray.Visible = true;
            _menu = new ContextMenuStrip();
            ToolStripMenuItem miShow = new ToolStripMenuItem("显示主窗口");
            miShow.Click += delegate { ShowFromTray(); };
            ToolStripMenuItem miCopy = new ToolStripMenuItem("复制手机地址");
            miCopy.Click += delegate { CopyUrl(); };
            ToolStripMenuItem miOpen = new ToolStripMenuItem("打开遥控网页");
            miOpen.Click += delegate { OpenUrl(); };
            ToolStripMenuItem miExit = new ToolStripMenuItem("退出程序");
            miExit.Click += delegate { ExitApp(); };
            _menu.Items.Add(miShow);
            _menu.Items.Add(miCopy);
            _menu.Items.Add(miOpen);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miExit);
            _tray.ContextMenuStrip = _menu;
            _tray.DoubleClick += delegate { ShowFromTray(); };
            _tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowFromTray(); };
        }

        void HideToTray()
        {
            Hide();
            if (!_trayHintShown && _tray != null)
            {
                _trayHintShown = true;
                try { _tray.ShowBalloonTip(2500, "音乐遥控器仍在运行", "已最小化到托盘，手机仍可控制电脑音乐。点托盘图标可以重新打开窗口。", ToolTipIcon.Info); } catch { }
            }
        }

        void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            Invalidate();
        }

        void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            try { if (_timer != null) _timer.Stop(); } catch { }
            KillNode();
            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; } } catch { }
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            if (!_exiting)
            {
                // Windows shutdown / task manager close: let the child process go too
                _exiting = true;
                KillNode();
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            Application.Exit();
        }

        // ---------- service lifecycle ----------
        void PostInvalidate()
        {
            try { _sync.Post(delegate { if (!IsDisposed) Invalidate(); }, null); } catch { }
        }

        void StartAllCore()
        {
            try
            {
                ExtractPayload();
                LaunchNode();
                WaitForReady();
                _error = null;
                _starting = false;
                PostInvalidate();
            }
            catch (Exception ex)
            {
                _error = ex.Message;
                _starting = false;
                PostInvalidate();
            }
        }

        void RestartAll()
        {
            if (_starting || _restarting) return;
            _restarting = true;
            _starting = true;
            _error = null;
            _online = false;
            _port = 0;
            _urls = new List<string[]>();
            _hasSession = false;
            Invalidate();
            Task.Run(delegate
            {
                KillNode();
                _restarting = false;
                StartAllCore();
            });
        }

        void ExtractPayload()
        {
            Directory.CreateDirectory(_appDir);
            Directory.CreateDirectory(_runtimeDir);
            // 根据内嵌 payload 的 SHA-256 判断解压目录是不是当前版本：
            // 只比文件大小会漏掉「长度没变、内容变了」的更新（例如 server.js 里的版本号）。
            string marker = Path.Combine(_localDir, "payload.sha256");
            string hash;
            using (Stream hs = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            {
                if (hs == null) throw new Exception("安装包损坏：缺少 payload.zip");
                using (SHA256 sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(hs)).Replace("-", "").ToLowerInvariant();
            }
            bool fresh = false;
            try { fresh = File.Exists(marker) && File.ReadAllText(marker).Trim() == hash; } catch { }
            if (fresh && File.Exists(Path.Combine(_appDir, "server.js")) && File.Exists(Path.Combine(_appDir, "netease.js"))
                && File.Exists(Path.Combine(_localDir, "tools", "cdp.js")) && File.Exists(_nodeExe)) return;

            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                if (zip == null) throw new Exception("安装包损坏：缺少 payload.zip");
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string rel = entry.FullName.Replace('\\', '/');
                    if (rel.EndsWith("/")) continue;
                    if (!rel.StartsWith("server/") && !rel.StartsWith("runtime/") && !rel.StartsWith("tools/")) continue;
                    string target = Path.Combine(_localDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
            }
            try { File.WriteAllText(marker, hash); } catch { }
        }

        void AppendLog(string line)
        {
            lock (_logLock)
            {
                _log.Enqueue(line);
                while (_log.Count > 40) _log.Dequeue();
            }
        }

        string LastLog()
        {
            lock (_logLock)
            {
                string last = "";
                foreach (string l in _log) if (l.Trim().Length > 0) last = l.Trim();
                return last;
            }
        }

        void LaunchNode()
        {
            if (!File.Exists(_nodeExe)) throw new Exception("运行时缺失：node.exe");
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = _nodeExe;
            psi.Arguments = "\"" + Path.Combine(_appDir, "server.js") + "\"";
            psi.WorkingDirectory = _appDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            Process p = new Process();
            p.StartInfo = psi;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs a) { if (a.Data != null) AppendLog(a.Data); };
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs a) { if (a.Data != null) AppendLog("[stderr] " + a.Data); };
            p.Exited += delegate
            {
                if (_exiting || _restarting) return;
                string tail = LastLog();
                _error = "服务进程已退出" + (tail.Length > 0 ? "：" + tail : "");
                _online = false;
                PostInvalidate();
            };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _node = p;
        }

        void KillNode()
        {
            Process p = _node;
            _node = null;
            if (p == null) return;
            try
            {
                if (!p.HasExited)
                {
                    ProcessStartInfo psi = new ProcessStartInfo("taskkill", "/PID " + p.Id + " /T /F");
                    psi.CreateNoWindow = true;
                    psi.UseShellExecute = false;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                    using (Process k = Process.Start(psi)) { k.WaitForExit(2000); }
                }
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        void WaitForReady()
        {
            string portFile = Path.Combine(_appDir, ".port");
            for (int i = 0; i < 150; i++)
            {
                Process p = _node;
                if (p != null && p.HasExited) throw new Exception("服务进程已退出" + (LastLog().Length > 0 ? "：" + LastLog() : ""));
                try
                {
                    if (File.Exists(portFile))
                    {
                        string txt = File.ReadAllText(portFile).Trim();
                        int port;
                        if (int.TryParse(txt, out port) && port > 0)
                        {
                            string body = HttpGet("http://127.0.0.1:" + port + "/api/info", 1500);
                            Dictionary<string, object> info = ParseJson(body);
                            if (info != null && Bool(info, "ok"))
                            {
                                _port = port;
                                ApplyInfo(info);
                                return;
                            }
                        }
                    }
                }
                catch { }
                Thread.Sleep(200);
            }
            throw new Exception("等待服务启动超时（30 秒）");
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
        }

        static string HttpGet(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;
            req.KeepAlive = false;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        static Dictionary<string, object> ParseJson(string s)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = 4 * 1024 * 1024;
            return js.Deserialize<Dictionary<string, object>>(s);
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return "";
        }

        static bool Bool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                if (v is bool) return (bool)v;
                string s = Convert.ToString(v);
                return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        void ApplyInfo(Dictionary<string, object> info)
        {
            _version = Str(info, "version");
            _agentOnline = Bool(info, "agent");
            List<string[]> list = new List<string[]>();
            object uo;
            if (info.TryGetValue("urls", out uo) && uo is System.Collections.IEnumerable && !(uo is string))
            {
                foreach (object o in (System.Collections.IEnumerable)uo)
                {
                    Dictionary<string, object> d = o as Dictionary<string, object>;
                    if (d != null) list.Add(new string[] { Str(d, "url"), Str(d, "iface") });
                }
            }
            _urls = list;
        }

        void OnTimerTick()
        {
            if (_starting || _restarting || _polling) return;
            Process p = _node;
            if (p == null || p.HasExited || _error != null) return;
            int port = _port;
            if (port <= 0) return;
            _polling = true;
            Task.Run(delegate { PollOnce(port); });
        }

        void PollOnce(int port)
        {
            try
            {
                Dictionary<string, object> info = ParseJson(HttpGet("http://127.0.0.1:" + port + "/api/info", 2000));
                if (info != null && Bool(info, "ok")) ApplyInfo(info);
                Dictionary<string, object> st = ParseJson(HttpGet("http://127.0.0.1:" + port + "/api/status", 4000));
                object dObj;
                Dictionary<string, object> d = null;
                if (st != null && st.TryGetValue("data", out dObj)) d = dObj as Dictionary<string, object>;
                if (st != null && Bool(st, "ok") && d != null)
                {
                    _hasSession = Bool(d, "hasSession") && Str(d, "title").Trim().Length > 0;
                    _title = Str(d, "title");
                    _artist = Str(d, "artist");
                    _appName = Str(d, "appName");
                    _playState = Str(d, "status");
                    _online = true;
                }
                else
                {
                    _online = false;
                }
            }
            catch
            {
                _online = false;
            }
            _polling = false;
            PostInvalidate();
        }
    }
}
