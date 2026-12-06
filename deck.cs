// language: C#, file: deck.cs, target: .NET Framework 4.x WinForms (/target:winexe), Windows 10/11
// Native Desktop GUI + System Tray Host for ESP32-2432S028 Stream Deck.
// Features:
//   - Extracts real 32x32 Windows icons from .exe / .lnk shortcuts (or custom .png/.ico)
//   - Encodes 32x32 ARGB4444 icons to ESP32 over USB Serial with ACK flow control
//   - Customizable Grid Rows (1..4) x Columns (3..5) and Text Lines (1 line, 2 lines, Icon only, Text only)
//   - Focuses existing application window when already open; minimizes to System Tray on close.
// Build: C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /out:deck.exe deck.cs

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using Microsoft.Win32;

class BtnConfig {
    public string Label = "Btn";
    public string ColorHex = "#3B82F6";
    public string Action = "none";
    public string Arg = "";
    public string IconPath = "";       // Optional custom icon path (.ico/.png/.exe)
    public Bitmap CachedBitmap = null; // 32x32 ARGB preview & source
    public string CachedB64 = "";      // 2048-byte ARGB4444 in Base64
    public string SentB64Hash = "";    // Avoid re-uploading identical icon unless forced

    public Color GetColor() {
        try {
            return ColorTranslator.FromHtml(ColorHex);
        } catch {
            return Color.FromArgb(59, 130, 246);
        }
    }
}

class KeyTile : Control {
    public int Index;
    public BtnConfig Config;
    public bool Selected;
    public bool Flash;
    public int TextMode = 0; // 0: Icon+1 line, 1: Icon+2 lines, 2: Icon only, 3: Text only

    public KeyTile(int idx, BtnConfig cfg) {
        Index = idx;
        Config = cfg;
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Rectangle r = new Rectangle(1, 1, Width - 3, Height - 3);
        Color accent = Config.GetColor();
        Color bg = Flash
            ? Color.FromArgb(55, accent.R, accent.G, accent.B)
            : (Selected ? Color.FromArgb(30, 34, 46) : Color.FromArgb(20, 23, 31));
        Color border = Selected ? Color.White : Color.FromArgb(165, accent.R, accent.G, accent.B);

        using (GraphicsPath path = RoundedRect(r, 9)) {
            using (SolidBrush br = new SolidBrush(bg)) {
                g.FillPath(br, path);
            }
            using (Pen pen = new Pen(border, Selected ? 2f : 1.3f)) {
                g.DrawPath(pen, path);
            }
        }

        bool showIcon = (TextMode != 3) && (Config.CachedBitmap != null);
        bool showText = (TextMode != 2) && !string.IsNullOrEmpty(Config.Label);
        bool canSplit = Config.Label != null && (Config.Label.Contains(" ") || Config.Label.Length > 8);
        bool twoLines = ((TextMode == 1) && canSplit) || (TextMode == 3 && canSplit);

        int cx = Width / 2;
        int cy = Height / 2;
        int icoSz = (Height < 75) ? 24 : 32;

        if (showIcon && !showText) {
            g.DrawImage(Config.CachedBitmap, cx - icoSz / 2, cy - icoSz / 2, icoSz, icoSz);
        } else if (!showIcon && showText) {
            DrawLabelText(g, Config.Label, new Rectangle(4, cy - 20, Width - 8, 40), twoLines);
        } else if (showIcon && showText) {
            int textH = twoLines ? 32 : 18;
            int totalH = icoSz + 4 + textH;
            int topY = Math.Max(5, (Height - totalH) / 2 - 2);
            g.DrawImage(Config.CachedBitmap, cx - icoSz / 2, topY, icoSz, icoSz);
            DrawLabelText(g, Config.Label, new Rectangle(4, topY + icoSz + 3, Width - 8, textH + 4), twoLines);
        }

        // Bottom accent bar
        if (Height >= 60) {
            int bw = Math.Max(20, Width / 2);
            Rectangle barRect = new Rectangle((Width - bw) / 2, Height - 7, bw, 3);
            using (SolidBrush bAcc = new SolidBrush(accent)) {
                g.FillRectangle(bAcc, barRect);
            }
        }
    }

    static void DrawLabelText(Graphics g, string text, Rectangle rect, bool twoLines) {
        using (Font f = new Font("Segoe UI", twoLines ? 8.5f : 9.5f, FontStyle.Bold))
        using (SolidBrush br = new SolidBrush(Color.White)) {
            StringFormat sf = new StringFormat();
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            if (!twoLines) sf.FormatFlags = StringFormatFlags.NoWrap;
            g.DrawString(text, f, br, rect, sf);
        }
    }

    static GraphicsPath RoundedRect(Rectangle b, int rad) {
        int d = rad * 2;
        GraphicsPath p = new GraphicsPath();
        p.AddArc(b.X, b.Y, d, d, 180, 90);
        p.AddArc(b.Right - d, b.Y, d, d, 270, 90);
        p.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
        p.AddArc(b.X, b.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

class DeckForm : Form {
    // ---- Win32 Serial P/Invoke ----
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa,
                                    uint disposition, uint flags, IntPtr templ);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr h, byte[] buf, uint n, out uint read, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(IntPtr h, byte[] buf, uint n, out uint w, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetCommState(IntPtr h, ref DCB dcb);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetCommState(IntPtr h, ref DCB dcb);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetCommTimeouts(IntPtr h, ref COMMTIMEOUTS t);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool PurgeComm(IntPtr h, uint flags);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    struct DCB {
        public uint DCBlength, BaudRate, Flags;
        public ushort wReserved, XonLim, XoffLim;
        public byte ByteSize, Parity, StopBits;
        public byte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct COMMTIMEOUTS {
        public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier,
                    ReadTotalTimeoutConstant, WriteTotalTimeoutMultiplier,
                    WriteTotalTimeoutConstant;
    }

    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint OPEN_EXISTING = 3, FILE_ATTRIBUTE_NORMAL = 0x80;

    // ---- Win32 Window Focus & Input ----
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")]
    static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyIcon(IntPtr hIcon);

    const int SW_RESTORE = 9, SW_SHOW = 5;
    const uint GW_OWNER = 4;
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

    const uint KEYUP = 2;
    const byte VK_VOLUME_UP = 0xAF, VK_VOLUME_DOWN = 0xAE, VK_VOLUME_MUTE = 0xAD,
               VK_MEDIA_NEXT = 0xB0, VK_MEDIA_PREV = 0xB1, VK_MEDIA_PP = 0xB3,
               VK_MENU = 0x12;

    const int MAX_BTNS = 20;

    // ---- State ----
    readonly object serialLock = new object();
    readonly object syncLock = new object();
    readonly AutoResetEvent ackEvent = new AutoResetEvent(false);
    IntPtr sp = IntPtr.Zero;
    volatile bool running = true;
    volatile bool forceReconnect = false;
    volatile bool syncRequested = false;
    volatile bool syncRunning = false;
    volatile bool forceFullIconSync = false;
    bool allowExit = false;
    bool trayHintShown = false;

    string cfgPath;
    string comPort = "COM5";
    int gridRows = 2;
    int gridCols = 4;
    int uiStyle = 0;
    int textMode = 0; // 0: Icon+1 line, 1: Icon+2 lines, 2: Icon only, 3: Text only
    int swapRB = 0;
    int invDisp = 1;
    int flip180 = 0;
    int brightness = 100; // 5..100 (%)

    // ---- PC Monitor Mode State ----
    volatile int displayMode = 0; // 0: Deck, 1: PC Monitor
    int monMask = 31;             // bit0:Clock, bit1:CPU, bit2:RAM, bit3:GPU, bit4:Net
    int monStyle = 0;             // 0: AIDA64 Rings, 1: Cyberpunk HUD, 2: Big Clock, 3: Minimal Cards
    bool mon24h = true;
    int monIntervalMs = 1000;
    Button btnMode;
    Button btnMonCfg;

    BtnConfig[] btns = new BtnConfig[MAX_BTNS];
    int selectedIdx = 0;
    bool updatingFields = false;

    // ---- UI Controls ----
    ComboBox cbPort;
    Label lblConn;
    Label lblBri;
    TrackBar tbBri;
    Button btnFlip;
    ComboBox cbGrid;
    ComboBox cbTextMode;
    ComboBox cbStyle;
    ComboBox cbColorMode;

    Panel gridPanel;
    KeyTile[] tiles = new KeyTile[MAX_BTNS];

    Label lblEditorTitle;
    PictureBox picIconPreview;
    TextBox txtLabel;
    Button btnColorPick;
    ComboBox cbAction;
    TextBox txtArg;
    Button btnBrowse;
    Label lblStatus;

    NotifyIcon trayIcon;
    Icon appIcon;

    readonly int[,] gridPresets = {
        { 1, 4 }, // 4 nút (1 dòng x 4 cột)
        { 2, 3 }, // 6 nút (2 dòng x 3 cột)
        { 2, 4 }, // 8 nút (2 dòng x 4 cột)
        { 3, 4 }, // 12 nút (3 dòng x 4 cột)
        { 3, 5 }, // 15 nút (3 dòng x 5 cột)
        { 4, 4 }, // 16 nút (4 dòng x 4 cột)
        { 4, 5 }  // 20 nút (4 dòng x 5 cột)
    };
    readonly string[] gridPresetNames = {
        "1 Dòng × 4 Cột (4 nút)",
        "2 Dòng × 3 Cột (6 nút)",
        "2 Dòng × 4 Cột (8 nút)",
        "3 Dòng × 4 Cột (12 nút)",
        "3 Dòng × 5 Cột (15 nút)",
        "4 Dòng × 4 Cột (16 nút)",
        "4 Dòng × 5 Cột (20 nút)"
    };

    readonly string[] actionCodes = { "none", "app", "url", "hotkey", "volup", "voldown", "volmute", "mediapp", "mediaprev", "medianext", "monitor" };
    readonly string[] actionNames = {
        "Trống (Không làm gì)",
        "Mở / Gọi ứng dụng (.exe / .lnk)",
        "Mở trang web (URL)",
        "Phím tắt (VD: Ctrl+C)",
        "Tăng âm lượng",
        "Giảm âm lượng",
        "Tắt tiếng (Mute)",
        "Phát / Tạm dừng nhạc",
        "Bài trước",
        "Bài tiếp theo",
        "Chuyển sang PC Monitor"
    };

    public DeckForm() {
        cfgPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "deck.cfg");
        LoadConfig();
        RebuildAllIcons();
        appIcon = CreateProceduralIcon();

        Text = "Stream Deck — ESP32-2432S028";
        Icon = appIcon;
        ClientSize = new Size(820, 480);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(14, 16, 22);
        ForeColor = Color.FromArgb(241, 245, 249);
        Font = new Font("Segoe UI", 9f, FontStyle.Regular);

        BuildUI();
        BuildTray();
        RefreshPortList();
        LayoutGridTiles();
        SelectTile(0);
    }

    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        Activate();
        BringToFront();
        Thread serialThread = new Thread(SerialLoop);
        serialThread.IsBackground = true;
        serialThread.Start();

        Thread monThread = new Thread(MonitorLoop);
        monThread.IsBackground = true;
        monThread.Start();
    }

    static Icon CreateProceduralIcon() {
        using (Bitmap bmp = new Bitmap(32, 32))
        using (Graphics g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(20, 24, 34)))
            using (Pen border = new Pen(Color.FromArgb(59, 130, 246), 2f)) {
                g.FillRectangle(bg, 2, 2, 28, 28);
                g.DrawRectangle(border, 2, 2, 28, 28);
            }
            Color[] cols = {
                Color.FromArgb(255, 128, 128), Color.FromArgb(139, 92, 246),
                Color.FromArgb(16, 185, 129),  Color.FromArgb(245, 158, 11)
            };
            for (int i = 0; i < 4; i++) {
                int x = 6 + (i % 2) * 11;
                int y = 6 + (i / 2) * 11;
                using (SolidBrush b = new SolidBrush(cols[i])) {
                    g.FillRectangle(b, x, y, 9, 9);
                }
            }
            IntPtr hIcon = bmp.GetHicon();
            Icon cloned = (Icon)Icon.FromHandle(hIcon).Clone();
            DestroyIcon(hIcon);
            return cloned;
        }
    }

    // ---- Extract & Encode 32x32 ARGB4444 Icons ----
    static string ResolveShortcutTarget(string lnkPath, out string iconLocOut) {
        iconLocOut = "";
        try {
            if (!lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(lnkPath))
                return lnkPath;
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return lnkPath;
            object shell = Activator.CreateInstance(t);
            object shortcut = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            object iconLoc = shortcut.GetType().InvokeMember("IconLocation", System.Reflection.BindingFlags.GetProperty, null, shortcut, null);
            if (iconLoc != null) {
                string il = Convert.ToString(iconLoc).Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(il) && File.Exists(il)) iconLocOut = il;
            }
            object target = shortcut.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null);
            string s = Convert.ToString(target);
            if (!string.IsNullOrEmpty(s) && File.Exists(s)) return s;
        } catch { }
        return lnkPath;
    }

    static Bitmap ExtractBitmapFromSource(string path) {
        if (string.IsNullOrEmpty(path)) return null;
        try {
            string clean = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            string ext = Path.GetExtension(clean).ToLower();
            if ((ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp") && File.Exists(clean)) {
                using (Image img = Image.FromFile(clean)) {
                    Bitmap bmp = new Bitmap(32, 32);
                    using (Graphics g = Graphics.FromImage(bmp)) {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.Clear(Color.Transparent);
                        g.DrawImage(img, 0, 0, 32, 32);
                    }
                    return bmp;
                }
            }

            string iconLoc;
            string resolved = ResolveShortcutTarget(clean, out iconLoc);
            string targetForIcon = (!string.IsNullOrEmpty(iconLoc) && File.Exists(iconLoc)) ? iconLoc :
                                   (File.Exists(resolved) ? resolved : (File.Exists(clean) ? clean : ""));
            if (!string.IsNullOrEmpty(targetForIcon)) {
                using (Icon ico = Icon.ExtractAssociatedIcon(targetForIcon)) {
                    if (ico != null) {
                        using (Bitmap raw = ico.ToBitmap()) {
                            Bitmap bmp = new Bitmap(32, 32);
                            using (Graphics g = Graphics.FromImage(bmp)) {
                                g.SmoothingMode = SmoothingMode.AntiAlias;
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.Clear(Color.Transparent);
                                g.DrawImage(raw, 0, 0, 32, 32);
                            }
                            return bmp;
                        }
                    }
                }
            }
        } catch { }
        return null;
    }

    static int GetVectorType(BtnConfig b) {
        string lbl = (b.Label ?? "").ToLower();
        string arg = (b.Arg ?? "").ToLower();
        switch (b.Action) {
            case "volup":     return 4;
            case "voldown":   return 5;
            case "volmute":   return 6;
            case "mediapp":   return 7;
            case "medianext": return 9;
            case "mediaprev": return 10;
            case "url":       return 11;
            case "hotkey":
                if (lbl.Contains("copy") || arg == "ctrl+c") return 2;
                if (lbl.Contains("paste") || arg == "ctrl+v") return 3;
                return 8;
        }
        if (lbl.Contains("copy")) return 2;
        if (lbl.Contains("paste")) return 3;
        if (lbl.Contains("vol+")) return 4;
        if (lbl.Contains("vol-")) return 5;
        return 0;
    }

    static Bitmap BuildBareVectorPreview(BtnConfig b) {
        int vt = GetVectorType(b);
        if (vt == 0) return null;
        Bitmap bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            Color fg = b.GetColor();
            using (Pen pen = new Pen(fg, 2.2f))
            using (SolidBrush br = new SolidBrush(fg)) {
                switch (vt) {
                    case 2: // Copy (two overlapping pages, no circle)
                        g.DrawRectangle(pen, 6, 5, 13, 16);
                        using (SolidBrush dark = new SolidBrush(Color.FromArgb(20, 23, 31))) {
                            g.FillRectangle(dark, 12, 10, 14, 17);
                        }
                        g.DrawRectangle(pen, 12, 10, 14, 17);
                        g.FillRectangle(br, 15, 15, 8, 2);
                        g.FillRectangle(br, 15, 19, 8, 2);
                        g.FillRectangle(br, 15, 23, 5, 2);
                        break;
                    case 3: // Paste (clipboard, no circle)
                        g.DrawRectangle(pen, 7, 7, 18, 20);
                        g.FillRectangle(br, 11, 4, 10, 5);
                        g.FillRectangle(br, 11, 14, 10, 2);
                        g.FillRectangle(br, 11, 18, 10, 2);
                        g.FillRectangle(br, 11, 22, 7, 2);
                        break;
                    case 4: // Vol+ (speaker + plus, no circle)
                        g.FillRectangle(br, 4, 12, 5, 8);
                        g.FillPolygon(br, new Point[] { new Point(9, 12), new Point(15, 6), new Point(15, 26), new Point(9, 20) });
                        g.FillRectangle(br, 19, 15, 9, 3);
                        g.FillRectangle(br, 22, 12, 3, 9);
                        break;
                    case 5: // Vol- (speaker + minus, no circle)
                        g.FillRectangle(br, 4, 12, 5, 8);
                        g.FillPolygon(br, new Point[] { new Point(9, 12), new Point(15, 6), new Point(15, 26), new Point(9, 20) });
                        g.FillRectangle(br, 19, 15, 9, 3);
                        break;
                    case 6: // Mute (speaker + X)
                        g.FillRectangle(br, 4, 12, 5, 8);
                        g.FillPolygon(br, new Point[] { new Point(9, 12), new Point(15, 6), new Point(15, 26), new Point(9, 20) });
                        g.DrawLine(pen, 19, 11, 27, 21);
                        g.DrawLine(pen, 27, 11, 19, 21);
                        break;
                    case 7: // Play/Pause
                        g.FillPolygon(br, new Point[] { new Point(7, 7), new Point(7, 25), new Point(20, 16) });
                        g.FillRectangle(br, 23, 8, 3, 16);
                        break;
                    case 9: // Next
                        g.FillPolygon(br, new Point[] { new Point(7, 8), new Point(7, 24), new Point(19, 16) });
                        g.FillRectangle(br, 21, 8, 4, 16);
                        break;
                    case 10: // Prev
                        g.FillPolygon(br, new Point[] { new Point(25, 8), new Point(25, 24), new Point(13, 16) });
                        g.FillRectangle(br, 7, 8, 4, 16);
                        break;
                    case 11: // Globe / URL
                        g.DrawEllipse(pen, 6, 6, 20, 20);
                        g.DrawLine(pen, 6, 16, 26, 16);
                        g.DrawLine(pen, 16, 6, 16, 26);
                        break;
                    default: // Hotkey lightning
                        g.FillPolygon(br, new Point[] { new Point(18, 5), new Point(9, 17), new Point(16, 17), new Point(14, 27), new Point(23, 15), new Point(16, 15) });
                        break;
                }
            }
        }
        return bmp;
    }

    static string EncodeBitmapArgb4444(Bitmap bmp) {
        if (bmp == null) return "";
        byte[] raw = new byte[32 * 32 * 2];
        int idx = 0;
        for (int y = 0; y < 32; y++) {
            for (int x = 0; x < 32; x++) {
                Color c = bmp.GetPixel(x, y);
                int a4 = (c.A + 8) / 17; if (a4 > 15) a4 = 15;
                int r4 = (c.R + 8) / 17; if (r4 > 15) r4 = 15;
                int g4 = (c.G + 8) / 17; if (g4 > 15) g4 = 15;
                int b4 = (c.B + 8) / 17; if (b4 > 15) b4 = 15;
                ushort px = (ushort)((a4 << 12) | (r4 << 8) | (g4 << 4) | b4);
                raw[idx++] = (byte)(px & 0xFF);
                raw[idx++] = (byte)((px >> 8) & 0xFF);
            }
        }
        return Convert.ToBase64String(raw);
    }

    static void RebuildButtonIcon(BtnConfig b) {
        if (b.CachedBitmap != null) {
            b.CachedBitmap.Dispose();
            b.CachedBitmap = null;
        }
        Bitmap appBmp = null;
        if (!string.IsNullOrEmpty(b.IconPath)) {
            appBmp = ExtractBitmapFromSource(b.IconPath);
        }
        if (appBmp == null && b.Action == "app" && !string.IsNullOrEmpty(b.Arg)) {
            string dummy;
            string exe = ExtractExecutablePath(b.Arg, out dummy);
            appBmp = ExtractBitmapFromSource(exe);
        }
        if (appBmp != null) {
            b.CachedBitmap = appBmp;
            b.CachedB64 = EncodeBitmapArgb4444(appBmp);
        } else {
            // Non-app buttons use bare vector icons (CachedB64 = "" so ESP32 draws bare vector icon natively)
            b.CachedBitmap = BuildBareVectorPreview(b);
            b.CachedB64 = "";
        }
    }

    void RebuildAllIcons() {
        for (int i = 0; i < MAX_BTNS; i++) {
            RebuildButtonIcon(btns[i]);
        }
    }

    // ---- UI Construction ----
    void BuildUI() {
        // ---- Top Toolbar ----
        Panel topBar = new Panel();
        topBar.Bounds = new Rectangle(14, 12, 792, 74);
        topBar.BackColor = Color.FromArgb(22, 25, 34);
        Controls.Add(topBar);

        // Row 1 of TopBar: Serial Port + Connection Status + Calibrate
        Label lPort = new Label();
        lPort.Text = "Cổng:";
        lPort.AutoSize = true;
        lPort.Location = new Point(12, 12);
        lPort.ForeColor = Color.FromArgb(148, 163, 184);
        topBar.Controls.Add(lPort);

        cbPort = new ComboBox();
        cbPort.DropDownStyle = ComboBoxStyle.DropDownList;
        cbPort.Bounds = new Rectangle(54, 9, 76, 24);
        cbPort.BackColor = Color.FromArgb(13, 15, 20);
        cbPort.ForeColor = Color.White;
        cbPort.FlatStyle = FlatStyle.Flat;
        cbPort.SelectedIndexChanged += delegate {
            if (cbPort.SelectedItem != null) {
                string p = cbPort.SelectedItem.ToString();
                if (!string.Equals(p, comPort, StringComparison.OrdinalIgnoreCase)) {
                    comPort = p;
                    SaveConfigToFile();
                    forceReconnect = true;
                }
            }
        };
        topBar.Controls.Add(cbPort);

        Button btnScan = MakeFlatButton("Quét", new Rectangle(136, 8, 50, 25), Color.FromArgb(35, 40, 54));
        btnScan.Click += delegate { RefreshPortList(); forceReconnect = true; };
        topBar.Controls.Add(btnScan);

        lblConn = new Label();
        lblConn.Text = "○ Đang kết nối...";
        lblConn.AutoSize = true;
        lblConn.Location = new Point(194, 12);
        lblConn.ForeColor = Color.FromArgb(148, 163, 184);
        topBar.Controls.Add(lblConn);

        lblBri = new Label();
        lblBri.Text = "Độ sáng: " + brightness + "%";
        lblBri.AutoSize = true;
        lblBri.Location = new Point(342, 12);
        lblBri.ForeColor = Color.FromArgb(148, 163, 184);
        topBar.Controls.Add(lblBri);

        tbBri = new TrackBar();
        tbBri.Minimum = 5;
        tbBri.Maximum = 100;
        tbBri.TickStyle = TickStyle.None;
        tbBri.AutoSize = false;
        tbBri.Bounds = new Rectangle(426, 8, 96, 24);
        tbBri.BackColor = Color.FromArgb(22, 25, 34);
        tbBri.Value = Math.Max(5, Math.Min(100, brightness));
        tbBri.Scroll += delegate {
            brightness = tbBri.Value;
            lblBri.Text = "Độ sáng: " + brightness + "%";
            SerialWriteRaw("BRI " + brightness);
        };
        tbBri.MouseUp += delegate {
            SaveConfigToFile();
        };
        topBar.Controls.Add(tbBri);

        Button btnSyncNow = MakeFlatButton("Đồng bộ Icon", new Rectangle(528, 8, 96, 25), Color.FromArgb(35, 40, 54));
        btnSyncNow.Click += delegate {
            forceFullIconSync = true;
            syncRequested = true;
        };
        topBar.Controls.Add(btnSyncNow);

        btnFlip = MakeFlatButton("Xoay 180°", new Rectangle(630, 8, 72, 25),
            flip180 != 0 ? Color.FromArgb(37, 99, 235) : Color.FromArgb(35, 40, 54));
        btnFlip.Click += delegate {
            flip180 = (flip180 == 0) ? 1 : 0;
            btnFlip.BackColor = (flip180 != 0) ? Color.FromArgb(37, 99, 235) : Color.FromArgb(35, 40, 54);
            SaveConfigToFile();
            SerialWrite("FLIP " + flip180);
            SetStatus(flip180 != 0 ? "Đã xoay màn hình ESP32 180°" : "Đã trả màn hình ESP32 về mặc định");
        };
        topBar.Controls.Add(btnFlip);

        Button btnCal = MakeFlatButton("Cân cảm ứng", new Rectangle(708, 8, 78, 25), Color.FromArgb(35, 40, 54));
        btnCal.Click += delegate {
            if (MessageBox.Show("Màn hình ESP32 sẽ hiện 2 chấm đỏ ở góc trên-trái và dưới-phải.\nChạm lần lượt từng chấm rồi thả tay.\n\nTiếp tục?",
                                "Hiệu chỉnh cảm ứng", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes) {
                SerialWrite("CAL");
                SetStatus("Đã gửi lệnh hiệu chỉnh cảm ứng xuống mạch");
            }
        };
        topBar.Controls.Add(btnCal);

        // Row 2 of TopBar: Grid Rows x Cols + Text Mode + UI Style + Color Mode
        Label lGrid = new Label();
        lGrid.Text = "Bố cục:";
        lGrid.AutoSize = true;
        lGrid.Location = new Point(12, 44);
        lGrid.ForeColor = Color.FromArgb(148, 163, 184);
        topBar.Controls.Add(lGrid);

        cbGrid = new ComboBox();
        cbGrid.DropDownStyle = ComboBoxStyle.DropDownList;
        cbGrid.Bounds = new Rectangle(64, 41, 148, 24);
        cbGrid.BackColor = Color.FromArgb(13, 15, 20);
        cbGrid.ForeColor = Color.White;
        cbGrid.FlatStyle = FlatStyle.Flat;
        int selGrid = 2;
        for (int i = 0; i < gridPresetNames.Length; i++) {
            cbGrid.Items.Add(gridPresetNames[i]);
            if (gridPresets[i, 0] == gridRows && gridPresets[i, 1] == gridCols) selGrid = i;
        }
        cbGrid.SelectedIndex = selGrid;
        cbGrid.SelectedIndexChanged += delegate {
            int idx = cbGrid.SelectedIndex;
            if (idx >= 0) {
                gridRows = gridPresets[idx, 0];
                gridCols = gridPresets[idx, 1];
                LayoutGridTiles();
                if (selectedIdx >= gridRows * gridCols) SelectTile(0);
                SaveConfigToFile();
                syncRequested = true;
            }
        };
        topBar.Controls.Add(cbGrid);

        Label lTm = new Label();
        lTm.Text = "Hiển thị:";
        lTm.AutoSize = true;
        lTm.Location = new Point(218, 44);
        lTm.ForeColor = Color.FromArgb(148, 163, 184);
        topBar.Controls.Add(lTm);

        cbTextMode = new ComboBox();
        cbTextMode.DropDownStyle = ComboBoxStyle.DropDownList;
        cbTextMode.Bounds = new Rectangle(272, 41, 126, 24);
        cbTextMode.BackColor = Color.FromArgb(13, 15, 20);
        cbTextMode.ForeColor = Color.White;
        cbTextMode.FlatStyle = FlatStyle.Flat;
        cbTextMode.Items.Add("Icon + 1 dòng chữ");
        cbTextMode.Items.Add("Icon + 2 dòng chữ");
        cbTextMode.Items.Add("Chỉ hiện Icon");
        cbTextMode.Items.Add("Chỉ hiện Chữ");
        cbTextMode.SelectedIndex = (textMode >= 0 && textMode <= 3) ? textMode : 0;
        cbTextMode.SelectedIndexChanged += delegate {
            textMode = cbTextMode.SelectedIndex;
            for (int i = 0; i < MAX_BTNS; i++) {
                tiles[i].TextMode = textMode;
                tiles[i].Invalidate();
            }
            SaveConfigToFile();
            syncRequested = true;
        };
        topBar.Controls.Add(cbTextMode);

        cbStyle = new ComboBox();
        cbStyle.DropDownStyle = ComboBoxStyle.DropDownList;
        cbStyle.Bounds = new Rectangle(404, 41, 126, 24);
        cbStyle.BackColor = Color.FromArgb(13, 15, 20);
        cbStyle.ForeColor = Color.White;
        cbStyle.FlatStyle = FlatStyle.Flat;
        cbStyle.Items.Add("Kiểu: Tối giản (Viền)");
        cbStyle.Items.Add("Kiểu: Màu đặc (Flat)");
        cbStyle.SelectedIndex = (uiStyle == 1) ? 1 : 0;
        cbStyle.SelectedIndexChanged += delegate {
            uiStyle = cbStyle.SelectedIndex;
            SaveConfigToFile();
            syncRequested = true;
        };
        topBar.Controls.Add(cbStyle);

        cbColorMode = new ComboBox();
        cbColorMode.DropDownStyle = ComboBoxStyle.DropDownList;
        cbColorMode.Bounds = new Rectangle(536, 41, 122, 24);
        cbColorMode.BackColor = Color.FromArgb(13, 15, 20);
        cbColorMode.ForeColor = Color.White;
        cbColorMode.FlatStyle = FlatStyle.Flat;
        cbColorMode.Items.Add("Màu: Chuẩn RGB");
        cbColorMode.Items.Add("Màu: Gốc BGR");
        cbColorMode.Items.Add("Màu: Invert RGB");
        cbColorMode.Items.Add("Màu: Invert BGR");
        cbColorMode.SelectedIndex = (invDisp != 0 ? 2 : 0) + (swapRB != 0 ? 0 : 1);
        cbColorMode.SelectedIndexChanged += delegate {
            int idx = cbColorMode.SelectedIndex;
            swapRB  = (idx == 0 || idx == 2) ? 1 : 0;
            invDisp = (idx >= 2) ? 1 : 0;
            SaveConfigToFile();
            syncRequested = true;
        };
        topBar.Controls.Add(cbColorMode);

        btnMode = MakeFlatButton(displayMode == 1 ? "← Deck" : "Monitor", new Rectangle(664, 40, 68, 25),
            displayMode == 1 ? Color.FromArgb(16, 185, 129) : Color.FromArgb(35, 40, 54));
        btnMode.Click += delegate {
            SetDisplayMode(displayMode == 0 ? 1 : 0, true);
        };
        topBar.Controls.Add(btnMode);

        btnMonCfg = MakeFlatButton("⚙ Mon", new Rectangle(736, 40, 50, 25), Color.FromArgb(35, 40, 54));
        btnMonCfg.Click += delegate { ShowMonitorConfigDialog(); };
        topBar.Controls.Add(btnMonCfg);

        // ---- Left Dynamic Grid Panel ----
        gridPanel = new Panel();
        gridPanel.Bounds = new Rectangle(14, 96, 504, 346);
        gridPanel.BackColor = Color.FromArgb(19, 22, 29);
        Controls.Add(gridPanel);

        for (int i = 0; i < MAX_BTNS; i++) {
            KeyTile tile = new KeyTile(i, btns[i]);
            tile.TextMode = textMode;
            int captured = i;
            tile.Click += delegate { SelectTile(captured); };
            tiles[i] = tile;
            gridPanel.Controls.Add(tile);
        }

        // ---- Right Editor Panel ----
        Panel editor = new Panel();
        editor.Bounds = new Rectangle(528, 96, 278, 346);
        editor.BackColor = Color.FromArgb(22, 25, 34);
        Controls.Add(editor);

        lblEditorTitle = new Label();
        lblEditorTitle.Text = "CHỈNH SỬA NÚT #1";
        lblEditorTitle.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        lblEditorTitle.ForeColor = Color.White;
        lblEditorTitle.Bounds = new Rectangle(16, 12, 246, 22);
        editor.Controls.Add(lblEditorTitle);

        // Icon preview + change/reset icon buttons
        picIconPreview = new PictureBox();
        picIconPreview.Bounds = new Rectangle(16, 40, 40, 40);
        picIconPreview.BackColor = Color.FromArgb(13, 15, 20);
        picIconPreview.SizeMode = PictureBoxSizeMode.CenterImage;
        picIconPreview.BorderStyle = BorderStyle.FixedSingle;
        editor.Controls.Add(picIconPreview);

        Button btnPickIcon = MakeFlatButton("Đổi Icon (.png/.ico/.exe)", new Rectangle(64, 40, 134, 24), Color.FromArgb(35, 40, 54));
        btnPickIcon.Font = new Font("Segoe UI", 8f, FontStyle.Regular);
        btnPickIcon.Click += delegate {
            using (OpenFileDialog ofd = new OpenFileDialog()) {
                ofd.Filter = "Icon / Ảnh / App (*.png;*.ico;*.exe;*.lnk;*.jpg)|*.png;*.ico;*.exe;*.lnk;*.jpg|Tất cả (*.*)|*.*";
                ofd.Title = "Chọn Icon cho nút";
                if (ofd.ShowDialog(this) == DialogResult.OK) {
                    btns[selectedIdx].IconPath = ofd.FileName;
                    RebuildButtonIcon(btns[selectedIdx]);
                    picIconPreview.Image = btns[selectedIdx].CachedBitmap;
                    tiles[selectedIdx].Invalidate();
                }
            }
        };
        editor.Controls.Add(btnPickIcon);

        Button btnResetIcon = MakeFlatButton("Mặc định", new Rectangle(204, 40, 58, 24), Color.FromArgb(35, 40, 54));
        btnResetIcon.Font = new Font("Segoe UI", 8f, FontStyle.Regular);
        btnResetIcon.Click += delegate {
            btns[selectedIdx].IconPath = "";
            RebuildButtonIcon(btns[selectedIdx]);
            picIconPreview.Image = btns[selectedIdx].CachedBitmap;
            tiles[selectedIdx].Invalidate();
        };
        editor.Controls.Add(btnResetIcon);

        Label lIconHint = MakeFieldLabel("Tự động lấy icon từ file ứng dụng", 64, 65);
        editor.Controls.Add(lIconHint);

        Label lName = MakeFieldLabel("Tên hiển thị (dùng dấu cách để tách 2 dòng)", 16, 88);
        editor.Controls.Add(lName);

        txtLabel = new TextBox();
        txtLabel.MaxLength = 24;
        txtLabel.Bounds = new Rectangle(16, 106, 246, 25);
        txtLabel.BackColor = Color.FromArgb(13, 15, 20);
        txtLabel.ForeColor = Color.White;
        txtLabel.BorderStyle = BorderStyle.FixedSingle;
        txtLabel.TextChanged += delegate {
            if (updatingFields) return;
            btns[selectedIdx].Label = txtLabel.Text;
            RebuildButtonIcon(btns[selectedIdx]);
            picIconPreview.Image = btns[selectedIdx].CachedBitmap;
            tiles[selectedIdx].Invalidate();
        };
        editor.Controls.Add(txtLabel);

        Label lCol = MakeFieldLabel("Màu sắc", 16, 136);
        editor.Controls.Add(lCol);

        btnColorPick = MakeFlatButton("", new Rectangle(16, 154, 42, 24), Color.FromArgb(59, 130, 246));
        btnColorPick.Click += delegate {
            using (ColorDialog cd = new ColorDialog()) {
                cd.FullOpen = true;
                cd.Color = btns[selectedIdx].GetColor();
                if (cd.ShowDialog(this) == DialogResult.OK) {
                    SetSelectedColor(string.Format("#{0:X2}{1:X2}{2:X2}", cd.Color.R, cd.Color.G, cd.Color.B));
                }
            }
        };
        editor.Controls.Add(btnColorPick);

        string[] presets = { "#FF8080", "#EF4444", "#F59E0B", "#22C55E", "#10B981", "#3B82F6", "#8B5CF6", "#EC4899" };
        for (int i = 0; i < presets.Length; i++) {
            string hex = presets[i];
            Button sw = MakeFlatButton("", new Rectangle(66 + i * 25, 155, 21, 22), ColorTranslator.FromHtml(hex));
            sw.Click += delegate { SetSelectedColor(hex); };
            editor.Controls.Add(sw);
        }

        Label lAct = MakeFieldLabel("Chức năng", 16, 184);
        editor.Controls.Add(lAct);

        cbAction = new ComboBox();
        cbAction.DropDownStyle = ComboBoxStyle.DropDownList;
        cbAction.Bounds = new Rectangle(16, 202, 246, 25);
        cbAction.BackColor = Color.FromArgb(13, 15, 20);
        cbAction.ForeColor = Color.White;
        cbAction.FlatStyle = FlatStyle.Flat;
        foreach (string n in actionNames) cbAction.Items.Add(n);
        cbAction.SelectedIndexChanged += delegate {
            if (updatingFields) return;
            int idx = cbAction.SelectedIndex;
            if (idx >= 0 && idx < actionCodes.Length) {
                btns[selectedIdx].Action = actionCodes[idx];
                UpdateArgState();
                RebuildButtonIcon(btns[selectedIdx]);
                picIconPreview.Image = btns[selectedIdx].CachedBitmap;
                tiles[selectedIdx].Invalidate();
            }
        };
        editor.Controls.Add(cbAction);

        Label lArg = MakeFieldLabel("Đường dẫn ứng dụng / Phím tắt / URL", 16, 232);
        editor.Controls.Add(lArg);

        txtArg = new TextBox();
        txtArg.Bounds = new Rectangle(16, 250, 178, 25);
        txtArg.BackColor = Color.FromArgb(13, 15, 20);
        txtArg.ForeColor = Color.White;
        txtArg.BorderStyle = BorderStyle.FixedSingle;
        txtArg.TextChanged += delegate {
            if (updatingFields) return;
            btns[selectedIdx].Arg = txtArg.Text;
            RebuildButtonIcon(btns[selectedIdx]);
            picIconPreview.Image = btns[selectedIdx].CachedBitmap;
            tiles[selectedIdx].Invalidate();
        };
        editor.Controls.Add(txtArg);

        btnBrowse = MakeFlatButton("Chọn...", new Rectangle(200, 249, 62, 25), Color.FromArgb(38, 44, 58));
        btnBrowse.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        btnBrowse.Click += delegate {
            using (OpenFileDialog ofd = new OpenFileDialog()) {
                ofd.Filter = "Ứng dụng (*.exe;*.lnk;*.bat)|*.exe;*.lnk;*.bat|Tất cả file (*.*)|*.*";
                ofd.Title = "Chọn ứng dụng cần mở";
                if (ofd.ShowDialog(this) == DialogResult.OK) {
                    txtArg.Text = ofd.FileName;
                    if (string.IsNullOrEmpty(txtLabel.Text) || txtLabel.Text.StartsWith("Btn")) {
                        string baseName = Path.GetFileNameWithoutExtension(ofd.FileName);
                        if (baseName.Length > 24) baseName = baseName.Substring(0, 24);
                        txtLabel.Text = baseName;
                    }
                    RebuildButtonIcon(btns[selectedIdx]);
                    picIconPreview.Image = btns[selectedIdx].CachedBitmap;
                    tiles[selectedIdx].Invalidate();
                }
            }
        };
        editor.Controls.Add(btnBrowse);

        Button btnSave = MakeFlatButton("Lưu & Đồng bộ", new Rectangle(16, 290, 160, 38), Color.FromArgb(37, 99, 235));
        btnSave.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        btnSave.Click += delegate {
            SaveConfigToFile();
            syncRequested = true;
            SetStatus("Đang đồng bộ cấu hình & Icon ứng dụng xuống mạch ESP32...");
        };
        editor.Controls.Add(btnSave);

        Button btnTest = MakeFlatButton("Chạy thử", new Rectangle(184, 290, 78, 38), Color.FromArgb(38, 44, 58));
        btnTest.Click += delegate {
            TriggerButton(selectedIdx);
        };
        editor.Controls.Add(btnTest);

        // ---- Bottom Status Bar ----
        lblStatus = new Label();
        lblStatus.Text = "Đóng cửa sổ [X] để thu nhỏ xuống khay hệ thống (System Tray).";
        lblStatus.Bounds = new Rectangle(16, 450, 788, 22);
        lblStatus.ForeColor = Color.FromArgb(120, 132, 150);
        lblStatus.Font = new Font("Segoe UI", 8.8f, FontStyle.Regular);
        Controls.Add(lblStatus);
    }

    void LayoutGridTiles() {
        int total = gridRows * gridCols;
        int pad = 10;
        int gap = 8;
        int availW = gridPanel.Width - pad * 2 - gap * (gridCols - 1);
        int availH = gridPanel.Height - pad * 2 - gap * (gridRows - 1);
        int tw = availW / gridCols;
        int th = availH / gridRows;

        for (int i = 0; i < MAX_BTNS; i++) {
            if (i < total) {
                int c = i % gridCols;
                int r = i / gridCols;
                tiles[i].Bounds = new Rectangle(pad + c * (tw + gap), pad + r * (th + gap), tw, th);
                tiles[i].TextMode = textMode;
                tiles[i].Visible = true;
                tiles[i].Invalidate();
            } else {
                tiles[i].Visible = false;
            }
        }
    }

    void BuildTray() {
        ContextMenu trayMenu = new ContextMenu();
        trayMenu.MenuItems.Add("Mở bảng điều khiển", delegate { RestoreFromTray(); });
        trayMenu.MenuItems.Add("Đồng bộ lại với mạch", delegate {
            forceFullIconSync = true;
            syncRequested = true;
        });
        trayMenu.MenuItems.Add("-");
        trayMenu.MenuItems.Add("Thoát hẳn", delegate {
            allowExit = true;
            running = false;
            CloseCom();
            trayIcon.Visible = false;
            Application.Exit();
        });

        trayIcon = new NotifyIcon();
        trayIcon.Text = "ESP32 Stream Deck";
        trayIcon.Icon = appIcon;
        trayIcon.ContextMenu = trayMenu;
        trayIcon.Visible = true;
        trayIcon.DoubleClick += delegate { RestoreFromTray(); };
    }

    public void RestoreFromTray() {
        if (InvokeRequired) {
            BeginInvoke(new MethodInvoker(RestoreFromTray));
            return;
        }
        Show();
        ShowInTaskbar = true;
        WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    protected override void OnFormClosing(FormClosingEventArgs e) {
        if (!allowExit && e.CloseReason == CloseReason.UserClosing) {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            if (!trayHintShown) {
                trayHintShown = true;
                trayIcon.ShowBalloonTip(2000, "Stream Deck đang chạy ngầm",
                    "Nháy đúp vào biểu tượng ở khay hệ thống để mở lại.", ToolTipIcon.Info);
            }
            return;
        }
        running = false;
        CloseCom();
        if (trayIcon != null) trayIcon.Visible = false;
        base.OnFormClosing(e);
    }

    static Label MakeFieldLabel(string text, int x, int y) {
        Label l = new Label();
        l.Text = text;
        l.AutoSize = true;
        l.Location = new Point(x, y);
        l.ForeColor = Color.FromArgb(148, 163, 184);
        l.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
        return l;
    }

    static Button MakeFlatButton(string text, Rectangle bounds, Color back) {
        Button b = new Button();
        b.Text = text;
        b.Bounds = bounds;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Color.FromArgb(50, 58, 75);
        b.FlatAppearance.BorderSize = 1;
        b.BackColor = back;
        b.ForeColor = Color.White;
        b.Cursor = Cursors.Hand;
        return b;
    }

    void SelectTile(int idx) {
        int total = gridRows * gridCols;
        if (idx < 0 || idx >= total) idx = 0;
        selectedIdx = idx;
        for (int i = 0; i < MAX_BTNS; i++) {
            tiles[i].Selected = (i == idx);
            if (tiles[i].Visible) tiles[i].Invalidate();
        }

        updatingFields = true;
        BtnConfig cfg = btns[idx];
        lblEditorTitle.Text = string.Format("CHỈNH SỬA NÚT #{0} (Dòng {1} · Cột {2})", idx + 1, (idx / gridCols) + 1, (idx % gridCols) + 1);
        txtLabel.Text = cfg.Label;
        btnColorPick.BackColor = cfg.GetColor();
        picIconPreview.Image = cfg.CachedBitmap;

        int actIdx = Array.IndexOf(actionCodes, cfg.Action);
        cbAction.SelectedIndex = actIdx >= 0 ? actIdx : 0;
        txtArg.Text = cfg.Arg;
        UpdateArgState();
        updatingFields = false;
    }

    void SetSelectedColor(string hex) {
        btns[selectedIdx].ColorHex = hex;
        btnColorPick.BackColor = btns[selectedIdx].GetColor();
        RebuildButtonIcon(btns[selectedIdx]);
        picIconPreview.Image = btns[selectedIdx].CachedBitmap;
        tiles[selectedIdx].Invalidate();
    }

    void UpdateArgState() {
        string act = btns[selectedIdx].Action;
        bool needArg = (act == "app" || act == "url" || act == "hotkey");
        txtArg.Enabled = needArg;
        btnBrowse.Enabled = (act == "app");
    }

    void RefreshPortList() {
        List<string> ports = new List<string>();
        try {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM")) {
                if (key != null) {
                    foreach (string n in key.GetValueNames()) {
                        string val = Convert.ToString(key.GetValue(n));
                        if (!string.IsNullOrEmpty(val) && !ports.Contains(val))
                            ports.Add(val);
                    }
                }
            }
        } catch { }
        if (!ports.Contains(comPort)) ports.Add(comPort);
        ports.Sort();

        cbPort.Items.Clear();
        foreach (string p in ports) cbPort.Items.Add(p);
        cbPort.SelectedItem = comPort;
    }

    void SetStatus(string msg) {
        if (!IsHandleCreated || IsDisposed) return;
        if (InvokeRequired) {
            try { BeginInvoke(new MethodInvoker(delegate { SetStatus(msg); })); } catch { }
            return;
        }
        lblStatus.Text = msg;
    }

    void SetConnStatus(bool connected, string port) {
        if (!IsHandleCreated || IsDisposed) return;
        if (InvokeRequired) {
            try { BeginInvoke(new MethodInvoker(delegate { SetConnStatus(connected, port); })); } catch { }
            return;
        }
        if (connected) {
            lblConn.Text = "● Đã kết nối " + port;
            lblConn.ForeColor = Color.FromArgb(34, 197, 94);
        } else {
            lblConn.Text = "○ Đang chờ " + port + "...";
            lblConn.ForeColor = Color.FromArgb(148, 163, 184);
        }
    }

    void FlashTileUI(int idx) {
        if (!IsHandleCreated || IsDisposed) return;
        if (InvokeRequired) {
            try { BeginInvoke(new MethodInvoker(delegate { FlashTileUI(idx); })); } catch { }
            return;
        }
        if (idx < 0 || idx >= MAX_BTNS) return;
        tiles[idx].Flash = true;
        tiles[idx].Invalidate();
        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
        t.Interval = 260;
        t.Tick += delegate {
            t.Stop();
            t.Dispose();
            tiles[idx].Flash = false;
            tiles[idx].Invalidate();
        };
        t.Start();
    }

    // ---- Config Load / Save ----
    void LoadConfig() {
        string[] defColors = { "#FF8080", "#8B5CF6", "#10B981", "#F59E0B", "#EC4899", "#6366F1", "#22C55E", "#EF4444" };
        for (int i = 0; i < MAX_BTNS; i++) {
            btns[i] = new BtnConfig();
            btns[i].Label = "Btn " + (i + 1);
            btns[i].ColorHex = defColors[i % defColors.Length];
        }

        if (!File.Exists(cfgPath)) return;
        string[] lines = File.ReadAllLines(cfgPath, Encoding.UTF8);
        int b = 0;
        foreach (string ln in lines) {
            string l = ln.Trim();
            if (l.Length == 0) continue;
            if (l.StartsWith("com=")) {
                string c = l.Substring(4).Trim();
                if (c.Length > 0) comPort = c;
                continue;
            }
            if (l.StartsWith("port=")) continue;
            if (l.StartsWith("rows=")) {
                int r;
                if (int.TryParse(l.Substring(5).Trim(), out r) && r >= 1 && r <= 4) gridRows = r;
                continue;
            }
            if (l.StartsWith("cols=")) {
                int c;
                if (int.TryParse(l.Substring(5).Trim(), out c) && c >= 2 && c <= 5) gridCols = c;
                continue;
            }
            if (l.StartsWith("textmode=")) {
                int tm;
                if (int.TryParse(l.Substring(9).Trim(), out tm) && tm >= 0 && tm <= 3) textMode = tm;
                continue;
            }
            if (l.StartsWith("swaprb=")) {
                int s;
                if (int.TryParse(l.Substring(7).Trim(), out s)) swapRB = (s != 0) ? 1 : 0;
                continue;
            }
            if (l.StartsWith("invert=")) {
                int inv;
                if (int.TryParse(l.Substring(7).Trim(), out inv)) invDisp = (inv != 0) ? 1 : 0;
                continue;
            }
            if (l.StartsWith("style=")) {
                int st;
                if (int.TryParse(l.Substring(6).Trim(), out st)) uiStyle = (st == 1) ? 1 : 0;
                continue;
            }
            if (l.StartsWith("brightness=")) {
                int br;
                if (int.TryParse(l.Substring(11).Trim(), out br)) brightness = Math.Max(5, Math.Min(100, br));
                continue;
            }
            if (l.StartsWith("flip180=")) {
                int fl;
                if (int.TryParse(l.Substring(8).Trim(), out fl)) flip180 = (fl != 0) ? 1 : 0;
                continue;
            }
            if (l.StartsWith("mode=")) {
                int md;
                if (int.TryParse(l.Substring(5).Trim(), out md)) displayMode = (md != 0) ? 1 : 0;
                continue;
            }
            if (l.StartsWith("monmask=")) {
                int mm;
                if (int.TryParse(l.Substring(8).Trim(), out mm)) monMask = Math.Max(1, Math.Min(31, mm));
                continue;
            }
            if (l.StartsWith("mon24h=")) {
                int m24;
                if (int.TryParse(l.Substring(7).Trim(), out m24)) mon24h = (m24 != 0);
                continue;
            }
            if (l.StartsWith("monms=")) {
                int mms;
                if (int.TryParse(l.Substring(6).Trim(), out mms)) monIntervalMs = Math.Max(500, Math.Min(5000, mms));
                continue;
            }
            if (l.StartsWith("monstyle=")) {
                int ms;
                if (int.TryParse(l.Substring(9).Trim(), out ms)) monStyle = Math.Max(0, Math.Min(3, ms));
                continue;
            }
            if (b < MAX_BTNS) {
                string[] parts = l.Split('|');
                btns[b].Label    = parts.Length > 0 ? parts[0] : ("Btn " + (b + 1));
                btns[b].ColorHex = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : defColors[b % defColors.Length];
                btns[b].Action   = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : "none";
                btns[b].Arg      = parts.Length > 3 ? parts[3] : "";
                btns[b].IconPath = parts.Length > 4 ? parts[4] : "";
                b++;
            }
        }
    }

    void SaveConfigToFile() {
        StringBuilder sb = new StringBuilder();
        sb.Append("com=").Append(comPort).Append("\n");
        sb.Append("rows=").Append(gridRows).Append("\n");
        sb.Append("cols=").Append(gridCols).Append("\n");
        sb.Append("textmode=").Append(textMode).Append("\n");
        sb.Append("swaprb=").Append(swapRB).Append("\n");
        sb.Append("invert=").Append(invDisp).Append("\n");
        sb.Append("style=").Append(uiStyle).Append("\n");
        sb.Append("brightness=").Append(brightness).Append("\n");
        sb.Append("flip180=").Append(flip180).Append("\n");
        sb.Append("mode=").Append(displayMode).Append("\n");
        sb.Append("monmask=").Append(monMask).Append("\n");
        sb.Append("mon24h=").Append(mon24h ? 1 : 0).Append("\n");
        sb.Append("monms=").Append(monIntervalMs).Append("\n");
        sb.Append("monstyle=").Append(monStyle).Append("\n");
        for (int i = 0; i < MAX_BTNS; i++) {
            sb.Append(btns[i].Label).Append('|')
              .Append(btns[i].ColorHex).Append('|')
              .Append(btns[i].Action).Append('|')
              .Append(btns[i].Arg).Append('|')
              .Append(btns[i].IconPath).Append("\n");
        }
        try {
            File.WriteAllText(cfgPath, sb.ToString(), Encoding.UTF8);
        } catch { }
    }

    // ---- Serial Communication & Sync ----
    bool OpenCom(string name) {
        lock (serialLock) {
            CloseCom();
            IntPtr h = CreateFile(@"\\.\" + name, GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero,
                                  OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
            if (h == (IntPtr)(-1) || h == IntPtr.Zero) return false;

            DCB d = new DCB();
            d.DCBlength = (uint)Marshal.SizeOf(d);
            if (!GetCommState(h, ref d)) { CloseHandle(h); return false; }
            d.BaudRate = 115200;
            d.Flags = 1;
            d.ByteSize = 8;
            d.Parity = 0;
            d.StopBits = 0;
            if (!SetCommState(h, ref d)) { CloseHandle(h); return false; }

            COMMTIMEOUTS t = new COMMTIMEOUTS();
            t.ReadIntervalTimeout = 5;
            t.ReadTotalTimeoutMultiplier = 0;
            t.ReadTotalTimeoutConstant = 15;
            t.WriteTotalTimeoutMultiplier = 5;
            t.WriteTotalTimeoutConstant = 200;
            if (!SetCommTimeouts(h, ref t)) { CloseHandle(h); return false; }

            PurgeComm(h, 0x000C);
            sp = h;
            return true;
        }
    }

    void CloseCom() {
        lock (serialLock) {
            if (sp != IntPtr.Zero && sp != (IntPtr)(-1)) {
                CloseHandle(sp);
            }
            sp = IntPtr.Zero;
        }
    }

    bool SerialWriteRaw(string s) {
        lock (serialLock) {
            if (sp == IntPtr.Zero) return false;
            byte[] b = Encoding.UTF8.GetBytes(s + "\n");
            uint total = 0;
            while (total < b.Length) {
                uint chunk = Math.Min(256u, (uint)(b.Length - total));
                byte[] part = new byte[chunk];
                Array.Copy(b, (int)total, part, 0, (int)chunk);
                uint w;
                if (!WriteFile(sp, part, chunk, out w, IntPtr.Zero) || w == 0) {
                    CloseCom();
                    return false;
                }
                total += w;
                if (total < b.Length) Thread.Sleep(4);
            }
            return true;
        }
    }

    void SerialWrite(string s) {
        ackEvent.Reset();
        if (SerialWriteRaw(s)) {
            ackEvent.WaitOne(350);
        }
    }

    void SyncAllToBoard(bool uploadAllIcons) {
        if (sp == IntPtr.Zero) return;
        int total = gridRows * gridCols;

        // 1. Send grid geometry, style, text mode, color mode, brightness, and 180-deg flip
        SerialWrite(string.Format("GRID {0} {1} {2} {3} {4} {5} {6} {7}",
            gridRows, gridCols, uiStyle, textMode, swapRB, invDisp, brightness, flip180));

        // 2. Send button vector type, colors & labels
        for (int i = 0; i < total && i < MAX_BTNS; i++) {
            string lbl = (btns[i].Label ?? "").Replace("|", " ").Replace("\r", "").Replace("\n", "");
            if (lbl.Length > 24) lbl = lbl.Substring(0, 24);
            int vt = GetVectorType(btns[i]);
            SerialWrite(string.Format("BTN {0} {1} {2}|{3}", i, vt, btns[i].ColorHex, lbl));
        }

        // 3. Send changed (or all) 32x32 ARGB4444 app icons (or clear non-app icons)
        for (int i = 0; i < total && i < MAX_BTNS; i++) {
            string b64 = btns[i].CachedB64;
            string hash = b64.Length > 0 ? (b64.GetHashCode().ToString() + ":" + b64.Length) : "CLR";
            if (!uploadAllIcons && hash == btns[i].SentB64Hash) continue;

            if (string.IsNullOrEmpty(b64)) {
                SerialWrite("ICOCLR " + i);
            } else {
                SetStatus(string.Format("Đang nạp Icon ứng dụng #{0}/{1} xuống mạch...", i + 1, total));
                ackEvent.Reset();
                if (SerialWriteRaw("ICO " + i + " " + b64)) {
                    ackEvent.WaitOne(800);
                }
            }
            btns[i].SentB64Hash = hash;
        }

        SerialWrite("RENDER");
        if (displayMode == 1) {
            SerialWrite("MODE 1");
            SendMonitorSnapshot();
        } else {
            SerialWrite("MODE 0");
        }
        SetStatus("Đã đồng bộ đầy đủ bố cục & Icon ứng dụng xuống mạch ESP32 ✓");
    }

    string DetectActivePort(string preferred) {
        try {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM")) {
                if (key != null) {
                    foreach (string n in key.GetValueNames()) {
                        string val = Convert.ToString(key.GetValue(n));
                        if (string.Equals(val, preferred, StringComparison.OrdinalIgnoreCase))
                            return val;
                    }
                    foreach (string n in key.GetValueNames()) {
                        string val = Convert.ToString(key.GetValue(n));
                        if (!string.IsNullOrEmpty(val) && !string.Equals(val, "COM1", StringComparison.OrdinalIgnoreCase))
                            return val;
                    }
                }
            }
        } catch { }
        return preferred;
    }

    // ---- PC Monitor Telemetry & Config ----
    long prevIdle = 0, prevKernel = 0, prevUser = 0;
    long prevNetRx = 0, prevNetTx = 0;
    DateTime prevNetTime = DateTime.MinValue;
    bool hasNvidiaSmi = true;

    void SetDisplayMode(int m, bool sendToBoard) {
        displayMode = (m != 0) ? 1 : 0;
        if (IsHandleCreated && !IsDisposed) {
            try {
                BeginInvoke(new MethodInvoker(delegate {
                    if (btnMode != null) {
                        btnMode.Text = (displayMode == 1) ? "← Deck" : "Monitor";
                        btnMode.BackColor = (displayMode == 1) ? Color.FromArgb(16, 185, 129) : Color.FromArgb(35, 40, 54);
                    }
                }));
            } catch { }
        }
        SaveConfigToFile();
        if (sendToBoard && sp != IntPtr.Zero) {
            ThreadPool.QueueUserWorkItem(delegate {
                SerialWrite("MODE " + displayMode);
                if (displayMode == 1) SendMonitorSnapshot();
            });
        }
        SetStatus(displayMode == 1 ? "Đã chuyển sang chế độ PC Monitor" : "Đã quay lại chế độ Stream Deck");
    }

    void ShowMonitorConfigDialog() {
        using (Form f = new Form()) {
            f.Text = "Tùy chỉnh PC Monitor";
            f.ClientSize = new Size(320, 304);
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = false;
            f.MinimizeBox = false;
            f.StartPosition = FormStartPosition.CenterParent;
            f.BackColor = Color.FromArgb(19, 22, 29);
            f.ForeColor = Color.White;
            f.Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

            Label lblSty = new Label() { Text = "Giao diện UI:", Location = new Point(20, 18), AutoSize = true, ForeColor = Color.FromArgb(148, 163, 184) };
            ComboBox cbSty = new ComboBox() { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(115, 14, 182, 24), BackColor = Color.FromArgb(13, 15, 20), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            cbSty.Items.Add("AIDA64 (Vòng tròn & Đồ thị)");
            cbSty.Items.Add("Cyberpunk Neon HUD");
            cbSty.Items.Add("Đồng hồ lớn + Thông số");
            cbSty.Items.Add("Thẻ tối giản (Minimal)");
            cbSty.SelectedIndex = Math.Max(0, Math.Min(3, monStyle));

            CheckBox chkClk = new CheckBox() { Text = "Hiện Đồng hồ & Ngày", Checked = (monMask & 1) != 0, Location = new Point(20, 50), AutoSize = true };
            CheckBox chkCpu = new CheckBox() { Text = "Hiện CPU (%)", Checked = (monMask & 2) != 0, Location = new Point(20, 78), AutoSize = true };
            CheckBox chkRam = new CheckBox() { Text = "Hiện RAM (% + GB)", Checked = (monMask & 4) != 0, Location = new Point(20, 106), AutoSize = true };
            CheckBox chkGpu = new CheckBox() { Text = "Hiện GPU (% + °C NVIDIA)", Checked = (monMask & 8) != 0, Location = new Point(20, 134), AutoSize = true };
            CheckBox chkNet = new CheckBox() { Text = "Hiện Mạng (Download / Upload)", Checked = (monMask & 16) != 0, Location = new Point(20, 162), AutoSize = true };
            CheckBox chk24h = new CheckBox() { Text = "Đồng hồ 24 giờ (bỏ tích = 12h AM/PM)", Checked = mon24h, Location = new Point(20, 194), AutoSize = true };

            Label lblSpd = new Label() { Text = "Cập nhật mỗi:", Location = new Point(20, 226), AutoSize = true, ForeColor = Color.FromArgb(148, 163, 184) };
            ComboBox cbSpd = new ComboBox() { DropDownStyle = ComboBoxStyle.DropDownList, Bounds = new Rectangle(125, 222, 172, 24), BackColor = Color.FromArgb(13, 15, 20), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            cbSpd.Items.Add("0.5 giây (Nhanh)");
            cbSpd.Items.Add("1.0 giây (Chuẩn)");
            cbSpd.Items.Add("2.0 giây (Nhẹ)");
            cbSpd.SelectedIndex = (monIntervalMs <= 500) ? 0 : (monIntervalMs >= 2000 ? 2 : 1);

            Button btnOk = MakeFlatButton("Lưu & Áp dụng", new Rectangle(20, 258, 277, 32), Color.FromArgb(37, 99, 235));
            btnOk.Click += delegate {
                int m = 0;
                if (chkClk.Checked) m |= 1;
                if (chkCpu.Checked) m |= 2;
                if (chkRam.Checked) m |= 4;
                if (chkGpu.Checked) m |= 8;
                if (chkNet.Checked) m |= 16;
                if (m == 0) m = 1;
                monMask = m;
                monStyle = Math.Max(0, Math.Min(3, cbSty.SelectedIndex));
                mon24h = chk24h.Checked;
                monIntervalMs = (cbSpd.SelectedIndex == 0) ? 500 : (cbSpd.SelectedIndex == 2 ? 2000 : 1000);
                SaveConfigToFile();
                if (displayMode == 1 && sp != IntPtr.Zero) {
                    ThreadPool.QueueUserWorkItem(delegate { SendMonitorSnapshot(); });
                }
                f.DialogResult = DialogResult.OK;
                f.Close();
            };

            f.Controls.AddRange(new Control[] { lblSty, cbSty, chkClk, chkCpu, chkRam, chkGpu, chkNet, chk24h, lblSpd, cbSpd, btnOk });
            f.ShowDialog(this);
        }
    }

    int SampleCpuPercent() {
        long idle, kernel, user;
        if (!GetSystemTimes(out idle, out kernel, out user)) return 0;
        if (prevKernel == 0 && prevUser == 0) {
            prevIdle = idle; prevKernel = kernel; prevUser = user;
            return 0;
        }
        long dIdle = idle - prevIdle;
        long dTotal = (kernel - prevKernel) + (user - prevUser);
        prevIdle = idle; prevKernel = kernel; prevUser = user;
        if (dTotal <= 0) return 0;
        int pct = (int)((dTotal - dIdle) * 100 / dTotal);
        return Math.Max(0, Math.Min(100, pct));
    }

    void SampleRam(out int pct, out string txt) {
        MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
        ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        if (GlobalMemoryStatusEx(ref ms) && ms.ullTotalPhys > 0) {
            pct = (int)ms.dwMemoryLoad;
            double totalG = ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            double usedG  = (ms.ullTotalPhys - ms.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
            txt = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.0}/{1:0}G", usedG, totalG);
        } else {
            pct = 0; txt = "0/0G";
        }
    }

    void SampleGpu(out int pct, out int temp) {
        pct = 0; temp = 0;
        if (!hasNvidiaSmi) return;
        try {
            ProcessStartInfo psi = new ProcessStartInfo("nvidia-smi.exe", "--query-gpu=utilization.gpu,temperature.gpu --format=csv,noheader,nounits");
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            using (Process p = Process.Start(psi)) {
                string outStr = p.StandardOutput.ReadLine();
                p.WaitForExit(350);
                if (!string.IsNullOrEmpty(outStr)) {
                    string[] pts = outStr.Split(',');
                    if (pts.Length >= 2) {
                        int.TryParse(pts[0].Trim(), out pct);
                        int.TryParse(pts[1].Trim(), out temp);
                    }
                }
            }
        } catch {
            hasNvidiaSmi = false;
        }
    }

    static string FmtRate(double bytesPerSec) {
        if (bytesPerSec >= 1024.0 * 1024.0)
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.0}M", bytesPerSec / (1024.0 * 1024.0));
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0}K", bytesPerSec / 1024.0);
    }

    void SampleNet(out string dn, out string up) {
        long rx = 0, tx = 0;
        try {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces()) {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPv4InterfaceStatistics st = ni.GetIPv4Statistics();
                rx += st.BytesReceived;
                tx += st.BytesSent;
            }
        } catch { }
        DateTime now = DateTime.UtcNow;
        if (prevNetTime == DateTime.MinValue) {
            prevNetRx = rx; prevNetTx = tx; prevNetTime = now;
            dn = "0K"; up = "0K";
            return;
        }
        double sec = (now - prevNetTime).TotalSeconds;
        if (sec < 0.1) sec = 0.1;
        dn = FmtRate(Math.Max(0, rx - prevNetRx) / sec);
        up = FmtRate(Math.Max(0, tx - prevNetTx) / sec);
        prevNetRx = rx; prevNetTx = tx; prevNetTime = now;
    }

    int SampleDiskPercent() {
        try {
            DriveInfo di = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
            if (di.IsReady && di.TotalSize > 0) {
                return (int)((di.TotalSize - di.AvailableFreeSpace) * 100L / di.TotalSize);
            }
        } catch { }
        return 0;
    }

    void SendMonitorSnapshot() {
        if (sp == IntPtr.Zero) return;
        DateTime now = DateTime.Now;
        string tStr = mon24h ? now.ToString("HH:mm:ss") : now.ToString("hh:mm tt");
        string dStr = now.ToString("dd/MM/yyyy");
        int cpu = (monMask & 2) != 0 ? SampleCpuPercent() : 0;
        int ram = 0; string ramTxt = "0/0G";
        if ((monMask & 4) != 0) SampleRam(out ram, out ramTxt);
        int gpu = 0, gpuTemp = 0;
        if ((monMask & 8) != 0) SampleGpu(out gpu, out gpuTemp);
        string dn = "0K", up = "0K";
        if ((monMask & 16) != 0) SampleNet(out dn, out up);
        int disk = SampleDiskPercent();

        string payload = string.Format("MON {0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}|{9}|{10}|{11}",
            monMask, tStr, dStr, cpu, ram, ramTxt, gpu, gpuTemp, dn, up, disk, monStyle);
        SerialWriteRaw(payload);
    }

    void MonitorLoop() {
        while (running) {
            if (displayMode == 1 && sp != IntPtr.Zero && !syncRunning) {
                SendMonitorSnapshot();
            }
            Thread.Sleep(monIntervalMs);
        }
    }

    void SerialLoop() {
        StringBuilder sb = new StringBuilder();
        byte[] buf = new byte[256];
        while (running) {
            if (forceReconnect) {
                forceReconnect = false;
                CloseCom();
            }
            if (sp == IntPtr.Zero) {
                string candidate = DetectActivePort(comPort);
                SetConnStatus(false, candidate);
                if (OpenCom(candidate)) {
                    if (!string.Equals(comPort, candidate, StringComparison.OrdinalIgnoreCase)) {
                        comPort = candidate;
                        SaveConfigToFile();
                        if (IsHandleCreated && !IsDisposed) {
                            try { BeginInvoke(new MethodInvoker(RefreshPortList)); } catch { }
                        }
                    }
                    SetConnStatus(true, comPort);
                    SetStatus("Đã kết nối mạch ESP32 trên cổng " + comPort);
                    Thread.Sleep(350);
                    for (int i = 0; i < MAX_BTNS; i++) btns[i].SentB64Hash = "";
                    syncRequested = true;
                } else {
                    Thread.Sleep(1200);
                    continue;
                }
            }

            if (syncRequested && !syncRunning) {
                syncRequested = false;
                bool full = forceFullIconSync;
                forceFullIconSync = false;
                syncRunning = true;
                ThreadPool.QueueUserWorkItem(delegate {
                    try {
                        lock (syncLock) {
                            SyncAllToBoard(full);
                        }
                    } finally {
                        syncRunning = false;
                    }
                });
            }

            uint n = 0;
            bool ok;
            lock (serialLock) {
                if (sp == IntPtr.Zero) continue;
                ok = ReadFile(sp, buf, (uint)buf.Length, out n, IntPtr.Zero);
            }
            if (!ok) {
                CloseCom();
                SetConnStatus(false, comPort);
                Thread.Sleep(800);
                continue;
            }
            if (n == 0) {
                Thread.Sleep(5);
                continue;
            }

            for (uint i = 0; i < n; i++) {
                char c = (char)buf[i];
                if (c == '\n') {
                    string line = sb.ToString().Trim();
                    sb.Length = 0;
                    if (line == "ACK") {
                        ackEvent.Set();
                    } else if (line == "READY") {
                        syncRequested = true;
                    } else if (line == "MODE 0") {
                        SetDisplayMode(0, false);
                    } else if (line == "MODE 1") {
                        SetDisplayMode(1, false);
                    } else if (line.StartsWith("KEY ")) {
                        int idx;
                        if (int.TryParse(line.Substring(4).Trim(), out idx)) {
                            TriggerButton(idx);
                        }
                    }
                } else if (c != '\r') {
                    if (sb.Length < 256) sb.Append(c);
                }
            }
        }
    }

    // ---- Action Execution & Focus Existing Window ----
    static void ForceWindowToFront(IntPtr hWnd) {
        if (hWnd == IntPtr.Zero) return;
        if (IsIconic(hWnd)) ShowWindow(hWnd, SW_RESTORE);
        else ShowWindow(hWnd, SW_SHOW);

        IntPtr fg = GetForegroundWindow();
        if (fg == hWnd) return;

        uint fgPid;
        uint fgThread = GetWindowThreadProcessId(fg, out fgPid);
        uint curThread = GetCurrentThreadId();
        bool attached = false;

        if (fgThread != 0 && fgThread != curThread) {
            attached = AttachThreadInput(curThread, fgThread, true);
        }

        keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYUP, UIntPtr.Zero);

        SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        BringWindowToTop(hWnd);
        SetForegroundWindow(hWnd);

        if (attached) {
            AttachThreadInput(curThread, fgThread, false);
        }
    }

    static string ExtractExecutablePath(string rawArg, out string argsOut) {
        argsOut = "";
        string target = Environment.ExpandEnvironmentVariables(rawArg.Trim());
        if (File.Exists(target) || Directory.Exists(target)) return target;

        if (target.StartsWith("\"")) {
            int endQ = target.IndexOf('"', 1);
            if (endQ > 1) {
                argsOut = target.Substring(endQ + 1).Trim();
                return target.Substring(1, endQ - 1);
            }
        }

        int exeIdx = target.IndexOf(".exe ", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0) {
            argsOut = target.Substring(exeIdx + 5).Trim();
            return target.Substring(0, exeIdx + 4);
        }

        int spc = target.IndexOf(' ');
        if (spc > 0 && !File.Exists(target)) {
            argsOut = target.Substring(spc + 1).Trim();
            return target.Substring(0, spc);
        }
        return target;
    }

    static IntPtr FindRunningAppWindow(string exePath) {
        string dummy;
        string resolved = ResolveShortcutTarget(exePath, out dummy);
        List<string> candidates = new List<string>();
        try {
            string p1 = Path.GetFileNameWithoutExtension(resolved);
            if (!string.IsNullOrEmpty(p1)) candidates.Add(p1);
            string p2 = Path.GetFileNameWithoutExtension(exePath);
            if (!string.IsNullOrEmpty(p2) && !candidates.Contains(p2)) candidates.Add(p2);
            if (p1 != null && p1.StartsWith("RiotClient", StringComparison.OrdinalIgnoreCase)) {
                candidates.Add("RiotClientUx");
                candidates.Add("Riot Client");
            }
        } catch { }
        if (candidates.Count == 0) return IntPtr.Zero;

        foreach (string procName in candidates) {
            try {
                Process[] procs = Process.GetProcessesByName(procName);
                foreach (Process p in procs) {
                    try {
                        if (p.MainWindowHandle != IntPtr.Zero && IsWindowVisible(p.MainWindowHandle))
                            return p.MainWindowHandle;
                    } catch { }
                }
            } catch { }
        }

        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr hWnd, IntPtr lParam) {
            if (!IsWindowVisible(hWnd)) return true;
            if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;
            if (GetWindowTextLength(hWnd) <= 0) return true;

            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid == 0) return true;
            try {
                Process p = Process.GetProcessById((int)pid);
                foreach (string procName in candidates) {
                    if (string.Equals(p.ProcessName, procName, StringComparison.OrdinalIgnoreCase)) {
                        found = hWnd;
                        return false;
                    }
                }
            } catch { }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    void TriggerButton(int n) {
        if (n < 0 || n >= MAX_BTNS) return;
        FlashTileUI(n);
        BtnConfig b = btns[n];
        string msg = string.Format("[{0}] Nút #{1} ({2}) -> {3}",
            DateTime.Now.ToString("HH:mm:ss"), n + 1, b.Label, b.Action);

        switch (b.Action) {
            case "app":
                if (!string.IsNullOrEmpty(b.Arg)) {
                    try {
                        string launchArgs;
                        string exePath = ExtractExecutablePath(b.Arg, out launchArgs);
                        IntPtr existingHwnd = FindRunningAppWindow(exePath);
                        if (existingHwnd != IntPtr.Zero) {
                            ForceWindowToFront(existingHwnd);
                            msg += " (Đã gọi cửa sổ đang mở lên trước)";
                        } else {
                            ProcessStartInfo psi = string.IsNullOrEmpty(launchArgs)
                                ? new ProcessStartInfo(exePath)
                                : new ProcessStartInfo(exePath, launchArgs);
                            psi.UseShellExecute = true;
                            Process.Start(psi);
                            msg += " (Đã mở mới)";
                        }
                    } catch (Exception ex) {
                        msg += " [Lỗi: " + ex.Message + "]";
                    }
                }
                break;

            case "url":
                if (!string.IsNullOrEmpty(b.Arg)) {
                    try {
                        ProcessStartInfo psi = new ProcessStartInfo(b.Arg);
                        psi.UseShellExecute = true;
                        Process.Start(psi);
                    } catch (Exception ex) {
                        msg += " [Lỗi: " + ex.Message + "]";
                    }
                }
                break;

            case "volup":     Tap(VK_VOLUME_UP); break;
            case "voldown":   Tap(VK_VOLUME_DOWN); break;
            case "volmute":   Tap(VK_VOLUME_MUTE); break;
            case "mediapp":   Tap(VK_MEDIA_PP); break;
            case "mediaprev": Tap(VK_MEDIA_PREV); break;
            case "medianext": Tap(VK_MEDIA_NEXT); break;
            case "hotkey":    Hotkey(b.Arg); break;
            case "monitor":   SetDisplayMode(1, true); break;
        }
        SetStatus(msg);
    }

    static void Tap(byte vk) {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KEYUP, UIntPtr.Zero);
    }

    static byte ResolveVk(string token) {
        string u = token.Trim().ToUpper();
        if (u.Length == 1 && ((u[0] >= 'A' && u[0] <= 'Z') || (u[0] >= '0' && u[0] <= '9')))
            return (byte)u[0];
        if (u.StartsWith("F") && u.Length <= 3) {
            int f;
            if (int.TryParse(u.Substring(1), out f) && f >= 1 && f <= 24)
                return (byte)(0x6F + f);
        }
        switch (u) {
            case "TAB": return 0x09;
            case "ENTER": case "RETURN": return 0x0D;
            case "ESC": case "ESCAPE": return 0x1B;
            case "SPACE": return 0x20;
            case "BACKSPACE": case "BKSP": return 0x08;
            case "DEL": case "DELETE": return 0x2E;
            case "INS": case "INSERT": return 0x2D;
            case "HOME": return 0x24;
            case "END": return 0x23;
            case "PGUP": case "PAGEUP": return 0x21;
            case "PGDN": case "PAGEDOWN": return 0x22;
            case "LEFT": return 0x25;
            case "UP": return 0x26;
            case "RIGHT": return 0x27;
            case "DOWN": return 0x28;
            case "PRTSC": case "PRINTSCREEN": return 0x2C;
        }
        return 0;
    }

    static void Hotkey(string spec) {
        if (string.IsNullOrEmpty(spec)) return;
        string[] parts = spec.Split('+');
        bool ctrl = false, shift = false, alt = false, win = false;
        byte key = 0;
        foreach (string p in parts) {
            string s = p.Trim().ToLower();
            if (s == "ctrl" || s == "control") ctrl = true;
            else if (s == "shift") shift = true;
            else if (s == "alt") alt = true;
            else if (s == "win" || s == "windows" || s == "meta") win = true;
            else {
                byte k = ResolveVk(p);
                if (k != 0) key = k;
            }
        }
        if (key == 0 && !ctrl && !shift && !alt && !win) return;
        if (ctrl)  keybd_event(0x11, 0, 0, UIntPtr.Zero);
        if (shift) keybd_event(0x10, 0, 0, UIntPtr.Zero);
        if (alt)   keybd_event(0x12, 0, 0, UIntPtr.Zero);
        if (win)   keybd_event(0x5B, 0, 0, UIntPtr.Zero);
        if (key != 0) {
            keybd_event(key, 0, 0, UIntPtr.Zero);
            keybd_event(key, 0, KEYUP, UIntPtr.Zero);
        }
        if (win)   keybd_event(0x5B, 0, KEYUP, UIntPtr.Zero);
        if (alt)   keybd_event(0x12, 0, KEYUP, UIntPtr.Zero);
        if (shift) keybd_event(0x10, 0, KEYUP, UIntPtr.Zero);
        if (ctrl)  keybd_event(0x11, 0, KEYUP, UIntPtr.Zero);
    }

    [STAThread]
    static void Main() {
        try {
            int curId = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcessesByName("deck")) {
                if (p.Id != curId) {
                    try {
                        p.Kill();
                        p.WaitForExit(1500);
                    } catch { }
                }
            }
        } catch { }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new DeckForm());
    }
}
