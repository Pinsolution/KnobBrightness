using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KnobBrightness
{
    static class Native
    {
        public const int WH_KEYBOARD_LL = 13;
        public const int WM_KEYDOWN = 0x0100;
        public const int WM_KEYUP = 0x0101;
        public const int WM_SYSKEYDOWN = 0x0104;
        public const int WM_SYSKEYUP = 0x0105;

        public const int VK_VOLUME_MUTE = 0xAD;
        public const int VK_VOLUME_DOWN = 0xAE;
        public const int VK_VOLUME_UP = 0xAF;
        public const int VK_LMENU = 0xA4; // Left Alt
        public const int VK_MENU = 0x12;  // Any Alt
        public const byte VK_MASK = 0xE8; // Unassigned VK to mask Alt menu activation

        public const uint KEYEVENTF_KEYUP = 0x0002;

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
        public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        public struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szPhysicalMonitorDescription;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWCP_ROUND = 2;

        [DllImport("user32.dll")]
        public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        public static bool IsLeftAltDown()
        {
            return (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0;
        }

        public static bool IsAltDown()
        {
            return (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
        }
    }

    class DdcController : IDisposable
    {
        private readonly object _handleLock = new object();
        private readonly List<Native.PHYSICAL_MONITOR> _monitors = new List<Native.PHYSICAL_MONITOR>();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _worker;
        private volatile bool _running = true;

        private int _targetBrightness = 50;
        private int _lastWrittenBrightness = -1;
        private long _lastAdjustTick = 0;

        public int CurrentBrightness { get { return Volatile.Read(ref _targetBrightness); } }

        public DdcController()
        {
            RefreshMonitors();
            ReadHardwareBrightness();
            _worker = new Thread(WorkerLoop);
            _worker.IsBackground = true;
            _worker.Name = "DDC-Worker";
            _worker.Start();
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        }

        private void OnDisplayChanged(object sender, EventArgs e)
        {
            RefreshMonitors();
            ReadHardwareBrightness();
        }

        public void RefreshMonitors()
        {
            lock (_handleLock)
            {
                DestroyHandlesUnsafe();
                Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref Native.RECT r, IntPtr data) =>
                {
                    uint count = 0;
                    if (Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out count) && count > 0)
                    {
                        var arr = new Native.PHYSICAL_MONITOR[count];
                        if (Native.GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
                        {
                            _monitors.AddRange(arr);
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }
        }

        public int ReadHardwareBrightness()
        {
            lock (_handleLock)
            {
                if (_monitors.Count == 0) RefreshMonitors();
                foreach (var pm in _monitors)
                {
                    uint min, cur, max;
                    if (Native.GetMonitorBrightness(pm.hPhysicalMonitor, out min, out cur, out max) && max > min)
                    {
                        int pct = (int)Math.Round((cur - min) * 100.0 / (max - min));
                        pct = Math.Max(0, Math.Min(100, pct));
                        Volatile.Write(ref _targetBrightness, pct);
                        Volatile.Write(ref _lastWrittenBrightness, pct);
                        return pct;
                    }
                }
            }
            return Volatile.Read(ref _targetBrightness);
        }

        public int StepBrightness(int delta)
        {
            long now = Environment.TickCount;
            long prev = Interlocked.Read(ref _lastAdjustTick);
            // If idle for > 4 seconds, lazily sync from hardware on worker before next turn?
            // Keep hook non-blocking: only sync synchronously if called on UI thread or track delta.
            // Here we keep it 100% non-blocking so keyboard hook never stalls.
            int cur = Volatile.Read(ref _targetBrightness);
            int next = Math.Max(0, Math.Min(100, cur + delta));
            Volatile.Write(ref _targetBrightness, next);
            Interlocked.Exchange(ref _lastAdjustTick, now);
            _signal.Set();
            return next;
        }

        public int SetBrightness(int value)
        {
            int next = Math.Max(0, Math.Min(100, value));
            Volatile.Write(ref _targetBrightness, next);
            Interlocked.Exchange(ref _lastAdjustTick, Environment.TickCount);
            _signal.Set();
            return next;
        }

        public void SyncAsync()
        {
            ThreadPool.QueueUserWorkItem(_ => ReadHardwareBrightness());
        }

        private void WorkerLoop()
        {
            while (_running)
            {
                _signal.WaitOne(2000);
                if (!_running) break;

                int target = Volatile.Read(ref _targetBrightness);
                int last = Volatile.Read(ref _lastWrittenBrightness);
                if (target != last)
                {
                    bool ok = ApplyBrightness(target);
                    if (!ok)
                    {
                        RefreshMonitors();
                        ok = ApplyBrightness(target);
                    }
                    if (ok)
                    {
                        Volatile.Write(ref _lastWrittenBrightness, target);
                    }
                }
            }
        }

        private bool ApplyBrightness(int pct)
        {
            bool anyOk = false;
            lock (_handleLock)
            {
                foreach (var pm in _monitors)
                {
                    uint min = 0, cur = 0, max = 100;
                    uint raw = (uint)pct;
                    if (Native.GetMonitorBrightness(pm.hPhysicalMonitor, out min, out cur, out max) && max > min)
                    {
                        raw = (uint)Math.Round(min + (max - min) * (pct / 100.0));
                    }
                    if (Native.SetMonitorBrightness(pm.hPhysicalMonitor, raw))
                    {
                        anyOk = true;
                    }
                }
            }
            return anyOk;
        }

        private void DestroyHandlesUnsafe()
        {
            if (_monitors.Count > 0)
            {
                Native.DestroyPhysicalMonitors((uint)_monitors.Count, _monitors.ToArray());
                _monitors.Clear();
            }
        }

        public void Dispose()
        {
            _running = false;
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _signal.Set();
            if (_worker != null && _worker.IsAlive) _worker.Join(500);
            lock (_handleLock) { DestroyHandlesUnsafe(); }
            _signal.Dispose();
        }
    }

    class OsdForm : Form
    {
        private int _percent = 50;
        private string _toastText = null;
        private bool _isLightTheme = true;
        private Color _accentColor = Color.FromArgb(209, 0, 63);
        private readonly System.Windows.Forms.Timer _hideTimer;
        private readonly System.Windows.Forms.Timer _fadeTimer;

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
                cp.ExStyle |= 0x08000000 | 0x00000008 | 0x00000080 | 0x00000020;
                return cp;
            }
        }

        public OsdForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            Opacity = 0.0;

            RefreshTheme();

            _hideTimer = new System.Windows.Forms.Timer();
            _hideTimer.Interval = 1800;
            _hideTimer.Tick += (s, e) =>
            {
                _hideTimer.Stop();
                _fadeTimer.Start();
            };

            _fadeTimer = new System.Windows.Forms.Timer();
            _fadeTimer.Interval = 15;
            _fadeTimer.Tick += (s, e) =>
            {
                if (Opacity > 0.12)
                {
                    Opacity -= 0.12;
                }
                else
                {
                    Opacity = 0.0;
                    _fadeTimer.Stop();
                    Hide();
                }
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyDwmStyle();
        }

        private void ApplyDwmStyle()
        {
            try
            {
                int corner = Native.DWMWCP_ROUND;
                Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                int dark = _isLightTheme ? 0 : 1;
                Native.DwmSetWindowAttribute(Handle, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                // Exact Windows 11 native OSD border color (COLORREF = 0x00BBGGRR)
                int border = _isLightTheme ? 0x00E2E2E2 : 0x00454545;
                Native.DwmSetWindowAttribute(Handle, Native.DWMWA_BORDER_COLOR, ref border, sizeof(int));
            }
            catch { }
        }

        private void RefreshTheme()
        {
            _isLightTheme = true;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("SystemUsesLightTheme") ?? key.GetValue("AppsUseLightTheme");
                        if (v is int) _isLightTheme = ((int)v != 0);
                    }
                }
            }
            catch { }

            bool gotPalette = false;
            try
            {
                // WinUI 3 uses AccentPalette[4] (AccentDark1) in Light theme, AccentPalette[1] (AccentLight2) in Dark theme
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", false))
                {
                    if (key != null)
                    {
                        byte[] pal = key.GetValue("AccentPalette") as byte[];
                        if (pal != null && pal.Length >= 24)
                        {
                            int idx = _isLightTheme ? 4 : 1;
                            _accentColor = Color.FromArgb(pal[idx * 4], pal[idx * 4 + 1], pal[idx * 4 + 2]);
                            gotPalette = true;
                        }
                    }
                }
            }
            catch { }

            if (!gotPalette)
            {
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM", false))
                    {
                        if (key != null)
                        {
                            object v = key.GetValue("AccentColor");
                            if (v is int)
                            {
                                uint abgr = unchecked((uint)(int)v);
                                _accentColor = Color.FromArgb((int)(abgr & 0xFF), (int)((abgr >> 8) & 0xFF), (int)((abgr >> 16) & 0xFF));
                            }
                        }
                    }
                }
                catch { }
            }

            BackColor = _isLightTheme ? Color.FromArgb(250, 250, 250) : Color.FromArgb(44, 44, 44);
            if (IsHandleCreated) ApplyDwmStyle();
        }

        private float GetScale()
        {
            using (Graphics g = CreateGraphics())
            {
                return g.DpiX / 96.0f;
            }
        }

        public void ShowBrightness(int percent)
        {
            RefreshTheme();
            _percent = Math.Max(0, Math.Min(100, percent));
            _toastText = null;
            ShowPositioned();
        }

        public void ShowMessage(string title, string subtitle, int percent, Color accent)
        {
            RefreshTheme();
            if (percent >= 0)
            {
                _percent = Math.Max(0, Math.Min(100, percent));
                _toastText = null;
            }
            else
            {
                _percent = -1;
                _toastText = string.IsNullOrEmpty(subtitle) ? title : (title + "  " + subtitle);
            }
            ShowPositioned();
        }

        private void ShowPositioned()
        {
            float s = GetScale();
            // Pixel-matched to Windows 11 native volume flyout (194 x 48 logical px -> 242 x 60 at 125% DPI)
            int w = (int)Math.Round(194 * s);
            int h = (int)Math.Round(48 * s);
            if (Size.Width != w || Size.Height != h) Size = new Size(w, h);

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int bottomMargin = (int)Math.Round(12 * s);
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Bottom - Height - bottomMargin);

            _fadeTimer.Stop();
            _hideTimer.Stop();
            Opacity = 1.0;
            if (!Visible) Show();
            Invalidate();
            _hideTimer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            float s = g.DpiX / 96.0f;
            Color fg = _isLightTheme ? Color.FromArgb(22, 22, 22) : Color.FromArgb(245, 245, 245);
            Color track = _isLightTheme ? Color.FromArgb(138, 138, 138) : Color.FromArgb(115, 115, 115);

            if (!string.IsNullOrEmpty(_toastText))
            {
                using (var font = new Font("Segoe UI", 10.0f, FontStyle.Regular))
                using (var brush = new SolidBrush(fg))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.DrawString(_toastText, font, brush, new RectangleF(0, 0, Width, Height), sf);
                }
                return;
            }

            float cy = Height / 2.0f;

            // 1. Left: crisp Windows 11 sun icon matching native speaker icon size (x=14..27 logical px)
            float iconCenterX = 20.0f * s;
            bool drewGlyph = false;
            try
            {
                using (var iconFont = new Font("Segoe Fluent Icons", 12.0f, FontStyle.Regular))
                {
                    if (iconFont.Name.Equals("Segoe Fluent Icons", StringComparison.OrdinalIgnoreCase))
                    {
                        using (var brush = new SolidBrush(fg))
                        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        {
                            g.DrawString("\uE706", iconFont, brush, new RectangleF(iconCenterX - 12 * s, 0, 24 * s, Height), sf);
                        }
                        drewGlyph = true;
                    }
                }
            }
            catch { }

            if (!drewGlyph)
            {
                using (var pen = new Pen(fg, 1.35f * s))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    float cr = 3.2f * s;
                    g.DrawEllipse(pen, iconCenterX - cr, cy - cr, cr * 2, cr * 2);
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4.0;
                        float r1 = 5.4f * s;
                        float r2 = 7.4f * s;
                        g.DrawLine(pen, iconCenterX + (float)Math.Cos(a) * r1, cy + (float)Math.Sin(a) * r1,
                                        iconCenterX + (float)Math.Cos(a) * r2, cy + (float)Math.Sin(a) * r2);
                    }
                }
            }

            // 2. Center: exact 4px rounded track (x=42..152 logical px -> 110 logical px wide)
            float barX = 42.0f * s;
            float barW = 110.0f * s;
            float barH = 4.0f * s;
            float barY = cy - barH / 2.0f;

            using (var bgBrush = new SolidBrush(track))
            using (var bgPath = RoundedRectF(barX, barY, barW, barH, barH / 2.0f))
            {
                g.FillPath(bgBrush, bgPath);
            }

            float fillW = barW * (_percent / 100.0f);
            if (fillW > 0.5f)
            {
                if (fillW < barH) fillW = barH;
                using (var fgBrush = new SolidBrush(_accentColor))
                using (var fgPath = RoundedRectF(barX, barY, fillW, barH, barH / 2.0f))
                {
                    g.FillPath(fgBrush, fgPath);
                }
            }

            // 3. Right: crisp tabular number matching native Win11 volume flyout (11.5pt Segoe UI)
            float numLeft = barX + barW + 6.0f * s;
            float numW = Width - numLeft - 12.0f * s;
            RectangleF numRect = new RectangleF(numLeft, 0, numW, Height);
            using (var numFont = new Font("Segoe UI", 11.5f, FontStyle.Regular))
            using (var brush = new SolidBrush(fg))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(_percent.ToString(), numFont, brush, numRect, sf);
            }
        }

        private static GraphicsPath RoundedRectF(float x, float y, float w, float h, float r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(r * 2, Math.Min(w, h));
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    enum TriggerMode
    {
        ClickToggle = 0, // Click knob (Mute) toggles Brightness/Volume; Alt+Click = real Mute
        AltHold = 1      // Hold Alt + turn knob = Brightness; normal = Volume & Mute
    }

    class AppConfig
    {
        public TriggerMode Mode = TriggerMode.AltHold;
        public int Step = 5;
        public bool StartInBrightnessMode = false;

        private static string ConfigPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini"); }
        }

        public static AppConfig Load()
        {
            var cfg = new AppConfig();
            try
            {
                if (File.Exists(ConfigPath))
                {
                    foreach (var line in File.ReadAllLines(ConfigPath))
                    {
                        var parts = line.Split('=');
                        if (parts.Length != 2) continue;
                        string k = parts[0].Trim();
                        string v = parts[1].Trim();
                        if (k == "TriggerMode")
                        {
                            int m;
                            if (int.TryParse(v, out m) && (m == 0 || m == 1)) cfg.Mode = (TriggerMode)m;
                        }
                        else if (k == "Step")
                        {
                            int s;
                            if (int.TryParse(v, out s) && s >= 1 && s <= 25) cfg.Step = s;
                        }
                        else if (k == "StartInBrightnessMode")
                        {
                            cfg.StartInBrightnessMode = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                }
            }
            catch { }
            return cfg;
        }

        public void Save()
        {
            try
            {
                File.WriteAllLines(ConfigPath, new[]
                {
                    "TriggerMode=" + (int)Mode,
                    "Step=" + Step,
                    "StartInBrightnessMode=" + (StartInBrightnessMode ? "1" : "0")
                });
            }
            catch { }
        }
    }

    class TrayApp : ApplicationContext
    {
        private const string AutoStartKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartName = "KnobBrightness";

        private readonly DdcController _ddc;
        private readonly OsdForm _osd;
        private readonly NotifyIcon _tray;
        private readonly AppConfig _cfg;
        private readonly Native.LowLevelKeyboardProc _hookProc;
        private IntPtr _hookId = IntPtr.Zero;

        private bool _brightnessMode;
        private bool _leftAltDown;
        private bool _usedAltForBrightness;
        private bool _swallowMuteUp;
        private bool _swallowVolUpUp;
        private bool _swallowVolDownUp;
        private readonly string _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "debug.log");

        private Icon _sunIcon;
        private Icon _volIcon;

        private ToolStripMenuItem _miToggleMode;
        private ToolStripMenuItem _miClickToggle;
        private ToolStripMenuItem _miAltHold;
        private ToolStripMenuItem _miAutoStart;
        private readonly List<ToolStripMenuItem> _stepItems = new List<ToolStripMenuItem>();

        public TrayApp()
        {
            _cfg = AppConfig.Load();
            _brightnessMode = _cfg.StartInBrightnessMode;
            _ddc = new DdcController();
            _osd = new OsdForm();

            _sunIcon = CreateSunIcon();
            _volIcon = CreateVolumeIcon();

            _tray = new NotifyIcon();
            _tray.Visible = true;
            _tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ToggleBrightnessMode();
                }
            };
            _tray.ContextMenuStrip = BuildMenu();
            UpdateTrayVisuals();

            _hookProc = HookCallback;
            using (Process curProcess = Process.GetCurrentProcess())
            using (ProcessModule curModule = curProcess.MainModule)
            {
                _hookId = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _hookProc, Native.GetModuleHandle(curModule.ModuleName), 0);
                int err = Marshal.GetLastWin32Error();
                Log("Started. hookId=" + _hookId + " err=" + err + " mode=" + _cfg.Mode + " initialBrightness=" + _ddc.CurrentBrightness);
            }

            // Show subtle startup OSD
            string hint = _cfg.Mode == TriggerMode.ClickToggle
                ? "单击旋钮切换 音量/亮度"
                : "按住 左Alt + 拧旋钮调亮度";
            _osd.ShowMessage("旋钮亮度助手已启动", hint, _ddc.CurrentBrightness, Color.FromArgb(245, 176, 65));
        }

        private void Log(string msg)
        {
            try
            {
                File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
            catch { }
        }

        private ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();

            _miToggleMode = new ToolStripMenuItem("切换旋钮模式 (当前: 音量)", null, (s, e) => ToggleBrightnessMode());
            menu.Items.Add(_miToggleMode);
            menu.Items.Add(new ToolStripSeparator());

            var presets = new ToolStripMenuItem("快捷亮度预设");
            foreach (var p in new[] { Tuple.Create("15%  夜间护眼", 15), Tuple.Create("30%  柔和舒适", 30), Tuple.Create("50%  日常办公", 50), Tuple.Create("75%  白天明亮", 75), Tuple.Create("100% 最高亮度", 100) })
            {
                int val = p.Item2;
                presets.DropDownItems.Add(new ToolStripMenuItem(p.Item1, null, (s, e) =>
                {
                    int b = _ddc.SetBrightness(val);
                    _osd.ShowMessage("显示器亮度", b + "%", b, Color.FromArgb(245, 176, 65));
                }));
            }
            menu.Items.Add(presets);

            var triggerMenu = new ToolStripMenuItem("旋钮触发方式");
            _miAltHold = new ToolStripMenuItem("按住 左Alt + 拧旋钮调亮度（其他功能照旧）", null, (s, e) => SetTriggerMode(TriggerMode.AltHold));
            _miClickToggle = new ToolStripMenuItem("单击旋钮切换 音量/亮度（Alt+按=静音）", null, (s, e) => SetTriggerMode(TriggerMode.ClickToggle));
            triggerMenu.DropDownItems.Add(_miAltHold);
            triggerMenu.DropDownItems.Add(_miClickToggle);
            menu.Items.Add(triggerMenu);

            var stepMenu = new ToolStripMenuItem("每格步长");
            foreach (int st in new[] { 2, 5, 10 })
            {
                int stepVal = st;
                var item = new ToolStripMenuItem(stepVal + "%", null, (s, e) => SetStep(stepVal));
                item.Tag = stepVal;
                _stepItems.Add(item);
                stepMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(stepMenu);

            menu.Items.Add(new ToolStripSeparator());

            _miAutoStart = new ToolStripMenuItem("开机自动启动", null, (s, e) => ToggleAutoStart());
            menu.Items.Add(_miAutoStart);

            menu.Items.Add(new ToolStripMenuItem("退出", null, (s, e) => ExitApp()));

            return menu;
        }

        private void SetTriggerMode(TriggerMode m)
        {
            _cfg.Mode = m;
            if (m == TriggerMode.AltHold) _brightnessMode = false;
            _cfg.Save();
            UpdateTrayVisuals();
            string msg = m == TriggerMode.ClickToggle ? "单击旋钮切换 音量/亮度" : "按住 Alt + 拧旋钮调亮度";
            _osd.ShowMessage("已更改触发方式", msg, -1, Color.FromArgb(100, 181, 246));
        }

        private void SetStep(int step)
        {
            _cfg.Step = step;
            _cfg.Save();
            UpdateTrayVisuals();
        }

        private void ToggleBrightnessMode()
        {
            if (_cfg.Mode == TriggerMode.AltHold)
            {
                SetTriggerMode(TriggerMode.ClickToggle);
            }
            _brightnessMode = !_brightnessMode;
            _cfg.StartInBrightnessMode = _brightnessMode;
            _cfg.Save();
            UpdateTrayVisuals();

            if (_brightnessMode)
            {
                _ddc.SyncAsync();
                int b = _ddc.CurrentBrightness;
                _osd.ShowMessage("☀ 亮度模式", b + "%", b, Color.FromArgb(245, 176, 65));
            }
            else
            {
                _osd.ShowMessage("🔊 音量模式", "旋钮控制系统音量", -1, Color.FromArgb(90, 190, 255));
            }
        }

        private void UpdateTrayVisuals()
        {
            bool isBri = _cfg.Mode == TriggerMode.ClickToggle && _brightnessMode;
            _tray.Icon = isBri ? _sunIcon : _volIcon;
            _tray.Text = isBri
                ? "旋钮亮度助手 - 当前: 亮度模式 (" + _ddc.CurrentBrightness + "%)"
                : (_cfg.Mode == TriggerMode.AltHold ? "旋钮亮度助手 - Alt+旋钮调亮度" : "旋钮亮度助手 - 当前: 音量模式");

            _miToggleMode.Text = isBri ? "切换到：音量模式" : "切换到：亮度模式";
            _miClickToggle.Checked = (_cfg.Mode == TriggerMode.ClickToggle);
            _miAltHold.Checked = (_cfg.Mode == TriggerMode.AltHold);
            foreach (var item in _stepItems)
            {
                item.Checked = ((int)item.Tag == _cfg.Step);
            }
            _miAutoStart.Checked = IsAutoStartEnabled();
        }

        private bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoStartKey, false))
                {
                    if (key == null) return false;
                    var val = key.GetValue(AutoStartName) as string;
                    return !string.IsNullOrEmpty(val);
                }
            }
            catch { return false; }
        }

        private void ToggleAutoStart()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoStartKey, true))
                {
                    if (key == null) return;
                    if (IsAutoStartEnabled())
                    {
                        key.DeleteValue(AutoStartName, false);
                    }
                    else
                    {
                        key.SetValue(AutoStartName, "\"" + Application.ExecutablePath + "\"");
                    }
                }
            }
            catch { }
            UpdateTrayVisuals();
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                bool isDown = (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN);
                bool isUp = (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP);

                if (isDown || isUp)
                {
                    var kb = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                    int vk = (int)kb.vkCode;

                    if (vk == Native.VK_LMENU)
                    {
                        _leftAltDown = isDown;
                        if (isUp && _usedAltForBrightness)
                        {
                            _usedAltForBrightness = false;
                            // Mask Alt release so foreground window doesn't focus its menu bar
                            Native.keybd_event(Native.VK_MASK, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
                        }
                    }

                    bool leftAlt = _leftAltDown || Native.IsLeftAltDown();

                    if (vk >= 0xA6 && vk <= 0xB7 && isDown)
                    {
                        Log("MEDIA_KEY vk=0x" + vk.ToString("X2") + " flags=0x" + kb.flags.ToString("X2") + " leftAlt=" + leftAlt + " mode=" + _cfg.Mode);
                    }

                    if (vk == Native.VK_VOLUME_MUTE && _cfg.Mode == TriggerMode.ClickToggle)
                    {
                        if (isDown)
                        {
                            if (!Native.IsAltDown())
                            {
                                _swallowMuteUp = true;
                                _osd.BeginInvoke(new Action(ToggleBrightnessMode));
                                return (IntPtr)1;
                            }
                        }
                        else if (isUp && _swallowMuteUp)
                        {
                            _swallowMuteUp = false;
                            return (IntPtr)1;
                        }
                    }
                    else if (vk == Native.VK_VOLUME_UP || vk == Native.VK_VOLUME_DOWN)
                    {
                        bool shouldIntercept = (_cfg.Mode == TriggerMode.ClickToggle && _brightnessMode)
                                            || (_cfg.Mode == TriggerMode.AltHold && leftAlt);

                        if (isDown && shouldIntercept)
                        {
                            if (vk == Native.VK_VOLUME_UP) _swallowVolUpUp = true;
                            else _swallowVolDownUp = true;
                            if (leftAlt) _usedAltForBrightness = true;

                            int delta = (vk == Native.VK_VOLUME_UP) ? _cfg.Step : -_cfg.Step;
                            int nextVal = _ddc.StepBrightness(delta);
                            _osd.BeginInvoke(new Action(() =>
                            {
                                _osd.ShowMessage("☀ 显示器亮度", nextVal + "%", nextVal, Color.FromArgb(245, 176, 65));
                                _tray.Text = "旋钮亮度助手 - 当前亮度: " + nextVal + "%";
                            }));
                            return (IntPtr)1;
                        }
                        else if (isUp)
                        {
                            if (vk == Native.VK_VOLUME_UP && _swallowVolUpUp)
                            {
                                _swallowVolUpUp = false;
                                return (IntPtr)1;
                            }
                            if (vk == Native.VK_VOLUME_DOWN && _swallowVolDownUp)
                            {
                                _swallowVolDownUp = false;
                                return (IntPtr)1;
                            }
                        }
                    }
                }
            }
            return Native.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private static Icon CreateSunIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var brush = new SolidBrush(Color.FromArgb(255, 200, 60)))
                using (var pen = new Pen(Color.FromArgb(255, 200, 60), 2.6f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.FillEllipse(brush, 9, 9, 14, 14);
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4.0;
                        float x1 = 16 + (float)(Math.Cos(a) * 10.5);
                        float y1 = 16 + (float)(Math.Sin(a) * 10.5);
                        float x2 = 16 + (float)(Math.Cos(a) * 14.0);
                        float y2 = 16 + (float)(Math.Sin(a) * 14.0);
                        g.DrawLine(pen, x1, y1, x2, y2);
                    }
                }
                IntPtr hIcon = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
                finally { Native.DestroyIcon(hIcon); }
            }
        }

        private static Icon CreateVolumeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var brush = new SolidBrush(Color.FromArgb(110, 200, 255)))
                using (var pen = new Pen(Color.FromArgb(110, 200, 255), 2.4f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    Point[] speaker = { new Point(5, 12), new Point(11, 12), new Point(17, 6), new Point(17, 26), new Point(11, 20), new Point(5, 20) };
                    g.FillPolygon(brush, speaker);
                    g.DrawArc(pen, 15, 10, 8, 12, -55, 110);
                    g.DrawArc(pen, 17, 6, 12, 20, -55, 110);
                }
                IntPtr hIcon = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
                finally { Native.DestroyIcon(hIcon); }
            }
        }

        private void ExitApp()
        {
            if (_hookId != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
            _tray.Visible = false;
            _tray.Dispose();
            _osd.Dispose();
            _ddc.Dispose();
            if (_sunIcon != null) _sunIcon.Dispose();
            if (_volIcon != null) _volIcon.Dispose();
            ExitThread();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            try
            {
                // Per-Monitor DPI Aware V2 for razor-sharp rendering on high-DPI displays
                if (!Native.SetProcessDpiAwarenessContext((IntPtr)(-4)))
                {
                    Native.SetProcessDPIAware();
                }
            }
            catch
            {
                try { Native.SetProcessDPIAware(); } catch { }
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\KnobBrightness_KTC_LEOBOG_SingleInstance", out createdNew))
            {
                if (!createdNew) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}
