using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AntigravitySidebar
{
    internal sealed class ProjectEntry
    {
        public string Label;
        public string Query;
        public string ConversationId;
        public string ProjectId;
        public string ProjectName;
        public string ActiveConvTitle;
        public bool IsProjectSearch; // true => project-scoped target (p: prefix), false => conversation/auto target
        public bool IsProjectGroup;  // true => represents a project workspace group rather than a single pinned chat
        public bool IsRunning;

        public string BuildHoverTip()
        {
            string lb = Label ?? string.Empty;
            string ct = ActiveConvTitle ?? string.Empty;
            string pn = ProjectName ?? string.Empty;
            if (ct.Length > 0 && !ct.Equals(lb, StringComparison.OrdinalIgnoreCase))
            {
                if (pn.Length > 0 &&
                    !pn.Equals(lb, StringComparison.OrdinalIgnoreCase) &&
                    !pn.Equals(ct, StringComparison.OrdinalIgnoreCase))
                {
                    return lb + " (" + pn + " · " + ct + ")";
                }
                return lb + " · " + ct;
            }
            return lb;
        }
    }

    internal sealed class ActiveRouteInfo
    {
        public IntPtr Hwnd;
        public string ConversationId;
        public string ProjectId;
        public string ConversationTitle;
        public string ProjectName;
        public string WindowTitle;
    }

    internal static class Program
    {
        private const string WATCHER_MUTEX_NAME = @"Local\AntigravitySidebarDaemonMutex_v6";
        private const string TOGGLE_EVENT_NAME = @"Local\AntigravitySidebarToggleEvent_v6";
        private const string EXIT_EVENT_NAME = @"Local\AntigravitySidebarExitEvent_v6";

        // Ultra-fast entry point: ONLY touches mscorlib (ZERO WinForms / System.Drawing load on F11 trigger!)
        // When warm standby daemon is running, F11 signals the event and exits in ~25ms instead of ~150ms!
        [STAThread]
        private static void Main(string[] args)
        {
            bool wantExit = false;
            bool wantStandby = false;
            if (args != null && args.Length > 0)
            {
                string a0 = args[0];
                wantExit = a0.Equals("--exit", StringComparison.OrdinalIgnoreCase) || a0.Equals("-exit", StringComparison.OrdinalIgnoreCase);
                wantStandby = a0.Equals("--standby", StringComparison.OrdinalIgnoreCase) || a0.Equals("-standby", StringComparison.OrdinalIgnoreCase);
            }

            if (wantExit)
            {
                EventWaitHandle exitEv;
                if (EventWaitHandle.TryOpenExisting(EXIT_EVENT_NAME, out exitEv))
                {
                    exitEv.Set();
                    exitEv.Dispose();
                }
                return;
            }

            EventWaitHandle toggleEv;
            if (EventWaitHandle.TryOpenExisting(TOGGLE_EVENT_NAME, out toggleEv))
            {
                if (!wantStandby) toggleEv.Set();
                toggleEv.Dispose();
                return;
            }

            RunDaemonHost(wantStandby);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunDaemonHost(bool startHidden)
        {
            Native.InitDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool isPrimary;
            using (var mutex = new Mutex(true, WATCHER_MUTEX_NAME, out isPrimary))
            {
                if (!isPrimary)
                {
                    if (!startHidden)
                    {
                        EventWaitHandle ev;
                        if (EventWaitHandle.TryOpenExisting(TOGGLE_EVENT_NAME, out ev))
                        {
                            ev.Set();
                            ev.Dispose();
                        }
                    }
                    return;
                }

                using (var toggleEvent = new EventWaitHandle(false, EventResetMode.AutoReset, TOGGLE_EVENT_NAME))
                using (var exitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, EXIT_EVENT_NAME))
                using (var daemon = new SidebarDaemon(toggleEvent, exitEvent, startHidden))
                {
                    daemon.Run();
                }
            }
        }
    }

    // --- All Win32 / DWM / GDI P/Invokes & Config (kept separate from Main so trigger path stays pure mscorlib) ---
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WINDOWPLACEMENT
        {
            public int length;
            public int flags;
            public int showCmd;
            public POINT ptMinPosition;
            public POINT ptMaxPosition;
            public RECT rcNormalPosition;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        internal struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL, wParamH;
        }

        internal class SavedState
        {
            public long LastHwnd;
            public long PrevFg;
            public bool HasPlacement;
            public bool WasMaximized;
            public RECT NormalRect;
            public bool HasBorders;
            public int BorderL, BorderT, BorderR, BorderB;
        }

        internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        internal delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
        internal delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
        [DllImport("user32.dll")] internal static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] internal static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")] internal static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, uint dwFlags);
        [DllImport("user32.dll")] internal static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleBitmap(IntPtr hDC, int nWidth, int nHeight);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);
        [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr hObject);
        [DllImport("gdi32.dll")] internal static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);
        [DllImport("user32.dll")] internal static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
        [DllImport("dwmapi.dll")] internal static extern int DwmFlush();
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] internal static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);
        [DllImport("user32.dll")] internal static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);
        [DllImport("user32.dll")] internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] internal static extern IntPtr BeginDeferWindowPos(int nNumWindows);
        [DllImport("user32.dll")] internal static extern IntPtr DeferWindowPos(IntPtr hWinPosInfo, IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] internal static extern bool EndDeferWindowPos(IntPtr hWinPosInfo);
        [DllImport("user32.dll")] internal static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
        [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hWinEventHook);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool PostThreadMessage(uint idThread, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int dwProcessId);
        [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] internal static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")] internal static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
        [DllImport("user32.dll")] internal static extern bool GetCursorPos(out POINT lpPoint);
        [DllImport("user32.dll")] internal static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
        [DllImport("user32.dll")] internal static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
        [DllImport("shcore.dll")] internal static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
        [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
        [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int pquns);
        [DllImport("user32.dll")] internal static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
        [DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint uPeriod);

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);
        internal static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        internal static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        internal static readonly IntPtr HWND_TOP = IntPtr.Zero;

        internal const uint SWP_NOSIZE = 0x0001;
        internal const uint SWP_NOMOVE = 0x0002;
        internal const uint SWP_NOZORDER = 0x0004;
        internal const uint SWP_NOACTIVATE = 0x0010;
        internal const uint SWP_SHOWWINDOW = 0x0040;
        internal const uint SWP_HIDEWINDOW = 0x0080;

        internal const int SW_HIDE = 0;
        internal const int SW_SHOWNORMAL = 1;
        internal const int SW_SHOWMINIMIZED = 2;
        internal const int SW_SHOWMAXIMIZED = 3;
        internal const int SW_MINIMIZE = 6;
        internal const int WPF_RESTORETOMAXIMIZED = 0x0002;

        internal const int SRCCOPY = 0x00CC0020;

        internal const int GWL_STYLE = -16;
        internal const int GWL_EXSTYLE = -20;
        internal const int WS_MAXIMIZEBOX = 0x00010000;
        internal const int WS_MINIMIZEBOX = 0x00020000;
        internal const int WS_THICKFRAME = 0x00040000;
        internal const int WS_EX_TOOLWINDOW = 0x00000080;
        internal const int WS_EX_TOPMOST = 0x00000008;
        internal const int WS_EX_TRANSPARENT = 0x00000020;
        internal const int WS_EX_LAYERED = 0x00080000;
        internal const int WS_EX_NOACTIVATE = 0x08000000;
        internal const uint LWA_ALPHA = 0x00000002;
        internal const uint ULW_ALPHA = 0x00000002;
        internal const uint ULW_OPAQUE = 0x00000004;
        internal const uint PW_RENDERFULLCONTENT = 0x00000002;
        internal const byte AC_SRC_OVER = 0x00;
        internal const byte AC_SRC_ALPHA = 0x01;

        internal const int WM_QUIT = 0x0012;
        internal const int WM_HOTKEY = 0x0312;
        internal const int WM_APP_TOGGLE = 0x8001;
        internal const int WH_MOUSE_LL = 14;
        internal const int WM_XBUTTONDOWN = 0x020B;
        internal const int WM_XBUTTONUP = 0x020C;
        internal const uint MOD_ALT = 0x0001;
        internal const uint MOD_CONTROL = 0x0002;
        internal const uint MOD_SHIFT = 0x0004;
        internal const uint MOD_WIN = 0x0008;
        internal const uint MOD_NOREPEAT = 0x4000;

        internal const uint GW_HWNDPREV = 3;
        internal const uint GW_OWNER = 4;
        internal const uint GA_ROOTOWNER = 3;
        internal const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        internal const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        internal const uint EVENT_SYSTEM_CAPTURESTART = 0x0008;
        internal const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
        internal const uint EVENT_OBJECT_CREATE = 0x8000;
        internal const uint EVENT_OBJECT_SHOW = 0x8002;
        internal const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        internal const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
        internal const int OBJID_WINDOW = 0;
        internal const uint MONITOR_DEFAULTTONEAREST = 2;

        internal const int DWMWA_NCRENDERING_POLICY = 2;
        internal const int DWMNCRP_DISABLED = 1;
        internal const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        internal const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        internal const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        internal const int DWMWCP_ROUND = 2;
        internal const int DWMWA_BORDER_COLOR = 34;
        internal const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);
        internal const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        // Configurable parameters (loaded from config.ini)
        internal static int WidthPercent = 35;
        internal static int MinWidthDip = 512;
        internal static int MaxWidthDip = 640;
        internal static int MarginDip = 10;
        internal static int BarHeightDip = 35;
        internal static int OverlapDip = 9;
        internal static bool ShowTopBar = true;
        internal static bool AutoSyncTopProjects = true; // true => auto top-N Antigravity projects, false => manual projects.txt
        internal static int AutoProjectCount = 5;        // default top 5 Antigravity projects
        internal static bool TopMost = true;
        internal static bool ResidentMode = true; // Warm standby (~4-6MB RAM, 0% CPU) for near-instant F11 response!
        internal static int AnimateMs = 105;
        internal static int SettleMs = 175;        // Used when shrinking fresh from wide desktop so left panel finishes collapsing off-screen!
        internal static int SwitchCtrlKMs = 40;
        internal static int SwitchFilterMs = 65;
        internal static int SwitchAfterMs = 140;  // Max fallback cap; EVENT_OBJECT_NAMECHANGE usually wakes far earlier!
        internal static bool HideOnFocusLost = true;
        internal static string HotkeySpec = "Ctrl+Alt+Space"; // Direct kernel hotkey (<1ms, works great for mouse side button!)
        internal static int MouseSideButton = 2; // 0=None, 1=Back(XBUTTON1), 2=Forward(XBUTTON2)
        internal static bool PauseMouseInFullscreenGame = true; // Pass mouse side button straight through to fullscreen games!
        internal static volatile bool IgnoreWhenDesktopForeground = true; // Do not shrink into sidebar when Desktop Antigravity is already the foreground window!

        internal static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        internal static readonly string ConfigFile = Path.Combine(BaseDir, "config.ini");
        internal static readonly string ProjectsFile = Path.Combine(BaseDir, "projects.txt");
        private static readonly string StateFile = Path.Combine(BaseDir, "state.ini");
        internal static readonly string AntigravitySummariesProtoFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            @".gemini\antigravity\agyhub_summaries_proto.pb");
        internal static readonly string AntigravityProjectsConfigDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            @".gemini\config\projects");

        internal static void InitDpiAwareness()
        {
            try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
        }

        internal static void SetImmersiveDarkMode(IntPtr hwnd, bool dark)
        {
            try
            {
                int val = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
            }
            catch { }
        }

        internal static void TrimIdleMemory()
        {
            try { SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); } catch { }
        }

        internal static Color GetUnifiedBorderColor(bool light)
        {
            return light ? Color.FromArgb(196, 199, 206) : Color.FromArgb(68, 72, 82);
        }

        internal static void SetWindowBorderColor(IntPtr hwnd, Color? color)
        {
            try
            {
                int val = color.HasValue
                    ? (color.Value.R | (color.Value.G << 8) | (color.Value.B << 16))
                    : DWMWA_COLOR_DEFAULT;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref val, sizeof(int));
            }
            catch { }
        }

        internal static void DisableDwmNcRendering(IntPtr hwnd)
        {
            try
            {
                int val = DWMNCRP_DISABLED;
                DwmSetWindowAttribute(hwnd, DWMWA_NCRENDERING_POLICY, ref val, sizeof(int));
            }
            catch { }
        }

        internal static void LoadConfig()
        {
            if (!File.Exists(ConfigFile)) return;
            try
            {
                foreach (string rawLine in File.ReadAllLines(ConfigFile, Encoding.UTF8))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    int iv;
                    if (k == "widthpercent" && int.TryParse(v, out iv)) WidthPercent = Math.Max(25, Math.Min(68, iv));
                    else if (k == "minwidthdip" && int.TryParse(v, out iv)) MinWidthDip = Math.Max(360, Math.Min(1100, iv));
                    else if (k == "maxwidthdip" && int.TryParse(v, out iv)) MaxWidthDip = Math.Max(420, Math.Min(1400, iv));
                    else if (k == "margindip" && int.TryParse(v, out iv)) MarginDip = Math.Max(0, Math.Min(40, iv));
                    else if (k == "barheightdip" && int.TryParse(v, out iv)) BarHeightDip = Math.Max(28, Math.Min(48, iv));
                    else if (k == "overlapdip" && int.TryParse(v, out iv)) OverlapDip = Math.Max(0, Math.Min(13, iv));
                    else if (k == "showtopbar") ShowTopBar = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "projectsource")
                    {
                        string lv = v.ToLowerInvariant();
                        AutoSyncTopProjects = !(lv == "manual" || lv == "file" || lv == "custom" || lv == "projects.txt" || lv == "0");
                    }
                    else if (k == "autoprojectcount" && int.TryParse(v, out iv)) AutoProjectCount = Math.Max(1, Math.Min(10, iv));
                    else if (k == "topmost") TopMost = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "residentmode") ResidentMode = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "animatems" && int.TryParse(v, out iv)) AnimateMs = Math.Max(0, Math.Min(400, iv));
                    else if (k == "settlems" && int.TryParse(v, out iv)) SettleMs = Math.Max(0, Math.Min(500, iv));
                    else if (k == "switchctrlkms" && int.TryParse(v, out iv)) SwitchCtrlKMs = Math.Max(15, Math.Min(200, iv));
                    else if (k == "switchfilterms" && int.TryParse(v, out iv)) SwitchFilterMs = Math.Max(25, Math.Min(300, iv));
                    else if (k == "switchafterms" && int.TryParse(v, out iv)) SwitchAfterMs = Math.Max(25, Math.Min(300, iv));
                    else if (k == "hideonfocuslost") HideOnFocusLost = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "hotkey") HotkeySpec = v;
                    else if (k == "mousesidebutton")
                    {
                        string lv = v.ToLowerInvariant();
                        if (lv == "forward" || lv == "xbutton2" || lv == "2") MouseSideButton = 2;
                        else if (lv == "back" || lv == "xbutton1" || lv == "1") MouseSideButton = 1;
                        else MouseSideButton = 0;
                    }
                    else if (k == "pausemouseinfullscreengame")
                    {
                        PauseMouseInFullscreenGame = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    }
                    else if (k == "ignorewhendesktopforeground")
                    {
                        IgnoreWhenDesktopForeground = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
            catch { }
        }

        internal static void SaveConfigValues(Dictionary<string, string> updates)
        {
            if (updates == null || updates.Count == 0) return;
            var remaining = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in updates)
                remaining[kv.Key] = kv.Value;

            var outLines = new List<string>();
            if (File.Exists(ConfigFile))
            {
                string[] lines = File.ReadAllLines(ConfigFile, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string raw = lines[i];
                    string trimmed = raw.Trim();
                    if (trimmed.Length > 0 && !trimmed.StartsWith("#") && !trimmed.StartsWith(";"))
                    {
                        int eq = trimmed.IndexOf('=');
                        if (eq > 0)
                        {
                            string key = trimmed.Substring(0, eq).Trim();
                            string newVal;
                            if (remaining.TryGetValue(key, out newVal))
                            {
                                outLines.Add(key + "=" + newVal);
                                remaining.Remove(key);
                                continue;
                            }
                        }
                    }
                    outLines.Add(raw);
                }
            }

            if (remaining.Count > 0)
            {
                foreach (var kv in remaining)
                {
                    if (kv.Key.Equals("ProjectSource", StringComparison.OrdinalIgnoreCase))
                        outLines.Add("# 顶部项目栏来源（Auto=自动同步 Antigravity 靠前项目，Manual=使用自定义 projects.txt）");
                    else if (kv.Key.Equals("AutoProjectCount", StringComparison.OrdinalIgnoreCase))
                        outLines.Add("# 自动同步模式下显示的靠前项目数量（默认 5，范围 1~10）");
                    outLines.Add(kv.Key + "=" + kv.Value);
                }
            }

            File.WriteAllLines(ConfigFile, outLines.ToArray(), new UTF8Encoding(false));
        }

        internal static bool ParseHotkey(string spec, out uint modifiers, out uint vk)
        {
            modifiers = MOD_NOREPEAT;
            vk = 0;
            if (string.IsNullOrWhiteSpace(spec)) return false;
            string s = spec.Trim();
            if (s.Equals("none", StringComparison.OrdinalIgnoreCase) || s.Equals("off", StringComparison.OrdinalIgnoreCase))
                return false;

            string[] parts = s.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in parts)
            {
                string tok = raw.Trim();
                string low = tok.ToLowerInvariant();
                if (low == "ctrl" || low == "control") modifiers |= MOD_CONTROL;
                else if (low == "alt") modifiers |= MOD_ALT;
                else if (low == "shift") modifiers |= MOD_SHIFT;
                else if (low == "win" || low == "windows") modifiers |= MOD_WIN;
                else if (low == "space") vk = 0x20;
                else if (low == "~" || low == "`" || low == "tilde" || low == "oem3") vk = 0xC0;
                else if (low == "tab") vk = 0x09;
                else if (low == "ins" || low == "insert") vk = 0x2D;
                else if (low == "del" || low == "delete") vk = 0x2E;
                else if (low == "home") vk = 0x24;
                else if (low == "end") vk = 0x23;
                else if (low == "pgup" || low == "pageup") vk = 0x21;
                else if (low == "pgdn" || low == "pagedown") vk = 0x22;
                else if (low == "pause") vk = 0x13;
                else if (low == "prtsc" || low == "printscreen") vk = 0x2C;
                else if (low == "up") vk = 0x26;
                else if (low == "down") vk = 0x28;
                else if (low == "left") vk = 0x25;
                else if (low == "right") vk = 0x27;
                else if (low == "-" || low == "minus" || low == "oemminus") vk = 0xBD;
                else if (low == "=" || low == "equals" || low == "oemplus") vk = 0xBB;
                else if (low == "[" || low == "oem4") vk = 0xDB;
                else if (low == "]" || low == "oem6") vk = 0xDD;
                else if (low == "\\" || low == "oem5") vk = 0xDC;
                else if (low == ";" || low == "oem1") vk = 0xBA;
                else if (low == "'" || low == "oem7") vk = 0xDE;
                else if (low == "," || low == "comma" || low == "oemcomma") vk = 0xBC;
                else if (low == "." || low == "period" || low == "oemperiod") vk = 0xBE;
                else if (low == "/" || low == "slash" || low == "oem2") vk = 0xBF;
                else if (low.StartsWith("num") && low.Length == 4 && low[3] >= '0' && low[3] <= '9')
                {
                    vk = (uint)(0x60 + (low[3] - '0'));
                }
                else if (low.StartsWith("f") && low.Length >= 2 && low.Length <= 3)
                {
                    int fn;
                    if (int.TryParse(low.Substring(1), out fn) && fn >= 1 && fn <= 24)
                        vk = (uint)(0x70 + fn - 1);
                }
                else if (tok.Length == 1)
                {
                    char c = char.ToUpperInvariant(tok[0]);
                    if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                        vk = (uint)c;
                }
            }
            return vk != 0;
        }

        internal static string VkToHotkeyToken(uint vk)
        {
            if (vk >= 'A' && vk <= 'Z') return ((char)vk).ToString();
            if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);
            if (vk >= 0x60 && vk <= 0x69) return "Num" + (vk - 0x60);
            switch (vk)
            {
                case 0x20: return "Space";
                case 0xC0: return "`";
                case 0x09: return "Tab";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "PageUp";
                case 0x22: return "PageDown";
                case 0x13: return "Pause";
                case 0x2C: return "PrintScreen";
                case 0x26: return "Up";
                case 0x28: return "Down";
                case 0x25: return "Left";
                case 0x27: return "Right";
                case 0xBD: return "-";
                case 0xBB: return "=";
                case 0xDB: return "[";
                case 0xDD: return "]";
                case 0xDC: return "\\";
                case 0xBA: return ";";
                case 0xDE: return "'";
                case 0xBC: return ",";
                case 0xBE: return ".";
                case 0xBF: return "/";
                default: return string.Empty;
            }
        }

        internal static string FormatHotkey(uint modifiers, uint vk)
        {
            string keyTok = VkToHotkeyToken(vk);
            if (string.IsNullOrEmpty(keyTok)) return string.Empty;
            var parts = new List<string>(5);
            if ((modifiers & MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((modifiers & MOD_ALT) != 0) parts.Add("Alt");
            if ((modifiers & MOD_SHIFT) != 0) parts.Add("Shift");
            if ((modifiers & MOD_WIN) != 0) parts.Add("Win");
            parts.Add(keyTok);
            return string.Join("+", parts.ToArray());
        }

        internal static bool TryBuildHotkeyFromKeyEvent(Keys keyCode, bool ctrl, bool alt, bool shift, bool win, out string spec, out string errorMsg)
        {
            spec = string.Empty;
            errorMsg = string.Empty;

            // Ignore bare modifier presses while user is holding them down
            if (keyCode == Keys.ControlKey || keyCode == Keys.LControlKey || keyCode == Keys.RControlKey ||
                keyCode == Keys.Menu || keyCode == Keys.LMenu || keyCode == Keys.RMenu ||
                keyCode == Keys.ShiftKey || keyCode == Keys.LShiftKey || keyCode == Keys.RShiftKey ||
                keyCode == Keys.LWin || keyCode == Keys.RWin || keyCode == Keys.None)
            {
                return false;
            }

            uint vk = (uint)keyCode;
            string token = VkToHotkeyToken(vk);
            if (string.IsNullOrEmpty(token))
            {
                errorMsg = "不支持该按键，请改用字母、数字、空格、功能键 (F1~F24) 或常用符号键。";
                return false;
            }

            bool isFunctionKey = (vk >= 0x70 && vk <= 0x87);
            if (!isFunctionKey && !ctrl && !alt && !win)
            {
                errorMsg = "普通按键需配合 Ctrl、Alt 或 Win 使用（功能键 F1~F24 可单独设置）。";
                return false;
            }

            uint mods = 0;
            if (ctrl) mods |= MOD_CONTROL;
            if (alt) mods |= MOD_ALT;
            if (shift) mods |= MOD_SHIFT;
            if (win) mods |= MOD_WIN;

            spec = FormatHotkey(mods, vk);
            return !string.IsNullOrEmpty(spec);
        }

        internal static string MouseSideButtonToConfigValue(int btn)
        {
            if (btn == 2) return "Forward";
            if (btn == 1) return "Back";
            return "None";
        }

        private sealed class AutoConvSummary
        {
            public string ConversationId;
            public string Title;
            public string ProjectId;
            public string ProjectName;
            public string WorkspaceFolderName;
            public bool HasProject;
            public bool IsRunning;
            public bool IsArchived;
            public long LastModifiedSec;
            public long LastModifiedNano;
        }

        private static readonly object ProjectMetaCacheLock = new object();
        private static Dictionary<string, string> CachedProjectNamesById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static DateTime CachedProjectsDirWriteUtc = DateTime.MinValue;
        private static int CachedProjectsFileCount = -1;

        private static Dictionary<string, string> GetProjectNamesById()
        {
            lock (ProjectMetaCacheLock)
            {
                try
                {
                    if (!Directory.Exists(AntigravityProjectsConfigDir))
                        return CachedProjectNamesById;

                    DateTime dirWrite = Directory.GetLastWriteTimeUtc(AntigravityProjectsConfigDir);
                    string[] files = Directory.GetFiles(AntigravityProjectsConfigDir, "*.json");
                    if (CachedProjectsFileCount == files.Length && dirWrite == CachedProjectsDirWriteUtc && CachedProjectNamesById.Count > 0)
                        return CachedProjectNamesById;

                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length; i++)
                    {
                        try
                        {
                            string path = files[i];
                            string fallbackId = Path.GetFileNameWithoutExtension(path);
                            byte[] raw = ReadFileBytesShared(path);
                            if (raw == null || raw.Length == 0) continue;
                            string json = Encoding.UTF8.GetString(raw);
                            string id = ExtractJsonStringField(json, "id");
                            string name = ExtractJsonStringField(json, "name");
                            if (string.IsNullOrEmpty(id)) id = fallbackId;
                            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                                map[id.Trim()] = name.Trim();
                        }
                        catch { }
                    }

                    CachedProjectNamesById = map;
                    CachedProjectsDirWriteUtc = dirWrite;
                    CachedProjectsFileCount = files.Length;
                }
                catch { }
                return CachedProjectNamesById;
            }
        }

        private static string ExtractJsonStringField(string json, string fieldName)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(fieldName)) return string.Empty;
            string token = "\"" + fieldName + "\"";
            int idx = 0;
            while (idx < json.Length)
            {
                int hit = json.IndexOf(token, idx, StringComparison.OrdinalIgnoreCase);
                if (hit < 0) return string.Empty;
                int p = hit + token.Length;
                while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
                if (p < json.Length && json[p] == ':')
                {
                    p++;
                    while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
                    if (p < json.Length && json[p] == '"')
                    {
                        p++;
                        var sb = new StringBuilder(64);
                        while (p < json.Length)
                        {
                            char c = json[p++];
                            if (c == '"') return sb.ToString();
                            if (c == '\\' && p < json.Length)
                            {
                                char esc = json[p++];
                                if (esc == '"' || esc == '\\' || esc == '/') sb.Append(esc);
                                else if (esc == 'n') sb.Append('\n');
                                else if (esc == 'r') sb.Append('\r');
                                else if (esc == 't') sb.Append('\t');
                                else if (esc == 'u' && p + 4 <= json.Length)
                                {
                                    int hex;
                                    if (int.TryParse(json.Substring(p, 4), System.Globalization.NumberStyles.HexNumber, null, out hex))
                                    {
                                        sb.Append((char)hex);
                                        p += 4;
                                    }
                                }
                            }
                            else
                            {
                                sb.Append(c);
                            }
                        }
                    }
                }
                idx = hit + token.Length;
            }
            return string.Empty;
        }

        private static string ExtractFolderNameFromUri(string rawUri)
        {
            if (string.IsNullOrEmpty(rawUri)) return string.Empty;
            try
            {
                string decoded = Uri.UnescapeDataString(rawUri).Trim();
                int q = decoded.IndexOfAny(new[] { '?', '#' });
                if (q >= 0) decoded = decoded.Substring(0, q);
                decoded = decoded.TrimEnd('/', '\\');
                int slash = decoded.LastIndexOfAny(new[] { '/', '\\' });
                if (slash >= 0 && slash + 1 < decoded.Length)
                {
                    string seg = decoded.Substring(slash + 1).Trim();
                    if (seg.Length > 0 && !seg.EndsWith(":", StringComparison.Ordinal))
                        return seg;
                }
            }
            catch { }
            return string.Empty;
        }

        internal static bool GetAutoProjectsFileStamp(out DateTime lastWriteUtc, out long length)
        {
            lastWriteUtc = DateTime.MinValue;
            length = -1;
            try
            {
                if (!File.Exists(AntigravitySummariesProtoFile)) return false;
                var fi = new FileInfo(AntigravitySummariesProtoFile);
                lastWriteUtc = fi.LastWriteTimeUtc;
                length = fi.Length;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static List<ProjectEntry> LoadEffectiveProjects()
        {
            List<AutoConvSummary> summaries = LoadParsedSummariesSorted();
            if (AutoSyncTopProjects)
            {
                var autoList = BuildAutoTopProjects(summaries, AutoProjectCount);
                if (autoList.Count > 0)
                    return autoList;
            }
            List<ProjectEntry> manual = LoadProjects();
            EnrichManualProjects(manual, summaries);
            return manual;
        }

        internal static bool AreProjectListsEqual(List<ProjectEntry> a, List<ProjectEntry> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Label, b[i].Label, StringComparison.Ordinal) ||
                    !string.Equals(a[i].Query, b[i].Query, StringComparison.Ordinal) ||
                    !string.Equals(a[i].ProjectName, b[i].ProjectName, StringComparison.Ordinal) ||
                    !string.Equals(a[i].ActiveConvTitle, b[i].ActiveConvTitle, StringComparison.Ordinal) ||
                    a[i].IsProjectSearch != b[i].IsProjectSearch ||
                    a[i].IsProjectGroup != b[i].IsProjectGroup)
                    return false;
            }
            return true;
        }

        internal static bool AreProjectListsRoutingEqual(List<ProjectEntry> a, List<ProjectEntry> b)
        {
            if (!AreProjectListsEqual(a, b)) return false;
            if (a == null || b == null) return true;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].ConversationId, b[i].ConversationId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(a[i].ProjectId, b[i].ProjectId, StringComparison.OrdinalIgnoreCase) ||
                    a[i].IsRunning != b[i].IsRunning)
                    return false;
            }
            return true;
        }

        // Pure zero-dependency protobuf reader for Antigravity's agyhub_summaries_proto.pb (Running first, then recent activity)
        private static List<AutoConvSummary> LoadParsedSummariesSorted()
        {
            var summaries = new List<AutoConvSummary>();
            byte[] buf = ReadFileBytesShared(AntigravitySummariesProtoFile);
            if (buf == null || buf.Length == 0) return summaries;

            Dictionary<string, string> projectNames = GetProjectNamesById();
            try
            {
                int pos = 0;
                int end = buf.Length;
                while (pos < end)
                {
                    ulong tag;
                    if (!TryReadVarint(buf, ref pos, end, out tag)) break;
                    int fieldNum = (int)(tag >> 3);
                    int wireType = (int)(tag & 7);
                    if (fieldNum == 1 && wireType == 2)
                    {
                        ulong len;
                        if (!TryReadVarint(buf, ref pos, end, out len)) break;
                        int entryEnd = pos + (int)len;
                        if (entryEnd < pos || entryEnd > end) break;
                        AutoConvSummary item = ParseSummaryMapEntry(buf, pos, entryEnd, projectNames);
                        if (item != null && !item.IsArchived)
                            summaries.Add(item);
                        pos = entryEnd;
                    }
                    else
                    {
                        if (!SkipProtoField(buf, ref pos, end, wireType)) break;
                    }
                }
            }
            catch { }

            summaries.Sort(delegate(AutoConvSummary x, AutoConvSummary y)
            {
                if (x.IsRunning != y.IsRunning) return x.IsRunning ? -1 : 1;
                int cmp = y.LastModifiedSec.CompareTo(x.LastModifiedSec);
                if (cmp != 0) return cmp;
                return y.LastModifiedNano.CompareTo(x.LastModifiedNano);
            });
            return summaries;
        }

        private static List<ProjectEntry> BuildAutoTopProjects(List<AutoConvSummary> summaries, int maxCount)
        {
            var result = new List<ProjectEntry>();
            if (maxCount <= 0 || summaries == null || summaries.Count == 0) return result;

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < summaries.Count && result.Count < maxCount; i++)
            {
                AutoConvSummary s = summaries[i];
                if (s == null || string.IsNullOrEmpty(s.Title)) continue;

                if (s.HasProject)
                {
                    string projKey = !string.IsNullOrEmpty(s.ProjectId) ? ("p:" + s.ProjectId) : ("w:" + s.ProjectName);
                    if (!seenKeys.Add(projKey)) continue;

                    string displayLabel = !string.IsNullOrEmpty(s.ProjectName) ? s.ProjectName : s.Title;
                    seenLabels.Add(displayLabel);
                    result.Add(new ProjectEntry
                    {
                        Label = displayLabel,
                        Query = s.Title,
                        ConversationId = s.ConversationId ?? string.Empty,
                        ProjectId = s.ProjectId ?? string.Empty,
                        ProjectName = s.ProjectName ?? string.Empty,
                        ActiveConvTitle = s.Title,
                        IsProjectSearch = false,
                        IsProjectGroup = true,
                        IsRunning = s.IsRunning
                    });
                }
                else
                {
                    string convKey = !string.IsNullOrEmpty(s.ConversationId) ? ("c:" + s.ConversationId) : ("t:" + s.Title);
                    if (!seenKeys.Add(convKey) || !seenLabels.Add(s.Title)) continue;

                    result.Add(new ProjectEntry
                    {
                        Label = s.Title,
                        Query = s.Title,
                        ConversationId = s.ConversationId ?? string.Empty,
                        ProjectId = string.Empty,
                        ProjectName = string.Empty,
                        ActiveConvTitle = s.Title,
                        IsProjectSearch = false,
                        IsProjectGroup = false,
                        IsRunning = s.IsRunning
                    });
                }
            }
            return result;
        }

        private static void EnrichManualProjects(List<ProjectEntry> entries, List<AutoConvSummary> summaries)
        {
            if (entries == null || entries.Count == 0 || summaries == null || summaries.Count == 0) return;

            for (int i = 0; i < entries.Count; i++)
            {
                ProjectEntry e = entries[i];
                if (e == null) continue;
                string q = (e.Query ?? string.Empty).Trim();
                string lb = (e.Label ?? string.Empty).Trim();
                if (q.Length == 0 && lb.Length == 0) continue;

                AutoConvSummary best = null;
                int bestTier = int.MaxValue;
                bool matchedViaProject = e.IsProjectSearch;

                for (int j = 0; j < summaries.Count; j++)
                {
                    AutoConvSummary s = summaries[j];
                    string pn = s.ProjectName ?? string.Empty;
                    string wf = s.WorkspaceFolderName ?? string.Empty;
                    string ct = s.Title ?? string.Empty;

                    int tier = int.MaxValue;
                    bool viaProj = e.IsProjectSearch;

                    if (e.IsProjectSearch)
                    {
                        if (EqualsIgnoreCase(pn, q) || EqualsIgnoreCase(wf, q))
                            tier = 1;
                        else if (ContainsEither(pn, q) || ContainsEither(wf, q))
                            tier = 2;
                        else if (lb.Length >= 2 && (ContainsEither(pn, lb) || ContainsEither(wf, lb)))
                            tier = 3;
                    }
                    else
                    {
                        if (EqualsIgnoreCase(pn, q) || EqualsIgnoreCase(wf, q))
                        {
                            tier = 1;
                            viaProj = s.HasProject;
                        }
                        else if (EqualsIgnoreCase(ct, q))
                        {
                            tier = 2;
                            viaProj = false;
                        }
                        else if (ContainsEither(pn, q) || ContainsEither(wf, q))
                        {
                            tier = 3;
                            viaProj = s.HasProject;
                        }
                        else if (ContainsEither(ct, q))
                        {
                            tier = 4;
                            viaProj = false;
                        }
                        else if (lb.Length >= 2 && (ContainsEither(pn, lb) || ContainsEither(wf, lb)))
                        {
                            tier = 5;
                            viaProj = s.HasProject;
                        }
                        else if (lb.Length >= 2 && ContainsEither(ct, lb))
                        {
                            tier = 6;
                            viaProj = false;
                        }
                    }

                    if (tier < bestTier)
                    {
                        bestTier = tier;
                        best = s;
                        matchedViaProject = viaProj;
                        if (tier == 1) break; // summaries already sorted by Running first + most recent!
                    }
                }

                if (best != null)
                {
                    e.ConversationId = best.ConversationId ?? string.Empty;
                    e.ProjectId = best.HasProject ? (best.ProjectId ?? string.Empty) : string.Empty;
                    e.ProjectName = best.ProjectName ?? string.Empty;
                    e.ActiveConvTitle = best.Title ?? string.Empty;
                    e.IsProjectGroup = matchedViaProject && best.HasProject;
                    e.IsRunning = best.IsRunning;
                }
            }
        }

        private static bool EqualsIgnoreCase(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
                   string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsEither(string hay, string needle)
        {
            if (string.IsNullOrEmpty(hay) || string.IsNullOrEmpty(needle)) return false;
            if (hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (hay.Length >= 2 && needle.IndexOf(hay, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static byte[] ReadFileBytesShared(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (fs.Length <= 0 || fs.Length > 8 * 1024 * 1024) return null;
                        int len = (int)fs.Length;
                        byte[] data = new byte[len];
                        int offset = 0;
                        while (offset < len)
                        {
                            int n = fs.Read(data, offset, len - offset);
                            if (n <= 0) break;
                            offset += n;
                        }
                        if (offset == len) return data;
                        byte[] trimmed = new byte[offset];
                        Buffer.BlockCopy(data, 0, trimmed, 0, offset);
                        return trimmed;
                    }
                }
                catch
                {
                    if (attempt == 0) Thread.Sleep(15);
                }
            }
            return null;
        }

        private static AutoConvSummary ParseSummaryMapEntry(byte[] buf, int start, int end, Dictionary<string, string> projectNames)
        {
            int pos = start;
            string convId = string.Empty;
            int valStart = -1, valEnd = -1;
            while (pos < end)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, end, out tag)) return null;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return null;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return null;
                    convId = Encoding.UTF8.GetString(buf, pos, (int)len).Trim();
                    pos = subEnd;
                }
                else if (fn == 2 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return null;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return null;
                    valStart = pos;
                    valEnd = subEnd;
                    pos = subEnd;
                }
                else
                {
                    if (!SkipProtoField(buf, ref pos, end, wt)) return null;
                }
            }
            if (valStart < 0) return null;

            string title = string.Empty;
            string customTitle = string.Empty;
            string workspaceUri = string.Empty;
            string metaWorkspaceUri = string.Empty;
            string projectId = string.Empty;
            long tsSec = 0;
            long tsNano = 0;
            ulong status = 0;
            ulong notFullyIdle = 0;
            bool isSubagent = false;
            bool isArchived = false;

            pos = valStart;
            while (pos < valEnd)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, valEnd, out tag)) break;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, valEnd, out len)) break;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > valEnd) break;
                    title = Encoding.UTF8.GetString(buf, pos, (int)len).Trim();
                    pos = subEnd;
                }
                else if (fn == 3 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, valEnd, out len)) break;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > valEnd) break;
                    ParseProtoTimestamp(buf, pos, subEnd, out tsSec, out tsNano);
                    pos = subEnd;
                }
                else if (fn == 5 && wt == 0)
                {
                    if (!TryReadVarint(buf, ref pos, valEnd, out status)) break;
                }
                else if (fn == 9 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, valEnd, out len)) break;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > valEnd) break;
                    string u = ParseFirstStringField(buf, pos, subEnd);
                    if (!string.IsNullOrEmpty(u)) workspaceUri = u;
                    pos = subEnd;
                }
                else if (fn == 21 && wt == 0)
                {
                    if (!TryReadVarint(buf, ref pos, valEnd, out notFullyIdle)) break;
                }
                else if (fn == 15 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, valEnd, out len)) break;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > valEnd) break;
                    string ct;
                    bool arch;
                    ParseAnnotationsFields(buf, pos, subEnd, out ct, out arch);
                    if (!string.IsNullOrEmpty(ct)) customTitle = ct;
                    if (arch) isArchived = true;
                    pos = subEnd;
                }
                else if (fn == 17 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, valEnd, out len)) break;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > valEnd) break;
                    bool sub;
                    string pid;
                    string mUri;
                    ParseMetadataFields(buf, pos, subEnd, out sub, out pid, out mUri);
                    if (sub) isSubagent = true;
                    if (!string.IsNullOrEmpty(pid)) projectId = pid;
                    if (!string.IsNullOrEmpty(mUri)) metaWorkspaceUri = mUri;
                    pos = subEnd;
                }
                else
                {
                    if (!SkipProtoField(buf, ref pos, valEnd, wt)) break;
                }
            }

            if (isSubagent || isArchived) return null;
            string effectiveTitle = !string.IsNullOrEmpty(customTitle) ? customTitle : title;
            if (string.IsNullOrEmpty(effectiveTitle)) return null;

            string folderName = ExtractFolderNameFromUri(!string.IsNullOrEmpty(workspaceUri) ? workspaceUri : metaWorkspaceUri);
            bool isOutsideProj = string.IsNullOrEmpty(projectId) || projectId.StartsWith("outside-", StringComparison.OrdinalIgnoreCase);
            string cleanProjId = isOutsideProj ? string.Empty : projectId;
            string projectName = string.Empty;
            if (!string.IsNullOrEmpty(cleanProjId) && projectNames != null)
            {
                string mapped;
                if (projectNames.TryGetValue(cleanProjId, out mapped) && !string.IsNullOrEmpty(mapped))
                    projectName = mapped;
            }
            if (string.IsNullOrEmpty(projectName) && !string.IsNullOrEmpty(folderName))
                projectName = folderName;

            bool hasProject = !string.IsNullOrEmpty(cleanProjId) || !string.IsNullOrEmpty(projectName);

            return new AutoConvSummary
            {
                ConversationId = convId,
                Title = effectiveTitle,
                ProjectId = cleanProjId,
                ProjectName = projectName,
                WorkspaceFolderName = folderName,
                HasProject = hasProject,
                IsRunning = (status == 2 || notFullyIdle != 0),
                IsArchived = false,
                LastModifiedSec = tsSec,
                LastModifiedNano = tsNano
            };
        }

        private static string ParseFirstStringField(byte[] buf, int start, int end)
        {
            int pos = start;
            while (pos < end)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, end, out tag)) return string.Empty;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return string.Empty;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return string.Empty;
                    return Encoding.UTF8.GetString(buf, pos, (int)len).Trim();
                }
                if (!SkipProtoField(buf, ref pos, end, wt)) return string.Empty;
            }
            return string.Empty;
        }

        private static void ParseProtoTimestamp(byte[] buf, int start, int end, out long sec, out long nano)
        {
            sec = 0;
            nano = 0;
            int pos = start;
            while (pos < end)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, end, out tag)) return;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 0)
                {
                    ulong v;
                    if (!TryReadVarint(buf, ref pos, end, out v)) return;
                    sec = unchecked((long)v);
                }
                else if (fn == 2 && wt == 0)
                {
                    ulong v;
                    if (!TryReadVarint(buf, ref pos, end, out v)) return;
                    nano = unchecked((long)v);
                }
                else
                {
                    if (!SkipProtoField(buf, ref pos, end, wt)) return;
                }
            }
        }

        private static void ParseAnnotationsFields(byte[] buf, int start, int end, out string customTitle, out bool isArchived)
        {
            customTitle = string.Empty;
            isArchived = false;
            int pos = start;
            while (pos < end)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, end, out tag)) return;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return;
                    customTitle = Encoding.UTF8.GetString(buf, pos, (int)len).Trim();
                    pos = subEnd;
                }
                else if (fn == 4 && wt == 0)
                {
                    ulong archVal;
                    if (!TryReadVarint(buf, ref pos, end, out archVal)) return;
                    if (archVal != 0) isArchived = true;
                }
                else
                {
                    if (!SkipProtoField(buf, ref pos, end, wt)) return;
                }
            }
        }

        private static void ParseMetadataFields(byte[] buf, int start, int end, out bool isSubagent, out string projectId, out string workspaceUri)
        {
            isSubagent = false;
            projectId = string.Empty;
            workspaceUri = string.Empty;
            int pos = start;
            while (pos < end)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, end, out tag)) return;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return;
                    string u = ParseFirstStringField(buf, pos, subEnd);
                    if (!string.IsNullOrEmpty(u)) workspaceUri = u;
                    pos = subEnd;
                }
                else if ((fn == 4 || fn == 5) && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return;
                    if (len > 0) isSubagent = true; // non-empty agent_name or parent_conversation_id
                    pos = subEnd;
                }
                else if (fn == 7 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return;
                    if (string.IsNullOrEmpty(workspaceUri))
                        workspaceUri = Encoding.UTF8.GetString(buf, pos, (int)len).Trim();
                    pos = subEnd;
                }
                else if (fn == 17 && wt == 0)
                {
                    ulong depth;
                    if (!TryReadVarint(buf, ref pos, end, out depth)) return;
                    if (depth > 0) isSubagent = true; // nesting_depth > 0
                }
                else if (fn == 18 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return;
                    projectId = Encoding.UTF8.GetString(buf, pos, (int)len).Trim();
                    pos = subEnd;
                }
                else
                {
                    if (!SkipProtoField(buf, ref pos, end, wt)) return;
                }
            }
        }

        private static bool TryReadVarint(byte[] buf, ref int pos, int end, out ulong value)
        {
            value = 0;
            int shift = 0;
            while (pos < end && shift < 64)
            {
                byte b = buf[pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
            return false;
        }

        private static bool SkipProtoField(byte[] buf, ref int pos, int end, int wireType)
        {
            if (wireType == 0)
            {
                ulong dummy;
                return TryReadVarint(buf, ref pos, end, out dummy);
            }
            if (wireType == 1)
            {
                if (pos + 8 > end) return false;
                pos += 8;
                return true;
            }
            if (wireType == 2)
            {
                ulong len;
                if (!TryReadVarint(buf, ref pos, end, out len)) return false;
                int next = pos + (int)len;
                if (next < pos || next > end) return false;
                pos = next;
                return true;
            }
            if (wireType == 5)
            {
                if (pos + 4 > end) return false;
                pos += 4;
                return true;
            }
            return false;
        }

        internal static List<ProjectEntry> LoadProjects()
        {
            var list = new List<ProjectEntry>();
            try
            {
                if (File.Exists(ProjectsFile))
                {
                    foreach (string rawLine in File.ReadAllLines(ProjectsFile, Encoding.UTF8))
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;

                        string label, query;
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                        {
                            label = line.Substring(0, eq).Trim();
                            query = line.Substring(eq + 1).Trim();
                        }
                        else
                        {
                            label = line;
                            query = line;
                        }
                        if (label.Length == 0 || query.Length == 0) continue;

                        bool isProj = false;
                        if (query.StartsWith("p:", StringComparison.OrdinalIgnoreCase))
                        {
                            isProj = true;
                            query = query.Substring(2).Trim();
                        }
                        if (query.Length > 0)
                            list.Add(new ProjectEntry { Label = label, Query = query, IsProjectSearch = isProj, IsProjectGroup = isProj });
                    }
                }
            }
            catch { }
            return list;
        }

        internal static string GetTitle(IntPtr hwnd)
        {
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len + 2);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        internal static void ParseWindowTitleParts(string rawTitle, out string convTitle, out string projectName)
        {
            convTitle = string.Empty;
            projectName = string.Empty;
            if (string.IsNullOrEmpty(rawTitle)) return;

            string t = rawTitle.Trim();
            const string suffix = " - Antigravity";
            if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                t = t.Substring(0, t.Length - suffix.Length).Trim();

            int sep = t.LastIndexOf(" - ", StringComparison.Ordinal);
            if (sep > 0)
            {
                convTitle = t.Substring(0, sep).Trim();
                string rhs = t.Substring(sep + 3).Trim();
                if (!rhs.Equals("Antigravity", StringComparison.OrdinalIgnoreCase) &&
                    !rhs.EndsWith("...", StringComparison.Ordinal) &&
                    !rhs.EndsWith("…", StringComparison.Ordinal))
                {
                    projectName = rhs;
                }
            }
            else
            {
                convTitle = t;
            }
        }

        internal static void SwitchAntigravityTo(IntPtr hwnd, ProjectEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Query)) return;
            SendChord(entry.IsProjectSearch, 0x4B); // Ctrl+K / Ctrl+Shift+K
            Thread.Sleep(SwitchCtrlKMs);
            SendUnicodeText(entry.Query);
            Thread.Sleep(SwitchFilterMs);
            SendVk(0x0D); // Enter
        }

        internal static void SendChord(bool withShift, ushort vk)
        {
            var inputs = new List<INPUT>(6);
            inputs.Add(MakeKey(0x11, 0));
            if (withShift) inputs.Add(MakeKey(0x10, 0));
            inputs.Add(MakeKey(vk, 0));
            inputs.Add(MakeKey(vk, KEYEVENTF_KEYUP));
            if (withShift) inputs.Add(MakeKey(0x10, KEYEVENTF_KEYUP));
            inputs.Add(MakeKey(0x11, KEYEVENTF_KEYUP));
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
        }

        internal static void SendEscKey()
        {
            SendVk(0x1B); // VK_ESCAPE
        }

        private static void SendVk(ushort vk)
        {
            var inputs = new[] { MakeKey(vk, 0), MakeKey(vk, KEYEVENTF_KEYUP) };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        internal static void SendUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var inputs = new INPUT[text.Length * 2];
            int idx = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                inputs[idx++] = new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
                };
                inputs[idx++] = new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
                };
            }
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        private static INPUT MakeKey(ushort vk, uint flags)
        {
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = flags } }
            };
        }

        // Off-screen GPU surface readiness probe: captures Antigravity's private DirectComposition buffer BEHIND the curtain
        // via PrintWindow(PW_RENDERFULLCONTENT) and checks whether the chat transcript canvas has painted non-blank content!
        internal static bool ProbeCanvasHasContent(IntPtr hwnd, bool light)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return true;
            RECT r;
            if (!GetWindowRect(hwnd, out r)) return true;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 120 || h < 160) return true;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return true;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hDib = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;
            IntPtr pBits = IntPtr.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                var bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = w;
                bmi.bmiHeader.biHeight = -h; // top-down
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;

                hDib = CreateDIBSection(screenDc, ref bmi, 0, out pBits, IntPtr.Zero, 0);
                if (hDib == IntPtr.Zero || pBits == IntPtr.Zero) return true;
                oldObj = SelectObject(memDc, hDib);

                if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                    return true;

                // Sample a 10x8 grid across the chat transcript region (x: 14%..86%, y: 16%..66%),
                // explicitly skipping the centered loading spinner box (x: 42%..58%, y: 36%..64%) so we don't even flash a 1-frame spinner!
                int nonBlank = 0;
                int xStart = (int)(w * 0.14);
                int xStep = Math.Max(4, (int)(w * 0.72) / 10);
                int yStart = (int)(h * 0.16);
                int yStep = Math.Max(4, (int)(h * 0.50) / 8);
                int spinL = (int)(w * 0.42), spinR = (int)(w * 0.58);
                int spinT = (int)(h * 0.36), spinB = (int)(h * 0.64);

                for (int iy = 0; iy < 8; iy++)
                {
                    int py = Math.Min(h - 4, yStart + iy * yStep);
                    int rowBase = py * w;
                    for (int ix = 0; ix < 10; ix++)
                    {
                        int px = Math.Min(w - 4, xStart + ix * xStep);
                        if (px >= spinL && px <= spinR && py >= spinT && py <= spinB)
                            continue;

                        int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                        int cr = (argb >> 16) & 0xFF;
                        int cg = (argb >> 8) & 0xFF;
                        int cb = argb & 0xFF;
                        if (light)
                        {
                            if (cr < 240 || cg < 240 || cb < 240)
                            {
                                if (++nonBlank >= 3) return true;
                            }
                        }
                        else
                        {
                            if (cr > 48 || cg > 50 || cb > 56)
                            {
                                if (++nonBlank >= 3) return true;
                            }
                        }
                    }
                }
                return false;
            }
            catch
            {
                return true;
            }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (hDib != IntPtr.Zero) DeleteObject(hDib);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // Off-screen cold-boot readiness probe: waits past ALL pre-ready stages:
        //   Stage 1: Electron #262626/#000000 boot frame or blank #FFFFFF shell with native [-][□][x] caption buttons on the right
        //   Stage 2: React outer shell with pulsing center 'A' splash before the chat composer mounts
        //   Stage 3: Chat composer mounted ('No Model Selected') ~100ms before user/model hydration & center greeting/messages render
        //   Stage 4 (READY): Left workbench toolbar + bottom composer + center greeting/transcript ALL hydrated & painted!
        internal static bool ProbeColdWindowPainted(IntPtr hwnd, bool light, ref long toolbarMountedAtMs, ref long composerMountedAtMs, long elapsedMs)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return true;
            RECT r;
            if (!GetWindowRect(hwnd, out r)) return true;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 160 || h < 200) return false;

            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            double scale = GetMonitorScale(hMon);
            int bL, bT, bR, bB;
            GetInvisibleBorders(hwnd, out bL, out bT, out bR, out bB);
            int visW = w - bL - bR;
            int visH = h - bT - bB;
            if (visW < 140 || visH < 180) return false;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return true;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hDib = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;
            IntPtr pBits = IntPtr.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                var bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = w;
                bmi.bmiHeader.biHeight = -h;
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;

                hDib = CreateDIBSection(screenDc, ref bmi, 0, out pBits, IntPtr.Zero, 0);
                if (hDib == IntPtr.Zero || pBits == IntPtr.Zero) return false;
                oldObj = SelectObject(memDc, hDib);

                if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                    return false;

                // 1. Sample header background at center-top (x ~ 52% of visW, y ~ 22 DIP)
                int hdrY = Math.Min(h - 4, bT + Math.Max(8, (int)Math.Round(22 * scale)));
                int hdrX = Math.Min(w - 4, bL + (int)(visW * 0.52));
                int hdrArgb = Marshal.ReadInt32(pBits, (hdrY * w + hdrX) * 4);
                int hr = (hdrArgb >> 16) & 0xFF;
                int hg = (hdrArgb >> 8) & 0xFF;
                int hb = hdrArgb & 0xFF;

                if (light)
                {
                    if (hr < 220 || hg < 220 || hb < 220)
                    {
                        toolbarMountedAtMs = 0;
                        composerMountedAtMs = 0;
                        return false;
                    }
                }
                else
                {
                    if ((hr == 0 && hg == 0 && hb == 0) || (hr == 38 && hg == 38 && hb == 38))
                    {
                        toolbarMountedAtMs = 0;
                        composerMountedAtMs = 0;
                        return false;
                    }
                }

                // 2. Strictly scan React's LEFT workbench toolbar (x: 14..195 DIP, <= 44% visW; y: 15..33 DIP)
                // Completely excludes Windows/Electron's native [-][□][x] titleBarOverlay buttons on the far right!
                int leftToolbarHits = 0;
                int tbXMin = bL + Math.Max(8, (int)Math.Round(14 * scale));
                int tbXMax = bL + Math.Min((int)(visW * 0.44), (int)Math.Round(195 * scale));
                int tbXStep = Math.Max(2, (int)Math.Round(3 * scale));
                int tbYMin = bT + Math.Max(8, (int)Math.Round(15 * scale));
                int tbYMax = Math.Min(h - 4, bT + (int)Math.Round(33 * scale));
                int tbYStep = Math.Max(2, (int)Math.Round(3 * scale));

                for (int py = tbYMin; py <= tbYMax && leftToolbarHits < 6; py += tbYStep)
                {
                    int rowBase = py * w;
                    for (int px = tbXMin; px <= tbXMax; px += tbXStep)
                    {
                        int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                        int cr = (argb >> 16) & 0xFF;
                        int cg = (argb >> 8) & 0xFF;
                        int cb = argb & 0xFF;
                        int diff = Math.Abs(cr - hr) + Math.Abs(cg - hg) + Math.Abs(cb - hb);
                        if (diff >= 90)
                        {
                            if (++leftToolbarHits >= 6) break;
                        }
                    }
                }

                if (leftToolbarHits < 6)
                {
                    toolbarMountedAtMs = 0;
                    composerMountedAtMs = 0;
                    return false;
                }

                if (toolbarMountedAtMs <= 0)
                    toolbarMountedAtMs = Math.Max(1, elapsedMs);

                // 3. Ensure React bottom chat composer has mounted past the pulsing center 'A' splash!
                // Scan bottom composer interior (x: 14%..86% of visW, y: visBottom - 140 DIP .. visBottom - 24 DIP)
                int composerHits = 0;
                int cXStart = bL + (int)(visW * 0.14);
                int cXEnd = bL + (int)(visW * 0.86);
                int cXStep = Math.Max(4, (cXEnd - cXStart) / 18);
                int cYStart = Math.Max(tbYMax + 10, bT + visH - (int)Math.Round(140 * scale));
                int cYEnd = Math.Max(cYStart + 8, bT + visH - (int)Math.Round(24 * scale));
                int cYStep = Math.Max(3, (cYEnd - cYStart) / 10);

                for (int py = cYStart; py <= cYEnd && py < h - 4 && composerHits < 4; py += cYStep)
                {
                    int rowBase = py * w;
                    for (int px = cXStart; px <= cXEnd && px < w - 4; px += cXStep)
                    {
                        int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                        int cr = (argb >> 16) & 0xFF;
                        int cg = (argb >> 8) & 0xFF;
                        int cb = argb & 0xFF;
                        if (light ? (cr < 218 || cg < 218 || cb < 218) : (cr > 68 || cg > 70 || cb > 78))
                        {
                            if (++composerHits >= 4) break;
                        }
                    }
                }

                if (composerHits < 4)
                {
                    composerMountedAtMs = 0;
                    // Fallback for non-chat tabs (e.g. Settings) that lack a bottom composer
                    return (elapsedMs - toolbarMountedAtMs) >= 520;
                }

                if (composerMountedAtMs <= 0)
                    composerMountedAtMs = Math.Max(1, elapsedMs);

                // 4. Wait ~90-130ms for center body hydration ('Good to see you...' greeting / chat transcript + model hydration)
                // so text & icons never pop into an empty white canvas mid-slide!
                int bodyHits = 0;
                int bYStart = bT + (int)(visH * 0.16);
                int bYEnd = Math.Max(bYStart + 16, cYStart - (int)Math.Round(20 * scale));
                int bYStep = Math.Max(4, (bYEnd - bYStart) / 14);
                for (int py = bYStart; py <= bYEnd && py < h - 4; py += bYStep)
                {
                    int rowBase = py * w;
                    for (int px = cXStart; px <= cXEnd && px < w - 4; px += cXStep)
                    {
                        int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                        int cr = (argb >> 16) & 0xFF;
                        int cg = (argb >> 8) & 0xFF;
                        int cb = argb & 0xFF;
                        if (light ? (cr < 215 || cg < 215 || cb < 215) : (cr > 72 || cg > 74 || cb > 82))
                        {
                            if (++bodyHits >= 4) return true;
                        }
                    }
                }

                return (elapsedMs - composerMountedAtMs) >= 240;
            }
            catch { return false; }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (hDib != IntPtr.Zero) DeleteObject(hDib);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // Strict check for Antigravity's real main BrowserWindow (excludes Electron tray right-click menus, tooltips, notifications & hidden helpers!)
        internal static bool IsMainAppWindowStyle(IntPtr h)
        {
            if (h == IntPtr.Zero || !IsWindow(h)) return false;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return false;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return false;
            const int MAIN_BOX_MASK = WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
            return (GetWindowLong(h, GWL_STYLE) & MAIN_BOX_MASK) == MAIN_BOX_MASK;
        }

        internal static bool IsValidAntigravityWindow(IntPtr ch)
        {
            if (!IsMainAppWindowStyle(ch)) return false;
            var cls = new StringBuilder(64);
            GetClassName(ch, cls, cls.Capacity);
            if (!cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)) return false;
            uint pid;
            GetWindowThreadProcessId(ch, out pid);
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                    return p.ProcessName.Equals("Antigravity", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        internal static IntPtr FindAntigravityWindow(SavedState cached)
        {
            if (cached != null && cached.LastHwnd != 0)
            {
                IntPtr ch = new IntPtr(cached.LastHwnd);
                if (IsValidAntigravityWindow(ch) && GetWindowTextLength(ch) > 0)
                    return ch;
            }

            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName("Antigravity"))
            {
                try { pids.Add((uint)p.Id); } catch { }
            }
            if (pids.Count == 0) return IntPtr.Zero;

            IntPtr best = IntPtr.Zero;
            int bestScore = -1;

            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (!pids.Contains(pid)) return true;
                if (!IsMainAppWindowStyle(hWnd)) return true;

                var cls = new StringBuilder(64);
                GetClassName(hWnd, cls, cls.Capacity);
                string clsStr = cls.ToString();
                if (!clsStr.Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)) return true;
                if (GetWindowTextLength(hWnd) == 0) return true;

                RECT r;
                GetWindowRect(hWnd, out r);
                int area = Math.Max(0, r.Right - r.Left) * Math.Max(0, r.Bottom - r.Top);
                int score = 2000
                          + (IsWindowVisible(hWnd) ? 1000 : 0)
                          + (IsIconic(hWnd) ? 500 : 0)
                          + Math.Min(400, area / 5000);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = hWnd;
                }
                return true;
            }, IntPtr.Zero);

            return best;
        }

        // Fast pre-show scanner: catches newly created main Chrome_WidgetWin_1 EVEN BEFORE Electron sets its window title or calls ShowWindow!
        internal static IntPtr FindEmergingAntigravityWindow(HashSet<uint> knownPids, HashSet<IntPtr> rejectedHwnds)
        {
            IntPtr best = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                if (rejectedHwnds != null && rejectedHwnds.Contains(hWnd)) return true;
                if (!IsMainAppWindowStyle(hWnd)) return true;

                var cls = new StringBuilder(64);
                GetClassName(hWnd, cls, cls.Capacity);
                if (!cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)) return true;

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                bool known;
                lock (knownPids) { known = knownPids.Contains(pid); }
                if (!known)
                {
                    try
                    {
                        using (var p = Process.GetProcessById((int)pid))
                        {
                            if (!p.ProcessName.Equals("Antigravity", StringComparison.OrdinalIgnoreCase))
                                return true;
                            lock (knownPids) { knownPids.Add(pid); }
                        }
                    }
                    catch { return true; }
                }

                best = hWnd;
                return false;
            }, IntPtr.Zero);
            return best;
        }

        internal static void TryInstantCloakAndParkOffscreen(IntPtr h, int offX, int offY, int w, int hgt, ref bool cloaked, ref bool addedLayered)
        {
            if (h == IntPtr.Zero || !IsWindow(h)) return;
            try
            {
                SetDwmTransitionsDisabled(h, true);
                int origEx = GetWindowLong(h, GWL_EXSTYLE);
                if (!cloaked)
                {
                    addedLayered = (origEx & WS_EX_LAYERED) == 0;
                }
                if ((origEx & WS_EX_LAYERED) == 0)
                    SetWindowLong(h, GWL_EXSTYLE, origEx | WS_EX_LAYERED);
                SetLayeredWindowAttributes(h, 0, 0, LWA_ALPHA);
                cloaked = true;

                // If Electron tried to maximize onto (0,0,3072,1856), immediately un-maximize & park off-screen right while alpha=0!
                if (IsZoomed(h))
                {
                    var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
                    if (GetWindowPlacement(h, ref wp))
                    {
                        wp.flags = 0;
                        wp.showCmd = SW_SHOWNORMAL;
                        wp.rcNormalPosition = new RECT { Left = offX - w - 10, Top = offY, Right = offX - 10, Bottom = offY + hgt };
                        SetWindowPlacement(h, ref wp);
                    }
                }
                SetWindowPos(h, HWND_NOTOPMOST, offX, offY, w, hgt, SWP_NOACTIVATE);
            }
            catch { }
        }

        // Checks if Electron's UI tray host window exists (distinguishes warm tray-resident Electron from a true cold Electron boot
        // even when a background Antigravity daemon/LS process is still running!)
        internal static bool HasRunningElectronTrayHost(HashSet<uint> agyPids)
        {
            if (agyPids == null || agyPids.Count == 0) return false;
            bool found = false;
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                bool match;
                lock (agyPids) { match = agyPids.Contains(pid); }
                if (!match) return true;
                var cls = new StringBuilder(64);
                GetClassName(hWnd, cls, cls.Capacity);
                if (cls.ToString().Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        internal static IntPtr LaunchAndFindAntigravity(
            int offX, int offY, int offW, int offH,
            bool light,
            HashSet<uint> knownPids,
            Func<IntPtr> hookCaughtGetter,
            Action onFailsafeLiftCurtain,
            Func<bool> beginOffscreenPaintAndConsumeHookLayered,
            out bool cloakedOut,
            out bool addedLayeredOut)
        {
            cloakedOut = false;
            addedLayeredOut = false;

            string exe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Programs\antigravity\Antigravity.exe");
            if (!File.Exists(exe)) return IntPtr.Zero;

            bool isFullColdElectronBoot = !HasRunningElectronTrayHost(knownPids);

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = true
                });
            }
            catch { return IntPtr.Zero; }

            var rejectedHwnds = new HashSet<IntPtr>();
            IntPtr found = IntPtr.Zero;
            var sw = Stopwatch.StartNew();
            bool curtainLifted = false;
            Action liftCurtainFailsafeOnce = () =>
            {
                if (!curtainLifted)
                {
                    curtainLifted = true;
                    if (onFailsafeLiftCurtain != null) onFailsafeLiftCurtain();
                }
            };

            int totalTimeoutMs = isFullColdElectronBoot ? 12000 : 8000;
            // Keep full-screen TOPMOST curtain solid across Electron's delayed ShowWindow(SW_MAXIMIZE) & off-screen React hydration
            // until OpenSidebar begins the 105ms slide-in (only lifting here on long failsafe timeout if launch ever hung!)
            int failsafeCurtainMaxMs = isFullColdElectronBoot ? 6800 : 4800;
            while (sw.ElapsedMilliseconds < totalTimeoutMs)
            {
                if (!curtainLifted && sw.ElapsedMilliseconds >= failsafeCurtainMaxMs)
                    liftCurtainFailsafeOnce();

                IntPtr h = (hookCaughtGetter != null) ? hookCaughtGetter() : IntPtr.Zero;
                if (h != IntPtr.Zero && (rejectedHwnds.Contains(h) || !IsWindow(h) || !IsMainAppWindowStyle(h)))
                    h = IntPtr.Zero;
                if (h == IntPtr.Zero)
                    h = FindEmergingAntigravityWindow(knownPids, rejectedHwnds);

                if (h != IntPtr.Zero)
                {
                    found = h;
                    TryInstantCloakAndParkOffscreen(h, offX, offY, offW, offH, ref cloakedOut, ref addedLayeredOut);

                    var initSw = Stopwatch.StartNew();
                    bool becameVisible = false;
                    // Generous ceiling (4800ms cold / 2200ms tray) that exits in 0ms when ready, preventing false rejection on cold boots!
                    int visWaitMax = isFullColdElectronBoot ? 4800 : 2200;
                    while (initSw.ElapsedMilliseconds < visWaitMax)
                    {
                        if (!IsWindow(h)) break;
                        TryInstantCloakAndParkOffscreen(h, offX, offY, offW, offH, ref cloakedOut, ref addedLayeredOut);
                        if (!curtainLifted && sw.ElapsedMilliseconds >= failsafeCurtainMaxMs)
                            liftCurtainFailsafeOnce();

                        if (IsWindowVisible(h) && GetWindowTextLength(h) > 0)
                        {
                            if (!becameVisible)
                            {
                                becameVisible = true;
                                initSw.Restart();
                            }
                            else if (initSw.ElapsedMilliseconds >= 85)
                            {
                                break;
                            }
                        }
                        Thread.Sleep(3);
                    }

                    if (!IsWindow(h) || !becameVisible)
                    {
                        bool hookHadLayered = (beginOffscreenPaintAndConsumeHookLayered != null) && beginOffscreenPaintAndConsumeHookLayered();
                        if (IsWindow(h) && cloakedOut)
                        {
                            try
                            {
                                SetLayeredWindowAttributes(h, 0, 255, LWA_ALPHA);
                                if (addedLayeredOut || hookHadLayered)
                                {
                                    int ex = GetWindowLong(h, GWL_EXSTYLE);
                                    SetWindowLong(h, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
                                }
                                SetDwmTransitionsDisabled(h, false);
                            }
                            catch { }
                        }
                        rejectedHwnds.Add(h);
                        cloakedOut = false;
                        addedLayeredOut = false;
                        found = IntPtr.Zero;
                        continue;
                    }

                    // Account for invisible DWM left resize border (~11px at 200% DPI) so Vis.Left = monitorRight - 2!
                    // Keeping 2 physical pixels inside the monitor (100% hidden behind _curtain!) prevents Chromium/DWM offscreen occlusion throttling!
                    int pbL, pbT, pbR, pbB;
                    GetInvisibleBorders(h, out pbL, out pbT, out pbR, out pbB);
                    if (pbL <= 0) pbL = 12;
                    int monitorRight = offX - 60;
                    int paintParkX = monitorRight - pbL - 2;

                    bool stripLayered = addedLayeredOut;
                    if (beginOffscreenPaintAndConsumeHookLayered != null && beginOffscreenPaintAndConsumeHookLayered())
                        stripLayered = true;

                    SetWindowPos(h, HWND_NOTOPMOST, paintParkX, offY, offW, offH, SWP_NOACTIVATE);
                    DwmFlush();
                    SetLayeredWindowAttributes(h, 0, 255, LWA_ALPHA);
                    if (stripLayered)
                    {
                        int curEx = GetWindowLong(h, GWL_EXSTYLE);
                        SetWindowLong(h, GWL_EXSTYLE, curEx & ~WS_EX_LAYERED);
                    }
                    cloakedOut = false;
                    addedLayeredOut = false;

                    var paintSw = Stopwatch.StartNew();
                    long toolbarMountedAtMs = 0;
                    long composerMountedAtMs = 0;
                    int paintMaxMs = isFullColdElectronBoot ? 4500 : 3200;
                    while (paintSw.ElapsedMilliseconds < paintMaxMs)
                    {
                        if (!IsWindow(h)) break;
                        RECT curR;
                        if (IsZoomed(h) || (GetWindowRect(h, out curR) && curR.Left < paintParkX - 30))
                        {
                            if (IsZoomed(h))
                            {
                                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
                                if (GetWindowPlacement(h, ref wp))
                                {
                                    wp.flags = 0;
                                    wp.showCmd = SW_SHOWNORMAL;
                                    wp.rcNormalPosition = new RECT { Left = paintParkX, Top = offY, Right = paintParkX + offW, Bottom = offY + offH };
                                    SetWindowPlacement(h, ref wp);
                                }
                            }
                            SetWindowPos(h, HWND_NOTOPMOST, paintParkX, offY, offW, offH, SWP_NOACTIVATE);
                        }

                        long pElapsed = paintSw.ElapsedMilliseconds;
                        if (pElapsed >= 70 && ProbeColdWindowPainted(h, light, ref toolbarMountedAtMs, ref composerMountedAtMs, pElapsed))
                        {
                            DwmFlush();
                            Thread.Sleep(24);
                            DwmFlush();
                            break;
                        }

                        Thread.Sleep(20);
                    }

                    if (IsWindow(h)) return h;
                    found = IntPtr.Zero;
                }
                Thread.Sleep(2);
            }
            return found;
        }

        internal static bool IsWindowTopMost(IntPtr hwnd)
        {
            return (GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        }

        internal static double GetMonitorScale(IntPtr hMon)
        {
            uint dx = 96, dy = 96;
            try
            {
                if (GetDpiForMonitor(hMon, 0, out dx, out dy) == 0 && dx >= 96)
                    return dx / 96.0;
            }
            catch { }
            return 1.0;
        }

        internal static bool IsRectSidebarShaped(RECT rect, IntPtr hMon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi)) return false;

            double scale = GetMonitorScale(hMon);
            int workW = mi.rcWork.Right - mi.rcWork.Left;
            int workH = mi.rcWork.Bottom - mi.rcWork.Top;
            int winW = rect.Right - rect.Left;
            int winH = rect.Bottom - rect.Top;
            int rightGap = Math.Abs(mi.rcWork.Right - rect.Right);
            // Must be tall (>=65% of screen height) so short bottom-right tray popups are NEVER mistaken for a sidebar!
            return (winW > 0) && (winW <= (int)(workW * 0.72)) && (winH >= (int)(workH * 0.65)) && (rightGap <= (int)(55 * scale));
        }

        internal static bool IsRectOffscreenParked(RECT rect, IntPtr hMon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi)) return false;
            double scale = GetMonitorScale(hMon);
            return rect.Left >= mi.rcMonitor.Right - (int)(120 * scale) ||
                   rect.Right <= mi.rcMonitor.Left + (int)(120 * scale);
        }

        internal static bool IsCurrentlyDockedSidebar(IntPtr hwnd)
        {
            if (IsZoomed(hwnd)) return false;
            RECT vis = GetVisibleRect(hwnd);
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            return IsRectSidebarShaped(vis, hMon);
        }

        internal static RECT GetVisibleRect(IntPtr hwnd)
        {
            RECT r;
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0)
                return r;
            GetWindowRect(hwnd, out r);
            return r;
        }

        internal static void GetInvisibleBorders(IntPtr hwnd, out int bLeft, out int bTop, out int bRight, out int bBottom)
        {
            bLeft = bTop = bRight = bBottom = 0;
            RECT full, vis;
            if (!GetWindowRect(hwnd, out full)) return;
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out vis, Marshal.SizeOf(typeof(RECT))) != 0) return;

            bLeft = Math.Max(0, vis.Left - full.Left);
            bTop = Math.Max(0, vis.Top - full.Top);
            bRight = Math.Max(0, full.Right - vis.Right);
            bBottom = Math.Max(0, full.Bottom - vis.Bottom);
        }

        internal static void SetDwmTransitionsDisabled(IntPtr hwnd, bool disable)
        {
            try
            {
                int val = disable ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref val, sizeof(int));
            }
            catch { }
        }

        internal static void SetRoundedCorners(IntPtr hwnd)
        {
            try
            {
                int pref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
            }
            catch { }
        }

        // Strict validator for saving desktop NormalRect: must be genuinely on-screen AND substantially wider than sidebar!
        internal static bool IsPlausibleDesktopNormalRect(RECT rect, IntPtr hMon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi)) return false;

            double scale = GetMonitorScale(hMon);
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            int minDesktopW = (int)Math.Round(Math.Max(MaxWidthDip + 100, 760) * scale);
            if (w < minDesktopW || h < (int)(360 * scale)) return false;

            // Reject off-screen parked windows!
            if (rect.Left >= mi.rcMonitor.Right - (int)(120 * scale) || rect.Right <= mi.rcMonitor.Left + (int)(120 * scale))
                return false;

            return !IsRectSidebarShaped(rect, hMon);
        }

        internal static void CaptureNormalPlacementIfNotSidebar(IntPtr hwnd, SavedState st)
        {
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
            if (!GetWindowPlacement(hwnd, ref wp)) return;

            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            bool maximizedNow = (wp.showCmd == SW_SHOWMAXIMIZED) ||
                                (wp.showCmd == SW_SHOWMINIMIZED && (wp.flags & WPF_RESTORETOMAXIMIZED) != 0);

            if (maximizedNow)
            {
                st.HasPlacement = true;
                st.WasMaximized = true;
                if (IsPlausibleDesktopNormalRect(wp.rcNormalPosition, hMon))
                    st.NormalRect = wp.rcNormalPosition;
                else if (!IsPlausibleDesktopNormalRect(st.NormalRect, hMon))
                    st.NormalRect = BuildDefaultNormalRect(hMon);
            }
            else if (IsPlausibleDesktopNormalRect(wp.rcNormalPosition, hMon))
            {
                st.HasPlacement = true;
                st.WasMaximized = false;
                st.NormalRect = wp.rcNormalPosition;
            }
            else if (!st.HasPlacement || !IsPlausibleDesktopNormalRect(st.NormalRect, hMon))
            {
                st.HasPlacement = true;
                st.WasMaximized = true;
                st.NormalRect = BuildDefaultNormalRect(hMon);
            }
        }

        internal static RECT BuildDefaultNormalRect(IntPtr hMon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi))
                return new RECT { Left = 120, Top = 80, Right = 1400, Bottom = 880 };

            int w = mi.rcWork.Right - mi.rcWork.Left;
            int h = mi.rcWork.Bottom - mi.rcWork.Top;
            int padX = (int)(w * 0.08);
            int padY = (int)(h * 0.06);
            return new RECT
            {
                Left = mi.rcWork.Left + padX,
                Top = mi.rcWork.Top + padY,
                Right = mi.rcWork.Right - padX,
                Bottom = mi.rcWork.Bottom - padY
            };
        }

        internal static void RestoreSavedPlacementWhileMinimized(IntPtr hwnd, SavedState st)
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
            if (!GetWindowPlacement(hwnd, ref wp)) return;

            wp.showCmd = SW_SHOWMINIMIZED;
            if (st != null && st.HasPlacement)
            {
                wp.rcNormalPosition = st.NormalRect;
                wp.flags = st.WasMaximized ? WPF_RESTORETOMAXIMIZED : 0;
            }
            else
            {
                wp.rcNormalPosition = BuildDefaultNormalRect(hMon);
                wp.flags = WPF_RESTORETOMAXIMIZED;
            }
            SetWindowPlacement(hwnd, ref wp);
        }

        private static Form _focusBridgeForm;

        internal static void ForceFocus(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd) return;

            try { AllowSetForegroundWindow(-1); } catch { }
            uint curTid = GetCurrentThreadId();
            uint dummy;
            uint fgTid = (fg != IntPtr.Zero) ? GetWindowThreadProcessId(fg, out dummy) : 0;
            uint targetTid = GetWindowThreadProcessId(hwnd, out dummy);

            bool attachedFg = (fgTid != 0 && fgTid != curTid) && AttachThreadInput(curTid, fgTid, true);
            bool attachedTarget = (targetTid != 0 && targetTid != curTid) && AttachThreadInput(curTid, targetTid, true);

            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);

                // Fallback 1: tap unassigned VK 0xFF (resets ForegroundLockTimeout WITHOUT lighting up Alt menu bars!)
                if (GetForegroundWindow() != hwnd)
                {
                    const byte VK_UNASSIGNED = 0xFF;
                    keybd_event(VK_UNASSIGNED, 0, 0, UIntPtr.Zero);
                    keybd_event(VK_UNASSIGNED, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                    try { AllowSetForegroundWindow(-1); } catch { }
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }

                // Fallback 2 (for >1s async cold-wake cross-process handoff):
                // Win11 grants keybd_event foreground permission to OUR process first; claim foreground via a 1x1 alpha=0
                // off-screen toolwindow bridge, then hand foreground straight over to Antigravity in <1ms!
                if (GetForegroundWindow() != hwnd)
                {
                    try
                    {
                        if (_focusBridgeForm == null || _focusBridgeForm.IsDisposed)
                        {
                            _focusBridgeForm = new Form
                            {
                                FormBorderStyle = FormBorderStyle.None,
                                ShowInTaskbar = false,
                                StartPosition = FormStartPosition.Manual,
                                Bounds = new Rectangle(-20000, -20000, 1, 1),
                                Opacity = 0.0
                            };
                        }
                        IntPtr bh = _focusBridgeForm.Handle;
                        int ex = GetWindowLong(bh, GWL_EXSTYLE);
                        SetWindowLong(bh, GWL_EXSTYLE, (ex | WS_EX_TOOLWINDOW | WS_EX_LAYERED) & ~WS_EX_NOACTIVATE);
                        SetLayeredWindowAttributes(bh, 0, 0, LWA_ALPHA);
                        ShowWindow(bh, SW_SHOWNORMAL);

                        const byte VK_UNASSIGNED = 0xFF;
                        keybd_event(VK_UNASSIGNED, 0, 0, UIntPtr.Zero);
                        keybd_event(VK_UNASSIGNED, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                        SetForegroundWindow(bh);
                        AllowSetForegroundWindow(-1);
                        BringWindowToTop(hwnd);
                        SetForegroundWindow(hwnd);
                        ShowWindow(bh, SW_HIDE);
                    }
                    catch { }
                }

                if (GetForegroundWindow() != hwnd)
                {
                    try { SwitchToThisWindow(hwnd, true); } catch { }
                }
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
                if (attachedFg) AttachThreadInput(curTid, fgTid, false);
            }
        }

        internal static bool IsFullscreenGameWindow(IntPtr fgHwnd)
        {
            if (fgHwnd == IntPtr.Zero || !IsWindow(fgHwnd) || !IsWindowVisible(fgHwnd) || IsIconic(fgHwnd))
                return false;

            var cls = new StringBuilder(64);
            GetClassName(fgHwnd, cls, cls.Capacity);
            string c = cls.ToString();
            // Desktop / Shell / Chromium browsers & Antigravity are NOT fullscreen games
            if (c.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("CabinetWClass", StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith("MozillaWindowClass", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Check Windows' own D3D fullscreen notification state (3 = QUNS_RUNNING_D3D_FULL_SCREEN) or borderless full-monitor game window
            int quns = 0;
            try { SHQueryUserNotificationState(out quns); } catch { }
            if (quns == 3) return true;

            RECT r;
            if (!GetWindowRect(fgHwnd, out r)) return false;
            // Exclude desktop wallpaper hosts attached to Progman/WorkerW
            int style = GetWindowLong(fgHwnd, -16); // GWL_STYLE
            const int WS_CAPTION = 0x00C00000;
            if ((style & WS_CAPTION) != 0) return false; // Normal maximized apps with titlebar caption are NOT borderless fullscreen games!
            IntPtr hMon = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi)) return false;

            // Covers full monitor bounds (exclusive or borderless fullscreen D3D/Vulkan game)
            if (r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top &&
                r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom)
            {
                uint pid;
                GetWindowThreadProcessId(fgHwnd, out pid);
                if (pid == 0) return false;
                try
                {
                    using (var p = Process.GetProcessById((int)pid))
                    {
                        string pn = p.ProcessName;
                        if (pn.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("Antigravity", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("AntigravitySidebar", StringComparison.OrdinalIgnoreCase))
                            return false;
                        return true;
                    }
                }
                catch { return false; }
            }
            return false;
        }

        internal static bool IsWindowsLightTheme()
        {
            try
            {
                object val = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1);
                if (val is int) return ((int)val) != 0;
            }
            catch { }
            return true;
        }

        internal static void SaveState(SavedState st)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("LastHwnd=" + st.LastHwnd);
                sb.AppendLine("PrevFg=" + st.PrevFg);
                sb.AppendLine("HasPlacement=" + (st.HasPlacement ? "1" : "0"));
                sb.AppendLine("WasMaximized=" + (st.WasMaximized ? "1" : "0"));
                sb.AppendLine("Rect=" + st.NormalRect.Left + "," + st.NormalRect.Top + "," + st.NormalRect.Right + "," + st.NormalRect.Bottom);
                if (st.HasBorders)
                    sb.AppendLine("Borders=" + st.BorderL + "," + st.BorderT + "," + st.BorderR + "," + st.BorderB);
                File.WriteAllText(StateFile, sb.ToString(), Encoding.ASCII);
            }
            catch { }
        }

        internal static SavedState LoadState()
        {
            var st = new SavedState();
            try
            {
                if (!File.Exists(StateFile)) return st;
                foreach (string raw in File.ReadAllLines(StateFile, Encoding.ASCII))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim();
                    string v = raw.Substring(eq + 1).Trim();
                    if (k == "LastHwnd") long.TryParse(v, out st.LastHwnd);
                    else if (k == "PrevFg") long.TryParse(v, out st.PrevFg);
                    else if (k == "HasPlacement") st.HasPlacement = (v == "1");
                    else if (k == "WasMaximized") st.WasMaximized = (v == "1");
                    else if (k == "Rect")
                    {
                        string[] p = v.Split(',');
                        if (p.Length == 4)
                        {
                            int l, t, r, b;
                            if (int.TryParse(p[0], out l) && int.TryParse(p[1], out t) && int.TryParse(p[2], out r) && int.TryParse(p[3], out b))
                                st.NormalRect = new RECT { Left = l, Top = t, Right = r, Bottom = b };
                        }
                    }
                    else if (k == "Borders")
                    {
                        string[] p = v.Split(',');
                        if (p.Length == 4)
                        {
                            int l, t, r, b;
                            if (int.TryParse(p[0], out l) && int.TryParse(p[1], out t) && int.TryParse(p[2], out r) && int.TryParse(p[3], out b))
                            {
                                st.HasBorders = true;
                                st.BorderL = l; st.BorderT = t; st.BorderR = r; st.BorderB = b;
                            }
                        }
                    }
                }
            }
            catch { }
            return st;
        }
    }

    // --- Seamless Per-Pixel Alpha Unified Header Bar (reused warm across F11 toggles!) ---
    internal sealed class ProjectStripBar : Form
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const int HTCLIENT = 1;

        private readonly double _scale;
        private readonly bool _light;
        private readonly int _padL;
        private readonly int _padT;
        private readonly int _padR;
        private readonly int _bodyH;
        private readonly int _overlapPx;
        private readonly int _netAbovePx;
        private readonly float _borderW;
        private readonly float _cornerR;

        private readonly Color _bgColor;
        private readonly Color _borderColor;
        private readonly Color _dividerColor;
        private readonly Color _textColor;
        private readonly Color _btnBg;
        private readonly Color _btnHoverBg;
        private readonly Color _accentBg;
        private readonly Color _accentText;
        private readonly Font _font;
        private readonly Font _boldFont;

        private List<ProjectEntry> _projects;
        private readonly List<Rectangle> _projRects = new List<Rectangle>();
        private Rectangle _bodyRect;
        private Rectangle _clipArea;
        private Rectangle _addRect;
        private Rectangle _settingsRect;
        private Rectangle _pinRect;

        private int _visW = 0;
        private int _winX = 0;
        private int _winY = 0;
        private int _winW = 0;
        private int _winH = 0;
        private Bitmap _cachedFrameBmp;
        private int _cachedFrameW = 0;
        private int _cachedFrameH = 0;
        private bool _hasRenderedOnce = false;
        private bool _dirty = true;

        private int _scrollOffset = 0;
        private int _maxScroll = 0;
        private int _hoverProj = -1;
        private bool _hoverAdd = false;
        private bool _hoverSettings = false;
        private bool _hoverPin = false;
        private int _activeProj = -1;
        private bool _isPinned = false;
        private readonly ToolTip _toolTip;
        private string _lastTipText = string.Empty;

        public event Action<ProjectEntry> ProjectClicked;
        public event Action NewConversationClicked;
        public event Action SettingsClicked;
        public event Action<Point> ContextMenuRequested;
        public event Action PinClicked;

        public double ScaleFactor { get { return _scale; } }
        public bool IsLight { get { return _light; } }
        public int BodyHeightPx { get { return _bodyH; } }
        public int OverlapPx { get { return _overlapPx; } }
        public int NetAbovePx { get { return _netAbovePx; } }
        public int PadLeft { get { return _padL; } }
        public int PadTop { get { return _padT; } }
        public int VisualWidth { get { return _visW; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | Native.WS_EX_LAYERED;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public ProjectStripBar(double scale, bool light, List<ProjectEntry> projects)
        {
            _scale = scale;
            _light = light;
            _projects = projects ?? new List<ProjectEntry>();

            _bgColor = _light ? Color.FromArgb(250, 250, 250) : Color.FromArgb(31, 32, 36);
            _borderColor = Native.GetUnifiedBorderColor(_light);
            _dividerColor = _light ? Color.FromArgb(234, 236, 240) : Color.FromArgb(46, 49, 56);
            _textColor = _light ? Color.FromArgb(52, 58, 68) : Color.FromArgb(232, 235, 240);
            _btnBg = _light ? Color.FromArgb(238, 240, 244) : Color.FromArgb(44, 47, 54);
            _btnHoverBg = _light ? Color.FromArgb(224, 229, 238) : Color.FromArgb(58, 62, 72);
            _accentBg = _light ? Color.FromArgb(219, 234, 254) : Color.FromArgb(35, 70, 124);
            _accentText = _light ? Color.FromArgb(29, 78, 216) : Color.FromArgb(147, 197, 253);

            _padL = (int)Math.Round(16 * _scale);
            _padT = (int)Math.Round(12 * _scale);
            _padR = (int)Math.Round(16 * _scale);
            _bodyH = (int)Math.Round(Native.BarHeightDip * _scale);
            _overlapPx = Math.Max(0, Math.Min(_bodyH - (int)Math.Round(22 * _scale), (int)Math.Round(Native.OverlapDip * _scale)));
            _netAbovePx = _bodyH - _overlapPx;
            _borderW = Math.Max(1f, (float)Math.Round(_scale));
            _cornerR = (float)(8.0 * _scale);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = Native.TopMost;
            StartPosition = FormStartPosition.Manual;

            float px = (float)(12.0 * _scale);
            _font = new Font("Microsoft YaHei UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
            _boldFont = new Font("Microsoft YaHei UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
            _toolTip = new ToolTip
            {
                InitialDelay = 360,
                ReshowDelay = 120,
                AutoPopDelay = 4500,
                ShowAlways = true
            };

            var h = Handle;
            Native.DisableDwmNcRendering(h);
        }

        public void SetPinned(bool pinned)
        {
            if (_isPinned == pinned) return;
            _isPinned = pinned;
            if (Visible && _hasRenderedOnce) RenderLayered();
            else _dirty = true;
        }

        public void UpdateProjects(List<ProjectEntry> projects)
        {
            _projects = projects ?? new List<ProjectEntry>();
            if (_activeProj >= _projects.Count) _activeProj = -1;
            _scrollOffset = 0;
            if (Visible && _hasRenderedOnce) RenderLayered();
            else _dirty = true;
        }

        public Func<bool> CanAcceptClick;

        public void SyncActiveByWindowTitle(string title, bool redrawIfChanged)
        {
            SyncActiveState(null, title, redrawIfChanged);
        }

        public void SyncActiveState(ActiveRouteInfo route, string fallbackWindowTitle, bool redrawIfChanged)
        {
            if (_projects.Count == 0) return;
            int found = -1;

            // Pass 1: Exact ProjectId UUID match for project-group pills (immune to window title truncation & new chats!)
            if (route != null && !string.IsNullOrEmpty(route.ProjectId))
            {
                for (int i = 0; i < _projects.Count; i++)
                {
                    if (_projects[i].IsProjectGroup &&
                        !string.IsNullOrEmpty(_projects[i].ProjectId) &&
                        string.Equals(_projects[i].ProjectId, route.ProjectId, StringComparison.OrdinalIgnoreCase))
                    {
                        found = i;
                        break;
                    }
                }
            }

            // Pass 2: Exact ConversationId UUID match
            if (found < 0 && route != null && !string.IsNullOrEmpty(route.ConversationId))
            {
                for (int i = 0; i < _projects.Count; i++)
                {
                    if (!string.IsNullOrEmpty(_projects[i].ConversationId) &&
                        string.Equals(_projects[i].ConversationId, route.ConversationId, StringComparison.OrdinalIgnoreCase))
                    {
                        found = i;
                        break;
                    }
                }
            }

            // Pass 3: Untruncated UIA Document ProjectName / ConversationTitle match
            if (found < 0 && route != null)
            {
                if (!string.IsNullOrEmpty(route.ProjectName))
                {
                    for (int i = 0; i < _projects.Count; i++)
                    {
                        if (_projects[i].IsProjectGroup &&
                            (string.Equals(_projects[i].ProjectName, route.ProjectName, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(_projects[i].Label, route.ProjectName, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(_projects[i].Query, route.ProjectName, StringComparison.OrdinalIgnoreCase)))
                        {
                            found = i;
                            break;
                        }
                    }
                }
                if (found < 0 && !string.IsNullOrEmpty(route.ConversationTitle))
                {
                    for (int i = 0; i < _projects.Count; i++)
                    {
                        if (string.Equals(_projects[i].ActiveConvTitle, route.ConversationTitle, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(_projects[i].Query, route.ConversationTitle, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(_projects[i].Label, route.ConversationTitle, StringComparison.OrdinalIgnoreCase))
                        {
                            found = i;
                            break;
                        }
                    }
                }
            }

            // Pass 4: Win32 window title fallback (instant 0ms path before first async UIA probe returns)
            string title = !string.IsNullOrEmpty(fallbackWindowTitle)
                ? fallbackWindowTitle
                : (route != null ? route.WindowTitle : string.Empty);

            if (found < 0 && !string.IsNullOrEmpty(title))
            {
                string convTitle;
                string projName;
                Native.ParseWindowTitleParts(title, out convTitle, out projName);

                if (!string.IsNullOrEmpty(projName))
                {
                    for (int i = 0; i < _projects.Count; i++)
                    {
                        if (_projects[i].IsProjectGroup &&
                            (string.Equals(_projects[i].ProjectName, projName, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(_projects[i].Label, projName, StringComparison.OrdinalIgnoreCase)))
                        {
                            found = i;
                            break;
                        }
                    }
                }

                if (found < 0 && !string.IsNullOrEmpty(convTitle))
                {
                    for (int i = 0; i < _projects.Count; i++)
                    {
                        if (string.Equals(_projects[i].ActiveConvTitle, convTitle, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(_projects[i].Query, convTitle, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(_projects[i].Label, convTitle, StringComparison.OrdinalIgnoreCase))
                        {
                            found = i;
                            break;
                        }
                    }
                }

                if (found < 0)
                {
                    int bestLen = -1;
                    for (int i = 0; i < _projects.Count; i++)
                    {
                        string ac = _projects[i].ActiveConvTitle ?? string.Empty;
                        string pn = _projects[i].ProjectName ?? string.Empty;
                        string q = _projects[i].Query ?? string.Empty;
                        string lb = _projects[i].Label ?? string.Empty;
                        int matchedLen = -1;
                        if (ac.Length > 0 && title.IndexOf(ac, StringComparison.OrdinalIgnoreCase) >= 0)
                            matchedLen = Math.Max(matchedLen, ac.Length);
                        if (pn.Length > 0 && title.IndexOf(pn, StringComparison.OrdinalIgnoreCase) >= 0)
                            matchedLen = Math.Max(matchedLen, pn.Length);
                        if (q.Length > 0 && title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                            matchedLen = Math.Max(matchedLen, q.Length);
                        if (lb.Length > 0 && title.IndexOf(lb, StringComparison.OrdinalIgnoreCase) >= 0)
                            matchedLen = Math.Max(matchedLen, lb.Length);
                        if (matchedLen > bestLen)
                        {
                            bestLen = matchedLen;
                            found = i;
                        }
                    }
                }
            }

            if (found != _activeProj)
            {
                _activeProj = found;
                if (redrawIfChanged && Visible && _hasRenderedOnce) RenderLayered();
                else _dirty = true;
            }
        }

        public void ShowAt(int visLeft, int visTop, int visW, IntPtr zOrder)
        {
            int newVisW = Math.Max(220, visW);
            bool needRender = !_hasRenderedOnce || _dirty || (newVisW != _visW);

            _visW = newVisW;
            _winW = _visW + _padL + _padR;
            _winH = _bodyH + _padT;
            _winX = visLeft - _padL;
            _winY = visTop - _netAbovePx - _padT;
            if (_hoverProj != -1 || _hoverAdd || _hoverSettings || _hoverPin)
            {
                _hoverProj = -1; _hoverAdd = false; _hoverSettings = false; _hoverPin = false;
                UpdateHoverTip(string.Empty);
                needRender = true;
            }

            if (!Visible)
            {
                Bounds = new Rectangle(_winX, _winY, _winW, _winH);
                Show();
            }

            if (needRender)
                RenderLayered();

            Native.SetWindowPos(Handle, zOrder, _winX, _winY, _winW, _winH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
        }

        public void SyncToAntigravity(int visLeft, int visTop, int visW, IntPtr zOrder, bool forceRender)
        {
            int newWinX = visLeft - _padL;
            int newWinY = visTop - _netAbovePx - _padT;
            bool sizeChanged = (visW != _visW) || (_winW == 0);

            _winX = newWinX;
            _winY = newWinY;

            if (sizeChanged || forceRender)
            {
                _visW = Math.Max(220, visW);
                _winW = _visW + _padL + _padR;
                _winH = _bodyH + _padT;
                RenderLayered();
                if (Visible)
                    Native.SetWindowPos(Handle, zOrder, _winX, _winY, _winW, _winH, Native.SWP_NOACTIVATE);
            }
            else
            {
                Native.SetWindowPos(Handle, zOrder, _winX, _winY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
        }

        public void FastMoveTo(int visLeft, int visTop, IntPtr zOrder)
        {
            _winX = visLeft - _padL;
            _winY = visTop - _netAbovePx - _padT;
            Native.SetWindowPos(Handle, zOrder, _winX, _winY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        private void RecalcLayout(Graphics g)
        {
            _bodyRect = new Rectangle(_padL, _padT, _visW, _bodyH);

            int padX = (int)Math.Round(10 * _scale);
            int padTop = (int)Math.Round(5 * _scale);
            int padBot = (int)Math.Round(5 * _scale);
            int gap = (int)Math.Round(5 * _scale);
            int btnH = Math.Max(18, _bodyH - padTop - padBot);
            int btnY = _bodyRect.Top + padTop;

            using (var sf = BuildMeasureFormat())
            {
                int pinW = btnH;
                int setW = btnH;
                int addW = btnH;

                _pinRect = new Rectangle(_bodyRect.Right - padX - pinW, btnY, pinW, btnH);
                _settingsRect = new Rectangle(_pinRect.Left - gap - setW, btnY, setW, btnH);
                _addRect = new Rectangle(_settingsRect.Left - gap - addW, btnY, addW, btnH);

                int projRightLimit = _addRect.Left - gap - (int)Math.Round(4 * _scale);
                _clipArea = new Rectangle(_bodyRect.Left + padX, _bodyRect.Top, Math.Max(0, projRightLimit - (_bodyRect.Left + padX)), _bodyH);

                _projRects.Clear();
                int count = _projects.Count;
                if (count == 0)
                {
                    _maxScroll = 0;
                    _scrollOffset = 0;
                    return;
                }

                int hPad = (int)Math.Round(8 * _scale);
                int minPillW = (int)Math.Round(44 * _scale);
                int[] natW = new int[count];
                int sumNat = 0;
                for (int i = 0; i < count; i++)
                {
                    Font f = (_activeProj == i) ? _boldFont : _font;
                    int tw = (int)Math.Ceiling(g.MeasureString(_projects[i].Label, f, 400, sf).Width);
                    natW[i] = Math.Max(minPillW, tw + hPad * 2);
                    sumNat += natW[i];
                }

                int totalGaps = gap * (count - 1);
                int availW = _clipArea.Width;
                int[] finalW = new int[count];

                if (sumNat + totalGaps <= availW)
                {
                    // Everything fits naturally with zero truncation
                    for (int i = 0; i < count; i++) finalW[i] = natW[i];
                    _maxScroll = 0;
                    _scrollOffset = 0;
                }
                else if (count * minPillW + totalGaps <= availW)
                {
                    // Adaptive water-filling: short labels keep natural width, long labels share remaining budget cleanly with ellipsis!
                    int budget = Math.Max(count * minPillW, availW - totalGaps);
                    bool[] fixedLen = new bool[count];
                    int remainingBudget = budget;
                    int remainingCount = count;

                    for (int pass = 0; pass < count && remainingCount > 0; pass++)
                    {
                        int fairShare = remainingBudget / remainingCount;
                        bool lockedAny = false;
                        for (int i = 0; i < count; i++)
                        {
                            if (!fixedLen[i] && natW[i] <= fairShare)
                            {
                                finalW[i] = natW[i];
                                fixedLen[i] = true;
                                remainingBudget -= natW[i];
                                remainingCount--;
                                lockedAny = true;
                            }
                        }
                        if (!lockedAny) break;
                    }

                    if (remainingCount > 0)
                    {
                        int baseShare = Math.Max(minPillW, remainingBudget / remainingCount);
                        int extra = Math.Max(0, remainingBudget - baseShare * remainingCount);
                        for (int i = 0; i < count; i++)
                        {
                            if (!fixedLen[i])
                            {
                                finalW[i] = baseShare + (extra > 0 ? 1 : 0);
                                if (extra > 0) extra--;
                            }
                        }
                    }

                    _maxScroll = 0;
                    _scrollOffset = 0;
                }
                else
                {
                    // Very large custom list -> fall back to smooth mouse-wheel horizontal scroll
                    for (int i = 0; i < count; i++) finalW[i] = natW[i];
                    int totalW = sumNat + totalGaps;
                    _maxScroll = Math.Max(0, totalW - availW);
                    if (_scrollOffset > _maxScroll) _scrollOffset = _maxScroll;
                    if (_scrollOffset < 0) _scrollOffset = 0;
                }

                int x = _clipArea.Left - _scrollOffset;
                for (int i = 0; i < count; i++)
                {
                    _projRects.Add(new Rectangle(x, btnY, finalW[i], btnH));
                    x += finalW[i] + gap;
                }
            }
        }

        private static StringFormat BuildMeasureFormat()
        {
            var sf = new StringFormat(StringFormat.GenericTypographic);
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            return sf;
        }

        private static StringFormat BuildCenterFormat()
        {
            var sf = new StringFormat(StringFormat.GenericTypographic);
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            sf.FormatFlags |= StringFormatFlags.NoWrap;
            return sf;
        }

        private static GraphicsPath CreateTopRoundedPath(RectangleF r, float radius, bool closeBottom)
        {
            var path = new GraphicsPath();
            float d = Math.Max(2f, Math.Min(radius * 2f, Math.Min(r.Width, r.Height * 2f)));
            path.AddLine(r.Left, r.Bottom, r.Left, r.Top + radius);
            path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
            path.AddLine(r.Right, r.Top + radius, r.Right, r.Bottom);
            if (closeBottom)
            {
                path.AddLine(r.Right, r.Bottom, r.Left, r.Bottom);
                path.CloseFigure();
            }
            return path;
        }

        private static GraphicsPath CreatePillPath(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Max(2f, Math.Min(radius * 2f, Math.Min(r.Width, r.Height)));
            path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        private void EnsureCachedFrame()
        {
            if (_cachedFrameBmp != null && _cachedFrameW == _winW && _cachedFrameH == _winH) return;
            if (_cachedFrameBmp != null) { _cachedFrameBmp.Dispose(); _cachedFrameBmp = null; }

            var frame = new Bitmap(_winW, _winH, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(frame))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;

                var body = new Rectangle(_padL, _padT, _visW, _bodyH);
                g.SetClip(new Rectangle(0, 0, _winW, _winH));

                int shadowLayers = 4;
                for (int i = shadowLayers; i >= 1; i--)
                {
                    float spread = i * (float)(2.8 * _scale);
                    int alpha = _light ? (int)Math.Round(7.5 * (shadowLayers - i + 1) / shadowLayers)
                                       : (int)Math.Round(14.0 * (shadowLayers - i + 1) / shadowLayers);
                    if (alpha < 1) alpha = 1;

                    var sr = new RectangleF(
                        body.Left - spread,
                        body.Top - spread * 0.7f,
                        body.Width + spread * 2f,
                        body.Height + spread * 2.5f);
                    using (var spath = CreateTopRoundedPath(sr, _cornerR + spread * 0.55f, closeBottom: true))
                    using (var sbr = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0)))
                    {
                        g.FillPath(sbr, spath);
                    }
                }

                var bodyF = new RectangleF(body.Left + 0.5f, body.Top + 0.5f, body.Width - 1f, body.Height - 0.5f);
                using (var bodyPath = CreateTopRoundedPath(bodyF, Math.Max(1f, _cornerR - 0.5f), closeBottom: true))
                using (var bgBr = new SolidBrush(_bgColor))
                {
                    g.FillPath(bgBr, bodyPath);
                }

                float halfB = _borderW * 0.5f;
                var borderF = new RectangleF(
                    body.Left + halfB,
                    body.Top + halfB,
                    body.Width - _borderW,
                    body.Height - halfB);
                using (var borderPath = CreateTopRoundedPath(borderF, Math.Max(1f, _cornerR - halfB), closeBottom: false))
                using (var bPen = new Pen(_borderColor, _borderW))
                {
                    bPen.LineJoin = LineJoin.Round;
                    g.DrawPath(bPen, borderPath);
                }

                float divH = Math.Max(1f, (float)Math.Round(_scale * 0.5));
                using (var divPen = new Pen(_dividerColor, divH))
                {
                    float divY = body.Bottom - divH * 0.5f;
                    g.DrawLine(divPen, body.Left + _borderW, divY, body.Right - _borderW, divY);
                }
            }

            _cachedFrameBmp = frame;
            _cachedFrameW = _winW;
            _cachedFrameH = _winH;
        }

        public void RenderLayered()
        {
            if (!IsHandleCreated || _winW <= 0 || _winH <= 0) return;
            EnsureCachedFrame();

            using (var bmp = (Bitmap)_cachedFrameBmp.Clone())
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                RecalcLayout(g);

                float pillR = (float)(6.0 * _scale);
                int textPadX = Math.Max(3, (int)Math.Round(5 * _scale));
                using (var centerFmt = BuildCenterFormat())
                {
                    g.SetClip(_clipArea);
                    for (int i = 0; i < _projects.Count; i++)
                    {
                        Rectangle r = _projRects[i];
                        if (r.Right < _clipArea.Left || r.Left > _clipArea.Right) continue;

                        bool isAct = (_activeProj == i);
                        bool isHov = (_hoverProj == i);
                        Color fill = isAct ? _accentBg : (isHov ? _btnHoverBg : _btnBg);
                        Color fg = isAct ? _accentText : _textColor;

                        using (var pPath = CreatePillPath(r, pillR))
                        using (var pBr = new SolidBrush(fill))
                        {
                            g.FillPath(pBr, pPath);
                        }

                        var textRect = new RectangleF(r.Left + textPadX, r.Top, Math.Max(8, r.Width - textPadX * 2), r.Height);
                        using (var tBr = new SolidBrush(fg))
                        {
                            g.DrawString(_projects[i].Label, isAct ? _boldFont : _font, tBr, textRect, centerFmt);
                        }
                    }
                    g.ResetClip();

                    float vDivX = _addRect.Left - (float)(4.5 * _scale);
                    using (var vPen = new Pen(_dividerColor, Math.Max(1f, (float)Math.Round(_scale * 0.5))))
                    {
                        g.DrawLine(vPen, vDivX, _addRect.Top + (float)(3 * _scale), vDivX, _addRect.Bottom - (float)(3 * _scale));
                    }

                    using (var aPath = CreatePillPath(_addRect, pillR))
                    using (var aBr = new SolidBrush(_hoverAdd ? _btnHoverBg : _btnBg))
                    {
                        g.FillPath(aBr, aPath);
                        DrawPlusIcon(g, _addRect, _textColor, _scale);
                    }

                    using (var sPath = CreatePillPath(_settingsRect, pillR))
                    using (var sBr = new SolidBrush(_hoverSettings ? _btnHoverBg : _btnBg))
                    {
                        g.FillPath(sBr, sPath);
                        DrawSettingsIcon(g, _settingsRect, _textColor, _scale);
                    }

                    using (var pPath = CreatePillPath(_pinRect, pillR))
                    using (var pBr = new SolidBrush(_isPinned ? _accentBg : (_hoverPin ? _btnHoverBg : _btnBg)))
                    {
                        g.FillPath(pBr, pPath);
                        DrawPinIcon(g, _pinRect, _isPinned ? _accentText : _textColor, _isPinned, _scale);
                    }
                }

                PushBitmapToLayeredWindow(bmp);
                _hasRenderedOnce = true;
                _dirty = false;
            }
        }

        private static void DrawPlusIcon(Graphics g, Rectangle rect, Color color, double scale)
        {
            float cx = rect.Left + rect.Width * 0.5f;
            float cy = rect.Top + rect.Height * 0.5f;
            float arm = (float)(4.6 * scale);
            float pw = Math.Max(1.3f, (float)(1.55 * scale));
            using (var pen = new Pen(color, pw))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, cx - arm, cy, cx + arm, cy);
                g.DrawLine(pen, cx, cy - arm, cx, cy + arm);
            }
        }

        private static void DrawSettingsIcon(Graphics g, Rectangle rect, Color color, double scale)
        {
            float cx = rect.Left + rect.Width * 0.5f;
            float cy = rect.Top + rect.Height * 0.5f;
            float s = (float)scale;
            float ringR = 3.55f * s;
            float innerR = 1.65f * s;
            float toothIn = 3.9f * s;
            float toothOut = 5.45f * s;
            float ringW = Math.Max(1.25f, 1.45f * s);
            float toothW = Math.Max(1.45f, 1.75f * s);

            using (var ringPen = new Pen(color, ringW))
            using (var toothPen = new Pen(color, toothW))
            {
                toothPen.StartCap = LineCap.Round;
                toothPen.EndCap = LineCap.Round;
                for (int i = 0; i < 8; i++)
                {
                    double ang = i * (Math.PI / 4.0);
                    float dx = (float)Math.Cos(ang);
                    float dy = (float)Math.Sin(ang);
                    g.DrawLine(toothPen, cx + dx * toothIn, cy + dy * toothIn, cx + dx * toothOut, cy + dy * toothOut);
                }
                g.DrawEllipse(ringPen, cx - ringR, cy - ringR, ringR * 2f, ringR * 2f);
                g.DrawEllipse(ringPen, cx - innerR, cy - innerR, innerR * 2f, innerR * 2f);
            }
        }

        private static void DrawPinIcon(Graphics g, Rectangle rect, Color color, bool pinned, double scale)
        {
            GraphicsState st = g.Save();
            try
            {
                float cx = rect.Left + rect.Width * 0.5f;
                float cy = rect.Top + rect.Height * 0.5f;
                float s = (float)scale;

                g.TranslateTransform(cx, cy);
                if (!pinned)
                    g.RotateTransform(38f);

                float pw = Math.Max(1.25f, 1.42f * s);
                using (var body = new GraphicsPath())
                {
                    body.AddPolygon(new[]
                    {
                        new PointF(-2.0f * s, -5.0f * s),
                        new PointF( 2.0f * s, -5.0f * s),
                        new PointF( 2.3f * s, -1.5f * s),
                        new PointF( 4.3f * s,  0.8f * s),
                        new PointF( 4.3f * s,  1.3f * s),
                        new PointF(-4.3f * s,  1.3f * s),
                        new PointF(-4.3f * s,  0.8f * s),
                        new PointF(-2.3f * s, -1.5f * s)
                    });

                    if (pinned)
                    {
                        using (var fillBr = new SolidBrush(color))
                        {
                            g.FillPath(fillBr, body);
                        }
                    }

                    using (var pen = new Pen(color, pw))
                    {
                        pen.LineJoin = LineJoin.Round;
                        pen.StartCap = LineCap.Round;
                        pen.EndCap = LineCap.Round;
                        // Top thumbtack cap bar
                        g.DrawLine(pen, -3.3f * s, -5.1f * s, 3.3f * s, -5.1f * s);
                        // Tapered thumbtack body & lower flange
                        g.DrawPath(pen, body);
                        // Needle stem
                        g.DrawLine(pen, 0f, 1.4f * s, 0f, pinned ? 5.6f * s : 6.1f * s);
                    }
                }
            }
            finally
            {
                g.Restore(st);
            }
        }

        private void PushBitmapToLayeredWindow(Bitmap bmp)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                oldBitmap = Native.SelectObject(memDc, hBitmap);

                var size = new Native.SIZE { cx = _winW, cy = _winH };
                var srcPt = new Native.POINT { X = 0, Y = 0 };
                var dstPt = new Native.POINT { X = _winX, Y = _winY };
                var blend = new Native.BLENDFUNCTION
                {
                    BlendOp = Native.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = Native.AC_SRC_ALPHA
                };

                Native.UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, Native.ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero) Native.SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) Native.DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) Native.DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (_maxScroll > 0)
            {
                int step = (int)Math.Round(48 * _scale);
                _scrollOffset = Math.Max(0, Math.Min(_maxScroll, _scrollOffset - Math.Sign(e.Delta) * step));
                RenderLayered();
            }
            base.OnMouseWheel(e);
        }

        private void UpdateHoverTip(string text)
        {
            string t = text ?? string.Empty;
            if (string.Equals(_lastTipText, t, StringComparison.Ordinal)) return;
            _lastTipText = t;
            try
            {
                if (t.Length == 0) _toolTip.SetToolTip(this, null);
                else _toolTip.SetToolTip(this, t);
            }
            catch { }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int hp = -1;
            if (_clipArea.Contains(e.Location))
            {
                for (int i = 0; i < _projRects.Count; i++)
                {
                    if (_projRects[i].Contains(e.Location)) { hp = i; break; }
                }
            }
            bool ha = _addRect.Contains(e.Location);
            bool hs = _settingsRect.Contains(e.Location);
            bool hpin = _pinRect.Contains(e.Location);

            if (hp != _hoverProj || ha != _hoverAdd || hs != _hoverSettings || hpin != _hoverPin)
            {
                _hoverProj = hp;
                _hoverAdd = ha;
                _hoverSettings = hs;
                _hoverPin = hpin;
                Cursor = (hp >= 0 || ha || hs || hpin) ? Cursors.Hand : Cursors.Default;
                if (hp >= 0 && hp < _projects.Count)
                    UpdateHoverTip(_projects[hp].BuildHoverTip());
                else if (ha)
                    UpdateHoverTip("新建对话 (Ctrl+N)");
                else if (hs)
                    UpdateHoverTip("唤醒快捷键与侧边栏设置");
                else if (hpin)
                    UpdateHoverTip(_isPinned ? "取消固定（点外部自动收起）" : "固定侧边栏");
                else
                    UpdateHoverTip(string.Empty);
                RenderLayered();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverProj != -1 || _hoverAdd || _hoverSettings || _hoverPin)
            {
                _hoverProj = -1;
                _hoverAdd = false;
                _hoverSettings = false;
                _hoverPin = false;
                Cursor = Cursors.Default;
                UpdateHoverTip(string.Empty);
                RenderLayered();
            }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                if (_bodyRect.Contains(e.Location))
                {
                    if (ContextMenuRequested != null)
                        ContextMenuRequested(PointToScreen(e.Location));
                }
                base.OnMouseDown(e);
                return;
            }

            if (e.Button != MouseButtons.Left) { base.OnMouseDown(e); return; }

            if (_pinRect.Contains(e.Location))
            {
                if (PinClicked != null) PinClicked();
            }
            else if (_settingsRect.Contains(e.Location))
            {
                if (SettingsClicked != null) SettingsClicked();
            }
            else if (_addRect.Contains(e.Location))
            {
                if (CanAcceptClick != null && !CanAcceptClick())
                {
                    base.OnMouseDown(e);
                    return;
                }
                _activeProj = -1;
                RenderLayered();
                if (NewConversationClicked != null) NewConversationClicked();
            }
            else if (_clipArea.Contains(e.Location))
            {
                if (CanAcceptClick != null && !CanAcceptClick())
                {
                    base.OnMouseDown(e);
                    return;
                }
                for (int i = 0; i < _projRects.Count; i++)
                {
                    if (_projRects[i].Contains(e.Location))
                    {
                        _activeProj = i;
                        RenderLayered();
                        if (ProjectClicked != null) ProjectClicked(_projects[i]);
                        break;
                    }
                }
            }
            base.OnMouseDown(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_cachedFrameBmp != null) { _cachedFrameBmp.Dispose(); _cachedFrameBmp = null; }
                _toolTip.Dispose();
                _font.Dispose();
                _boldFont.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            if (m.Msg == WM_NCHITTEST)
            {
                long lp = m.LParam.ToInt64();
                int sx = (short)(lp & 0xFFFF);
                int sy = (short)((lp >> 16) & 0xFFFF);
                Point pt = PointToClient(new Point(sx, sy));
                m.Result = _bodyRect.Contains(pt) ? (IntPtr)HTCLIENT : (IntPtr)HTTRANSPARENT;
                return;
            }
            base.WndProc(ref m);
        }
    }

    // --- Tier-1 Zero-Modal Direct SPA Router + Tier-2 Hardware-Curtained Bilingual UIA Modal Fallback ---
    // Kept in its own class so Program.Main() never loads UIAutomationClient.dll on fast F11 trigger (~25ms)!
    internal static class UiaProjectSwitcher
    {
        private enum DirectSwitchResult
        {
            AlreadyActive = 0,
            Switched = 1,
            NeedModalFallback = 2
        }

        private struct SidebarLinkCandidate
        {
            public AutomationElement Element;
            public string Name;
            public string Url;
            public string ConvId;
            public string NewChatProjectId;
            public string OwnerProjectId;
        }

        private static readonly Condition CondWindow = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window);
        private static readonly Condition CondDocument = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);
        private static readonly Condition CondHyperlink = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink);
        private static readonly Condition CondListItem = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem);
        private static readonly Condition CondComboBox = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox);
        private static readonly Condition CondEdit = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
        private static readonly Condition CondWebDomProbe = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
        private static readonly Condition CondSearchBtn = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new OrCondition(
                new PropertyCondition(AutomationElement.NameProperty, "搜索对话"),
                new PropertyCondition(AutomationElement.NameProperty, "Search Conversations")));

        private static int _warmUpInFlight = 0;
        private static IntPtr _lastWarmedHwnd = IntPtr.Zero;

        // Pre-warms Chromium's lazy Blink Accessibility Tree off the UI thread so pill clicks hit warm DOM in 0ms!
        internal static void WarmUpAccessibilityAsync(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
            if (Interlocked.CompareExchange(ref _warmUpInFlight, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    EnsureWebAccessibilityReady(hwnd, 480);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _warmUpInFlight, 0);
                }
            });
        }

        private static AutomationElement EnsureWebAccessibilityReady(IntPtr hwnd, int maxWaitMs)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return null;
            AutomationElement root = null;
            try { root = AutomationElement.FromHandle(hwnd); }
            catch { return null; }
            if (root == null) return null;

            if (_lastWarmedHwnd == hwnd && SafeFindFirst(root, CondWebDomProbe) != null)
                return root;

            PingRenderWidgetChildren(hwnd);
            if (SafeFindFirst(root, CondWebDomProbe) != null)
            {
                _lastWarmedHwnd = hwnd;
                return root;
            }

            if (maxWaitMs <= 0) return root;

            var sw = Stopwatch.StartNew();
            bool repinged = false;
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                Thread.Sleep(12);
                if (!repinged && sw.ElapsedMilliseconds >= 130)
                {
                    repinged = true;
                    PingRenderWidgetChildren(hwnd);
                }
                if (SafeFindFirst(root, CondWebDomProbe) != null)
                {
                    _lastWarmedHwnd = hwnd;
                    return root;
                }
            }
            return root;
        }

        private static void PingRenderWidgetChildren(IntPtr hwnd)
        {
            try
            {
                var renderChildren = new List<IntPtr>(4);
                Native.EnumChildWindows(hwnd, (child, lParam) =>
                {
                    var sb = new StringBuilder(64);
                    Native.GetClassName(child, sb, sb.Capacity);
                    if (sb.ToString().Equals("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase))
                        renderChildren.Add(child);
                    return true;
                }, IntPtr.Zero);

                for (int i = 0; i < renderChildren.Count; i++)
                {
                    try
                    {
                        AutomationElement cel = AutomationElement.FromHandle(renderChildren[i]);
                        if (cel != null)
                        {
                            var unused = cel.Current.ControlType;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        internal static ActiveRouteInfo QueryActiveRoute(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return null;
            string winTitle = Native.GetTitle(hwnd);
            AutomationElement root = EnsureWebAccessibilityReady(hwnd, 90);
            if (root == null)
            {
                return BuildFallbackRouteFromWindowTitle(hwnd, winTitle);
            }

            AutomationElement mainDoc;
            string docUrl;
            string docName;
            if (TryFindMainDocument(root, out mainDoc, out docUrl, out docName))
            {
                // Guard against Chromium's ~30ms async UIA Document attribute lag right after an instant SPA route jump
                if (!string.IsNullOrEmpty(winTitle) && !string.IsNullOrEmpty(docName))
                {
                    string winConv, winProj;
                    ParseDocumentDisplayTitle(winTitle, out winConv, out winProj);
                    string docConv, docProj;
                    ParseDocumentDisplayTitle(docName, out docConv, out docProj);
                    string cleanWinConv = winConv.TrimEnd('.', '…').Trim();
                    if (cleanWinConv.Length >= 2 && docConv.Length > 0 &&
                        !docConv.StartsWith(cleanWinConv, StringComparison.OrdinalIgnoreCase))
                    {
                        Thread.Sleep(40);
                        winTitle = Native.GetTitle(hwnd);
                        TryFindMainDocument(root, out mainDoc, out docUrl, out docName);
                    }
                }

                string convTitle;
                string projName;
                ParseDocumentDisplayTitle(docName, out convTitle, out projName);
                return new ActiveRouteInfo
                {
                    Hwnd = hwnd,
                    ConversationId = ExtractConversationIdFromUrl(docUrl),
                    ProjectId = ExtractProjectIdFromUrl(docUrl),
                    ConversationTitle = convTitle,
                    ProjectName = projName,
                    WindowTitle = winTitle
                };
            }

            return BuildFallbackRouteFromWindowTitle(hwnd, winTitle);
        }

        private static ActiveRouteInfo BuildFallbackRouteFromWindowTitle(IntPtr hwnd, string winTitle)
        {
            string convTitle;
            string projName;
            ParseDocumentDisplayTitle(winTitle, out convTitle, out projName);
            return new ActiveRouteInfo
            {
                Hwnd = hwnd,
                ConversationId = string.Empty,
                ProjectId = string.Empty,
                ConversationTitle = convTitle,
                ProjectName = projName,
                WindowTitle = winTitle ?? string.Empty
            };
        }

        internal static void ParseDocumentDisplayTitle(string rawTitle, out string convTitle, out string projectName)
        {
            convTitle = string.Empty;
            projectName = string.Empty;
            if (string.IsNullOrEmpty(rawTitle)) return;

            string t = rawTitle.Trim();
            const string suffix = " - Antigravity";
            if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                t = t.Substring(0, t.Length - suffix.Length).Trim();

            int sep = t.LastIndexOf(" - ", StringComparison.Ordinal);
            if (sep > 0)
            {
                convTitle = t.Substring(0, sep).Trim();
                string rhs = t.Substring(sep + 3).Trim();
                // Guard against truncated Win32 title like "长标题 - Antigravity..." without dropping projects named "Antigravity..."
                if (!rhs.Equals("Antigravity", StringComparison.OrdinalIgnoreCase) &&
                    !rhs.EndsWith("...", StringComparison.Ordinal) &&
                    !rhs.EndsWith("…", StringComparison.Ordinal))
                    projectName = rhs;
            }
            else
            {
                convTitle = t;
            }
        }

        internal static string ExtractConversationIdFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;
            int idx = url.IndexOf("/c/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return string.Empty;
            int start = idx + 3;
            int end = start;
            while (end < url.Length)
            {
                char ch = url[end];
                if (ch == '?' || ch == '&' || ch == '#' || ch == '/') break;
                end++;
            }
            return (end > start) ? url.Substring(start, end - start).Trim() : string.Empty;
        }

        internal static string ExtractProjectIdFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;
            int idx = url.IndexOf("?project=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) idx = url.IndexOf("&project=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return string.Empty;
            int start = idx + 9;
            int end = start;
            while (end < url.Length)
            {
                char ch = url[end];
                if (ch == '&' || ch == '#' || ch == '/') break;
                end++;
            }
            return (end > start) ? url.Substring(start, end - start).Trim() : string.Empty;
        }

        internal static bool IsAlreadyActive(ActiveRouteInfo route, string windowTitle, ProjectEntry entry, string preferredConvId)
        {
            if (entry == null) return false;

            if (route != null)
            {
                if (entry.IsProjectGroup && !string.IsNullOrEmpty(entry.ProjectId) && !string.IsNullOrEmpty(route.ProjectId))
                {
                    if (string.Equals(entry.ProjectId, route.ProjectId, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                string targetCid = !string.IsNullOrEmpty(preferredConvId) ? preferredConvId : entry.ConversationId;
                if (!string.IsNullOrEmpty(targetCid) && !string.IsNullOrEmpty(route.ConversationId))
                {
                    if (string.Equals(targetCid, route.ConversationId, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                if (entry.IsProjectGroup && !string.IsNullOrEmpty(entry.ProjectName) && !string.IsNullOrEmpty(route.ProjectName))
                {
                    if (string.Equals(entry.ProjectName, route.ProjectName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                if (!entry.IsProjectGroup && !string.IsNullOrEmpty(route.ConversationTitle))
                {
                    string targetTitle = !string.IsNullOrEmpty(entry.ActiveConvTitle) ? entry.ActiveConvTitle : entry.Query;
                    if (!string.IsNullOrEmpty(targetTitle) &&
                        string.Equals(route.ConversationTitle, targetTitle, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return IsAlreadyActiveTitle(windowTitle, entry);
        }

        internal static bool IsAlreadyActiveTitle(string windowTitle, ProjectEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(windowTitle)) return false;
            string convTitle;
            string projName;
            ParseDocumentDisplayTitle(windowTitle, out convTitle, out projName);

            if (entry.IsProjectGroup)
            {
                if (!string.IsNullOrEmpty(projName))
                {
                    if (!string.IsNullOrEmpty(entry.ProjectName) &&
                        string.Equals(projName, entry.ProjectName, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (!string.IsNullOrEmpty(entry.Label) &&
                        string.Equals(projName, entry.Label, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                if (!string.IsNullOrEmpty(convTitle) && !string.IsNullOrEmpty(entry.ActiveConvTitle) &&
                    string.Equals(convTitle, entry.ActiveConvTitle, StringComparison.OrdinalIgnoreCase))
                    return true;
                return false;
            }

            if (entry.IsProjectSearch || convTitle.Length == 0) return false;
            if (!string.IsNullOrEmpty(entry.ActiveConvTitle) &&
                string.Equals(convTitle, entry.ActiveConvTitle, StringComparison.OrdinalIgnoreCase))
                return true;
            return (!string.IsNullOrEmpty(entry.Query) && convTitle.Equals(entry.Query, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(entry.Label) && convTitle.Equals(entry.Label, StringComparison.OrdinalIgnoreCase));
        }

        internal static ActiveRouteInfo ExecuteSeamlessSwitch(
            IntPtr hwnd,
            ProjectEntry entry,
            string preferredConvId,
            string oldTitle,
            bool light,
            ManualResetEventSlim titleChangedSignal,
            Action ensureCurtainFrozen)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd) || entry == null)
                return null;
            if (string.IsNullOrEmpty(entry.Query) && string.IsNullOrEmpty(entry.ConversationId) && string.IsNullOrEmpty(entry.ProjectId))
                return null;

            AutomationElement root = EnsureWebAccessibilityReady(hwnd, 320);

            // TIER 1: Zero-Modal, Zero-Curtain, Zero-Keystroke Direct React-Router SPA Navigation (~30-45ms)!
            // Works even when Antigravity is narrow and left sidebar is visually collapsed off-canvas!
            if (root != null)
            {
                ActiveRouteInfo directRoute;
                DirectSwitchResult directResult = TrySwitchDirectViaHyperlink(hwnd, root, entry, preferredConvId, oldTitle, titleChangedSignal, out directRoute);
                if (directResult == DirectSwitchResult.AlreadyActive || directResult == DirectSwitchResult.Switched)
                {
                    return directRoute ?? QueryActiveRouteFromRoot(hwnd, root);
                }
            }

            // TIER 2: Fallback for collapsed project groups or deep older conversations not mounted in sidebar links.
            // Raise hardware-synchronized ULW_OPAQUE curtain ONLY when we actually need to open the search modal!
            if (ensureCurtainFrozen != null)
                ensureCurtainFrozen();

            bool invoked = false;
            if (root != null)
            {
                try
                {
                    invoked = TrySwitchViaUiaModal(hwnd, root, entry);
                }
                catch
                {
                    invoked = false;
                }

                // MANDATORY GATE 1: Wait until the search modal ([ControlType.Window]) is 100% UNMOUNTED from Antigravity's DOM!
                WaitUntilModalCompletelyGone(hwnd, root);
            }
            else
            {
                // Ultimate fallback if UIA root completely unavailable
                if (Native.GetForegroundWindow() != hwnd)
                {
                    Native.ForceFocus(hwnd);
                    Thread.Sleep(15);
                }
                Native.SwitchAntigravityTo(hwnd, entry);
                bool sig = titleChangedSignal.Wait(360);
                if (!sig && string.Equals(Native.GetTitle(hwnd), oldTitle, StringComparison.Ordinal))
                {
                    Native.SendEscKey();
                    Thread.Sleep(60);
                }
                else
                {
                    invoked = true;
                    Thread.Sleep(120);
                }
            }

            // MANDATORY GATE 2: Ensure title updated & Chromium GPU compositor committed the clean post-modal conversation frame!
            if (invoked)
            {
                if (string.Equals(Native.GetTitle(hwnd), oldTitle, StringComparison.Ordinal))
                    titleChangedSignal.Wait(160);

                Native.DwmFlush();

                var paintSw = Stopwatch.StartNew();
                while (paintSw.ElapsedMilliseconds < 240)
                {
                    if (Native.ProbeCanvasHasContent(hwnd, light))
                        break;
                    Thread.Sleep(12);
                }
                Native.DwmFlush();
            }
            else
            {
                Native.DwmFlush();
                Thread.Sleep(16);
                Native.DwmFlush();
            }

            return (root != null) ? QueryActiveRouteFromRoot(hwnd, root) : BuildFallbackRouteFromWindowTitle(hwnd, Native.GetTitle(hwnd));
        }

        private static ActiveRouteInfo QueryActiveRouteFromRoot(IntPtr hwnd, AutomationElement root)
        {
            string winTitle = Native.GetTitle(hwnd);
            AutomationElement doc;
            string url;
            string docName;
            if (root != null && TryFindMainDocument(root, out doc, out url, out docName))
            {
                string convTitle;
                string projName;
                ParseDocumentDisplayTitle(docName, out convTitle, out projName);
                return new ActiveRouteInfo
                {
                    Hwnd = hwnd,
                    ConversationId = ExtractConversationIdFromUrl(url),
                    ProjectId = ExtractProjectIdFromUrl(url),
                    ConversationTitle = convTitle,
                    ProjectName = projName,
                    WindowTitle = winTitle
                };
            }
            return BuildFallbackRouteFromWindowTitle(hwnd, winTitle);
        }

        private static DirectSwitchResult TrySwitchDirectViaHyperlink(
            IntPtr hwnd,
            AutomationElement root,
            ProjectEntry entry,
            string preferredConvId,
            string oldTitle,
            ManualResetEventSlim titleChangedSignal,
            out ActiveRouteInfo resolvedRoute)
        {
            resolvedRoute = null;
            try
            {
                // When a modal dialog is open, Radix/Base-UI marks the underlying app aria-hidden; let Tier-2 handle modal state cleanly.
                if (SafeFindFirst(root, CondWindow) != null)
                    return DirectSwitchResult.NeedModalFallback;

                // Single UIA query (~25ms) fetches BOTH the active breadcrumb project AND all sidebar conversation links!
                AutomationElementCollection rawLinks = SafeFindAll(root, CondHyperlink);
                if (rawLinks == null || rawLinks.Count == 0)
                    return DirectSwitchResult.NeedModalFallback;

                var candidates = new List<SidebarLinkCandidate>(rawLinks.Count);
                string runningOwnerProjId = string.Empty;
                string breadcrumbProjId = string.Empty;
                for (int i = 0; i < rawLinks.Count; i++)
                {
                    AutomationElement link = rawLinks[i];
                    if (link == null) continue;
                    string url = GetElementValue(link);
                    if (string.IsNullOrEmpty(url)) continue;

                    string nm = string.Empty;
                    try { nm = (link.Current.Name ?? string.Empty).Trim(); } catch { }

                    // Extract active project UUID straight from top breadcrumb ("项目：xxx" / "Project: xxx") with 0 extra UIA queries!
                    if (nm.StartsWith("项目：", StringComparison.OrdinalIgnoreCase) ||
                        nm.StartsWith("Project:", StringComparison.OrdinalIgnoreCase))
                    {
                        breadcrumbProjId = ExtractProjectIdFromUrl(url);
                        continue;
                    }

                    string cid = ExtractConversationIdFromUrl(url);
                    string newChatPid = string.IsNullOrEmpty(cid) ? ExtractProjectIdFromUrl(url) : string.Empty;
                    if (!string.IsNullOrEmpty(newChatPid))
                        runningOwnerProjId = newChatPid;

                    candidates.Add(new SidebarLinkCandidate
                    {
                        Element = link,
                        Name = nm,
                        Url = url,
                        ConvId = cid,
                        NewChatProjectId = newChatPid,
                        OwnerProjectId = !string.IsNullOrEmpty(cid) ? runningOwnerProjId : string.Empty
                    });
                }

                if (entry.IsProjectGroup && !string.IsNullOrEmpty(entry.ProjectId) &&
                    !string.IsNullOrEmpty(breadcrumbProjId) &&
                    string.Equals(entry.ProjectId, breadcrumbProjId, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedRoute = new ActiveRouteInfo
                    {
                        Hwnd = hwnd,
                        ConversationId = !string.IsNullOrEmpty(preferredConvId) ? preferredConvId : (entry.ConversationId ?? string.Empty),
                        ProjectId = entry.ProjectId,
                        ConversationTitle = entry.ActiveConvTitle ?? string.Empty,
                        ProjectName = entry.ProjectName ?? entry.Label ?? string.Empty,
                        WindowTitle = oldTitle
                    };
                    return DirectSwitchResult.AlreadyActive;
                }

                if (candidates.Count == 0)
                    return DirectSwitchResult.NeedModalFallback;

                int pickIdx = ChooseBestSidebarLink(candidates, entry, preferredConvId);
                if (pickIdx < 0)
                    return DirectSwitchResult.NeedModalFallback;

                SidebarLinkCandidate chosen = candidates[pickIdx];
                if (!TryInvokeElement(chosen.Element))
                    return DirectSwitchResult.NeedModalFallback;

                string resolvedProjId = !string.IsNullOrEmpty(entry.ProjectId)
                    ? entry.ProjectId
                    : (!string.IsNullOrEmpty(chosen.OwnerProjectId) ? chosen.OwnerProjectId : chosen.NewChatProjectId);
                string resolvedConvTitle = !string.IsNullOrEmpty(chosen.Name)
                    ? chosen.Name
                    : (entry.ActiveConvTitle ?? entry.Query ?? string.Empty);

                // Confirm SPA route transition (~10-25ms typical via zero-cost Win32 GetTitle!)
                var sw = Stopwatch.StartNew();
                bool checkedDocFallback = false;
                while (sw.ElapsedMilliseconds < 185)
                {
                    string curWinTitle = Native.GetTitle(hwnd);
                    if ((titleChangedSignal != null && titleChangedSignal.IsSet) ||
                        !string.Equals(curWinTitle, oldTitle, StringComparison.Ordinal))
                    {
                        resolvedRoute = new ActiveRouteInfo
                        {
                            Hwnd = hwnd,
                            ConversationId = chosen.ConvId ?? string.Empty,
                            ProjectId = resolvedProjId ?? string.Empty,
                            ConversationTitle = resolvedConvTitle,
                            ProjectName = entry.ProjectName ?? string.Empty,
                            WindowTitle = curWinTitle
                        };
                        return DirectSwitchResult.Switched;
                    }

                    // Only query Document URL if two distinct projects happen to share an identical conversation title!
                    if (!checkedDocFallback && sw.ElapsedMilliseconds >= 55 && !string.IsNullOrEmpty(chosen.ConvId))
                    {
                        checkedDocFallback = true;
                        AutomationElement docEl;
                        string nowUrl;
                        string nowDocName;
                        if (TryFindMainDocument(root, out docEl, out nowUrl, out nowDocName))
                        {
                            string nowCid = ExtractConversationIdFromUrl(nowUrl);
                            if (string.Equals(nowCid, chosen.ConvId, StringComparison.OrdinalIgnoreCase))
                            {
                                resolvedRoute = new ActiveRouteInfo
                                {
                                    Hwnd = hwnd,
                                    ConversationId = nowCid,
                                    ProjectId = ExtractProjectIdFromUrl(nowUrl),
                                    ConversationTitle = resolvedConvTitle,
                                    ProjectName = entry.ProjectName ?? string.Empty,
                                    WindowTitle = Native.GetTitle(hwnd)
                                };
                                return DirectSwitchResult.Switched;
                            }
                        }
                    }
                    Thread.Sleep(4);
                }

                return DirectSwitchResult.NeedModalFallback;
            }
            catch
            {
                return DirectSwitchResult.NeedModalFallback;
            }
        }

        private static int ChooseBestSidebarLink(List<SidebarLinkCandidate> list, ProjectEntry entry, string preferredConvId)
        {
            // Priority 1: Runtime last-visited conversation ID in this project
            if (!string.IsNullOrEmpty(preferredConvId))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (!string.IsNullOrEmpty(list[i].ConvId) &&
                        string.Equals(list[i].ConvId, preferredConvId, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            // Priority 2: Summary-bound ConversationId UUID
            if (!string.IsNullOrEmpty(entry.ConversationId))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (!string.IsNullOrEmpty(list[i].ConvId) &&
                        string.Equals(list[i].ConvId, entry.ConversationId, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            // Priority 3: First expanded conversation immediately under the project's header (?project=<ProjectId>)
            if (!string.IsNullOrEmpty(entry.ProjectId) && string.IsNullOrEmpty(entry.ConversationId))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (!string.IsNullOrEmpty(list[i].NewChatProjectId) &&
                        string.Equals(list[i].NewChatProjectId, entry.ProjectId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 < list.Count && !string.IsNullOrEmpty(list[i + 1].ConvId))
                            return i + 1;
                        return i; // Empty brand-new project with 0 conversations -> open project landing page
                    }
                }
            }

            // Priority 4: Title match against mounted /c/ conversation links
            string targetTitle = !string.IsNullOrEmpty(entry.ActiveConvTitle) ? entry.ActiveConvTitle : entry.Query;
            if (!string.IsNullOrEmpty(targetTitle))
            {
                int prefixIdx = -1;
                int containsIdx = -1;
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.IsNullOrEmpty(list[i].ConvId) || string.IsNullOrEmpty(list[i].Name)) continue;
                    if (string.Equals(list[i].Name, targetTitle, StringComparison.OrdinalIgnoreCase))
                        return i;
                    if (prefixIdx < 0 && list[i].Name.StartsWith(targetTitle, StringComparison.OrdinalIgnoreCase))
                        prefixIdx = i;
                    if (containsIdx < 0 && list[i].Name.IndexOf(targetTitle, StringComparison.OrdinalIgnoreCase) >= 0)
                        containsIdx = i;
                }
                if (prefixIdx >= 0) return prefixIdx;
                if (containsIdx >= 0 && !entry.IsProjectSearch) return containsIdx;
            }

            if (!entry.IsProjectSearch && !string.IsNullOrEmpty(entry.Label) && entry.Label.Length >= 2)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.IsNullOrEmpty(list[i].ConvId) || string.IsNullOrEmpty(list[i].Name)) continue;
                    if (string.Equals(list[i].Name, entry.Label, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            return -1;
        }

        private static bool TryFindMainDocument(AutomationElement root, out AutomationElement bestDoc, out string bestUrl, out string bestName)
        {
            bestDoc = null;
            bestUrl = string.Empty;
            bestName = string.Empty;
            if (root == null) return false;

            AutomationElementCollection docs = SafeFindAll(root, CondDocument);
            if (docs == null || docs.Count == 0) return false;

            for (int i = 0; i < docs.Count; i++)
            {
                AutomationElement d = docs[i];
                if (d == null) continue;
                string val = GetElementValue(d);
                if (string.IsNullOrEmpty(val)) continue;
                if (!val.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                    !val.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase))
                    continue;

                string nm = string.Empty;
                try { nm = d.Current.Name ?? string.Empty; } catch { }

                if (nm.EndsWith(" - Antigravity", StringComparison.OrdinalIgnoreCase) ||
                    nm.Equals("Antigravity", StringComparison.OrdinalIgnoreCase))
                {
                    bestDoc = d;
                    bestUrl = val;
                    bestName = nm;
                    return true;
                }

                if (bestDoc == null &&
                    (val.IndexOf("/c/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     val.IndexOf("?project=", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    bestDoc = d;
                    bestUrl = val;
                    bestName = nm;
                }
            }
            return bestDoc != null;
        }

        private static string GetElementValue(AutomationElement el)
        {
            if (el == null) return string.Empty;
            try
            {
                object vpObj;
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out vpObj))
                    return ((ValuePattern)vpObj).Current.Value ?? string.Empty;
            }
            catch { }
            return string.Empty;
        }

        private static bool TrySwitchViaUiaModal(IntPtr hwnd, AutomationElement root, ProjectEntry entry)
        {
            AutomationElement modal = SafeFindFirst(root, CondWindow);
            bool useUnifiedConvSearch = !entry.IsProjectSearch || !string.IsNullOrEmpty(entry.ActiveConvTitle) || !string.IsNullOrEmpty(entry.ProjectName);

            if (useUnifiedConvSearch)
            {
                if (modal == null)
                {
                    bool openedViaBtn = TryInvokeSearchButton(root);
                    if (openedViaBtn)
                        modal = WaitForModal(root, 140);

                    if (modal == null)
                    {
                        if (Native.GetForegroundWindow() != hwnd) { Native.ForceFocus(hwnd); Thread.Sleep(12); }
                        Native.SendChord(false, 0x4B);
                        modal = WaitForModal(root, 240);
                    }
                }
            }
            else
            {
                if (modal != null)
                {
                    DismissModalCleanly(hwnd, root);
                    modal = null;
                }
                if (Native.GetForegroundWindow() != hwnd) { Native.ForceFocus(hwnd); Thread.Sleep(12); }
                Native.SendChord(true, 0x4B);
                modal = WaitForModal(root, 260);
            }

            if (modal == null)
            {
                // Safety net: if a chord was sent while UIA lagged, ensure no stray modal remains open
                if (Native.GetForegroundWindow() == hwnd)
                    Native.SendEscKey();
                return false;
            }

            // FAST PATH (0 characters typed!): check if target item is ALREADY in the pre-populated list!
            var listSw = Stopwatch.StartNew();
            AutomationElementCollection initialItems = null;
            while (listSw.ElapsedMilliseconds < 65)
            {
                initialItems = SafeFindAll(modal, CondListItem);
                if (initialItems != null && initialItems.Count > 0) break;
                Thread.Sleep(4);
            }

            AutomationElement matched = FindBestMatchingModalItem(initialItems, entry);
            if (matched != null && TryInvokeElement(matched))
                return true;

            // FILTER PATH: apply best filter keyword directly via UIA ValuePattern on the real search input!
            string filterQuery = ChooseModalFilterQuery(entry);
            if (!string.IsNullOrEmpty(filterQuery))
            {
                bool filterApplied = TrySetSearchFilterValue(modal, filterQuery);
                if (!filterApplied)
                {
                    if (Native.GetForegroundWindow() != hwnd) { Native.ForceFocus(hwnd); Thread.Sleep(10); }
                    Native.SendUnicodeText(filterQuery);
                }

                Thread.Sleep(24);
                var filterSw = Stopwatch.StartNew();
                while (filterSw.ElapsedMilliseconds < 220)
                {
                    var filteredItems = SafeFindAll(modal, CondListItem);
                    matched = FindBestMatchingModalItem(filteredItems, entry);
                    if (matched != null && TryInvokeElement(matched))
                        return true;
                    Thread.Sleep(6);
                }
            }

            // 0 matches -> dismiss modal cleanly before returning!
            DismissModalCleanly(hwnd, root);
            return false;
        }

        private static string ChooseModalFilterQuery(ProjectEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.ActiveConvTitle)) return entry.ActiveConvTitle;
            if (!string.IsNullOrEmpty(entry.ProjectName)) return entry.ProjectName;
            if (!string.IsNullOrEmpty(entry.Query)) return entry.Query;
            return entry.Label ?? string.Empty;
        }

        private static bool TryInvokeSearchButton(AutomationElement root)
        {
            AutomationElement btn = SafeFindFirst(root, CondSearchBtn);
            return (btn != null && TryInvokeElement(btn));
        }

        private static AutomationElement WaitForModal(AutomationElement root, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                AutomationElement m = SafeFindFirst(root, CondWindow);
                if (m != null) return m;
                Thread.Sleep(4);
            }
            return null;
        }

        private static void WaitUntilModalCompletelyGone(IntPtr hwnd, AutomationElement root)
        {
            var sw = Stopwatch.StartNew();
            bool sentEscFallback = false;
            while (sw.ElapsedMilliseconds < 750)
            {
                if (SafeFindFirst(root, CondWindow) == null)
                    return;

                if (!sentEscFallback && sw.ElapsedMilliseconds >= 320)
                {
                    sentEscFallback = true;
                    if (Native.GetForegroundWindow() != hwnd) { Native.ForceFocus(hwnd); Thread.Sleep(8); }
                    Native.SendEscKey();
                }
                Thread.Sleep(4);
            }
        }

        private static void DismissModalCleanly(IntPtr hwnd, AutomationElement root)
        {
            if (SafeFindFirst(root, CondWindow) == null) return;
            if (Native.GetForegroundWindow() != hwnd)
            {
                Native.ForceFocus(hwnd);
                Thread.Sleep(10);
            }
            Native.SendEscKey();
            WaitUntilModalCompletelyGone(hwnd, root);
        }

        private static bool TrySetSearchFilterValue(AutomationElement modal, string query)
        {
            try
            {
                AutomationElement namedMatch = null;
                AutomationElement textCapableMatch = null;
                AutomationElement fallbackMatch = null;

                AutomationElementCollection combos = SafeFindAll(modal, CondComboBox);
                if (combos != null)
                {
                    for (int i = 0; i < combos.Count; i++)
                    {
                        AutomationElement c = combos[i];
                        if (c == null) continue;
                        object patObj;
                        if (!c.TryGetCurrentPattern(ValuePattern.Pattern, out patObj))
                            continue;

                        string nm = string.Empty;
                        try { nm = c.Current.Name ?? string.Empty; } catch { }
                        if (nm.IndexOf("搜索", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            nm.IndexOf("Search", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            namedMatch = c;
                            break;
                        }

                        object txtPat;
                        if (textCapableMatch == null && c.TryGetCurrentPattern(TextPattern.Pattern, out txtPat))
                            textCapableMatch = c;
                        else if (fallbackMatch == null)
                            fallbackMatch = c;
                    }
                }

                AutomationElement targetInput = namedMatch ?? textCapableMatch;
                if (targetInput == null)
                {
                    AutomationElement ed = SafeFindFirst(modal, CondEdit);
                    if (ed != null) targetInput = ed;
                }
                if (targetInput == null)
                    targetInput = fallbackMatch;

                if (targetInput != null)
                {
                    object vpObj;
                    if (targetInput.TryGetCurrentPattern(ValuePattern.Pattern, out vpObj))
                    {
                        ((ValuePattern)vpObj).SetValue(query);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static AutomationElement FindBestMatchingModalItem(AutomationElementCollection items, ProjectEntry entry)
        {
            if (items == null || items.Count == 0 || entry == null) return null;

            if (!string.IsNullOrEmpty(entry.ActiveConvTitle))
            {
                AutomationElement hit = FindBestMatchingItemByKeyword(items, entry.ActiveConvTitle);
                if (hit != null) return hit;
            }
            if (!string.IsNullOrEmpty(entry.Query) && !string.Equals(entry.Query, entry.ActiveConvTitle, StringComparison.OrdinalIgnoreCase))
            {
                AutomationElement hit = FindBestMatchingItemByKeyword(items, entry.Query);
                if (hit != null) return hit;
            }
            if (!string.IsNullOrEmpty(entry.ProjectName))
            {
                AutomationElement hit = FindBestMatchingItemByKeyword(items, entry.ProjectName);
                if (hit != null) return hit;
            }
            if (!string.IsNullOrEmpty(entry.Label) && entry.Label.Length >= 2)
            {
                AutomationElement hit = FindBestMatchingItemByKeyword(items, entry.Label);
                if (hit != null) return hit;
            }
            return null;
        }

        private static AutomationElement FindBestMatchingItemByKeyword(AutomationElementCollection items, string query)
        {
            if (items == null || items.Count == 0 || string.IsNullOrEmpty(query)) return null;
            AutomationElement startsMatch = null;
            AutomationElement containsMatch = null;
            for (int i = 0; i < items.Count; i++)
            {
                try
                {
                    AutomationElement it = items[i];
                    string nm = it.Current.Name;
                    if (string.IsNullOrEmpty(nm)) continue;
                    string trimmed = nm.Trim();
                    if (trimmed.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith(query + " ", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith(query + "\r", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith(query + "\n", StringComparison.OrdinalIgnoreCase))
                        return it;
                    if (startsMatch == null && trimmed.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                        startsMatch = it;
                    if (containsMatch == null && trimmed.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        containsMatch = it;
                }
                catch { }
            }
            return startsMatch ?? containsMatch;
        }

        private static bool TryInvokeElement(AutomationElement el)
        {
            if (el == null) return false;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out pat))
                {
                    ((InvokePattern)pat).Invoke();
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static AutomationElement SafeFindFirst(AutomationElement scopeEl, Condition cond)
        {
            if (scopeEl == null) return null;
            try { return scopeEl.FindFirst(TreeScope.Descendants, cond); }
            catch { return null; }
        }

        private static AutomationElementCollection SafeFindAll(AutomationElement scopeEl, Condition cond)
        {
            if (scopeEl == null) return null;
            try { return scopeEl.FindAll(TreeScope.Descendants, cond); }
            catch { return null; }
        }
    }

    // --- Hardware-Synchronized 32-bit Opaque Layered Curtain (UpdateLayeredWindow ULW_OPAQUE + DwmFlush, ZERO WM_PAINT lag!) ---
    internal sealed class SwitchCurtainForm : Form
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;

        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _hBmp = IntPtr.Zero;
        private IntPtr _oldBmp = IntPtr.Zero;
        private int _capW = 0;
        private int _capH = 0;
        private bool _ncDisabled = false;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOPMOST | Native.WS_EX_LAYERED;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public SwitchCurtainForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
        }

        private void EnsureBuffer(IntPtr screenDc, int w, int h)
        {
            if (_memDc != IntPtr.Zero && _capW == w && _capH == h) return;
            ReleaseBuffer();
            _memDc = Native.CreateCompatibleDC(screenDc);
            var bmi = new Native.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0;
            IntPtr pBits;
            _hBmp = Native.CreateDIBSection(screenDc, ref bmi, 0, out pBits, IntPtr.Zero, 0);
            _oldBmp = Native.SelectObject(_memDc, _hBmp);
            _capW = w;
            _capH = h;
        }

        private void ReleaseBuffer()
        {
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBmp != IntPtr.Zero) Native.SelectObject(_memDc, _oldBmp);
                if (_hBmp != IntPtr.Zero) Native.DeleteObject(_hBmp);
                Native.DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
                _hBmp = IntPtr.Zero;
                _oldBmp = IntPtr.Zero;
                _capW = 0;
                _capH = 0;
            }
        }

        public void FreezeRegion(Rectangle rect)
        {
            if (rect.Width <= 4 || rect.Height <= 4) return;
            IntPtr h = Handle;
            if (!_ncDisabled)
            {
                Native.DisableDwmNcRendering(h);
                _ncDisabled = true;
            }

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                EnsureBuffer(screenDc, rect.Width, rect.Height);
                Native.BitBlt(_memDc, 0, 0, rect.Width, rect.Height, screenDc, rect.Left, rect.Top, Native.SRCCOPY);

                var size = new Native.SIZE { cx = rect.Width, cy = rect.Height };
                var srcPt = new Native.POINT { X = 0, Y = 0 };
                var dstPt = new Native.POINT { X = rect.Left, Y = rect.Top };
                var blend = new Native.BLENDFUNCTION
                {
                    BlendOp = Native.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = 0
                };

                // CRITICAL: Upload the new layered buffer BEFORE Show() so reusing _curtain after a bright-white project-switch
                // NEVER flashes the stale sidebar bitmap at (0, 0) on the left side of the screen!
                // Then call UpdateLayeredWindow once more right after first Show() so WinForms Show() can never clear the ULW surface!
                Native.UpdateLayeredWindow(h, screenDc, ref dstPt, ref size, _memDc, ref srcPt, 0, ref blend, Native.ULW_OPAQUE);
                if (!Visible)
                {
                    Show();
                    Native.UpdateLayeredWindow(h, screenDc, ref dstPt, ref size, _memDc, ref srcPt, 0, ref blend, Native.ULW_OPAQUE);
                }
                Native.SetWindowPos(h, Native.HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }

            // Wait for DWM VSync commit (~4-6ms) so physical display is 100% guaranteed showing the frozen frame!
            Native.DwmFlush();
        }

        public void InstantHideAndFreeBuffer()
        {
            if (IsHandleCreated && !IsDisposed)
                Native.SetWindowPos(Handle, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            if (Visible && !IsDisposed) Hide();
            ReleaseBuffer(); // Frees ~7.5MB uncompressed GDI HBITMAP immediately when sidebar closes!
        }

        public void InstantHide()
        {
            if (IsHandleCreated && !IsDisposed)
                Native.SetWindowPos(Handle, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            if (Visible && !IsDisposed) Hide();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
            if (m.Msg == WM_NCHITTEST) { m.Result = (IntPtr)HTTRANSPARENT; return; }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            ReleaseBuffer();
            base.Dispose(disposing);
        }
    }

    // --- Hidden Message Window for Direct Kernel WM_HOTKEY, Mouse PostMessage & Cross-Thread Invoke ---
    internal sealed class MessageHostControl : Control
    {
        public event Action HotkeyPressed;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY || m.Msg == Native.WM_APP_TOGGLE)
            {
                if (HotkeyPressed != null) HotkeyPressed();
                return;
            }
            base.WndProc(ref m);
        }
    }

    internal sealed class SettingsDraft
    {
        public string HotkeySpec;
        public int MouseSideButton;
        public bool IgnoreWhenDesktopForeground;
        public bool PauseMouseInFullscreenGame;
        public bool AutoSyncTopProjects;
        public int AutoProjectCount;
    }

    // Dedicated keyboard shortcut recorder box: captures Ctrl/Alt/Shift/Win + key cleanly without system beeps or menu activation
    internal sealed class HotkeyCaptureBox : TextBox
    {
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;

        private string _hotkeySpec = "none";
        private string _specBeforeCapture = "none";
        private bool _capturing = false;
        private readonly Color _normalBg;
        private readonly Color _captureBg;
        private readonly Color _normalFg;
        private readonly Color _accentFg;

        public event Action<bool> CaptureStateChanged;
        public event Action<string> ValidationError;

        public string HotkeySpec
        {
            get { return _hotkeySpec; }
            set
            {
                _hotkeySpec = NormalizeSpec(value);
                RefreshDisplay();
            }
        }

        public bool IsCapturing { get { return _capturing; } }

        public HotkeyCaptureBox(bool light)
        {
            ReadOnly = true;
            TabStop = true;
            TextAlign = HorizontalAlignment.Center;
            BorderStyle = BorderStyle.FixedSingle;
            ShortcutsEnabled = false;
            Cursor = Cursors.Hand;

            _normalBg = light ? Color.White : Color.FromArgb(42, 45, 52);
            _captureBg = light ? Color.FromArgb(232, 242, 255) : Color.FromArgb(34, 58, 96);
            _normalFg = light ? Color.FromArgb(28, 34, 44) : Color.FromArgb(236, 239, 244);
            _accentFg = light ? Color.FromArgb(29, 78, 216) : Color.FromArgb(147, 197, 253);

            BackColor = _normalBg;
            ForeColor = _normalFg;
        }

        private static string NormalizeSpec(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "none";
            string s = raw.Trim();
            if (s.Equals("none", StringComparison.OrdinalIgnoreCase) || s.Equals("off", StringComparison.OrdinalIgnoreCase))
                return "none";
            uint mods, vk;
            if (Native.ParseHotkey(s, out mods, out vk))
            {
                string fmt = Native.FormatHotkey(mods, vk);
                if (!string.IsNullOrEmpty(fmt)) return fmt;
            }
            return s;
        }

        private void RefreshDisplay()
        {
            if (_capturing)
            {
                BackColor = _captureBg;
                ForeColor = _accentFg;
                Text = "请按下组合键... (Esc 取消)";
            }
            else
            {
                BackColor = _normalBg;
                ForeColor = _hotkeySpec.Equals("none", StringComparison.OrdinalIgnoreCase)
                    ? Color.FromArgb(130, 136, 148)
                    : _normalFg;
                Text = _hotkeySpec.Equals("none", StringComparison.OrdinalIgnoreCase) ? "未启用 (none)" : _hotkeySpec;
            }
            SelectionLength = 0;
        }

        private void SetCapturing(bool active)
        {
            if (_capturing == active) return;
            _capturing = active;
            if (_capturing)
                _specBeforeCapture = _hotkeySpec;
            RefreshDisplay();
            if (CaptureStateChanged != null)
                CaptureStateChanged(_capturing);
        }

        protected override void OnEnter(EventArgs e)
        {
            base.OnEnter(e);
            SetCapturing(true);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!_capturing) SetCapturing(true);
        }

        protected override void OnLeave(EventArgs e)
        {
            base.OnLeave(e);
            SetCapturing(false);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (msg.Msg != WM_KEYDOWN && msg.Msg != WM_SYSKEYDOWN)
                return base.ProcessCmdKey(ref msg, keyData);

            Keys keyCode = keyData & Keys.KeyCode;
            bool ctrl = (keyData & Keys.Control) != 0;
            bool alt = (keyData & Keys.Alt) != 0;
            bool shift = (keyData & Keys.Shift) != 0;
            bool win = ((Native.GetAsyncKeyState(0x5B) & 0x8000) != 0) || ((Native.GetAsyncKeyState(0x5C) & 0x8000) != 0);

            if (!ctrl && !alt && !shift && !win && keyCode == Keys.Escape)
            {
                _hotkeySpec = _specBeforeCapture;
                SetCapturing(false);
                if (ValidationError != null) ValidationError(string.Empty);
                if (Parent != null) Parent.SelectNextControl(this, true, true, true, true);
                return true;
            }

            if (!ctrl && !alt && !shift && !win && (keyCode == Keys.Back || keyCode == Keys.Delete))
            {
                _hotkeySpec = "none";
                SetCapturing(false);
                if (ValidationError != null) ValidationError(string.Empty);
                return true;
            }

            string newSpec;
            string err;
            if (Native.TryBuildHotkeyFromKeyEvent(keyCode, ctrl, alt, shift, win, out newSpec, out err))
            {
                _hotkeySpec = newSpec;
                SetCapturing(false);
                if (ValidationError != null) ValidationError(string.Empty);
                if (Parent != null) Parent.SelectNextControl(this, true, true, true, true);
            }
            else if (!string.IsNullOrEmpty(err))
            {
                if (ValidationError != null) ValidationError(err);
            }
            return true;
        }
    }

    // Native DPI-aware settings dialog for wake hotkeys, mouse side button, and top project bar source
    internal sealed class SidebarSettingsForm : Form
    {
        private readonly double _scale;
        private readonly bool _light;
        private readonly Font _sectionFont;
        private readonly Font _bodyFont;
        private readonly Font _boldBodyFont;
        private readonly Font _hintFont;

        private readonly HotkeyCaptureBox _hotkeyBox;
        private readonly ComboBox _mouseCombo;
        private readonly CheckBox _chkIgnoreDesktopFg;
        private readonly CheckBox _chkPauseGame;
        private readonly RadioButton _radAutoProjects;
        private readonly NumericUpDown _numAutoCount;
        private readonly RadioButton _radManualProjects;
        private readonly Button _btnEditProjects;
        private readonly Label _statusLabel;
        private readonly Color _hintColor;
        private readonly Color _errorColor;

        private readonly Func<SettingsDraft, string> _onApply;
        private readonly Action _onEditProjects;
        private readonly Action<bool> _onCaptureChanged;
        private bool _captureActive = false;

        public SidebarSettingsForm(
            double scale,
            bool light,
            SettingsDraft initial,
            Rectangle anchorWorkArea,
            Func<SettingsDraft, string> onApply,
            Action onEditProjects,
            Action<bool> onCaptureChanged)
        {
            _scale = Math.Max(1.0, scale);
            _light = light;
            _onApply = onApply;
            _onEditProjects = onEditProjects;
            _onCaptureChanged = onCaptureChanged;

            Color bg = _light ? Color.FromArgb(248, 249, 251) : Color.FromArgb(30, 32, 37);
            Color fg = _light ? Color.FromArgb(28, 34, 44) : Color.FromArgb(234, 237, 242);
            Color ctrlBg = _light ? Color.White : Color.FromArgb(42, 45, 52);
            Color btnBg = _light ? Color.FromArgb(236, 239, 244) : Color.FromArgb(52, 56, 66);
            Color borderColor = _light ? Color.FromArgb(206, 211, 220) : Color.FromArgb(72, 77, 88);
            Color dividerColor = _light ? Color.FromArgb(224, 228, 235) : Color.FromArgb(52, 56, 66);
            Color accentBg = _light ? Color.FromArgb(37, 99, 235) : Color.FromArgb(59, 130, 246);
            _hintColor = _light ? Color.FromArgb(105, 113, 126) : Color.FromArgb(156, 163, 175);
            _errorColor = _light ? Color.FromArgb(200, 38, 38) : Color.FromArgb(248, 113, 113);

            _sectionFont = new Font("Microsoft YaHei UI", (float)(13.0 * _scale), FontStyle.Bold, GraphicsUnit.Pixel);
            _bodyFont = new Font("Microsoft YaHei UI", (float)(12.5 * _scale), FontStyle.Regular, GraphicsUnit.Pixel);
            _boldBodyFont = new Font("Microsoft YaHei UI", (float)(12.5 * _scale), FontStyle.Bold, GraphicsUnit.Pixel);
            _hintFont = new Font("Microsoft YaHei UI", (float)(11.2 * _scale), FontStyle.Regular, GraphicsUnit.Pixel);

            Text = "Antigravity 侧边栏设置";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = bg;
            ForeColor = fg;
            Font = _bodyFont;
            ClientSize = new Size(S(444), S(380));

            int left = Math.Max(anchorWorkArea.Left + S(16), anchorWorkArea.Left + (anchorWorkArea.Width - Width) / 2);
            int top = Math.Max(anchorWorkArea.Top + S(16), anchorWorkArea.Top + (anchorWorkArea.Height - Height) / 2);
            Location = new Point(left, top);

            // Section 1: Wake Hotkeys
            var lblSec1 = new Label
            {
                Text = "唤醒快捷键",
                Font = _sectionFont,
                ForeColor = fg,
                AutoSize = false,
                Bounds = new Rectangle(S(18), S(14), S(408), S(22))
            };
            Controls.Add(lblSec1);

            var lblHotkey = new Label
            {
                Text = "全局快捷键",
                Font = _bodyFont,
                ForeColor = fg,
                TextAlign = ContentAlignment.MiddleLeft,
                Bounds = new Rectangle(S(18), S(42), S(82), S(28))
            };
            Controls.Add(lblHotkey);

            _hotkeyBox = new HotkeyCaptureBox(_light);
            _hotkeyBox.Font = _boldBodyFont;
            _hotkeyBox.Bounds = new Rectangle(S(104), S(43), S(198), S(26));
            _hotkeyBox.HotkeySpec = initial.HotkeySpec;
            _hotkeyBox.CaptureStateChanged += OnBoxCaptureChanged;
            _hotkeyBox.ValidationError += OnHotkeyValidationMessage;
            Controls.Add(_hotkeyBox);

            var btnClear = CreateFlatButton("清除", new Rectangle(S(308), S(42), S(56), S(28)), btnBg, fg, borderColor);
            btnClear.Click += delegate
            {
                _hotkeyBox.HotkeySpec = "none";
                SetDefaultStatusText();
            };
            Controls.Add(btnClear);

            var btnDefault = CreateFlatButton("默认", new Rectangle(S(370), S(42), S(56), S(28)), btnBg, fg, borderColor);
            btnDefault.Click += delegate
            {
                _hotkeyBox.HotkeySpec = "Ctrl+Alt+Space";
                SetDefaultStatusText();
            };
            Controls.Add(btnDefault);

            var lblHotkeyTip = new Label
            {
                Text = "点击输入框后直接按下组合键录入（Backspace 清除，Esc 取消）",
                Font = _hintFont,
                ForeColor = _hintColor,
                Bounds = new Rectangle(S(104), S(73), S(326), S(18))
            };
            Controls.Add(lblHotkeyTip);

            var lblMouse = new Label
            {
                Text = "鼠标侧键",
                Font = _bodyFont,
                ForeColor = fg,
                TextAlign = ContentAlignment.MiddleLeft,
                Bounds = new Rectangle(S(18), S(100), S(82), S(26))
            };
            Controls.Add(lblMouse);

            _mouseCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat,
                Font = _bodyFont,
                BackColor = ctrlBg,
                ForeColor = fg,
                Bounds = new Rectangle(S(104), S(100), S(198), S(26))
            };
            _mouseCombo.Items.Add("关闭 (None)");
            _mouseCombo.Items.Add("后退侧键 (Back)");
            _mouseCombo.Items.Add("前进侧键 (Forward)");
            _mouseCombo.SelectedIndex = (initial.MouseSideButton >= 0 && initial.MouseSideButton <= 2) ? initial.MouseSideButton : 2;
            Controls.Add(_mouseCombo);

            _chkIgnoreDesktopFg = new CheckBox
            {
                Text = "桌面版 Antigravity 位于最前方时不缩成侧边栏",
                Font = _bodyFont,
                ForeColor = fg,
                Checked = initial.IgnoreWhenDesktopForeground,
                AutoSize = false,
                Bounds = new Rectangle(S(18), S(136), S(408), S(24))
            };
            Controls.Add(_chkIgnoreDesktopFg);

            _chkPauseGame = new CheckBox
            {
                Text = "全屏游戏时自动放行鼠标侧键（键盘热键仍可用）",
                Font = _bodyFont,
                ForeColor = fg,
                Checked = initial.PauseMouseInFullscreenGame,
                AutoSize = false,
                Bounds = new Rectangle(S(18), S(163), S(408), S(24))
            };
            Controls.Add(_chkPauseGame);

            var divider = new Panel
            {
                BackColor = dividerColor,
                Bounds = new Rectangle(S(18), S(196), S(408), Math.Max(1, S(1)))
            };
            Controls.Add(divider);

            // Section 2: Top Project Bar Source
            var lblSec2 = new Label
            {
                Text = "顶部项目栏来源",
                Font = _sectionFont,
                ForeColor = fg,
                AutoSize = false,
                Bounds = new Rectangle(S(18), S(207), S(408), S(22))
            };
            Controls.Add(lblSec2);

            _radAutoProjects = new RadioButton
            {
                Text = "自动同步 Antigravity 靠前项目",
                Font = _bodyFont,
                ForeColor = fg,
                Checked = initial.AutoSyncTopProjects,
                AutoSize = false,
                Bounds = new Rectangle(S(18), S(236), S(244), S(26))
            };
            Controls.Add(_radAutoProjects);

            var lblCount = new Label
            {
                Text = "显示",
                Font = _bodyFont,
                ForeColor = _hintColor,
                TextAlign = ContentAlignment.MiddleRight,
                Bounds = new Rectangle(S(266), S(236), S(38), S(26))
            };
            Controls.Add(lblCount);

            _numAutoCount = new NumericUpDown
            {
                Minimum = 1,
                Maximum = 8,
                Value = Math.Max(1, Math.Min(8, initial.AutoProjectCount)),
                Font = _bodyFont,
                BackColor = ctrlBg,
                ForeColor = fg,
                TextAlign = HorizontalAlignment.Center,
                Bounds = new Rectangle(S(308), S(237), S(54), S(24))
            };
            Controls.Add(_numAutoCount);

            var lblUnit = new Label
            {
                Text = "个",
                Font = _bodyFont,
                ForeColor = _hintColor,
                TextAlign = ContentAlignment.MiddleLeft,
                Bounds = new Rectangle(S(366), S(236), S(26), S(26))
            };
            Controls.Add(lblUnit);

            _radManualProjects = new RadioButton
            {
                Text = "使用自定义清单 (projects.txt)",
                Font = _bodyFont,
                ForeColor = fg,
                Checked = !initial.AutoSyncTopProjects,
                AutoSize = false,
                Bounds = new Rectangle(S(18), S(268), S(244), S(26))
            };
            Controls.Add(_radManualProjects);

            _btnEditProjects = CreateFlatButton("编辑清单...", new Rectangle(S(276), S(267), S(100), S(26)), btnBg, fg, borderColor);
            _btnEditProjects.Click += delegate
            {
                if (_onEditProjects != null) _onEditProjects();
            };
            Controls.Add(_btnEditProjects);

            EventHandler syncProjectControls = delegate
            {
                _numAutoCount.Enabled = _radAutoProjects.Checked;
            };
            _radAutoProjects.CheckedChanged += syncProjectControls;
            _radManualProjects.CheckedChanged += syncProjectControls;
            syncProjectControls(this, EventArgs.Empty);

            _statusLabel = new Label
            {
                Font = _hintFont,
                ForeColor = _hintColor,
                AutoSize = false,
                Bounds = new Rectangle(S(18), S(303), S(408), S(28))
            };
            SetDefaultStatusText();
            Controls.Add(_statusLabel);

            var btnCancel = CreateFlatButton("取消", new Rectangle(S(244), S(338), S(82), S(30)), btnBg, fg, borderColor);
            btnCancel.Click += delegate { Close(); };
            Controls.Add(btnCancel);

            var btnSave = CreateFlatButton("保存并生效", new Rectangle(S(334), S(338), S(92), S(30)), accentBg, Color.White, accentBg);
            btnSave.Font = _boldBodyFont;
            btnSave.Click += OnSaveClick;
            Controls.Add(btnSave);

            Load += delegate
            {
                Native.SetImmersiveDarkMode(Handle, !_light);
                btnSave.Focus();
            };
            FormClosed += delegate
            {
                if (_captureActive)
                {
                    _captureActive = false;
                    if (_onCaptureChanged != null) _onCaptureChanged(false);
                }
            };
        }

        private int S(double dip)
        {
            return (int)Math.Round(dip * _scale);
        }

        private Button CreateFlatButton(string text, Rectangle bounds, Color bg, Color fg, Color border)
        {
            var btn = new Button
            {
                Text = text,
                Bounds = bounds,
                FlatStyle = FlatStyle.Flat,
                BackColor = bg,
                ForeColor = fg,
                Font = _bodyFont,
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = border;
            return btn;
        }

        private void SetDefaultStatusText()
        {
            _statusLabel.ForeColor = _hintColor;
            _statusLabel.Text = "F11（H-Super）与上述快捷键可同时使用，保存后立即生效。";
        }

        private void OnBoxCaptureChanged(bool capturing)
        {
            _captureActive = capturing;
            if (_onCaptureChanged != null) _onCaptureChanged(capturing);
        }

        private void OnHotkeyValidationMessage(string msg)
        {
            if (string.IsNullOrEmpty(msg))
            {
                SetDefaultStatusText();
            }
            else
            {
                _statusLabel.ForeColor = _errorColor;
                _statusLabel.Text = msg;
            }
        }

        private void OnSaveClick(object sender, EventArgs e)
        {
            var draft = new SettingsDraft
            {
                HotkeySpec = _hotkeyBox.HotkeySpec,
                MouseSideButton = _mouseCombo.SelectedIndex,
                IgnoreWhenDesktopForeground = _chkIgnoreDesktopFg.Checked,
                PauseMouseInFullscreenGame = _chkPauseGame.Checked,
                AutoSyncTopProjects = _radAutoProjects.Checked,
                AutoProjectCount = (int)_numAutoCount.Value
            };

            if (_onApply != null)
            {
                string err = _onApply(draft);
                if (!string.IsNullOrEmpty(err))
                {
                    _statusLabel.ForeColor = _errorColor;
                    _statusLabel.Text = err;
                    return;
                }
            }
            Close();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && !_hotkeyBox.IsCapturing)
            {
                Close();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _sectionFont.Dispose();
                _bodyFont.Dispose();
                _boldBodyFont.Dispose();
                _hintFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // --- High-Speed Warm-Standby Daemon Controller ---
    internal sealed class SidebarDaemon : IDisposable
    {
        private const int HOTKEY_ID = 0x4147;

        private readonly EventWaitHandle _toggleEvent;
        private readonly EventWaitHandle _exitEvent;
        private readonly bool _startHidden;
        private readonly MessageHostControl _marshalCtrl;
        private readonly Thread _signalThread;
        private readonly System.Windows.Forms.Timer _watchTimer;
        private readonly ManualResetEventSlim _titleChangedSignal = new ManualResetEventSlim(false);
        private readonly Stopwatch _openWatch = new Stopwatch();
        private readonly Stopwatch _lastToggleWatch = new Stopwatch();
        private readonly Stopwatch _busyWatch = new Stopwatch();
        private readonly Stopwatch _guardDebounceWatch = new Stopwatch();

        private string _registeredHotkeySpec = string.Empty;
        private bool _hotkeyRegistered = false;
        private Native.LowLevelMouseProc _mouseHookDelegate;
        private IntPtr _mouseHook = IntPtr.Zero;
        private Thread _mouseHookThread;
        private uint _mouseHookThreadId = 0;
        private IntPtr _marshalHwnd = IntPtr.Zero;
        private volatile int _hookedMouseButton = 0;
        private volatile bool _bypassMouseForGame = false;
        private volatile bool _bypassMouseForDesktopAgy = false;
        private bool _passThroughXButton = false;
        private volatile IntPtr _lastNonAgyHwnd = IntPtr.Zero;

        private ProjectStripBar _bar;
        private SwitchCurtainForm _curtain;
        private SidebarSettingsForm _settingsForm;
        private ContextMenuStrip _barContextMenu;
        private FileSystemWatcher _configWatcher;
        private int _configReloadPending = 0;
        private Native.SavedState _savedState;

        private volatile IntPtr _hwnd = IntPtr.Zero;
        private volatile uint _agyPid = 0;
        private Native.MONITORINFO _mi;
        private double _scale = 1.0;
        private int _margin = 10;
        private int _bL, _bT, _bR, _bB;

        private Native.WinEventDelegate _winEventDelegate;
        private IntPtr _hookFgCapture = IntPtr.Zero;
        private IntPtr _hookNameChange = IntPtr.Zero;
        private Native.WinEventDelegate _desktopGuardDelegate;
        private IntPtr _hookDesktopFg = IntPtr.Zero;
        private IntPtr _hookDesktopUnmin = IntPtr.Zero;
        private IntPtr _hookDesktopShow = IntPtr.Zero;
        private IntPtr _lastGuardHandledHwnd = IntPtr.Zero;
        private Native.WinEventDelegate _coldCatchDelegate;
        private IntPtr _hookColdCatch = IntPtr.Zero;
        private volatile IntPtr _coldCaughtHwnd = IntPtr.Zero;

        private volatile bool _sidebarOpen = false;
        private bool _wasMinimizedFromSidebar = false;
        private bool _isPinned = false;
        private bool _hasAcquiredFocusSinceOpen = false;
        private bool _openedViaColdLaunch = false;
        private int _dockTargetX, _dockTargetY, _dockActualW, _dockActualH;
        private volatile bool _isBusy = false;
        private volatile bool _isSwitchingProject = false;
        private volatile bool _isModalUiOpen = false;
        private volatile bool _isCapturingHotkey = false;
        private volatile bool _closeRequestedAfterSwitch = false;
        private ProjectEntry _pendingSwitchEntry = null;
        private volatile bool _expectingTitleChange = false;
        private volatile string _oldTitleBeforeSwitch = string.Empty;
        private bool _disposed = false;
        private int _focusLostStreakMs = 0;
        private int _tickCount = 0;

        private DateTime _configLastWriteUtc = DateTime.MinValue;
        private DateTime _projectsLastWriteUtc = DateTime.MinValue;
        private DateTime _autoProjLastWriteUtc = DateTime.MinValue;
        private long _autoProjLastLength = -1;
        private bool _lastLoadedAutoSync = true;
        private int _lastLoadedAutoCount = 5;
        private List<ProjectEntry> _projects = new List<ProjectEntry>();
        private ActiveRouteInfo _cachedRoute = null;
        private int _routeProbeInFlight = 0;
        private string _lastObservedWinTitle = string.Empty;
        private readonly Dictionary<string, string> _lastSeenConvByProject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public SidebarDaemon(EventWaitHandle toggleEvent, EventWaitHandle exitEvent, bool startHidden)
        {
            _toggleEvent = toggleEvent;
            _exitEvent = exitEvent;
            _startHidden = startHidden;

            // Hidden message host whose handle receives direct WM_HOTKEY (<1ms) and marshals background signals
            _marshalCtrl = new MessageHostControl();
            _marshalCtrl.HotkeyPressed += HandleToggle;
            _marshalHwnd = _marshalCtrl.Handle;

            _savedState = Native.LoadState();
            if (_savedState != null && _savedState.LastHwnd != 0)
            {
                IntPtr cachedH = new IntPtr(_savedState.LastHwnd);
                if (Native.IsValidAntigravityWindow(cachedH))
                {
                    _hwnd = cachedH;
                    uint cPid;
                    Native.GetWindowThreadProcessId(cachedH, out cPid);
                    _agyPid = cPid;
                    UiaProjectSwitcher.WarmUpAccessibilityAsync(cachedH);
                }
            }
            ReloadFilesIfChanged(force: true);
            RefreshMouseBypassFlags(Native.GetForegroundWindow());
            SyncRegisteredHotkey();
            SyncMouseHook();
            InstallDesktopGuardHook();
            InstallConfigWatcher();

            _watchTimer = new System.Windows.Forms.Timer { Interval = 80 };
            _watchTimer.Tick += OnWatchTick;

            _signalThread = new Thread(WaitSignalLoop) { IsBackground = true };
        }

        // Zero-CPU background watcher so manual edits to config.ini apply immediately even while standby!
        private void InstallConfigWatcher()
        {
            try
            {
                if (!Directory.Exists(Native.BaseDir)) return;
                _configWatcher = new FileSystemWatcher(Native.BaseDir, "config.ini");
                _configWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                FileSystemEventHandler onChanged = delegate { ScheduleConfigReload(); };
                RenamedEventHandler onRenamed = delegate { ScheduleConfigReload(); };
                _configWatcher.Changed += onChanged;
                _configWatcher.Created += onChanged;
                _configWatcher.Renamed += onRenamed;
                _configWatcher.EnableRaisingEvents = true;
            }
            catch { }
        }

        private void ScheduleConfigReload()
        {
            if (_disposed) return;
            if (Interlocked.CompareExchange(ref _configReloadPending, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(220);
                Interlocked.Exchange(ref _configReloadPending, 0);
                SafeBeginInvoke(() =>
                {
                    if (_disposed || _isCapturingHotkey) return;
                    bool projChanged = ReloadFilesIfChanged(force: false);
                    SyncRegisteredHotkey();
                    SyncMouseHook();
                    RefreshMouseBypassFlags(Native.GetForegroundWindow());
                    if (projChanged && _sidebarOpen && _bar != null && !_bar.IsDisposed)
                    {
                        _bar.UpdateProjects(_projects);
                        if (Native.IsWindow(_hwnd))
                            _bar.SyncActiveState(_cachedRoute, Native.GetTitle(_hwnd), redrawIfChanged: true);
                    }
                });
            });
        }

        // Permanent 0%-CPU foreground, un-minimize & tray-show guard: whenever Antigravity is opened/restored OUTSIDE our sidebar trigger
        // (desktop icon, taskbar, tray), automatically rescue it from Electron's saved narrow bounds & heal NormalRect!
        private void InstallDesktopGuardHook()
        {
            UnhookDesktopGuard();
            _desktopGuardDelegate = OnGlobalDesktopGuardEvent;
            _hookDesktopFg = Native.SetWinEventHook(
                Native.EVENT_SYSTEM_FOREGROUND,
                Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _desktopGuardDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
            _hookDesktopUnmin = Native.SetWinEventHook(
                Native.EVENT_SYSTEM_MINIMIZEEND,
                Native.EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero, _desktopGuardDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
            _hookDesktopShow = Native.SetWinEventHook(
                Native.EVENT_OBJECT_SHOW,
                Native.EVENT_OBJECT_SHOW,
                IntPtr.Zero, _desktopGuardDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        }

        private void UnhookDesktopGuard()
        {
            if (_hookDesktopFg != IntPtr.Zero)
            {
                Native.UnhookWinEvent(_hookDesktopFg);
                _hookDesktopFg = IntPtr.Zero;
            }
            if (_hookDesktopUnmin != IntPtr.Zero)
            {
                Native.UnhookWinEvent(_hookDesktopUnmin);
                _hookDesktopUnmin = IntPtr.Zero;
            }
            if (_hookDesktopShow != IntPtr.Zero)
            {
                Native.UnhookWinEvent(_hookDesktopShow);
                _hookDesktopShow = IntPtr.Zero;
            }
        }

        private void RescueDesktopWindowIfNeeded(IntPtr targetHwnd)
        {
            if (_sidebarOpen || _isBusy || _disposed || targetHwnd == IntPtr.Zero || !Native.IsWindow(targetHwnd)) return;
            if (!Native.IsMainAppWindowStyle(targetHwnd)) return;
            if (!Native.IsWindowVisible(targetHwnd) || Native.IsIconic(targetHwnd)) return;

            IntPtr hMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
            var wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT)) };
            if (!Native.GetWindowPlacement(targetHwnd, ref wp)) return;

            Native.RECT desktopRect = (_savedState != null && _savedState.HasPlacement)
                ? _savedState.NormalRect
                : Native.BuildDefaultNormalRect(hMon);

            Native.RECT vis = Native.GetVisibleRect(targetHwnd);
            if (!Native.IsZoomed(targetHwnd) &&
                (Native.IsCurrentlyDockedSidebar(targetHwnd) || Native.IsRectOffscreenParked(vis, hMon)))
            {
                // Electron restored its persisted narrow sidebar or off-screen parked bounds (e.g. opened from system tray!) -> snap straight back to desktop mode!
                Native.SetWindowBorderColor(targetHwnd, null);
                Native.SetWindowPos(targetHwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                wp.rcNormalPosition = desktopRect;
                wp.flags = 0;
                wp.showCmd = (_savedState == null || !_savedState.HasPlacement || _savedState.WasMaximized)
                    ? Native.SW_SHOWMAXIMIZED
                    : Native.SW_SHOWNORMAL;
                Native.SetWindowPlacement(targetHwnd, ref wp);
            }
            else if (Native.IsZoomed(targetHwnd) && !Native.IsPlausibleDesktopNormalRect(wp.rcNormalPosition, hMon))
            {
                // Already maximized, silently heal stale narrow/offscreen rcNormalPosition (Electron sometimes rewrites norm on SW_RESTORE/MAXIMIZE!)
                wp.rcNormalPosition = desktopRect;
                Native.SetWindowPlacement(targetHwnd, ref wp);
            }
        }

        private void RefreshMouseBypassFlags(IntPtr fgHwnd)
        {
            if (_sidebarOpen)
            {
                _bypassMouseForGame = false;
                _bypassMouseForDesktopAgy = false;
                return;
            }
            _bypassMouseForGame = (fgHwnd != IntPtr.Zero) && Native.PauseMouseInFullscreenGame && Native.IsFullscreenGameWindow(fgHwnd);
            _bypassMouseForDesktopAgy = IsDesktopAntigravityForegroundCore(fgHwnd);
        }

        private void OnGlobalDesktopGuardEvent(IntPtr hWinEventHook, uint eventType, IntPtr targetHwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (_disposed || targetHwnd == IntPtr.Zero || idObject != Native.OBJID_WINDOW || idChild != 0) return;

            if (eventType == Native.EVENT_SYSTEM_FOREGROUND)
            {
                // Update precomputed 0-cost flags on foreground changes so WH_MOUSE_LL never runs cross-process IPC!
                RefreshMouseBypassFlags(targetHwnd);

                // While sidebar is open & pinned, track the user's latest external working window so closing restores to it (not a stale window!)
                if (_sidebarOpen && !IsFocusInsideSidebarFamily(targetHwnd) && Native.IsWindowVisible(targetHwnd) && !Native.IsIconic(targetHwnd))
                {
                    var extCls = new StringBuilder(64);
                    Native.GetClassName(targetHwnd, extCls, extCls.Capacity);
                    string ec = extCls.ToString();
                    if (!ec.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) &&
                        !ec.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) &&
                        !ec.Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase) &&
                        ec.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        if (_savedState != null) _savedState.PrevFg = targetHwnd.ToInt64();
                    }
                }
            }

            if (_sidebarOpen || _isBusy) return;

            // Ultra-fast class filter (99% of system events exit here in microseconds!)
            var cls = new StringBuilder(64);
            Native.GetClassName(targetHwnd, cls, cls.Capacity);
            if (!cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)) return;

            if (!Native.IsValidAntigravityWindow(targetHwnd)) return;

            _wasMinimizedFromSidebar = false;
            IntPtr prevKnown = _hwnd;
            _hwnd = targetHwnd;
            uint gPid;
            Native.GetWindowThreadProcessId(targetHwnd, out gPid);
            _agyPid = gPid;
            if (targetHwnd != prevKnown)
                UiaProjectSwitcher.WarmUpAccessibilityAsync(targetHwnd);
            RefreshMouseBypassFlags(Native.GetForegroundWindow());

            // Always run immediate idempotent check, and debounce follow-up timers by 120ms (never permanently lock out same HWND!)
            RescueDesktopWindowIfNeeded(targetHwnd);
            if (_guardDebounceWatch.IsRunning && _guardDebounceWatch.ElapsedMilliseconds < 120 && targetHwnd == _lastGuardHandledHwnd)
                return;

            _lastGuardHandledHwnd = targetHwnd;
            _guardDebounceWatch.Restart();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(110);
                SafeBeginInvoke(() => RescueDesktopWindowIfNeeded(targetHwnd));
                Thread.Sleep(180);
                SafeBeginInvoke(() => RescueDesktopWindowIfNeeded(targetHwnd));
                Thread.Sleep(260);
                SafeBeginInvoke(() => RescueDesktopWindowIfNeeded(targetHwnd));
            });
        }

        // Dedicated zero-blocking thread for WH_MOUSE_LL so sidebar animations or Antigravity cold-launch NEVER stall mouse or trigger LowLevelHooksTimeout!
        private void SyncMouseHook()
        {
            int desired = Native.MouseSideButton;
            if (desired == _hookedMouseButton && (desired == 0 || (_mouseHookThread != null && _mouseHookThread.IsAlive)))
                return;

            UninstallMouseHook();
            if (desired == 1 || desired == 2)
            {
                _hookedMouseButton = desired;
                var ready = new ManualResetEventSlim(false);
                _mouseHookThread = new Thread(() =>
                {
                    _mouseHookThreadId = Native.GetCurrentThreadId();
                    _mouseHookDelegate = MouseHookCallback;
                    IntPtr hMod = Native.GetModuleHandle(null);
                    _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseHookDelegate, hMod, 0);
                    if (_mouseHook == IntPtr.Zero)
                    {
                        _hookedMouseButton = 0;
                        ready.Set();
                        return;
                    }
                    ready.Set();
                    Application.Run();
                    if (_mouseHook != IntPtr.Zero)
                    {
                        Native.UnhookWindowsHookEx(_mouseHook);
                        _mouseHook = IntPtr.Zero;
                    }
                    _mouseHookThreadId = 0;
                });
                _mouseHookThread.IsBackground = true;
                _mouseHookThread.Start();
                ready.Wait(1000);
                ready.Dispose();
            }
        }

        private void UninstallMouseHook()
        {
            _hookedMouseButton = 0;
            uint tid = _mouseHookThreadId;
            if (tid != 0)
            {
                Native.PostThreadMessage(tid, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                if (_mouseHookThread != null && _mouseHookThread.IsAlive)
                    _mouseHookThread.Join(300);
            }
            _mouseHookThread = null;
        }

        private bool IsDesktopAntigravityForeground()
        {
            return IsDesktopAntigravityForegroundCore(Native.GetForegroundWindow());
        }

        private bool IsDesktopAntigravityForegroundCore(IntPtr fg)
        {
            if (!Native.IgnoreWhenDesktopForeground || _sidebarOpen || fg == IntPtr.Zero)
                return false;

            IntPtr root = Native.GetAncestor(fg, Native.GA_ROOTOWNER);
            if (root == IntPtr.Zero) root = fg;

            if (!Native.IsMainAppWindowStyle(root) || !Native.IsWindowVisible(root) || Native.IsIconic(root))
                return false;

            bool isAgy = false;
            IntPtr knownHwnd = _hwnd;
            uint knownPid = _agyPid;

            if (knownHwnd != IntPtr.Zero && !Native.IsWindow(knownHwnd))
            {
                _hwnd = IntPtr.Zero;
                _agyPid = 0;
                knownHwnd = IntPtr.Zero;
                knownPid = 0;
            }

            if (knownHwnd != IntPtr.Zero && (fg == knownHwnd || root == knownHwnd))
            {
                isAgy = true;
            }
            else if (root == _lastNonAgyHwnd)
            {
                return false;
            }
            else
            {
                uint fgPid;
                Native.GetWindowThreadProcessId(root, out fgPid);

                if (knownHwnd != IntPtr.Zero && knownPid != 0 && fgPid == knownPid)
                {
                    isAgy = true;
                }
                else if (fgPid != 0)
                {
                    var cls = new StringBuilder(64);
                    Native.GetClassName(root, cls, cls.Capacity);
                    if (cls.ToString().StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            using (var p = Process.GetProcessById((int)fgPid))
                            {
                                if (p.ProcessName.Equals("Antigravity", StringComparison.OrdinalIgnoreCase))
                                {
                                    _agyPid = fgPid;
                                    if (Native.GetWindow(root, Native.GW_OWNER) == IntPtr.Zero)
                                        _hwnd = root;
                                    isAgy = true;
                                }
                                else
                                {
                                    _lastNonAgyHwnd = root;
                                }
                            }
                        }
                        catch { }
                    }
                    else
                    {
                        _lastNonAgyHwnd = root;
                    }
                }
            }

            if (!isAgy)
                return false;

            // Orphaned topmost narrow sidebar (if daemon restarted while sidebar was open) is sidebar mode, not desktop mode
            if (Native.IsCurrentlyDockedSidebar(root) && Native.IsWindowTopMost(root))
                return false;

            return true;
        }

        // Ultra-fast lock-free WH_MOUSE_LL callback on dedicated thread: ZERO IPC, ZERO allocations, immune to LowLevelHooksTimeout!
        private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == Native.WM_XBUTTONDOWN || msg == Native.WM_XBUTTONUP)
                {
                    int xbtn = (Marshal.ReadInt32(lParam, 8) >> 16) & 0xFFFF;
                    if (xbtn == _hookedMouseButton)
                    {
                        if (msg == Native.WM_XBUTTONDOWN)
                        {
                            // Pure volatile boolean / shared-heap style read (<1us): never blocks WH_MOUSE_LL!
                            if (_isCapturingHotkey)
                            {
                                _passThroughXButton = true;
                                return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                            }
                            bool fastDesktopAgy = !_sidebarOpen && Native.IgnoreWhenDesktopForeground &&
                                                  (_bypassMouseForDesktopAgy ||
                                                   (_hwnd != IntPtr.Zero && Native.GetForegroundWindow() == _hwnd && !Native.IsWindowTopMost(_hwnd)));
                            if (_bypassMouseForGame || fastDesktopAgy)
                            {
                                _passThroughXButton = true;
                                return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                            }
                            _passThroughXButton = false;
                            // Allow toggle press even during _isSwitchingProject (HandleToggle queues immediate close after switch!)
                            if (!_isBusy && _marshalHwnd != IntPtr.Zero)
                                Native.PostMessage(_marshalHwnd, Native.WM_APP_TOGGLE, IntPtr.Zero, IntPtr.Zero);
                            return (IntPtr)1;
                        }
                        else
                        {
                            if (_passThroughXButton || _bypassMouseForGame)
                            {
                                _passThroughXButton = false;
                                return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                            }
                            return (IntPtr)1;
                        }
                    }
                }
            }
            return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private void SyncRegisteredHotkey()
        {
            if (_isCapturingHotkey) return;
            string desired = (Native.HotkeySpec ?? string.Empty).Trim();
            if (string.Equals(desired, _registeredHotkeySpec, StringComparison.OrdinalIgnoreCase))
                return;

            UnregisterCurrentHotkey();
            uint mods, vk;
            if (Native.ParseHotkey(desired, out mods, out vk))
            {
                if (Native.RegisterHotKey(_marshalCtrl.Handle, HOTKEY_ID, mods, vk))
                {
                    _hotkeyRegistered = true;
                    _registeredHotkeySpec = desired;
                }
            }
            else
            {
                _registeredHotkeySpec = desired;
            }
        }

        private bool TryRegisterDesiredHotkey(string desiredSpec, out string errorMsg)
        {
            errorMsg = string.Empty;
            string desired = (desiredSpec ?? string.Empty).Trim();
            if (desired.Length == 0 || desired.Equals("none", StringComparison.OrdinalIgnoreCase) || desired.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                UnregisterCurrentHotkey();
                _registeredHotkeySpec = "none";
                return true;
            }

            uint mods, vk;
            if (!Native.ParseHotkey(desired, out mods, out vk))
            {
                errorMsg = "快捷键格式无效，请重新点击输入框录入。";
                return false;
            }

            string prevSpec = _registeredHotkeySpec;
            UnregisterCurrentHotkey();

            if (Native.RegisterHotKey(_marshalCtrl.Handle, HOTKEY_ID, mods, vk))
            {
                _hotkeyRegistered = true;
                _registeredHotkeySpec = Native.FormatHotkey(mods, vk);
                return true;
            }

            // Registration failed (occupied by OS or another app) -> restore previous hotkey immediately!
            uint prevMods, prevVk;
            if (Native.ParseHotkey(prevSpec, out prevMods, out prevVk))
            {
                if (Native.RegisterHotKey(_marshalCtrl.Handle, HOTKEY_ID, prevMods, prevVk))
                {
                    _hotkeyRegistered = true;
                    _registeredHotkeySpec = prevSpec;
                }
            }
            errorMsg = string.Format("快捷键 \"{0}\" 已被系统或其他程序占用，请换一个组合键。", desired);
            return false;
        }

        private void UnregisterCurrentHotkey()
        {
            if (_hotkeyRegistered && _marshalCtrl != null && !_marshalCtrl.IsDisposed && _marshalCtrl.IsHandleCreated)
            {
                Native.UnregisterHotKey(_marshalCtrl.Handle, HOTKEY_ID);
            }
            _hotkeyRegistered = false;
            _registeredHotkeySpec = string.Empty;
        }

        public void Run()
        {
            _signalThread.Start();

            if (_startHidden)
            {
                Native.TrimIdleMemory();
            }
            else
            {
                // Perform initial toggle immediately on launch!
                HandleToggle();

                // If ResidentMode=0 and initial action closed the sidebar, exit immediately
                if (!Native.ResidentMode && !_sidebarOpen)
                    return;
            }

            Application.Run();
        }

        private void WaitSignalLoop()
        {
            var handles = new WaitHandle[] { _toggleEvent, _exitEvent };
            while (!_disposed)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 1 || _disposed)
                {
                    SafeBeginInvoke(() => Application.ExitThread());
                    return;
                }
                if (idx == 0)
                {
                    SafeBeginInvoke(HandleToggle);
                }
            }
        }

        private void SafeBeginInvoke(Action act)
        {
            try
            {
                if (!_disposed && _marshalCtrl != null && !_marshalCtrl.IsDisposed && _marshalCtrl.IsHandleCreated)
                    _marshalCtrl.BeginInvoke(act);
            }
            catch { }
        }

        private bool ReloadFilesIfChanged(bool force)
        {
            bool configChanged = false;
            try
            {
                if (File.Exists(Native.ConfigFile))
                {
                    DateTime cw = File.GetLastWriteTimeUtc(Native.ConfigFile);
                    if (force || cw != _configLastWriteUtc)
                    {
                        _configLastWriteUtc = cw;
                        Native.LoadConfig();
                        configChanged = true;
                    }
                }
            }
            catch { }

            bool needReloadProjects = force || configChanged ||
                                      (Native.AutoSyncTopProjects != _lastLoadedAutoSync) ||
                                      (Native.AutoProjectCount != _lastLoadedAutoCount);

            // Always monitor agyhub_summaries_proto.pb so both Auto mode AND Manual mode keep ConversationId UUID bindings live!
            DateTime aw;
            long alen;
            if (Native.GetAutoProjectsFileStamp(out aw, out alen))
            {
                if (aw != _autoProjLastWriteUtc || alen != _autoProjLastLength)
                {
                    _autoProjLastWriteUtc = aw;
                    _autoProjLastLength = alen;
                    needReloadProjects = true;
                }
            }

            if (!Native.AutoSyncTopProjects || !File.Exists(Native.AntigravitySummariesProtoFile))
            {
                try
                {
                    if (File.Exists(Native.ProjectsFile))
                    {
                        DateTime pw = File.GetLastWriteTimeUtc(Native.ProjectsFile);
                        if (pw != _projectsLastWriteUtc)
                        {
                            _projectsLastWriteUtc = pw;
                            needReloadProjects = true;
                        }
                    }
                }
                catch { }
            }

            if (!needReloadProjects) return false;

            _lastLoadedAutoSync = Native.AutoSyncTopProjects;
            _lastLoadedAutoCount = Native.AutoProjectCount;
            List<ProjectEntry> nextProjects = Native.LoadEffectiveProjects();
            bool visuallyDifferent = !Native.AreProjectListsEqual(_projects, nextProjects);
            if (force || visuallyDifferent)
            {
                _projects = nextProjects;
                return true;
            }
            if (!Native.AreProjectListsRoutingEqual(_projects, nextProjects))
            {
                // Silently refresh background ConversationId / ProjectId bindings without wasting a GDI+ layered redraw!
                _projects = nextProjects;
            }
            return false;
        }

        private void EnsureBarReady(double scale, bool light, bool projectsChanged)
        {
            if (!Native.ShowTopBar)
            {
                if (_bar != null) { _bar.Hide(); }
                return;
            }

            int expectedBodyH = (int)Math.Round(Native.BarHeightDip * scale);
            bool needRecreate = (_bar == null || _bar.IsDisposed ||
                                 Math.Abs(_bar.ScaleFactor - scale) > 0.01 ||
                                 _bar.IsLight != light ||
                                 _bar.BodyHeightPx != expectedBodyH);

            if (needRecreate)
            {
                if (_bar != null) { _bar.Dispose(); _bar = null; }
                _bar = new ProjectStripBar(scale, light, _projects);
                _bar.CanAcceptClick = () => !_isBusy && _sidebarOpen;
                _bar.ProjectClicked += OnProjectClicked;
                _bar.NewConversationClicked += OnNewConversationClicked;
                _bar.SettingsClicked += OnSettingsClicked;
                _bar.ContextMenuRequested += OnBarContextMenuRequested;
                _bar.PinClicked += OnTogglePin;
            }
            else if (projectsChanged)
            {
                _bar.UpdateProjects(_projects);
            }
        }

        private void HandleToggle()
        {
            if (_disposed || _isCapturingHotkey) return;

            // Watchdog self-heal: ensure _isBusy can never permanently wedge if an OS call ever stalled
            if (_isBusy)
            {
                if (!_busyWatch.IsRunning || _busyWatch.ElapsedMilliseconds < 12000)
                    return;
                _isBusy = false;
            }

            // If user presses close/toggle while a project switch is in flight, honour their press right as the switch finishes!
            if (_isSwitchingProject)
            {
                if (_sidebarOpen)
                {
                    Interlocked.Exchange(ref _pendingSwitchEntry, null);
                    _closeRequestedAfterSwitch = true;
                }
                return;
            }

            if (_lastToggleWatch.IsRunning && _lastToggleWatch.ElapsedMilliseconds < 55) return;
            _lastToggleWatch.Restart();

            bool projChanged = ReloadFilesIfChanged(force: false);
            SyncRegisteredHotkey();
            SyncMouseHook();

            // Validate or find Antigravity window
            if (!Native.IsValidAntigravityWindow(_hwnd))
            {
                _hwnd = Native.FindAntigravityWindow(_savedState);
                if (_hwnd == IntPtr.Zero)
                {
                    // Cold launch: freeze monitor behind a click-through TOPMOST curtain BEFORE spawning Antigravity.exe
                    // so Electron's synchronous CreateWindowEx + ShowWindow(MAXIMIZED) white frame is 100% hidden!
                    _isBusy = true;
                    _busyWatch.Restart();
                    _coldCaughtHwnd = IntPtr.Zero;
                    IntPtr launchPrevFg = Native.GetForegroundWindow();

                    Native.POINT cpt;
                    Native.GetCursorPos(out cpt);
                    IntPtr cMon = Native.MonitorFromPoint(cpt, Native.MONITOR_DEFAULTTONEAREST);
                    var cMi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
                    if (!Native.GetMonitorInfo(cMon, ref cMi)) { _isBusy = false; return; }
                    double cScale = Native.GetMonitorScale(cMon);
                    int cWorkW = cMi.rcWork.Right - cMi.rcWork.Left;
                    int cWorkH = cMi.rcWork.Bottom - cMi.rcWork.Top;
                    int cMargin = (int)Math.Round(Native.MarginDip * cScale);
                    int cOffW = Math.Max((int)Math.Round(Native.MinWidthDip * cScale), Math.Min((int)Math.Round(Native.MaxWidthDip * cScale), (int)Math.Round(cWorkW * (Native.WidthPercent / 100.0)))) + (int)Math.Round(14 * cScale);
                    int cOffH = cWorkH - cMargin * 2;
                    int cOffX = cMi.rcWork.Right + 60;
                    int cOffY = cMi.rcWork.Top + cMargin;

                    var monRect = new Rectangle(
                        cMi.rcMonitor.Left,
                        cMi.rcMonitor.Top,
                        cMi.rcMonitor.Right - cMi.rcMonitor.Left,
                        cMi.rcMonitor.Bottom - cMi.rcMonitor.Top);
                    try
                    {
                        if (_curtain == null || _curtain.IsDisposed) _curtain = new SwitchCurtainForm();
                        _curtain.FreezeRegion(monRect);
                    }
                    catch { }

                    var knownPids = new HashSet<uint>();
                    foreach (var p in Process.GetProcessesByName("Antigravity"))
                    {
                        try { knownPids.Add((uint)p.Id); } catch { }
                    }

                    bool coldLight = Native.IsWindowsLightTheme();
                    bool hookCloaked = false, hookAddedLayered = false;
                    int uncloakedOffscreenForPaint = 0;
                    _coldCatchDelegate = (hHook, evType, evHwnd, idObj, idChild, dwThread, dwTime) =>
                    {
                        if (idObj != Native.OBJID_WINDOW || idChild != 0 || evHwnd == IntPtr.Zero) return;
                        if (_coldCaughtHwnd != IntPtr.Zero && evHwnd == _coldCaughtHwnd)
                        {
                            if (Volatile.Read(ref uncloakedOffscreenForPaint) == 0)
                            {
                                Native.TryInstantCloakAndParkOffscreen(evHwnd, cOffX, cOffY, cOffW, cOffH, ref hookCloaked, ref hookAddedLayered);
                                if (_curtain != null && !_curtain.IsDisposed && _curtain.Visible)
                                    Native.SetWindowPos(_curtain.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                            }
                            else
                            {
                                // Keep parked at right edge (Vis.Left ~ monitorRight - 2) strictly below the TOPMOST desktop curtain while Chromium paints!
                                Native.RECT er;
                                int ppBLeft, ppBTop, ppBRight, ppBBot;
                                Native.GetInvisibleBorders(evHwnd, out ppBLeft, out ppBTop, out ppBRight, out ppBBot);
                                if (ppBLeft <= 0) ppBLeft = 12;
                                int ppX = (cOffX - 60) - ppBLeft - 2;
                                if (Native.IsZoomed(evHwnd) || (Native.GetWindowRect(evHwnd, out er) && er.Left < ppX - 30))
                                    Native.SetWindowPos(evHwnd, Native.HWND_NOTOPMOST, ppX, cOffY, cOffW, cOffH, Native.SWP_NOACTIVATE);
                                if (_curtain != null && !_curtain.IsDisposed && _curtain.Visible)
                                    Native.SetWindowPos(_curtain.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                            }
                            return;
                        }
                        var cls = new StringBuilder(64);
                        Native.GetClassName(evHwnd, cls, cls.Capacity);
                        if (!cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)) return;
                        if (!Native.IsMainAppWindowStyle(evHwnd)) return;
                        uint pid;
                        Native.GetWindowThreadProcessId(evHwnd, out pid);
                        bool known;
                        lock (knownPids) { known = knownPids.Contains(pid); }
                        if (!known)
                        {
                            try
                            {
                                using (var proc = Process.GetProcessById((int)pid))
                                {
                                    if (!proc.ProcessName.Equals("Antigravity", StringComparison.OrdinalIgnoreCase)) return;
                                    lock (knownPids) { knownPids.Add(pid); }
                                }
                            }
                            catch { return; }
                        }
                        _coldCaughtHwnd = evHwnd;
                        Native.TryInstantCloakAndParkOffscreen(evHwnd, cOffX, cOffY, cOffW, cOffH, ref hookCloaked, ref hookAddedLayered);
                        if (_curtain != null && !_curtain.IsDisposed && _curtain.Visible)
                            Native.SetWindowPos(_curtain.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                    };

                    _hookColdCatch = Native.SetWinEventHook(
                        Native.EVENT_OBJECT_CREATE,
                        Native.EVENT_OBJECT_LOCATIONCHANGE,
                        IntPtr.Zero, _coldCatchDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT);

                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        bool preCloaked = false, preAddedLayered = false;
                        IntPtr launched = IntPtr.Zero;
                        try
                        {
                            launched = Native.LaunchAndFindAntigravity(
                                cOffX, cOffY, cOffW, cOffH,
                                coldLight,
                                knownPids,
                                () => _coldCaughtHwnd,
                                () =>
                                {
                                    SafeBeginInvoke(() =>
                                    {
                                        if (_curtain != null && !_curtain.IsDisposed)
                                            _curtain.InstantHideAndFreeBuffer();
                                    });
                                },
                                () =>
                                {
                                    bool hadHookLayered = hookAddedLayered;
                                    Interlocked.Exchange(ref uncloakedOffscreenForPaint, 1);
                                    hookCloaked = false;
                                    hookAddedLayered = false;
                                    return hadHookLayered;
                                },
                                out preCloaked, out preAddedLayered);
                        }
                        catch { }
                        finally
                        {
                            SafeBeginInvoke(() =>
                            {
                                if (_hookColdCatch != IntPtr.Zero)
                                {
                                    Native.UnhookWinEvent(_hookColdCatch);
                                    _hookColdCatch = IntPtr.Zero;
                                }
                                bool finalCloaked = preCloaked || hookCloaked;
                                bool finalAddedLayered = preAddedLayered || hookAddedLayered;

                                if (_disposed || launched == IntPtr.Zero || !Native.IsWindow(launched))
                                {
                                    if (_curtain != null && !_curtain.IsDisposed) _curtain.InstantHideAndFreeBuffer();
                                    _lastToggleWatch.Restart();
                                    _isBusy = false;
                                    if (finalCloaked && launched != IntPtr.Zero && Native.IsWindow(launched))
                                    {
                                        Native.SetLayeredWindowAttributes(launched, 0, 255, Native.LWA_ALPHA);
                                        if (finalAddedLayered)
                                        {
                                            int ex = Native.GetWindowLong(launched, Native.GWL_EXSTYLE);
                                            Native.SetWindowLong(launched, Native.GWL_EXSTYLE, ex & ~Native.WS_EX_LAYERED);
                                        }
                                        Native.SetDwmTransitionsDisabled(launched, false);
                                    }
                                    return;
                                }
                                _hwnd = launched;
                                _wasMinimizedFromSidebar = false;
                                // Keep _isBusy=true and _curtain UP straight into OpenSidebar until _hwnd is parked off-screen!
                                OpenSidebar(projChanged, isColdLaunch: true, overridePrevFg: launchPrevFg, preCloaked: finalCloaked, preAddedLayered: finalAddedLayered);
                            });
                        }
                    });
                    return;
                }
                _wasMinimizedFromSidebar = false;
            }

            bool visible = Native.IsWindowVisible(_hwnd) && !Native.IsIconic(_hwnd);
            bool orphanedSidebar = !_sidebarOpen && visible && Native.IsCurrentlyDockedSidebar(_hwnd) && Native.IsWindowTopMost(_hwnd);

            if (_sidebarOpen || orphanedSidebar)
            {
                CloseSidebar(restorePrevFocus: true);
            }
            else
            {
                if (IsDesktopAntigravityForeground())
                    return;
                OpenSidebar(projChanged, isColdLaunch: false, overridePrevFg: IntPtr.Zero, preCloaked: false, preAddedLayered: false);
            }
        }

        private void OpenSidebar(bool projChanged, bool isColdLaunch, IntPtr overridePrevFg, bool preCloaked, bool preAddedLayered)
        {
            _isBusy = true;
            _busyWatch.Restart();
            _closeRequestedAfterSwitch = false;
            _isPinned = false;
            _focusLostStreakMs = 0;
            _tickCount = 0;

            IntPtr fg = (overridePrevFg != IntPtr.Zero) ? overridePrevFg : Native.GetForegroundWindow();
            IntPtr prevFg = (fg != IntPtr.Zero && fg != _hwnd) ? fg : IntPtr.Zero;

            Native.POINT pt;
            Native.GetCursorPos(out pt);
            IntPtr hMon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);

            _mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (!Native.GetMonitorInfo(hMon, ref _mi)) { _isBusy = false; return; }

            _scale = Native.GetMonitorScale(hMon);
            _margin = (int)Math.Round(Native.MarginDip * _scale);
            uint oPid;
            Native.GetWindowThreadProcessId(_hwnd, out oPid);
            _agyPid = oPid;

            bool light = Native.IsWindowsLightTheme();

            _savedState.LastHwnd = _hwnd.ToInt64();
            _savedState.PrevFg = prevFg.ToInt64();
            // Never capture placement from a cold-launched window we just parked off-screen ourselves!
            if (!isColdLaunch)
            {
                Native.CaptureNormalPlacementIfNotSidebar(_hwnd, _savedState);
            }
            else if (!_savedState.HasPlacement || !Native.IsPlausibleDesktopNormalRect(_savedState.NormalRect, hMon))
            {
                _savedState.HasPlacement = true;
                _savedState.WasMaximized = true;
                _savedState.NormalRect = Native.BuildDefaultNormalRect(hMon);
            }

            int workW = _mi.rcWork.Right - _mi.rcWork.Left;
            int workH = _mi.rcWork.Bottom - _mi.rcWork.Top;

            int desiredVisW = (int)Math.Round(workW * (Native.WidthPercent / 100.0));
            int minW = (int)Math.Round(Native.MinWidthDip * _scale);
            int maxW = (int)Math.Round(Native.MaxWidthDip * _scale);
            desiredVisW = Math.Max(minW, Math.Min(maxW, desiredVisW));
            if (desiredVisW > workW - _margin * 2) desiredVisW = workW - _margin * 2;

            int barBodyPx = (int)Math.Round(Native.BarHeightDip * _scale);
            int overlapPx = Math.Max(0, Math.Min(barBodyPx - (int)Math.Round(22 * _scale), (int)Math.Round(Native.OverlapDip * _scale)));
            int barNetAbove = Native.ShowTopBar ? (barBodyPx - overlapPx) : 0;
            int topOffset = _margin + barNetAbove;
            int desiredVisH = workH - topOffset - _margin;

            bool wasVisible = Native.IsWindowVisible(_hwnd);
            bool wasIconic = Native.IsIconic(_hwnd);
            bool wasZoomed = Native.IsZoomed(_hwnd);
            bool fastReopen = (!isColdLaunch && _wasMinimizedFromSidebar && wasIconic);

            Native.SetDwmTransitionsDisabled(_hwnd, true);
            bool addedLayered = preAddedLayered;
            bool cloaked = preCloaked;

            try
            {
                // On cold launch (when LaunchAndFindAntigravity already uncloaked & painted off-screen behind the 6px bezel guard),
                // DO NOT re-add/strip WS_EX_LAYERED! Re-toggling WS_EX_LAYERED tears down Chromium's DirectComposition surface right before slide-in!
                if (!cloaked && !isColdLaunch)
                {
                    int origEx = Native.GetWindowLong(_hwnd, Native.GWL_EXSTYLE);
                    addedLayered = (origEx & Native.WS_EX_LAYERED) == 0;
                    if (addedLayered)
                        Native.SetWindowLong(_hwnd, Native.GWL_EXSTYLE, origEx | Native.WS_EX_LAYERED);
                    Native.SetLayeredWindowAttributes(_hwnd, 0, 0, Native.LWA_ALPHA);
                    cloaked = true;
                }

                // Use cached invisible borders if available so we pre-set exact narrow size BEFORE un-minimizing!
                if (_savedState.HasBorders)
                {
                    _bL = _savedState.BorderL; _bT = _savedState.BorderT; _bR = _savedState.BorderR; _bB = _savedState.BorderB;
                }
                else
                {
                    _bL = (int)Math.Round(7 * _scale);
                    _bT = 0;
                    _bR = _bL;
                    _bB = _bL;
                }

                int reqW = desiredVisW + _bL + _bR;
                int reqH = desiredVisH + _bT + _bB;
                int targetX = _mi.rcWork.Right - _margin - reqW + _bR;
                int targetY = _mi.rcWork.Top + topOffset - _bT;
                int startX = _mi.rcWork.Right - _bL + 24;

                // KEY SPEEDUP: Pre-set wp.rcNormalPosition to exact narrow sidebar dimensions BEFORE ShowWindow(SW_SHOWNORMAL)!
                // Also handles windows hidden in tray (!wasVisible) cleanly!
                if (!wasVisible || wasIconic || wasZoomed)
                {
                    var wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT)) };
                    if (Native.GetWindowPlacement(_hwnd, ref wp))
                    {
                        wp.flags = 0;
                        wp.showCmd = wasIconic ? Native.SW_SHOWMINIMIZED : Native.SW_SHOWNORMAL;
                        wp.rcNormalPosition = new Native.RECT
                        {
                            Left = targetX,
                            Top = targetY,
                            Right = targetX + reqW,
                            Bottom = targetY + reqH
                        };
                        Native.SetWindowPlacement(_hwnd, ref wp);
                    }
                    Native.ShowWindow(_hwnd, Native.SW_SHOWNORMAL);
                }

                IntPtr zOrder = Native.TopMost ? Native.HWND_TOPMOST : Native.HWND_TOP;
                Native.SetRoundedCorners(_hwnd);
                if (Native.ShowTopBar)
                    Native.SetWindowBorderColor(_hwnd, Native.GetUnifiedBorderColor(light));

                // Move immediately off-screen right and ALWAYS measure live invisible borders on this unmaximized HWND
                // (prevents 22px post-slide top-bar width jump when frameless Electron cold-launch has 0px borders vs 11px!)
                Native.SetWindowPos(_hwnd, zOrder, startX, targetY, reqW, reqH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);

                int liveBL, liveBT, liveBR, liveBB;
                Native.GetInvisibleBorders(_hwnd, out liveBL, out liveBT, out liveBR, out liveBB);
                if (!_savedState.HasBorders || liveBL != _bL || liveBT != _bT || liveBR != _bR || liveBB != _bB)
                {
                    _bL = liveBL; _bT = liveBT; _bR = liveBR; _bB = liveBB;
                    _savedState.HasBorders = true;
                    _savedState.BorderL = _bL; _savedState.BorderT = _bT; _savedState.BorderR = _bR; _savedState.BorderB = _bB;
                    reqW = desiredVisW + _bL + _bR;
                    reqH = desiredVisH + _bT + _bB;
                    targetX = _mi.rcWork.Right - _margin - reqW + _bR;
                    targetY = _mi.rcWork.Top + topOffset - _bT;
                    startX = _mi.rcWork.Right - _bL + 24;
                    Native.SetWindowPos(_hwnd, zOrder, startX, targetY, reqW, reqH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                }

                Native.RECT actualFull;
                Native.GetWindowRect(_hwnd, out actualFull);
                int actualW = actualFull.Right - actualFull.Left;
                int actualH = actualFull.Bottom - actualFull.Top;
                int visibleW = actualW - _bL - _bR;
                targetX = _mi.rcWork.Right - _margin - actualW + _bR;
                int visTop = targetY + _bT;

                // Pre-warm Chromium Web Accessibility Tree in background right as sidebar prepares to glide in!
                UiaProjectSwitcher.WarmUpAccessibilityAsync(_hwnd);

                // Prepare warm _bar inside the adaptive settle window (on warm re-open, _bar is ALREADY rendered -> <1ms!)
                var settleSw = Stopwatch.StartNew();
                EnsureBarReady(_scale, light, projChanged);
                if (_bar != null)
                {
                    _bar.SetPinned(false);
                    string initTitle = Native.GetTitle(_hwnd);
                    _lastObservedWinTitle = initTitle;
                    ActiveRouteInfo initRoute = (_cachedRoute != null && _cachedRoute.Hwnd == _hwnd &&
                                                 string.Equals(_cachedRoute.WindowTitle, initTitle, StringComparison.Ordinal))
                        ? _cachedRoute
                        : null;
                    _bar.SyncActiveState(initRoute, initTitle, redrawIfChanged: true);
                    _bar.ShowAt(startX + _bL, visTop, visibleW, zOrder);
                }

                // On cold launch, LaunchAndFindAntigravity ALREADY waited off-screen until PrintWindow confirmed real UI pixels!
                int targetSettle = isColdLaunch ? 25 : (fastReopen ? 35 : Native.SettleMs);
                int remainSettle = targetSettle - (int)settleSw.ElapsedMilliseconds;
                if (remainSettle > 0) Thread.Sleep(remainSettle);

                // Uncloak off-screen if we were cloaked (warm wake path)
                if (cloaked)
                {
                    Native.SetLayeredWindowAttributes(_hwnd, 0, 255, Native.LWA_ALPHA);
                    if (addedLayered)
                    {
                        int curEx = Native.GetWindowLong(_hwnd, Native.GWL_EXSTYLE);
                        Native.SetWindowLong(_hwnd, Native.GWL_EXSTYLE, curEx & ~Native.WS_EX_LAYERED);
                    }
                    cloaked = false;
                }

                // Now that _hwnd & _bar are 100% parked off-screen right (startX), lift & free the 6px bezel guard right before gliding in!
                if (isColdLaunch && _curtain != null && !_curtain.IsDisposed)
                {
                    _curtain.InstantHideAndFreeBuffer();
                }

                if (Native.AnimateMs > 0)
                {
                    int barWinY = (_bar != null) ? (visTop - _bar.NetAbovePx - _bar.PadTop) : 0;
                    int barOffX = (_bar != null) ? (_bL - _bar.PadLeft) : 0;

                    Native.timeBeginPeriod(1);
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        while (true)
                        {
                            double t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / Native.AnimateMs);
                            double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                            int x = (int)Math.Round(startX + (targetX - startX) * eased);

                            IntPtr hdwp = Native.BeginDeferWindowPos(_bar != null ? 2 : 1);
                            if (hdwp != IntPtr.Zero)
                            {
                                hdwp = Native.DeferWindowPos(hdwp, _hwnd, IntPtr.Zero, x, targetY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                                if (_bar != null && hdwp != IntPtr.Zero)
                                    hdwp = Native.DeferWindowPos(hdwp, _bar.Handle, IntPtr.Zero, x + barOffX, barWinY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                                if (hdwp != IntPtr.Zero) Native.EndDeferWindowPos(hdwp);
                            }
                            if (t >= 1.0) break;
                            Thread.Sleep(5);
                        }
                    }
                    finally
                    {
                        Native.timeEndPeriod(1);
                    }
                }

                if (!Native.IsWindow(_hwnd))
                {
                    if (_bar != null && !_bar.IsDisposed) _bar.Hide();
                    return;
                }

                Native.SetWindowPos(_hwnd, zOrder, targetX, targetY, actualW, actualH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                Native.ForceFocus(_hwnd);

                if (_bar != null)
                {
                    Native.RECT finalVis = Native.GetVisibleRect(_hwnd);
                    int finalVisW = finalVis.Right - finalVis.Left;
                    if (Math.Abs(finalVisW - _bar.VisualWidth) > 1)
                        _bar.SyncToAntigravity(finalVis.Left, finalVis.Top, finalVisW, zOrder, forceRender: false);
                    else
                        _bar.FastMoveTo(finalVis.Left, finalVis.Top, zOrder);
                }

                _dockTargetX = targetX;
                _dockTargetY = targetY;
                _dockActualW = actualW;
                _dockActualH = actualH;
                _openedViaColdLaunch = isColdLaunch;
                _sidebarOpen = true;
                _bypassMouseForGame = false;
                _bypassMouseForDesktopAgy = false;
                _hasAcquiredFocusSinceOpen = IsFocusInsideSidebarFamily(Native.GetForegroundWindow());
                _openWatch.Restart();
                InstallHooks();
                _watchTimer.Start();
                RefreshActiveRouteAsync(_hwnd);

                if (isColdLaunch)
                {
                    IntPtr coldHwnd = _hwnd;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        Thread.Sleep(180);
                        SafeBeginInvoke(() =>
                        {
                            if (_sidebarOpen && !_disposed && _hwnd == coldHwnd && Native.IsWindow(coldHwnd))
                            {
                                Native.ForceFocus(coldHwnd);
                                if (IsFocusInsideSidebarFamily(Native.GetForegroundWindow()))
                                    _hasAcquiredFocusSinceOpen = true;
                                RefreshActiveRouteAsync(coldHwnd);
                            }
                        });
                    });
                }

                // Persist state asynchronously off the critical wake-up path
                Native.SaveState(_savedState);
            }
            finally
            {
                if (isColdLaunch && _curtain != null && !_curtain.IsDisposed)
                {
                    try { _curtain.InstantHideAndFreeBuffer(); } catch { }
                }
                if (!_sidebarOpen && _bar != null && !_bar.IsDisposed && _bar.Visible)
                {
                    try { _bar.Hide(); } catch { }
                }
                if (cloaked)
                {
                    try
                    {
                        Native.SetLayeredWindowAttributes(_hwnd, 0, 255, Native.LWA_ALPHA);
                        if (addedLayered)
                        {
                            int curEx = Native.GetWindowLong(_hwnd, Native.GWL_EXSTYLE);
                            Native.SetWindowLong(_hwnd, Native.GWL_EXSTYLE, curEx & ~Native.WS_EX_LAYERED);
                        }
                    }
                    catch { }
                }
                Native.SetDwmTransitionsDisabled(_hwnd, false);
                _lastToggleWatch.Restart();
                _isBusy = false;
            }
        }

        private void CloseSidebar(bool restorePrevFocus)
        {
            if (_isBusy) return;
            CloseModalPopups();
            _isBusy = true;
            _busyWatch.Restart();
            _closeRequestedAfterSwitch = false;
            _sidebarOpen = false;
            _watchTimer.Stop();
            UnhookEvents();
            if (_curtain != null && !_curtain.IsDisposed) _curtain.InstantHideAndFreeBuffer();

            try
            {
                if (Native.IsWindow(_hwnd) && Native.IsWindowVisible(_hwnd) && !Native.IsIconic(_hwnd))
                {
                    // Refresh monitor bounds in case display topology changed while sidebar was open
                    IntPtr curMon = Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST);
                    var curMi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
                    if (Native.GetMonitorInfo(curMon, ref curMi)) _mi = curMi;

                    Native.RECT r;
                    Native.GetWindowRect(_hwnd, out r);
                    int curX = r.Left;
                    int curY = r.Top;

                    int barCurX = 0, barCurY = 0;
                    bool hasBar = (_bar != null && !_bar.IsDisposed && _bar.IsHandleCreated && _bar.Visible);
                    if (hasBar)
                    {
                        Native.RECT br;
                        Native.GetWindowRect(_bar.Handle, out br);
                        barCurX = br.Left;
                        barCurY = br.Top;
                    }

                    Native.SetDwmTransitionsDisabled(_hwnd, true);
                    try
                    {
                        if (Native.AnimateMs > 0)
                        {
                            int endX = _mi.rcWork.Right + 24;
                            int deltaX = endX - curX;
                            int hideMs = Math.Max(65, (int)(Native.AnimateMs * 0.85));

                            Native.timeBeginPeriod(1);
                            try
                            {
                                var sw = Stopwatch.StartNew();
                                while (true)
                                {
                                    double t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / hideMs);
                                    double eased = t * t;
                                    int dx = (int)Math.Round(deltaX * eased);
                                    IntPtr hdwp = Native.BeginDeferWindowPos(hasBar ? 2 : 1);
                                    if (hdwp != IntPtr.Zero)
                                    {
                                        hdwp = Native.DeferWindowPos(hdwp, _hwnd, IntPtr.Zero, curX + dx, curY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                                        if (hasBar && hdwp != IntPtr.Zero)
                                            hdwp = Native.DeferWindowPos(hdwp, _bar.Handle, IntPtr.Zero, barCurX + dx, barCurY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                                        if (hdwp != IntPtr.Zero) Native.EndDeferWindowPos(hdwp);
                                    }
                                    if (t >= 1.0) break;
                                    Thread.Sleep(5);
                                }
                            }
                            finally
                            {
                                Native.timeEndPeriod(1);
                            }
                        }

                        if (hasBar) _bar.Hide();
                        Native.SetWindowBorderColor(_hwnd, null);
                        Native.SetWindowPos(_hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                        Native.ShowWindow(_hwnd, Native.SW_MINIMIZE);
                        Native.RestoreSavedPlacementWhileMinimized(_hwnd, _savedState);
                        _wasMinimizedFromSidebar = true;
                    }
                    finally
                    {
                        Native.SetDwmTransitionsDisabled(_hwnd, false);
                    }

                    if (restorePrevFocus && _savedState != null)
                    {
                        IntPtr prevFg = new IntPtr(_savedState.PrevFg);
                        if (prevFg != IntPtr.Zero && Native.IsWindow(prevFg) && Native.IsWindowVisible(prevFg) && !Native.IsIconic(prevFg))
                            Native.ForceFocus(prevFg);
                    }
                }
                else
                {
                    if (_bar != null && !_bar.IsDisposed) _bar.Hide();
                    if (Native.IsWindow(_hwnd)) Native.SetWindowBorderColor(_hwnd, null);
                }
            }
            finally
            {
                _lastToggleWatch.Restart();
                _isBusy = false;
                EnterStandbyOrExit();
            }
        }

        private void EnterStandbyOrExit()
        {
            _lastGuardHandledHwnd = IntPtr.Zero;
            RefreshMouseBypassFlags(Native.GetForegroundWindow());
            if (!Native.ResidentMode)
            {
                Application.ExitThread();
                return;
            }
            if (_curtain != null && !_curtain.IsDisposed) _curtain.InstantHideAndFreeBuffer();
            GC.Collect(1, GCCollectionMode.Optimized);
            // Trim resident working set (~1-2MB idle RAM, 0.00% CPU while sleeping on kernel WaitAny!)
            Native.TrimIdleMemory();
        }

        private void InstallHooks()
        {
            UnhookEvents();
            if (_agyPid == 0) return;
            _winEventDelegate = OnAntigravityWinEvent;
            _hookFgCapture = Native.SetWinEventHook(
                Native.EVENT_SYSTEM_FOREGROUND,
                Native.EVENT_SYSTEM_CAPTURESTART,
                IntPtr.Zero, _winEventDelegate, _agyPid, 0, Native.WINEVENT_OUTOFCONTEXT);
            _hookNameChange = Native.SetWinEventHook(
                Native.EVENT_OBJECT_LOCATIONCHANGE,
                Native.EVENT_OBJECT_NAMECHANGE,
                IntPtr.Zero, _winEventDelegate, _agyPid, 0, Native.WINEVENT_OUTOFCONTEXT);
        }

        private void UnhookEvents()
        {
            if (_hookFgCapture != IntPtr.Zero) { Native.UnhookWinEvent(_hookFgCapture); _hookFgCapture = IntPtr.Zero; }
            if (_hookNameChange != IntPtr.Zero) { Native.UnhookWinEvent(_hookNameChange); _hookNameChange = IntPtr.Zero; }
        }

        private void OnAntigravityWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (!_sidebarOpen || _disposed) return;

            if (eventType == Native.EVENT_OBJECT_LOCATIONCHANGE)
            {
                if (!_isBusy && hwnd == _hwnd && idObject == Native.OBJID_WINDOW && idChild == 0 &&
                    _openedViaColdLaunch && _openWatch.ElapsedMilliseconds < 600 &&
                    (Native.GetAsyncKeyState(0x01) & 0x8000) == 0 && !IsCursorNearSidebar())
                {
                    Native.RECT vis = Native.GetVisibleRect(_hwnd);
                    if (Native.IsZoomed(_hwnd) || !IsDockedFast(vis))
                    {
                        if (Native.IsZoomed(_hwnd))
                            Native.ShowWindow(_hwnd, Native.SW_SHOWNORMAL);
                        IntPtr zOrd = Native.TopMost ? Native.HWND_TOPMOST : Native.HWND_TOP;
                        Native.SetWindowPos(_hwnd, zOrd, _dockTargetX, _dockTargetY, _dockActualW, _dockActualH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                    }
                }
                return;
            }

            if (eventType == Native.EVENT_OBJECT_NAMECHANGE)
            {
                if (hwnd == _hwnd && idObject == Native.OBJID_WINDOW && idChild == 0)
                {
                    if (_expectingTitleChange)
                    {
                        string cur = Native.GetTitle(_hwnd);
                        if (!string.Equals(cur, _oldTitleBeforeSwitch, StringComparison.Ordinal))
                        {
                            _expectingTitleChange = false;
                            _titleChangedSignal.Set();
                        }
                    }
                    else if (!_isBusy && !_isSwitchingProject && _bar != null && !_bar.IsDisposed && _bar.Visible)
                    {
                        // Instant 0ms title feedback + async untruncated UIA route UUID sync!
                        string curTitle = Native.GetTitle(_hwnd);
                        _lastObservedWinTitle = curTitle;
                        _bar.SyncActiveState(null, curTitle, redrawIfChanged: true);
                        RefreshActiveRouteAsync(_hwnd);
                    }
                }
                return;
            }

            // Only enforce Z-order for events on the actual main sidebar window (NEVER interfere when Electron_NotifyIconHostWindow opens a tray menu!)
            if (!_isBusy && hwnd == _hwnd)
                EnsureBarAboveAntigravity();
        }

        private void EnsureBarAboveAntigravity()
        {
            IntPtr zOrder = Native.TopMost ? Native.HWND_TOPMOST : Native.HWND_TOP;
            if (_curtain != null && !_curtain.IsDisposed && _curtain.IsHandleCreated && _curtain.Visible)
            {
                if (Native.GetWindow(_hwnd, Native.GW_HWNDPREV) != _curtain.Handle)
                    Native.SetWindowPos(_curtain.Handle, zOrder, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            if (_bar == null || _bar.IsDisposed || !_bar.IsHandleCreated || !_bar.Visible) return;
            IntPtr anchorBelowBar = (_curtain != null && !_curtain.IsDisposed && _curtain.IsHandleCreated && _curtain.Visible) ? _curtain.Handle : _hwnd;
            if (Native.GetWindow(anchorBelowBar, Native.GW_HWNDPREV) != _bar.Handle)
            {
                Native.SetWindowPos(_bar.Handle, zOrder, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
        }

        private string GetPreferredConvIdForEntry(ProjectEntry entry)
        {
            if (entry == null) return string.Empty;
            if (entry.IsProjectGroup && !string.IsNullOrEmpty(entry.ProjectId))
            {
                lock (_lastSeenConvByProject)
                {
                    string remembered;
                    if (_lastSeenConvByProject.TryGetValue(entry.ProjectId, out remembered) && !string.IsNullOrEmpty(remembered))
                        return remembered;
                }
            }
            return entry.ConversationId ?? string.Empty;
        }

        private void RecordAndSyncActiveRoute(ActiveRouteInfo route, bool redrawBar)
        {
            if (route != null)
            {
                _cachedRoute = route;
                if (!string.IsNullOrEmpty(route.ProjectId) && !string.IsNullOrEmpty(route.ConversationId))
                {
                    lock (_lastSeenConvByProject)
                    {
                        _lastSeenConvByProject[route.ProjectId] = route.ConversationId;
                    }
                }
            }
            if (redrawBar && _bar != null && !_bar.IsDisposed && _bar.Visible && Native.IsWindow(_hwnd))
            {
                _bar.SyncActiveState(_cachedRoute, Native.GetTitle(_hwnd), redrawIfChanged: true);
            }
        }

        private void RefreshActiveRouteAsync(IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero || !Native.IsWindow(targetHwnd)) return;
            if (Interlocked.CompareExchange(ref _routeProbeInFlight, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                ActiveRouteInfo info = null;
                try
                {
                    info = UiaProjectSwitcher.QueryActiveRoute(targetHwnd);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _routeProbeInFlight, 0);
                }
                if (info != null)
                {
                    SafeBeginInvoke(() =>
                    {
                        if (!_disposed && targetHwnd == _hwnd && !_isSwitchingProject)
                        {
                            _lastObservedWinTitle = info.WindowTitle ?? string.Empty;
                            RecordAndSyncActiveRoute(info, redrawBar: _sidebarOpen);
                        }
                    });
                }
            });
        }

        private void OnProjectClicked(ProjectEntry entry)
        {
            if (!_sidebarOpen || _isBusy || !Native.IsWindow(_hwnd) || entry == null) return;

            // Refresh any newly written agyhub_summaries_proto.pb UUIDs immediately (<0.5ms when unchanged)
            bool listChanged = ReloadFilesIfChanged(force: false);
            if (listChanged && _bar != null && !_bar.IsDisposed)
                _bar.UpdateProjects(_projects);
            for (int i = 0; i < _projects.Count; i++)
            {
                if ((!string.IsNullOrEmpty(entry.ProjectId) &&
                     string.Equals(_projects[i].ProjectId, entry.ProjectId, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(_projects[i].Label, entry.Label, StringComparison.OrdinalIgnoreCase))
                {
                    entry = _projects[i];
                    if (listChanged && _bar != null && !_bar.IsDisposed)
                        _bar.SyncActiveState(new ActiveRouteInfo { ProjectId = entry.ProjectId, ConversationId = entry.ConversationId, ProjectName = entry.ProjectName, ConversationTitle = entry.ActiveConvTitle }, string.Empty, redrawIfChanged: true);
                    break;
                }
            }

            // Latest-click-wins coalescing: if a switch is already running, atomically replace queued target!
            if (_isSwitchingProject)
            {
                Interlocked.Exchange(ref _pendingSwitchEntry, entry);
                return;
            }

            string oldTitle = Native.GetTitle(_hwnd);
            ActiveRouteInfo snapshotRoute = (_cachedRoute != null && _cachedRoute.Hwnd == _hwnd &&
                                             string.Equals(_cachedRoute.WindowTitle, oldTitle, StringComparison.Ordinal))
                ? _cachedRoute
                : null;
            string initialPrefCid = GetPreferredConvIdForEntry(entry);
            if (UiaProjectSwitcher.IsAlreadyActive(snapshotRoute, oldTitle, entry, initialPrefCid))
            {
                return;
            }

            _isSwitchingProject = true;
            _closeRequestedAfterSwitch = false;
            _hasAcquiredFocusSinceOpen = true;
            _focusLostStreakMs = 0;
            Interlocked.Exchange(ref _pendingSwitchEntry, null);

            bool isLight = (_bar != null) ? _bar.IsLight : Native.IsWindowsLightTheme();
            IntPtr targetHwnd = _hwnd;
            ProjectEntry firstTarget = entry;
            int curtainFrozenFlag = 0;

            // On-demand ULW_OPAQUE curtain: ONLY raised if Tier-1 direct React-Router SPA link navigation needs Tier-2 modal fallback!
            Action ensureCurtainFrozen = () =>
            {
                if (Interlocked.CompareExchange(ref curtainFrozenFlag, 1, 0) != 0)
                    return;
                if (_disposed || !_sidebarOpen || !Native.IsWindow(targetHwnd))
                    return;
                using (var frozenGate = new ManualResetEventSlim(false))
                {
                    SafeBeginInvoke(() =>
                    {
                        try
                        {
                            if (!_disposed && _sidebarOpen && Native.IsWindow(targetHwnd))
                            {
                                Native.RECT vis = Native.GetVisibleRect(targetHwnd);
                                int overlapSub = (_bar != null) ? Math.Max(0, _bar.OverlapPx - 2) : 0;
                                int cy = vis.Top + overlapSub;
                                int cw = vis.Right - vis.Left;
                                int ch = Math.Max(40, vis.Bottom - cy);
                                if (_curtain == null || _curtain.IsDisposed) _curtain = new SwitchCurtainForm();
                                _curtain.FreezeRegion(new Rectangle(vis.Left, cy, cw, ch));
                                EnsureBarAboveAntigravity();
                            }
                        }
                        catch { }
                        finally
                        {
                            frozenGate.Set();
                        }
                    });
                    frozenGate.Wait(250);
                }
            };

            ThreadPool.QueueUserWorkItem(_ =>
            {
                ActiveRouteInfo finalRoute = null;
                try
                {
                    ProjectEntry current = firstTarget;
                    while (current != null && !_disposed && _sidebarOpen && Native.IsWindow(targetHwnd))
                    {
                        string curOldTitle = Native.GetTitle(targetHwnd);
                        string prefCid = GetPreferredConvIdForEntry(current);
                        _oldTitleBeforeSwitch = curOldTitle;
                        _titleChangedSignal.Reset();
                        _expectingTitleChange = true;
                        try
                        {
                            finalRoute = UiaProjectSwitcher.ExecuteSeamlessSwitch(
                                targetHwnd,
                                current,
                                prefCid,
                                curOldTitle,
                                isLight,
                                _titleChangedSignal,
                                ensureCurtainFrozen);
                        }
                        finally
                        {
                            _expectingTitleChange = false;
                        }
                        current = Interlocked.Exchange(ref _pendingSwitchEntry, null);
                    }
                }
                finally
                {
                    _expectingTitleChange = false;
                    SafeBeginInvoke(() =>
                    {
                        try
                        {
                            if (Volatile.Read(ref curtainFrozenFlag) != 0 && _curtain != null && !_curtain.IsDisposed)
                                _curtain.InstantHide();
                            if (finalRoute != null)
                            {
                                _lastObservedWinTitle = finalRoute.WindowTitle ?? string.Empty;
                                RecordAndSyncActiveRoute(finalRoute, redrawBar: true);
                            }
                            else if (_bar != null && !_bar.IsDisposed && _bar.Visible && Native.IsWindow(_hwnd))
                            {
                                _bar.SyncActiveState(_cachedRoute, Native.GetTitle(_hwnd), redrawIfChanged: true);
                            }
                            EnsureBarAboveAntigravity();
                            if (_sidebarOpen && Native.IsWindow(_hwnd) && (!_isPinned || IsCursorNearSidebar()))
                                Native.ForceFocus(_hwnd);
                        }
                        finally
                        {
                            _isSwitchingProject = false;
                        }
                        if (_closeRequestedAfterSwitch && _sidebarOpen)
                        {
                            _closeRequestedAfterSwitch = false;
                            CloseSidebar(restorePrevFocus: true);
                        }
                    });
                }
            });
        }

        private bool IsCursorNearSidebar()
        {
            try
            {
                Native.POINT pt;
                if (!Native.GetCursorPos(out pt)) return true;
                if (_bar != null && !_bar.IsDisposed && _bar.IsHandleCreated && _bar.Visible)
                {
                    Native.RECT br;
                    if (Native.GetWindowRect(_bar.Handle, out br) &&
                        pt.X >= br.Left - 16 && pt.X <= br.Right + 16 && pt.Y >= br.Top - 16 && pt.Y <= br.Bottom + 16)
                        return true;
                }
                if (Native.IsWindow(_hwnd))
                {
                    Native.RECT wr;
                    if (Native.GetWindowRect(_hwnd, out wr) &&
                        pt.X >= wr.Left && pt.X <= wr.Right && pt.Y >= wr.Top && pt.Y <= wr.Bottom)
                        return true;
                }
                return false;
            }
            catch { return true; }
        }

        private void OnNewConversationClicked()
        {
            if (!_sidebarOpen || _isBusy || _isSwitchingProject || !Native.IsWindow(_hwnd)) return;
            _hasAcquiredFocusSinceOpen = true;
            _focusLostStreakMs = 0;

            if (Native.GetForegroundWindow() != _hwnd)
            {
                Native.ForceFocus(_hwnd);
                Thread.Sleep(12);
            }
            Native.SendChord(false, 0x4E); // Ctrl+N -> Instant in-window New Conversation!
            if (_bar != null && !_bar.IsDisposed)
                _bar.SyncActiveByWindowTitle(string.Empty, redrawIfChanged: true);
        }

        private void CloseModalPopups()
        {
            try
            {
                if (_barContextMenu != null && !_barContextMenu.IsDisposed && _barContextMenu.Visible)
                    _barContextMenu.Close();
            }
            catch { }
            try
            {
                if (_settingsForm != null && !_settingsForm.IsDisposed)
                    _settingsForm.Close();
            }
            catch { }
            _isModalUiOpen = false;
            if (_isCapturingHotkey)
            {
                _isCapturingHotkey = false;
                SyncRegisteredHotkey();
            }
        }

        private void OnSettingsCaptureChanged(bool capturing)
        {
            _isCapturingHotkey = capturing;
            if (capturing)
                UnregisterCurrentHotkey();
            else
                SyncRegisteredHotkey();
        }

        private void OnSettingsClicked()
        {
            if (_disposed) return;
            if (_settingsForm != null && !_settingsForm.IsDisposed)
            {
                _settingsForm.BringToFront();
                _settingsForm.Activate();
                return;
            }

            bool light = Native.IsWindowsLightTheme();
            var workArea = new Rectangle(
                _mi.rcWork.Left,
                _mi.rcWork.Top,
                Math.Max(640, _mi.rcWork.Right - _mi.rcWork.Left),
                Math.Max(480, _mi.rcWork.Bottom - _mi.rcWork.Top));
            var initial = new SettingsDraft
            {
                HotkeySpec = Native.HotkeySpec,
                MouseSideButton = Native.MouseSideButton,
                IgnoreWhenDesktopForeground = Native.IgnoreWhenDesktopForeground,
                PauseMouseInFullscreenGame = Native.PauseMouseInFullscreenGame,
                AutoSyncTopProjects = Native.AutoSyncTopProjects,
                AutoProjectCount = Native.AutoProjectCount
            };

            _isModalUiOpen = true;
            _focusLostStreakMs = 0;

            _settingsForm = new SidebarSettingsForm(
                _scale,
                light,
                initial,
                workArea,
                ApplySettingsDraft,
                OnEditProjectsClicked,
                OnSettingsCaptureChanged);
            _settingsForm.FormClosed += delegate
            {
                _settingsForm = null;
                _isModalUiOpen = false;
                _focusLostStreakMs = 0;
                if (_sidebarOpen && !_disposed && !_isPinned && Native.IsWindow(_hwnd))
                    Native.ForceFocus(_hwnd);
            };
            _settingsForm.Show();
            _settingsForm.Activate();
        }

        private string ApplySettingsDraft(SettingsDraft draft)
        {
            if (draft == null) return null;

            // 1. Validate & register keyboard hotkey BEFORE saving so conflicts never leave user without a hotkey!
            string regErr;
            _isCapturingHotkey = false;
            if (!TryRegisterDesiredHotkey(draft.HotkeySpec, out regErr))
                return regErr;

            string normalizedHotkey = string.IsNullOrEmpty(_registeredHotkeySpec) ? "none" : _registeredHotkeySpec;

            // 2. Persist losslessly to config.ini
            try
            {
                var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                updates["Hotkey"] = normalizedHotkey;
                updates["MouseSideButton"] = Native.MouseSideButtonToConfigValue(draft.MouseSideButton);
                updates["IgnoreWhenDesktopForeground"] = draft.IgnoreWhenDesktopForeground ? "1" : "0";
                updates["PauseMouseInFullscreenGame"] = draft.PauseMouseInFullscreenGame ? "1" : "0";
                updates["ProjectSource"] = draft.AutoSyncTopProjects ? "Auto" : "Manual";
                updates["AutoProjectCount"] = Math.Max(1, Math.Min(10, draft.AutoProjectCount)).ToString();
                Native.SaveConfigValues(updates);
            }
            catch (Exception ex)
            {
                return "保存 config.ini 失败：" + ex.Message;
            }

            // 3. Apply live in memory immediately
            Native.HotkeySpec = normalizedHotkey;
            Native.MouseSideButton = Math.Max(0, Math.Min(2, draft.MouseSideButton));
            Native.IgnoreWhenDesktopForeground = draft.IgnoreWhenDesktopForeground;
            Native.PauseMouseInFullscreenGame = draft.PauseMouseInFullscreenGame;
            Native.AutoSyncTopProjects = draft.AutoSyncTopProjects;
            Native.AutoProjectCount = Math.Max(1, Math.Min(10, draft.AutoProjectCount));

            try
            {
                if (File.Exists(Native.ConfigFile))
                    _configLastWriteUtc = File.GetLastWriteTimeUtc(Native.ConfigFile);
            }
            catch { }

            SyncMouseHook();
            RefreshMouseBypassFlags(Native.GetForegroundWindow());

            if (ReloadFilesIfChanged(force: true) && _bar != null && !_bar.IsDisposed)
            {
                _bar.UpdateProjects(_projects);
                if (Native.IsWindow(_hwnd))
                    _bar.SyncActiveState(_cachedRoute, Native.GetTitle(_hwnd), redrawIfChanged: true);
            }
            return null;
        }

        private Font _barMenuFont;

        private void OnBarContextMenuRequested(Point screenPos)
        {
            if (_disposed || !_sidebarOpen) return;
            float menuPx = (float)(12.5 * Math.Max(1.0, _scale));
            if (_barContextMenu == null || _barContextMenu.IsDisposed || _barMenuFont == null || Math.Abs(_barMenuFont.Size - menuPx) > 0.5f)
            {
                if (_barContextMenu != null && !_barContextMenu.IsDisposed) _barContextMenu.Dispose();
                if (_barMenuFont != null) _barMenuFont.Dispose();
                _barMenuFont = new Font("Microsoft YaHei UI", menuPx, FontStyle.Regular, GraphicsUnit.Pixel);
                _barContextMenu = new ContextMenuStrip();
                _barContextMenu.ShowImageMargin = false;
                _barContextMenu.Font = _barMenuFont;
                _barContextMenu.Closed += delegate
                {
                    if (_settingsForm == null || _settingsForm.IsDisposed)
                    {
                        _isModalUiOpen = false;
                        _focusLostStreakMs = 0;
                    }
                };
            }

            _barContextMenu.Items.Clear();

            var miSettings = new ToolStripMenuItem("唤醒快捷键与侧边栏设置...");
            miSettings.Click += delegate { OnSettingsClicked(); };
            _barContextMenu.Items.Add(miSettings);

            var miRefresh = new ToolStripMenuItem("立即刷新顶部项目列表");
            miRefresh.Click += delegate
            {
                if (ReloadFilesIfChanged(force: true) && _bar != null && !_bar.IsDisposed)
                {
                    _bar.UpdateProjects(_projects);
                    if (Native.IsWindow(_hwnd))
                        _bar.SyncActiveState(_cachedRoute, Native.GetTitle(_hwnd), redrawIfChanged: true);
                }
            };
            _barContextMenu.Items.Add(miRefresh);

            var miEditProj = new ToolStripMenuItem("编辑自定义项目清单 (projects.txt)");
            miEditProj.Click += delegate { OnEditProjectsClicked(); };
            _barContextMenu.Items.Add(miEditProj);

            _barContextMenu.Items.Add(new ToolStripSeparator());

            var miOpenCfg = new ToolStripMenuItem("打开配置文件 (config.ini)");
            miOpenCfg.Click += delegate
            {
                _isPinned = true;
                if (_bar != null) _bar.SetPinned(true);
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = "\"" + Native.ConfigFile + "\"", UseShellExecute = true });
                }
                catch { }
            };
            _barContextMenu.Items.Add(miOpenCfg);

            _isModalUiOpen = true;
            _focusLostStreakMs = 0;
            _barContextMenu.Show(screenPos);
        }

        private void OnEditProjectsClicked()
        {
            _isPinned = true;
            if (_bar != null) _bar.SetPinned(true);
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = "\"" + Native.ProjectsFile + "\"", UseShellExecute = true });
            }
            catch { }
        }

        private void OnTogglePin()
        {
            _isPinned = !_isPinned;
            _focusLostStreakMs = 0;
            if (_bar != null) _bar.SetPinned(_isPinned);
        }

        private bool IsDockedFast(Native.RECT vis)
        {
            int workW = _mi.rcWork.Right - _mi.rcWork.Left;
            int winW = vis.Right - vis.Left;
            int rightGap = Math.Abs(_mi.rcWork.Right - vis.Right);
            return (winW > 0) && (winW <= (int)(workW * 0.72)) && (rightGap <= (int)(55 * _scale));
        }

        private void LeaveSidebarWithoutSlide(bool restorePlacementIfMinimized)
        {
            CloseModalPopups();
            _sidebarOpen = false;
            _watchTimer.Stop();
            UnhookEvents();
            if (_curtain != null && !_curtain.IsDisposed) _curtain.InstantHideAndFreeBuffer();
            if (_bar != null && !_bar.IsDisposed) _bar.Hide();

            if (Native.IsWindow(_hwnd))
            {
                Native.SetWindowBorderColor(_hwnd, null);
                Native.SetWindowPos(_hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                if (restorePlacementIfMinimized)
                {
                    Native.RestoreSavedPlacementWhileMinimized(_hwnd, _savedState);
                    _wasMinimizedFromSidebar = true;
                }
                else
                {
                    _wasMinimizedFromSidebar = false;
                    // If user clicked Maximize from sidebar mode, restore saved desktop NormalRect now AND 160ms later (after Electron's async maximize handler)
                    if (Native.IsZoomed(_hwnd) && _savedState != null && _savedState.HasPlacement)
                    {
                        IntPtr maxHwnd = _hwnd;
                        RescueDesktopWindowIfNeeded(maxHwnd);
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            Thread.Sleep(160);
                            SafeBeginInvoke(() => RescueDesktopWindowIfNeeded(maxHwnd));
                        });
                    }
                }
            }
            EnterStandbyOrExit();
        }

        private void OnWatchTick(object sender, EventArgs e)
        {
            if (!_sidebarOpen || _isBusy || _isSwitchingProject || _disposed) return;
            _tickCount++;

            if (!Native.IsWindow(_hwnd) || !Native.IsWindowVisible(_hwnd))
            {
                LeaveSidebarWithoutSlide(restorePlacementIfMinimized: false);
                return;
            }

            if (Native.IsIconic(_hwnd))
            {
                LeaveSidebarWithoutSlide(restorePlacementIfMinimized: true);
                return;
            }

            Native.RECT vis = Native.GetVisibleRect(_hwnd);
            if (Native.IsZoomed(_hwnd) || !IsDockedFast(vis))
            {
                // Shield against delayed Electron cold-startup maximize/setBounds during the first 600ms (never blocks user's own click on [□] when cursor is on sidebar!)
                if (_openedViaColdLaunch && _openWatch.ElapsedMilliseconds < 600 &&
                    (Native.GetAsyncKeyState(0x01) & 0x8000) == 0 && !IsCursorNearSidebar())
                {
                    if (Native.IsZoomed(_hwnd))
                        Native.ShowWindow(_hwnd, Native.SW_SHOWNORMAL);
                    IntPtr zOrd = Native.TopMost ? Native.HWND_TOPMOST : Native.HWND_TOP;
                    Native.SetWindowPos(_hwnd, zOrd, _dockTargetX, _dockTargetY, _dockActualW, _dockActualH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                    return;
                }
                LeaveSidebarWithoutSlide(restorePlacementIfMinimized: false);
                return;
            }

            if (_bar != null && _bar.Visible)
            {
                EnsureBarAboveAntigravity();
                int visW = vis.Right - vis.Left;
                int expectedX = vis.Left - _bar.PadLeft;
                int expectedY = vis.Top - _bar.NetAbovePx - _bar.PadTop;
                Native.RECT br;
                Native.GetWindowRect(_bar.Handle, out br);

                if (Math.Abs(br.Left - expectedX) > 1 || Math.Abs(br.Top - expectedY) > 1 || Math.Abs(_bar.VisualWidth - visW) > 1)
                {
                    IntPtr zOrder = Native.TopMost ? Native.HWND_TOPMOST : Native.HWND_TOP;
                    _bar.SyncToAntigravity(vis.Left, vis.Top, visW, zOrder, forceRender: false);
                }

                // Periodic ~1s active-pill title sync & live auto top-5 / projects.txt hot-reload
                if (_tickCount % 12 == 0)
                {
                    if (ReloadFilesIfChanged(force: false))
                        _bar.UpdateProjects(_projects);
                    string curWinTitle = Native.GetTitle(_hwnd);
                    if (_cachedRoute == null || _cachedRoute.Hwnd != _hwnd ||
                        !string.Equals(curWinTitle, _lastObservedWinTitle, StringComparison.Ordinal))
                    {
                        _lastObservedWinTitle = curWinTitle;
                        RefreshActiveRouteAsync(_hwnd);
                    }
                    _bar.SyncActiveState(_cachedRoute, curWinTitle, redrawIfChanged: true);
                }
            }

            if (Native.HideOnFocusLost && !_isPinned && !_isModalUiOpen && _openWatch.ElapsedMilliseconds > 300)
            {
                IntPtr curFg = Native.GetForegroundWindow();
                if (IsFocusInsideSidebarFamily(curFg))
                {
                    _hasAcquiredFocusSinceOpen = true;
                    _focusLostStreakMs = 0;
                }
                else if (_hasAcquiredFocusSinceOpen)
                {
                    _focusLostStreakMs += _watchTimer.Interval;
                    if (_focusLostStreakMs >= 160)
                    {
                        CloseSidebar(restorePrevFocus: false);
                        return;
                    }
                }
                else if (_openWatch.ElapsedMilliseconds > 900 && (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 && !IsCursorNearSidebar())
                {
                    CloseSidebar(restorePrevFocus: false);
                    return;
                }
            }
        }

        private bool IsFocusInsideSidebarFamily(IntPtr fg)
        {
            if (fg == IntPtr.Zero || fg == _hwnd) return true;
            if (_bar != null && _bar.IsHandleCreated && fg == _bar.Handle) return true;

            var cls = new StringBuilder(64);
            Native.GetClassName(fg, cls, cls.Capacity);
            string c = cls.ToString();

            // System tray icon host & taskbar overflow must NEVER be treated as inside the sidebar (so right-clicking tray works cleanly!)
            if (c.Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                c.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            if (Native.GetWindow(fg, Native.GW_OWNER) == _hwnd || Native.GetAncestor(fg, Native.GA_ROOTOWNER) == _hwnd)
                return true;

            if (c.IndexOf("IME", StringComparison.OrdinalIgnoreCase) >= 0 ||
                c.IndexOf("MSCTFIME", StringComparison.OrdinalIgnoreCase) >= 0 ||
                c.IndexOf("TextInput", StringComparison.OrdinalIgnoreCase) >= 0 ||
                c.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Win32 popup menu (#32768): inside sidebar if cursor is near the sidebar (not down on taskbar/tray!)
            if (c.Equals("#32768", StringComparison.OrdinalIgnoreCase))
                return IsCursorNearSidebar();

            uint fgPid;
            Native.GetWindowThreadProcessId(fg, out fgPid);
            if (fgPid != 0 && (fgPid == _agyPid || fgPid == (uint)Process.GetCurrentProcess().Id))
            {
                // Owned dialogs (#32770), main windows, OR Chromium in-app dropdown/context-menu popups (Chrome_WidgetWin_*)
                // are inside the sidebar as long as the popup/cursor isn't down in the bottom-right system tray!
                if (c.Equals("#32770", StringComparison.OrdinalIgnoreCase) || Native.IsMainAppWindowStyle(fg))
                    return true;

                if (IsCursorNearSidebar())
                    return true;

                Native.RECT fr;
                if (Native.GetWindowRect(fg, out fr) && Native.IsWindow(_hwnd))
                {
                    Native.RECT wr;
                    if (Native.GetWindowRect(_hwnd, out wr))
                    {
                        bool overlapsHoriz = (fr.Right >= wr.Left - 40) && (fr.Left <= wr.Right + 40);
                        bool aboveTaskbarTray = fr.Top < (wr.Bottom - (int)(120 * _scale));
                        if (overlapsHoriz && aboveTaskbarTray)
                            return true;
                    }
                }
            }

            return false;
        }

        public void Dispose()
        {
            _disposed = true;
            if (_configWatcher != null) { try { _configWatcher.EnableRaisingEvents = false; _configWatcher.Dispose(); } catch { } _configWatcher = null; }
            if (_hookColdCatch != IntPtr.Zero) { Native.UnhookWinEvent(_hookColdCatch); _hookColdCatch = IntPtr.Zero; }
            UnhookEvents();
            UnhookDesktopGuard();
            UninstallMouseHook();
            UnregisterCurrentHotkey();
            _exitEvent.Set();
            _watchTimer.Stop();
            _watchTimer.Dispose();
            if (_barContextMenu != null && !_barContextMenu.IsDisposed) _barContextMenu.Dispose();
            if (_barMenuFont != null) { _barMenuFont.Dispose(); _barMenuFont = null; }
            if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.Dispose();
            if (_curtain != null && !_curtain.IsDisposed) _curtain.Dispose();
            if (_bar != null && !_bar.IsDisposed) _bar.Dispose();
            if (_marshalCtrl != null && !_marshalCtrl.IsDisposed) _marshalCtrl.Dispose();
            _titleChangedSignal.Dispose();
        }
    }
}
