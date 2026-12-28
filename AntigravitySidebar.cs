using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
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
        private const string PERF_EVENT_NAME = @"Local\AntigravitySidebarPerfEvent_v6";

        // Ultra-fast entry point: ONLY touches mscorlib (ZERO WinForms / System.Drawing load on F11 trigger!)
        // When warm standby daemon is running, F11 signals the event and exits in ~25ms (or <5ms via native forwarder)!
        [STAThread]
        private static void Main(string[] args)
        {
            bool wantExit = false;
            bool wantStandby = false;
            bool wantDumpPerf = false;
            if (args != null && args.Length > 0)
            {
                string a0 = args[0];
                wantExit = a0.Equals("--exit", StringComparison.OrdinalIgnoreCase) || a0.Equals("-exit", StringComparison.OrdinalIgnoreCase);
                wantStandby = a0.Equals("--standby", StringComparison.OrdinalIgnoreCase) || a0.Equals("-standby", StringComparison.OrdinalIgnoreCase);
                wantDumpPerf = a0.Equals("--dump-perf", StringComparison.OrdinalIgnoreCase) || a0.Equals("-dump-perf", StringComparison.OrdinalIgnoreCase);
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

            if (wantDumpPerf)
            {
                EventWaitHandle perfEv;
                if (EventWaitHandle.TryOpenExisting(PERF_EVENT_NAME, out perfEv))
                {
                    perfEv.Set();
                    perfEv.Dispose();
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
                using (var perfEvent = new EventWaitHandle(false, EventResetMode.AutoReset, PERF_EVENT_NAME))
                using (var daemon = new SidebarDaemon(toggleEvent, exitEvent, perfEvent, startHidden))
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
            public long MinSidebarHwnd;
            public bool HasPlacement;
            public bool WasMaximized;
            public RECT NormalRect;
            public bool HasBorders;
            public int BorderL, BorderT, BorderR, BorderB;
        }

        internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        internal delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);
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

        [StructLayout(LayoutKind.Sequential)]
        internal struct WIN32_FILE_ATTRIBUTE_DATA
        {
            public uint dwFileAttributes;
            public uint ftCreationTimeLow;
            public uint ftCreationTimeHigh;
            public uint ftLastAccessTimeLow;
            public uint ftLastAccessTimeHigh;
            public uint ftLastWriteTimeLow;
            public uint ftLastWriteTimeHigh;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
        }

        internal static class PerfTelemetry
        {
            public static long LastOpenCommitTicks;
            public static long LastOpenFocusReadyTicks;
            public static long LastSwitchDispatchTicks;
            public static int LastSwitchTier; // 0=HotPreIndexedCOM, 1=ScopedCOMRefresh, 2=ModalFallback
            public static long LastFocusLostReactionTicks;
            public static long LastBarRenderTicks;
            public static long LastProtoScanTicks;
            public static long LastDesktopColdShieldTicks;
            public static long LastSidebarColdLaunchTicks;
            public static int LastColdProbeBranch;
            public static long OpenCount;
            public static long HotParkedOpenCount;
            public static long SwitchCount;
            public static long BarRenderCount;
            public static long ProtoScanCount;

            public static double TicksToUs(long ticks)
            {
                return ticks > 0 ? (ticks * 1000000.0 / Stopwatch.Frequency) : 0.0;
            }

            public static void DumpToTempFile()
            {
                try
                {
                    string outPath = Path.Combine(Path.GetTempPath(), "AntigravitySidebar_perf.ini");
                    var sb = new StringBuilder(512);
                    sb.AppendLine("TimestampUtc=" + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    sb.AppendLine("StopwatchFreq=" + Stopwatch.Frequency);
                    sb.AppendLine("LastOpenCommitUs=" + TicksToUs(Interlocked.Read(ref LastOpenCommitTicks)).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastOpenFocusReadyUs=" + TicksToUs(Interlocked.Read(ref LastOpenFocusReadyTicks)).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastSwitchDispatchUs=" + TicksToUs(Interlocked.Read(ref LastSwitchDispatchTicks)).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastSwitchTier=" + Volatile.Read(ref LastSwitchTier));
                    sb.AppendLine("LastFocusLostReactionUs=" + TicksToUs(Interlocked.Read(ref LastFocusLostReactionTicks)).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastBarRenderUs=" + TicksToUs(Interlocked.Read(ref LastBarRenderTicks)).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastProtoScanUs=" + TicksToUs(Interlocked.Read(ref LastProtoScanTicks)).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastDesktopColdShieldMs=" + (TicksToUs(Interlocked.Read(ref LastDesktopColdShieldTicks)) / 1000.0).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastSidebarColdLaunchMs=" + (TicksToUs(Interlocked.Read(ref LastSidebarColdLaunchTicks)) / 1000.0).ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine("LastColdProbeBranch=" + Volatile.Read(ref LastColdProbeBranch));
                    sb.AppendLine("OpenCount=" + Interlocked.Read(ref OpenCount));
                    sb.AppendLine("HotParkedOpenCount=" + Interlocked.Read(ref HotParkedOpenCount));
                    sb.AppendLine("SwitchCount=" + Interlocked.Read(ref SwitchCount));
                    sb.AppendLine("BarRenderCount=" + Interlocked.Read(ref BarRenderCount));
                    sb.AppendLine("ProtoScanCount=" + Interlocked.Read(ref ProtoScanCount));
                    File.WriteAllText(outPath, sb.ToString(), Encoding.ASCII);
                }
                catch { }
            }
        }

        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);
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
        [DllImport("gdi32.dll")] internal static extern bool GdiFlush();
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
        [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowsHookExW")] internal static extern IntPtr SetWindowsHookExPtr(int idHook, IntPtr lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool PostThreadMessage(uint idThread, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern IntPtr GetShellWindow();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)] internal static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] internal static extern void CopyMemory(IntPtr dest, IntPtr src, UIntPtr count);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetFileAttributesEx(string lpFileName, int fInfoLevelId, out WIN32_FILE_ATTRIBUTE_DATA fileData);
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
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr hObject);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, uint dwFlags);
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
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
        internal const int WS_CHILD = 0x40000000;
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
        internal const int WM_APP_PRESTAGE = 0x8002;
        internal const int WH_MOUSE_LL = 14;
        internal const int WM_LBUTTONDOWN = 0x0201;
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
        internal const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        internal const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        internal const uint EVENT_SYSTEM_CAPTURESTART = 0x0008;
        internal const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
        internal const uint EVENT_OBJECT_CREATE = 0x8000;
        internal const uint EVENT_OBJECT_DESTROY = 0x8001;
        internal const uint EVENT_OBJECT_SHOW = 0x8002;
        internal const uint EVENT_OBJECT_HIDE = 0x8003;
        internal const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        internal const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
        internal const int OBJID_WINDOW = 0;
        internal const uint MONITOR_DEFAULTTONEAREST = 2;
        private const uint MOVEFILE_REPLACE_EXISTING = 0x00000001;
        private const uint MOVEFILE_WRITE_THROUGH = 0x00000008;

        internal const int DWMWA_NCRENDERING_POLICY = 2;
        internal const int DWMNCRP_DISABLED = 1;
        internal const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        internal const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        internal const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        internal const int DWMWCP_ROUND = 2;
        internal const int DWMWA_BORDER_COLOR = 34;
        internal const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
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

        internal static void SuppressWindowBorder(IntPtr hwnd)
        {
            try
            {
                int val = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref val, sizeof(int));
            }
            catch { }
        }

        internal static void SafeUncloakAndRestoreWindow(IntPtr hwnd, bool stripLayered, bool restoreDwmTransitions)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
            try { SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA); } catch { }
            if (stripLayered)
            {
                try
                {
                    int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                    if ((ex & WS_EX_LAYERED) != 0)
                        SetWindowLong(hwnd, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
                }
                catch { }
            }
            if (restoreDwmTransitions)
            {
                SetWindowBorderColor(hwnd, null);
                SetDwmTransitionsDisabled(hwnd, false);
            }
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
        private static long CachedProjectsDirWriteTicks = -1;
        private static int CachedProjectsFileCount = -1;
        private static readonly char[] UriQueryOrHashChars = new char[] { '?', '#' };
        private static readonly char[] UriSlashChars = new char[] { '/', '\\' };

        internal static bool TryGetFastFileStamp(string path, out long writeTicks, out long length)
        {
            writeTicks = 0;
            length = -1;
            if (string.IsNullOrEmpty(path)) return false;
            WIN32_FILE_ATTRIBUTE_DATA fad;
            if (!GetFileAttributesEx(path, 0, out fad))
                return false;
            writeTicks = ((long)fad.ftLastWriteTimeHigh << 32) | (uint)fad.ftLastWriteTimeLow;
            length = ((long)fad.nFileSizeHigh << 32) | (uint)fad.nFileSizeLow;
            return true;
        }

        private static Dictionary<string, string> GetProjectNamesById()
        {
            lock (ProjectMetaCacheLock)
            {
                try
                {
                    long dirTicks;
                    long dummyLen;
                    if (!TryGetFastFileStamp(AntigravityProjectsConfigDir, out dirTicks, out dummyLen))
                        return CachedProjectNamesById;

                    // Fast zero-allocation directory timestamp hit: avoids Directory.GetFiles kernel enumeration when unchanged!
                    if (dirTicks == CachedProjectsDirWriteTicks && CachedProjectsFileCount >= 0 && CachedProjectNamesById.Count > 0)
                        return CachedProjectNamesById;

                    string[] files = Directory.GetFiles(AntigravityProjectsConfigDir, "*.json");
                    if (CachedProjectsFileCount == files.Length && dirTicks == CachedProjectsDirWriteTicks && CachedProjectNamesById.Count > 0)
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
                    CachedProjectsDirWriteTicks = dirTicks;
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
                string decoded = (rawUri.IndexOf('%') >= 0 ? Uri.UnescapeDataString(rawUri) : rawUri).Trim();
                int q = decoded.IndexOfAny(UriQueryOrHashChars);
                if (q >= 0) decoded = decoded.Substring(0, q);
                decoded = decoded.TrimEnd('/', '\\');
                int slash = decoded.LastIndexOfAny(UriSlashChars);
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
            long ft;
            if (!TryGetFastFileStamp(AntigravitySummariesProtoFile, out ft, out length) || ft <= 0)
                return false;
            try
            {
                lastWriteUtc = DateTime.FromFileTimeUtc(ft);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static List<ProjectEntry> LoadEffectiveProjects()
        {
            long t0 = Stopwatch.GetTimestamp();
            List<AutoConvSummary> summaries = LoadParsedSummariesSorted();
            List<ProjectEntry> result;
            if (AutoSyncTopProjects)
            {
                var autoList = BuildAutoTopProjects(summaries, AutoProjectCount);
                if (autoList.Count > 0)
                {
                    Interlocked.Exchange(ref PerfTelemetry.LastProtoScanTicks, Stopwatch.GetTimestamp() - t0);
                    Interlocked.Increment(ref PerfTelemetry.ProtoScanCount);
                    return autoList;
                }
            }
            result = LoadProjects();
            EnrichManualProjects(result, summaries);
            Interlocked.Exchange(ref PerfTelemetry.LastProtoScanTicks, Stopwatch.GetTimestamp() - t0);
            Interlocked.Increment(ref PerfTelemetry.ProtoScanCount);
            return result;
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

        private struct ProtoSpanEntry
        {
            public int CidOff, CidLen;
            public int TitleOff, TitleLen;
            public int WsUriOff, WsUriLen;
            public int ProjIdOff, ProjIdLen;
            public long TsSec;
            public long TsNano;
            public bool IsRunning;
        }

        private sealed class ProtoSpanComparer : IComparer<ProtoSpanEntry>
        {
            public static readonly ProtoSpanComparer Instance = new ProtoSpanComparer();
            public int Compare(ProtoSpanEntry x, ProtoSpanEntry y)
            {
                if (x.IsRunning != y.IsRunning) return x.IsRunning ? -1 : 1;
                int cmp = y.TsSec.CompareTo(x.TsSec);
                return (cmp != 0) ? cmp : y.TsNano.CompareTo(x.TsNano);
            }
        }

        private static readonly object ProtoParseScratchLock = new object();
        private static byte[] _protoSharedBuf = new byte[128 * 1024];
        private static ProtoSpanEntry[] _protoSpanScratch = new ProtoSpanEntry[256];

        private static int ReadFileIntoPooledBufferLocked(string path, ref byte[] poolBuf)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        long flen = fs.Length;
                        if (flen <= 0 || flen > 8 * 1024 * 1024) return 0;
                        int len = (int)flen;
                        if (poolBuf == null || poolBuf.Length < len)
                            poolBuf = new byte[Math.Max(len + 16384, (poolBuf != null ? poolBuf.Length * 2 : 131072))];
                        int offset = 0;
                        while (offset < len)
                        {
                            int n = fs.Read(poolBuf, offset, len - offset);
                            if (n <= 0) break;
                            offset += n;
                        }
                        return offset;
                    }
                }
                catch
                {
                    if (attempt == 0) Thread.Sleep(10);
                }
            }
            return 0;
        }

        // Zero-allocation two-pass Span protobuf scanner for agyhub_summaries_proto.pb:
        // Pass 1 scans raw byte offsets/varints and discards subagent/archived entries (~78% of file!) with ZERO UTF-8 string allocations!
        // Pass 2 sorts lightweight structs in-place and decodes UTF-8 strings ONLY for active user conversations!
        private static List<AutoConvSummary> LoadParsedSummariesSorted()
        {
            var summaries = new List<AutoConvSummary>(24);
            Dictionary<string, string> projectNames = GetProjectNamesById();

            lock (ProtoParseScratchLock)
            {
                int end = ReadFileIntoPooledBufferLocked(AntigravitySummariesProtoFile, ref _protoSharedBuf);
                if (end <= 0) return summaries;

                byte[] buf = _protoSharedBuf;
                int spanCount = 0;
                try
                {
                    int pos = 0;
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
                            ProtoSpanEntry spanItem;
                            if (TryScanSummaryMapEntrySpan(buf, pos, entryEnd, out spanItem))
                            {
                                if (spanCount >= _protoSpanScratch.Length)
                                {
                                    var grown = new ProtoSpanEntry[_protoSpanScratch.Length * 2];
                                    Array.Copy(_protoSpanScratch, 0, grown, 0, spanCount);
                                    _protoSpanScratch = grown;
                                }
                                _protoSpanScratch[spanCount++] = spanItem;
                            }
                            pos = entryEnd;
                        }
                        else
                        {
                            if (!SkipProtoField(buf, ref pos, end, wireType)) break;
                        }
                    }
                }
                catch { }

                if (spanCount <= 0) return summaries;
                if (spanCount > 1)
                    Array.Sort(_protoSpanScratch, 0, spanCount, ProtoSpanComparer.Instance);

                for (int i = 0; i < spanCount; i++)
                {
                    AutoConvSummary materialized = MaterializeSummaryFromSpan(buf, ref _protoSpanScratch[i], projectNames);
                    if (materialized != null)
                        summaries.Add(materialized);
                }
            }
            return summaries;
        }

        private static bool TryScanSummaryMapEntrySpan(byte[] buf, int start, int end, out ProtoSpanEntry entry)
        {
            entry = new ProtoSpanEntry();
            int pos = start;
            int cidO = 0, cidL = 0;
            int valStart = -1, valEnd = -1;
            while (pos < end)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, end, out tag)) return false;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return false;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return false;
                    cidO = pos;
                    cidL = (int)len;
                    pos = subEnd;
                }
                else if (fn == 2 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return false;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return false;
                    valStart = pos;
                    valEnd = subEnd;
                    pos = subEnd;
                }
                else
                {
                    if (!SkipProtoField(buf, ref pos, end, wt)) return false;
                }
            }
            if (valStart < 0) return false;

            int titleO = 0, titleL = 0;
            int customO = 0, customL = 0;
            int wsUriO = 0, wsUriL = 0;
            int metaUriO = 0, metaUriL = 0;
            int projIdO = 0, projIdL = 0;
            long tsSec = 0, tsNano = 0;
            ulong status = 0, notFullyIdle = 0;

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
                    titleO = pos;
                    titleL = (int)len;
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
                    int uO, uL;
                    if (TryScanFirstStringSpan(buf, pos, subEnd, out uO, out uL) && uL > 0)
                    {
                        wsUriO = uO;
                        wsUriL = uL;
                    }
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
                    int ap = pos;
                    while (ap < subEnd)
                    {
                        ulong atag;
                        if (!TryReadVarint(buf, ref ap, subEnd, out atag)) break;
                        int afn = (int)(atag >> 3);
                        int awt = (int)(atag & 7);
                        if (afn == 1 && awt == 2)
                        {
                            ulong alen;
                            if (!TryReadVarint(buf, ref ap, subEnd, out alen)) break;
                            int asub = ap + (int)alen;
                            if (asub < ap || asub > subEnd) break;
                            if (alen > 0) { customO = ap; customL = (int)alen; }
                            ap = asub;
                        }
                        else if (afn == 4 && awt == 0)
                        {
                            ulong archVal;
                            if (!TryReadVarint(buf, ref ap, subEnd, out archVal)) break;
                            if (archVal != 0) return false; // Immediate zero-alloc discard of archived chats!
                        }
                        else
                        {
                            if (!SkipProtoField(buf, ref ap, subEnd, awt)) break;
                        }
                    }
                    pos = subEnd;
                }
                else if (fn == 17 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, valEnd, out len)) break;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > valEnd) break;
                    int mp = pos;
                    while (mp < subEnd)
                    {
                        ulong mtag;
                        if (!TryReadVarint(buf, ref mp, subEnd, out mtag)) break;
                        int mfn = (int)(mtag >> 3);
                        int mwt = (int)(mtag & 7);
                        if (mfn == 1 && mwt == 2)
                        {
                            ulong mlen;
                            if (!TryReadVarint(buf, ref mp, subEnd, out mlen)) break;
                            int msub = mp + (int)mlen;
                            if (msub < mp || msub > subEnd) break;
                            int uO, uL;
                            if (TryScanFirstStringSpan(buf, mp, msub, out uO, out uL) && uL > 0)
                            {
                                metaUriO = uO;
                                metaUriL = uL;
                            }
                            mp = msub;
                        }
                        else if ((mfn == 4 || mfn == 5) && mwt == 2)
                        {
                            ulong mlen;
                            if (!TryReadVarint(buf, ref mp, subEnd, out mlen)) break;
                            if (mlen > 0) return false; // Immediate zero-alloc discard of subagent chats!
                            int msub = mp + (int)mlen;
                            if (msub < mp || msub > subEnd) break;
                            mp = msub;
                        }
                        else if (mfn == 7 && mwt == 2)
                        {
                            ulong mlen;
                            if (!TryReadVarint(buf, ref mp, subEnd, out mlen)) break;
                            int msub = mp + (int)mlen;
                            if (msub < mp || msub > subEnd) break;
                            if (metaUriL == 0 && mlen > 0) { metaUriO = mp; metaUriL = (int)mlen; }
                            mp = msub;
                        }
                        else if (mfn == 17 && mwt == 0)
                        {
                            ulong depth;
                            if (!TryReadVarint(buf, ref mp, subEnd, out depth)) break;
                            if (depth > 0) return false; // Immediate zero-alloc discard of nested subagent chats!
                        }
                        else if (mfn == 18 && mwt == 2)
                        {
                            ulong mlen;
                            if (!TryReadVarint(buf, ref mp, subEnd, out mlen)) break;
                            int msub = mp + (int)mlen;
                            if (msub < mp || msub > subEnd) break;
                            if (mlen > 0) { projIdO = mp; projIdL = (int)mlen; }
                            mp = msub;
                        }
                        else
                        {
                            if (!SkipProtoField(buf, ref mp, subEnd, mwt)) break;
                        }
                    }
                    pos = subEnd;
                }
                else
                {
                    if (!SkipProtoField(buf, ref pos, valEnd, wt)) break;
                }
            }

            int effTitleO = customL > 0 ? customO : titleO;
            int effTitleL = customL > 0 ? customL : titleL;
            if (effTitleL <= 0) return false;

            entry.CidOff = cidO; entry.CidLen = cidL;
            entry.TitleOff = effTitleO; entry.TitleLen = effTitleL;
            entry.WsUriOff = wsUriL > 0 ? wsUriO : metaUriO;
            entry.WsUriLen = wsUriL > 0 ? wsUriL : metaUriL;
            entry.ProjIdOff = projIdO; entry.ProjIdLen = projIdL;
            entry.TsSec = tsSec;
            entry.TsNano = tsNano;
            entry.IsRunning = (status == 2 || notFullyIdle != 0);
            return true;
        }

        private static bool TryScanFirstStringSpan(byte[] buf, int start, int end, out int strOff, out int strLen)
        {
            strOff = 0;
            strLen = 0;
            int pos = start;
            while (pos < end)
            {
                ulong tag;
                if (!TryReadVarint(buf, ref pos, end, out tag)) return false;
                int fn = (int)(tag >> 3);
                int wt = (int)(tag & 7);
                if (fn == 1 && wt == 2)
                {
                    ulong len;
                    if (!TryReadVarint(buf, ref pos, end, out len)) return false;
                    int subEnd = pos + (int)len;
                    if (subEnd < pos || subEnd > end) return false;
                    strOff = pos;
                    strLen = (int)len;
                    return true;
                }
                if (!SkipProtoField(buf, ref pos, end, wt)) return false;
            }
            return false;
        }

        private static string DecodeTrimmedUtf8(byte[] buf, int off, int len)
        {
            if (len <= 0) return string.Empty;
            int s = off;
            int e = off + len;
            while (s < e && buf[s] <= 0x20) s++;
            while (e > s && buf[e - 1] <= 0x20) e--;
            return (e > s) ? Encoding.UTF8.GetString(buf, s, e - s) : string.Empty;
        }

        private static AutoConvSummary MaterializeSummaryFromSpan(byte[] buf, ref ProtoSpanEntry sp, Dictionary<string, string> projectNames)
        {
            string effectiveTitle = DecodeTrimmedUtf8(buf, sp.TitleOff, sp.TitleLen);
            if (string.IsNullOrEmpty(effectiveTitle)) return null;

            string convId = DecodeTrimmedUtf8(buf, sp.CidOff, sp.CidLen);
            string rawUri = DecodeTrimmedUtf8(buf, sp.WsUriOff, sp.WsUriLen);
            string projectId = DecodeTrimmedUtf8(buf, sp.ProjIdOff, sp.ProjIdLen);

            string folderName = ExtractFolderNameFromUri(rawUri);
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
                IsRunning = sp.IsRunning,
                IsArchived = false,
                LastModifiedSec = sp.TsSec,
                LastModifiedNano = sp.TsNano
            };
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
        // via PrintWindow(PW_RENDERFULLCONTENT) into the shared reusable scratch DIBSection (zero 7.8MB per-poll allocation churn)!
        internal static bool ProbeCanvasHasContent(IntPtr hwnd, bool light)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return true;
            RECT r;
            if (!GetWindowRect(hwnd, out r)) return true;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 120 || h < 160) return true;

            lock (_probeScratchLock)
            {
                IntPtr screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return true;
                try
                {
                    IntPtr memDc, pBits;
                    int stride;
                    if (!EnsureProbeScratchLocked(screenDc, w, h, out memDc, out pBits, out stride))
                        return true;

                    if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                        return true;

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
                        int rowBase = py * stride;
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
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }

        // Off-screen cold-boot readiness probe (reusing shared _probeDib buffer across polls):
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

            lock (_probeScratchLock)
            {
                IntPtr screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return true;
                try
                {
                    IntPtr memDc, pBits;
                    int stride;
                    if (!EnsureProbeScratchLocked(screenDc, w, h, out memDc, out pBits, out stride))
                        return false;

                    if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                        return false;

                    // 1. Sample header background at center-top (x ~ 52% of visW, y ~ 22 DIP)
                    int hdrY = Math.Min(h - 4, bT + Math.Max(8, (int)Math.Round(22 * scale)));
                    int hdrX = Math.Min(w - 4, bL + (int)(visW * 0.52));
                    int hdrArgb = Marshal.ReadInt32(pBits, (hdrY * stride + hdrX) * 4);
                    int hr = (hdrArgb >> 16) & 0xFF;
                    int hg = (hdrArgb >> 8) & 0xFF;
                    int hb = hdrArgb & 0xFF;

                    if ((hr == 0 && hg == 0 && hb == 0) || (hr == 38 && hg == 38 && hb == 38))
                    {
                        toolbarMountedAtMs = 0;
                        composerMountedAtMs = 0;
                        return false;
                    }
                    bool surfaceLight = (hr + hg + hb) >= 384;

                    // 2. Strictly scan React's LEFT workbench toolbar (x: 14..195 DIP, <= 44% visW; y: 15..33 DIP)
                    int leftToolbarHits = 0;
                    int tbXMin = bL + Math.Max(8, (int)Math.Round(14 * scale));
                    int tbXMax = bL + Math.Min((int)(visW * 0.44), (int)Math.Round(195 * scale));
                    int tbXStep = Math.Max(2, (int)Math.Round(3 * scale));
                    int tbYMin = bT + Math.Max(8, (int)Math.Round(15 * scale));
                    int tbYMax = Math.Min(h - 4, bT + (int)Math.Round(33 * scale));
                    int tbYStep = Math.Max(2, (int)Math.Round(3 * scale));

                    for (int py = tbYMin; py <= tbYMax && leftToolbarHits < 6; py += tbYStep)
                    {
                        int rowBase = py * stride;
                        for (int px = tbXMin; px <= tbXMax; px += tbXStep)
                        {
                            int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                            int cr = (argb >> 16) & 0xFF;
                            int cg = (argb >> 8) & 0xFF;
                            int cb = argb & 0xFF;
                            int diff = Math.Abs(cr - hr) + Math.Abs(cg - hg) + Math.Abs(cb - hb);
                            if (diff >= 85)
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
                    int composerHits = 0;
                    int cXStart = bL + (int)(visW * 0.14);
                    int cXEnd = bL + (int)(visW * 0.86);
                    int cXStep = Math.Max(4, (cXEnd - cXStart) / 18);
                    int cYStart = Math.Max(tbYMax + 10, bT + visH - (int)Math.Round(146 * scale));
                    int cYEnd = Math.Max(cYStart + 8, bT + visH - (int)Math.Round(22 * scale));
                    int cYStep = Math.Max(2, (int)Math.Round(3 * scale));

                    for (int py = cYStart; py <= cYEnd && py < h - 4 && composerHits < 4; py += cYStep)
                    {
                        int rowBase = py * stride;
                        for (int px = cXStart; px <= cXEnd && px < w - 4; px += cXStep)
                        {
                            int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                            int cr = (argb >> 16) & 0xFF;
                            int cg = (argb >> 8) & 0xFF;
                            int cb = argb & 0xFF;
                            if (Math.Abs(cr - hr) + Math.Abs(cg - hg) + Math.Abs(cb - hb) >= 48 ||
                                (surfaceLight ? (cr < 218 || cg < 218 || cb < 218) : (cr > 68 || cg > 70 || cb > 78)))
                            {
                                if (++composerHits >= 4) break;
                            }
                        }
                    }

                    if (composerHits < 4)
                    {
                        composerMountedAtMs = 0;
                        return (elapsedMs - toolbarMountedAtMs) >= 320;
                    }

                    if (composerMountedAtMs <= 0)
                        composerMountedAtMs = Math.Max(1, elapsedMs);

                    // 4. Confirm center body hydration ('Good to see you...' / short Chinese greeting / chat transcript)
                    // Fine 4-DIP vertical stride across center greeting zone prevents 42-DIP row gaps from skipping single-line greetings!
                    int bodyHits = 0;
                    int bYStart = bT + (int)(visH * 0.14);
                    int bYEnd = Math.Max(bYStart + 16, cYStart - (int)Math.Round(18 * scale));
                    int bYStep = Math.Max(3, (int)Math.Round(4 * scale));
                    int bXStep = Math.Max(3, (int)Math.Round(5 * scale));
                    for (int py = bYStart; py <= bYEnd && py < h - 4; py += bYStep)
                    {
                        int rowBase = py * stride;
                        for (int px = cXStart; px <= cXEnd && px < w - 4; px += bXStep)
                        {
                            int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                            int cr = (argb >> 16) & 0xFF;
                            int cg = (argb >> 8) & 0xFF;
                            int cb = argb & 0xFF;
                            if (Math.Abs(cr - hr) + Math.Abs(cg - hg) + Math.Abs(cb - hb) >= 48 ||
                                (surfaceLight ? (cr < 218 || cg < 218 || cb < 218) : (cr > 68 || cg > 70 || cb > 78)))
                            {
                                if (++bodyHits >= 4)
                                {
                                    Volatile.Write(ref PerfTelemetry.LastColdProbeBranch, 1);
                                    return true;
                                }
                            }
                        }
                    }

                    if ((elapsedMs - composerMountedAtMs) >= 95)
                    {
                        Volatile.Write(ref PerfTelemetry.LastColdProbeBranch, 2);
                        return true;
                    }
                    return false;
                }
                catch { return false; }
                finally
                {
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }

        private static readonly object _probeScratchLock = new object();
        private static IntPtr _probeMemDc = IntPtr.Zero;
        private static IntPtr _probeDib = IntPtr.Zero;
        private static IntPtr _probeOldObj = IntPtr.Zero;
        private static IntPtr _probeBits = IntPtr.Zero;
        private static int _probeCapW = 0;
        private static int _probeCapH = 0;

        private static bool EnsureProbeScratchLocked(IntPtr screenDc, int w, int h, out IntPtr memDc, out IntPtr pBits, out int stride)
        {
            if (_probeMemDc == IntPtr.Zero || _probeDib == IntPtr.Zero || _probeBits == IntPtr.Zero || w > _probeCapW || h > _probeCapH)
            {
                FreeProbeScratchLocked();
                int allocW = Math.Max(w, 1600);
                int allocH = Math.Max(h, 1000);
                _probeMemDc = CreateCompatibleDC(screenDc);
                var bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = allocW;
                bmi.bmiHeader.biHeight = -allocH;
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;
                _probeDib = CreateDIBSection(screenDc, ref bmi, 0, out _probeBits, IntPtr.Zero, 0);
                if (_probeMemDc == IntPtr.Zero || _probeDib == IntPtr.Zero || _probeBits == IntPtr.Zero)
                {
                    FreeProbeScratchLocked();
                    memDc = IntPtr.Zero;
                    pBits = IntPtr.Zero;
                    stride = 0;
                    return false;
                }
                _probeOldObj = SelectObject(_probeMemDc, _probeDib);
                _probeCapW = allocW;
                _probeCapH = allocH;
            }
            memDc = _probeMemDc;
            pBits = _probeBits;
            stride = _probeCapW;
            return true;
        }

        private static void FreeProbeScratchLocked()
        {
            if (_probeMemDc != IntPtr.Zero)
            {
                if (_probeOldObj != IntPtr.Zero) SelectObject(_probeMemDc, _probeOldObj);
                if (_probeDib != IntPtr.Zero) DeleteObject(_probeDib);
                DeleteDC(_probeMemDc);
            }
            _probeMemDc = IntPtr.Zero;
            _probeDib = IntPtr.Zero;
            _probeOldObj = IntPtr.Zero;
            _probeBits = IntPtr.Zero;
            _probeCapW = 0;
            _probeCapH = 0;
        }

        internal static void FreeProbeScratchBuffer()
        {
            lock (_probeScratchLock)
            {
                FreeProbeScratchLocked();
            }
        }

        private static int Median3(int a, int b, int c)
        {
            if (a > b) { int t = a; a = b; b = t; }
            if (b > c) { b = c; }
            return a > b ? a : b;
        }

        private static void ReadPixelRgb(IntPtr pBits, int stride, int maxW, int maxH, int x, int y, out int r, out int g, out int b)
        {
            int cx = x < 0 ? 0 : (x >= maxW ? maxW - 1 : x);
            int cy = y < 0 ? 0 : (y >= maxH ? maxH - 1 : y);
            int argb = Marshal.ReadInt32(pBits, (cy * stride + cx) * 4);
            r = (argb >> 16) & 0xFF;
            g = (argb >> 8) & 0xFF;
            b = argb & 0xFF;
        }

        // Full-resolution Desktop cold-boot & swapchain-resize readiness probe (theme-agnostic across Light & Dark Antigravity themes):
        //   1. Reuses a cached DIBSection (zero 23MB per-poll page-fault churn; freed on curtain teardown)
        //   2. 3-point median background reference + far-right/bottom swapchain gutter checks (catches 83%->100% black resize bars & #000000/#262626 boot frames)
        //   3. Anti-border-spoof left toolbar scan (16..29 DIP, >=2 rows each containing background spacing; also rejects #F3F3F3 unhydrated shell)
        //   4. Strictly scans MAIN RIGHT PANE (right of 0..270 DIP left sidebar!) across >=2 horizontal columns so left-sidebar rows NEVER lift _curtain onto an empty white center canvas before the greeting / chat body hydrates!
        internal static bool ProbeDesktopColdWindowPainted(IntPtr hwnd, ref long toolbarMountedAtMs, long elapsedMs)
        {
            long dummyComposerAtMs = toolbarMountedAtMs;
            return ProbeDesktopColdWindowPainted(hwnd, ref toolbarMountedAtMs, ref dummyComposerAtMs, elapsedMs, false);
        }

        internal static bool ProbeDesktopColdWindowPainted(IntPtr hwnd, ref long toolbarMountedAtMs, ref long composerMountedAtMs, long elapsedMs)
        {
            return ProbeDesktopColdWindowPainted(hwnd, ref toolbarMountedAtMs, ref composerMountedAtMs, elapsedMs, false);
        }

        internal static bool ProbeDesktopColdWindowPainted(IntPtr hwnd, ref long toolbarMountedAtMs, ref long composerMountedAtMs, long elapsedMs, bool isWarmResize)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return true;
            RECT r;
            if (!GetWindowRect(hwnd, out r)) return true;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 320 || h < 240) return false;

            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            double scale = GetMonitorScale(hMon);
            int bL, bT, bR, bB;
            GetInvisibleBorders(hwnd, out bL, out bT, out bR, out bB);
            int visW = w - bL - bR;
            int visH = h - bT - bB;
            if (visW < 280 || visH < 200) return false;

            lock (_probeScratchLock)
            {
                IntPtr screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return true;
                try
                {
                    IntPtr memDc, pBits;
                    int stride;
                    if (!EnsureProbeScratchLocked(screenDc, w, h, out memDc, out pBits, out stride))
                        return false;

                    if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT))
                        return false;

                    // 1. 3-point median main-header, left-header & bottom canvas background + far-right/bottom swapchain gutter black checks
                    int hdrY = Math.Min(h - 4, bT + Math.Max(8, (int)Math.Round(22 * scale)));
                    int hr1, hg1, hb1, hr2, hg2, hb2, hr3, hg3, hb3;
                    ReadPixelRgb(pBits, stride, w, h, bL + (int)(visW * 0.46), hdrY, out hr1, out hg1, out hb1);
                    ReadPixelRgb(pBits, stride, w, h, bL + (int)(visW * 0.52), hdrY, out hr2, out hg2, out hb2);
                    ReadPixelRgb(pBits, stride, w, h, bL + (int)(visW * 0.58), hdrY, out hr3, out hg3, out hb3);
                    int hr = Median3(hr1, hr2, hr3);
                    int hg = Median3(hg1, hg2, hg3);
                    int hb = Median3(hb1, hb2, hb3);

                    // Local left-header 3-point median (above 16..29 DIP toolbar icons) so two-tone left-sidebar themes never stall Step 2!
                    int lhdrY = Math.Min(h - 4, bT + Math.Max(4, (int)Math.Round(9 * scale)));
                    int lhX1 = bL + Math.Min((int)(visW * 0.36), Math.Max(6, (int)Math.Round(24 * scale)));
                    int lhX2 = bL + Math.Min((int)(visW * 0.36), Math.Max(12, (int)Math.Round(96 * scale)));
                    int lhX3 = bL + Math.Min((int)(visW * 0.36), Math.Max(18, (int)Math.Round(168 * scale)));
                    int lhr1, lhg1, lhb1, lhr2, lhg2, lhb2, lhr3, lhg3, lhb3;
                    ReadPixelRgb(pBits, stride, w, h, lhX1, lhdrY, out lhr1, out lhg1, out lhb1);
                    ReadPixelRgb(pBits, stride, w, h, lhX2, lhdrY, out lhr2, out lhg2, out lhb2);
                    ReadPixelRgb(pBits, stride, w, h, lhX3, lhdrY, out lhr3, out lhg3, out lhb3);
                    int lhr = Median3(lhr1, lhr2, lhr3);
                    int lhg = Median3(lhg1, lhg2, lhg3);
                    int lhb = Median3(lhb1, lhb2, lhb3);

                    int btmY = Math.Min(h - 4, bT + visH - Math.Max(8, (int)Math.Round(12 * scale)));
                    int br1, bg1, bb1, br2, bg2, bb2, br3, bg3, bb3;
                    ReadPixelRgb(pBits, stride, w, h, bL + (int)(visW * 0.45), btmY, out br1, out bg1, out bb1);
                    ReadPixelRgb(pBits, stride, w, h, bL + (int)(visW * 0.55), btmY, out br2, out bg2, out bb2);
                    ReadPixelRgb(pBits, stride, w, h, bL + (int)(visW * 0.65), btmY, out br3, out bg3, out bb3);
                    int bgr = Median3(br1, br2, br3);
                    int bgg = Median3(bg1, bg2, bg3);
                    int bgb = Median3(bb1, bb2, bb3);

                    int btmBlackCount = ((br1 | bg1 | bb1) == 0 ? 1 : 0) +
                                        ((br2 | bg2 | bb2) == 0 ? 1 : 0) +
                                        ((br3 | bg3 | bb3) == 0 ? 1 : 0);

                    // Far-right vertical swapchain gutter checks (below 34 DIP caption buttons, catches 83%->100% maximize black gutter!)
                    int rightEdgeX = Math.Min(w - 4, bL + visW - Math.Max(8, (int)Math.Round(14 * scale)));
                    int gr1, gg1, gb1, gr2, gg2, gb2, gr3, gg3, gb3;
                    ReadPixelRgb(pBits, stride, w, h, rightEdgeX, bT + (int)(visH * 0.38), out gr1, out gg1, out gb1);
                    ReadPixelRgb(pBits, stride, w, h, rightEdgeX, bT + (int)(visH * 0.72), out gr2, out gg2, out gb2);
                    ReadPixelRgb(pBits, stride, w, h, bL + (int)(visW * 0.94), btmY, out gr3, out gg3, out gb3);
                    bool rightGutterBlack = ((gr1 | gg1 | gb1) == 0 && (gr2 | gg2 | gb2) == 0) ||
                                            ((gr2 | gg2 | gb2) == 0 && (gr3 | gg3 | gb3) == 0);

                    if (((hr | hg | hb) == 0) ||
                        ((lhr | lhg | lhb) == 0) ||
                        btmBlackCount >= 2 ||
                        rightGutterBlack ||
                        (hr == 38 && hg == 38 && hb == 38 && bgr == 38 && bgg == 38 && bgb == 38))
                    {
                        toolbarMountedAtMs = 0;
                        composerMountedAtMs = 0;
                        return false;
                    }

                    // If an IDE/Editor window has a colored 22-DIP bottom status bar (e.g. #007ACC), avoid poisoning canvas background reference with status-bar color!
                    int canvasBgR = bgr, canvasBgG = bgg, canvasBgB = bgb;
                    if (Math.Abs(hr - bgr) + Math.Abs(hg - bgg) + Math.Abs(hb - bgb) > 85)
                    {
                        canvasBgR = hr;
                        canvasBgG = hg;
                        canvasBgB = hb;
                    }

                    // 2. Anti-border-spoof scan of React's LEFT workbench toolbar (x: 14..195 DIP, y: 16..29 DIP)
                    // Requires >= 6 icon hits across >= 2 distinct rows AND >= 2 horizontally separated columns (>= 12 DIP apart), each row containing >= 4 background spacing pixels!
                    int leftToolbarHits = 0;
                    int toolbarRowsWithIcons = 0;
                    int firstTbHitX = -1;
                    bool hasDistinctToolbarCols = false;
                    int minTbColSepPx = Math.Max(6, (int)Math.Round(12 * scale));
                    int tbXMin = bL + Math.Max(8, (int)Math.Round(14 * scale));
                    int tbXMax = bL + Math.Min((int)(visW * 0.40), (int)Math.Round(195 * scale));
                    int tbXStep = Math.Max(2, (int)Math.Round(3 * scale));
                    int tbYMin = bT + Math.Max(8, (int)Math.Round(16 * scale));
                    int tbYMax = Math.Min(h - 4, bT + (int)Math.Round(29 * scale));
                    int tbYStep = Math.Max(2, (int)Math.Round(2 * scale));

                    for (int py = tbYMin; py <= tbYMax; py += tbYStep)
                    {
                        int rowBase = py * stride;
                        int rowHits = 0;
                        int rowBg = 0;
                        int rowFirstX = -1;
                        int rowLastX = -1;
                        for (int px = tbXMin; px <= tbXMax; px += tbXStep)
                        {
                            int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                            int cr = (argb >> 16) & 0xFF;
                            int cg = (argb >> 8) & 0xFF;
                            int cb = argb & 0xFF;
                            int diffLocal = Math.Abs(cr - lhr) + Math.Abs(cg - lhg) + Math.Abs(cb - lhb);
                            if (diffLocal >= 85)
                            {
                                rowHits++;
                                if (rowFirstX < 0) rowFirstX = px;
                                rowLastX = px;
                            }
                            else if (diffLocal <= 34)
                            {
                                rowBg++;
                            }
                        }
                        if (rowHits > 0 && rowBg >= 4)
                        {
                            toolbarRowsWithIcons++;
                            leftToolbarHits += rowHits;
                            if (firstTbHitX < 0) firstTbHitX = rowFirstX;
                            if (!hasDistinctToolbarCols && firstTbHitX >= 0 &&
                                (Math.Abs(rowLastX - firstTbHitX) >= minTbColSepPx || Math.Abs(rowFirstX - firstTbHitX) >= minTbColSepPx))
                            {
                                hasDistinctToolbarCols = true;
                            }
                            if (leftToolbarHits >= 6 && toolbarRowsWithIcons >= 2 && hasDistinctToolbarCols)
                                break;
                        }
                    }

                    if (leftToolbarHits < 6 || toolbarRowsWithIcons < 2 || !hasDistinctToolbarCols)
                    {
                        toolbarMountedAtMs = 0;
                        composerMountedAtMs = 0;
                        return false;
                    }

                    if (toolbarMountedAtMs <= 0)
                        toolbarMountedAtMs = Math.Max(1, elapsedMs);

                    // 3. Fine 3-DIP vertical scan of bottom composer card/borders/icons (strictly in main right pane, extending near right edge on Win+Right 768 DIP!)
                    int mainXStart = bL + Math.Min((int)(visW * 0.45), Math.Max((int)(visW * 0.22), (int)Math.Round(302 * scale)));
                    int rightScanEnd = bL + Math.Min(visW - Math.Max(8, (int)Math.Round(22 * scale)), Math.Max((int)(visW * 0.88), visW - (int)Math.Round(36 * scale)));
                    int composerHits = 0;
                    int cXStart = Math.Max(mainXStart, bL + (int)(visW * 0.24));
                    int cXEnd = Math.Max(cXStart + 16, rightScanEnd);
                    int cXStep = Math.Max(5, (int)Math.Round(9 * scale));
                    int cYStart = Math.Max(tbYMax + 12, bT + visH - (int)Math.Round(152 * scale));
                    int cYEnd = Math.Max(cYStart + 8, bT + visH - (int)Math.Round(20 * scale));
                    int cYStep = Math.Max(2, (int)Math.Round(3 * scale));

                    for (int py = cYStart; py <= cYEnd && py < h - 4 && composerHits < 12; py += cYStep)
                    {
                        int rowBase = py * stride;
                        for (int px = cXStart; px <= cXEnd && px < w - 4; px += cXStep)
                        {
                            int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                            int cr = (argb >> 16) & 0xFF;
                            int cg = (argb >> 8) & 0xFF;
                            int cb = argb & 0xFF;
                            if (Math.Abs(cr - canvasBgR) + Math.Abs(cg - canvasBgG) + Math.Abs(cb - canvasBgB) >= 52)
                            {
                                if (++composerHits >= 12) break;
                            }
                        }
                    }

                    if (composerHits >= 10)
                    {
                        if (composerMountedAtMs <= 0)
                            composerMountedAtMs = Math.Max(1, elapsedMs);
                    }
                    else
                    {
                        composerMountedAtMs = 0;
                    }

                    // 4. Strictly scan the MAIN RIGHT PANE (x: mainXStart..rightScanEnd, completely excluding 0..270 DIP left conversation sidebar!)
                    // Requires >=2 horizontally separated hit columns (>=18 DIP apart) so a 1px vertical sidebar divider can NEVER spoof main-pane hydration!
                    bool maskCenterSplash = (composerHits < 10);
                    int splashL = bL + (int)(visW * 0.48);
                    int splashR = bL + (int)(visW * 0.62);
                    int splashT = bT + (int)(visH * 0.41);
                    int splashB = bT + (int)(visH * 0.59);

                    int refR = (hr + canvasBgR) >> 1;
                    int refG = (hg + canvasBgG) >> 1;
                    int refB = (hb + canvasBgB) >> 1;

                    int mainPaneHits = 0;
                    int firstHitX = -1;
                    bool hasDistinctMainCols = false;
                    int minColSepPx = Math.Max(8, (int)Math.Round(18 * scale));

                    int mainXEnd = Math.Max(mainXStart + 16, rightScanEnd);
                    int mainXStep = Math.Max(6, (int)Math.Round(10 * scale));
                    int mainYStart = bT + Math.Max(24, (int)Math.Round(56 * scale));
                    int mainYEnd = Math.Max(mainYStart + 20, cYStart - (int)Math.Round(14 * scale));
                    int mainYStep = Math.Max(6, (int)Math.Round(10 * scale));

                    for (int py = mainYStart; py <= mainYEnd && py < h - 4 && mainPaneHits < 28; py += mainYStep)
                    {
                        int rowBase = py * stride;
                        for (int px = mainXStart; px <= mainXEnd && px < w - 4; px += mainXStep)
                        {
                            if (maskCenterSplash && px >= splashL && px <= splashR && py >= splashT && py <= splashB)
                                continue;

                            int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                            int cr = (argb >> 16) & 0xFF;
                            int cg = (argb >> 8) & 0xFF;
                            int cb = argb & 0xFF;
                            int diffRef = Math.Abs(cr - refR) + Math.Abs(cg - refG) + Math.Abs(cb - refB);
                            int diffBtm = Math.Abs(cr - canvasBgR) + Math.Abs(cg - canvasBgG) + Math.Abs(cb - canvasBgB);
                            if (diffRef >= 56 || diffBtm >= 58)
                            {
                                mainPaneHits++;
                                if (firstHitX < 0) firstHitX = px;
                                else if (!hasDistinctMainCols && Math.Abs(px - firstHitX) >= minColSepPx) hasDistinctMainCols = true;
                                if (mainPaneHits >= 28 && hasDistinctMainCols) break;
                            }
                        }
                    }

                    // Fine 2.5-DIP main-pane greeting/top-message scan when bottom composer is mounted (catches short 3-6 char Chinese greetings on Frame 1!)
                    if (composerHits >= 10 && (mainPaneHits < 6 || !hasDistinctMainCols))
                    {
                        int gXStart = Math.Max(mainXStart, bL + (int)(visW * 0.30));
                        int gXEnd = bL + Math.Min(visW - Math.Max(12, (int)Math.Round(26 * scale)), Math.Max((int)(visW * 0.86), visW - (int)Math.Round(46 * scale)));
                        int gYStart = Math.Max(mainYStart, bT + (int)(visH * 0.12));
                        int gYEnd = Math.Min(mainYEnd, bT + (int)(visH * 0.72));
                        int gStep = Math.Max(2, (int)Math.Round(2.5 * scale));
                        for (int py = gYStart; py <= gYEnd && py < h - 4 && (mainPaneHits < 8 || !hasDistinctMainCols); py += gStep)
                        {
                            int rowBase = py * stride;
                            for (int px = gXStart; px <= gXEnd && px < w - 4; px += gStep)
                            {
                                int argb = Marshal.ReadInt32(pBits, (rowBase + px) * 4);
                                int cr = (argb >> 16) & 0xFF;
                                int cg = (argb >> 8) & 0xFF;
                                int cb = argb & 0xFF;
                                if (Math.Abs(cr - refR) + Math.Abs(cg - refG) + Math.Abs(cb - refB) >= 48 ||
                                    Math.Abs(cr - canvasBgR) + Math.Abs(cg - canvasBgG) + Math.Abs(cb - canvasBgB) >= 48)
                                {
                                    mainPaneHits++;
                                    if (firstHitX < 0) firstHitX = px;
                                    else if (!hasDistinctMainCols && Math.Abs(px - firstHitX) >= minColSepPx) hasDistinctMainCols = true;
                                    if (mainPaneHits >= 8 && hasDistinctMainCols) break;
                                }
                            }
                        }
                    }

                    long sinceToolbar = elapsedMs - toolbarMountedAtMs;
                    if (isWarmResize && btmBlackCount == 0 && !rightGutterBlack)
                    {
                        // Already-hydrated warm un-minimized window: once swapchain resize frame has 0 black gutters & toolbar painted, never stall on an intentionally blank tab!
                        if ((mainPaneHits >= 6 && hasDistinctMainCols) ||
                            (composerHits >= 10 && sinceToolbar >= 35) ||
                            sinceToolbar >= 90)
                        {
                            Volatile.Write(ref PerfTelemetry.LastColdProbeBranch, 5);
                            return true;
                        }
                    }

                    if (composerHits >= 10)
                    {
                        if (mainPaneHits >= 6 && hasDistinctMainCols)
                        {
                            Volatile.Write(ref PerfTelemetry.LastColdProbeBranch, 1);
                            return true;
                        }
                        // Both left toolbar AND bottom composer are mounted (Stage 3->4 gap is ~80-100ms; never dead-wait 1250ms on sparse/empty tabs!)
                        long sinceComposer = (composerMountedAtMs > 0) ? (elapsedMs - composerMountedAtMs) : 0;
                        if (sinceComposer >= 105)
                        {
                            Volatile.Write(ref PerfTelemetry.LastColdProbeBranch, 2);
                            return true;
                        }
                        return false;
                    }

                    // Non-chat pages (e.g. Settings / Extensions / centered Welcome cards) lack a bottom composer but render main-pane cards outside the center logo box
                    if (mainPaneHits >= 12 && hasDistinctMainCols && sinceToolbar >= 80)
                    {
                        Volatile.Write(ref PerfTelemetry.LastColdProbeBranch, 3);
                        return true;
                    }

                    // Empty-workspace failsafe after React workbench toolbar is already rendered (trimmed from 2400ms to 750ms)
                    if (sinceToolbar >= 750)
                    {
                        Volatile.Write(ref PerfTelemetry.LastColdProbeBranch, 4);
                        return true;
                    }
                    return false;
                }
                catch { return false; }
                finally
                {
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }
        }

        [ThreadStatic]
        private static StringBuilder _procImgBuf;

        // Ultra-fast <36us zero-allocation Win32 process image check (avoids System.Diagnostics.Process 25-90ms NtQuerySystemInformation OS-wide snapshot!)
        internal static bool IsAntigravityProcessFast(uint pid)
        {
            if (pid == 0) return false;
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return false;
            try
            {
                StringBuilder sb = _procImgBuf;
                if (sb == null)
                {
                    sb = new StringBuilder(512);
                    _procImgBuf = sb;
                }
                int cap = sb.Capacity;
                if (!QueryFullProcessImageName(hProc, 0, sb, ref cap) || cap <= 0)
                    return false;
                string path = sb.ToString(0, cap);
                return path.EndsWith(@"\Antigravity.exe", StringComparison.OrdinalIgnoreCase) ||
                       path.EndsWith(@"/Antigravity.exe", StringComparison.OrdinalIgnoreCase) ||
                       path.Equals("Antigravity.exe", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        // Strict check for Antigravity's real main BrowserWindow (excludes child controls, Electron tray menus, tooltips, notifications & hidden helpers!)
        internal static bool IsMainAppWindowStyle(IntPtr h)
        {
            if (h == IntPtr.Zero || !IsWindow(h)) return false;
            int style = GetWindowLong(h, GWL_STYLE);
            const int MAIN_BOX_MASK = WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
            if ((style & WS_CHILD) != 0 || (style & MAIN_BOX_MASK) != MAIN_BOX_MASK) return false;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return false;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return false;
            return true;
        }

        internal static List<IntPtr> EnumerateLiveAntigravityMainWindows()
        {
            var list = new List<IntPtr>();
            var agyPids = new Dictionary<uint, bool>();
            var cls = new StringBuilder(64);
            EnumWindows((hWnd, lParam) =>
            {
                if (!IsMainAppWindowStyle(hWnd)) return true;
                cls.Length = 0;
                GetClassName(hWnd, cls, cls.Capacity);
                if (cls.Length != 18 || !cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase))
                    return true;
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0) return true;
                bool isAgy;
                if (!agyPids.TryGetValue(pid, out isAgy))
                {
                    isAgy = IsAntigravityProcessFast(pid);
                    agyPids[pid] = isAgy;
                }
                if (isAgy)
                    list.Add(hWnd);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        internal static bool IsWindowParkedOffscreen(IntPtr h)
        {
            if (h == IntPtr.Zero) return false;
            RECT r;
            if (!GetWindowRect(h, out r)) return false;
            return r.Left >= 24000 || r.Top >= 24000 || r.Right <= -24000 || r.Bottom <= -24000;
        }

        internal static bool HasOtherVisibleMainAntigravityWindow(IntPtr excludeHwnd)
        {
            List<IntPtr> all = EnumerateLiveAntigravityMainWindows();
            for (int i = 0; i < all.Count; i++)
            {
                IntPtr h = all[i];
                if (h != excludeHwnd && IsWindowVisible(h) && !IsIconic(h) && !IsWindowParkedOffscreen(h))
                    return true;
            }
            return false;
        }

        internal static bool HasAnyVisibleMainAntigravityWindow()
        {
            return HasOtherVisibleMainAntigravityWindow(IntPtr.Zero);
        }

        internal static void FreeGdiBitmapDc(IntPtr memDc, IntPtr hBmp, IntPtr oldBmp)
        {
            try
            {
                if (memDc != IntPtr.Zero)
                {
                    if (oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp);
                    if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                    DeleteDC(memDc);
                }
                else if (hBmp != IntPtr.Zero)
                {
                    DeleteObject(hBmp);
                }
            }
            catch { }
        }

        // Captures a desktop rectangle into a fresh 32-bpp DIBSection completely OFF the UI thread (~38-45ms DWM readback
        // without blocking WinEventHook / WM_HOTKEY on the UI message loop for even 0.01ms!).
        internal static bool CaptureScreenRegionOffThread(Rectangle rect, out IntPtr memDc, out IntPtr hBmp, out IntPtr oldBmp)
        {
            memDc = IntPtr.Zero;
            hBmp = IntPtr.Zero;
            oldBmp = IntPtr.Zero;
            if (rect.Width <= 4 || rect.Height <= 4) return false;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;
            IntPtr dc = IntPtr.Zero;
            IntPtr bmp = IntPtr.Zero;
            IntPtr old = IntPtr.Zero;
            try
            {
                dc = CreateCompatibleDC(screenDc);
                if (dc == IntPtr.Zero) return false;
                var bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = rect.Width;
                bmi.bmiHeader.biHeight = -rect.Height;
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;
                IntPtr pBits;
                bmp = CreateDIBSection(screenDc, ref bmi, 0, out pBits, IntPtr.Zero, 0);
                if (bmp == IntPtr.Zero)
                {
                    FreeGdiBitmapDc(dc, IntPtr.Zero, IntPtr.Zero);
                    return false;
                }
                old = SelectObject(dc, bmp);
                if (!BitBlt(dc, 0, 0, rect.Width, rect.Height, screenDc, rect.Left, rect.Top, SRCCOPY))
                {
                    FreeGdiBitmapDc(dc, bmp, old);
                    return false;
                }
                GdiFlush();
                memDc = dc;
                hBmp = bmp;
                oldBmp = old;
                return true;
            }
            catch
            {
                FreeGdiBitmapDc(dc, bmp, old);
                memDc = IntPtr.Zero;
                hBmp = IntPtr.Zero;
                oldBmp = IntPtr.Zero;
                return false;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        internal static bool IsValidAntigravityWindow(IntPtr ch)
        {
            if (!IsMainAppWindowStyle(ch)) return false;
            var cls = new StringBuilder(64);
            GetClassName(ch, cls, cls.Capacity);
            if (!cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)) return false;
            uint pid;
            GetWindowThreadProcessId(ch, out pid);
            return IsAntigravityProcessFast(pid);
        }

        internal static IntPtr FindAntigravityWindow(SavedState cached)
        {
            if (cached != null && cached.LastHwnd != 0)
            {
                IntPtr ch = new IntPtr(cached.LastHwnd);
                if (IsValidAntigravityWindow(ch) && GetWindowTextLength(ch) > 0)
                    return ch;
            }

            IntPtr best = IntPtr.Zero;
            int bestScore = -1;
            var agyPids = new Dictionary<uint, bool>();
            var cls = new StringBuilder(64);

            EnumWindows((hWnd, lParam) =>
            {
                if (!IsMainAppWindowStyle(hWnd)) return true;

                cls.Length = 0;
                GetClassName(hWnd, cls, cls.Capacity);
                if (cls.Length != 18 || !cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (GetWindowTextLength(hWnd) == 0) return true;

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0) return true;
                bool isAgy;
                if (!agyPids.TryGetValue(pid, out isAgy))
                {
                    isAgy = IsAntigravityProcessFast(pid);
                    agyPids[pid] = isAgy;
                }
                if (!isAgy) return true;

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
            var cls = new StringBuilder(64);
            EnumWindows((hWnd, lParam) =>
            {
                if (rejectedHwnds != null && rejectedHwnds.Contains(hWnd)) return true;
                if (!IsMainAppWindowStyle(hWnd)) return true;

                cls.Length = 0;
                GetClassName(hWnd, cls, cls.Capacity);
                if (cls.Length != 18 || !cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase))
                    return true;

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                bool known;
                lock (knownPids) { known = knownPids.Contains(pid); }
                if (!known)
                {
                    if (!IsAntigravityProcessFast(pid))
                        return true;
                    lock (knownPids) { knownPids.Add(pid); }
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
                            else if (initSw.ElapsedMilliseconds >= 32)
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
                    var probeIterSw = new Stopwatch();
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
                        if (pElapsed >= 18)
                        {
                            probeIterSw.Restart();
                            bool ready = ProbeColdWindowPainted(h, light, ref toolbarMountedAtMs, ref composerMountedAtMs, pElapsed);
                            probeIterSw.Stop();
                            if (ready)
                            {
                                FreeProbeScratchBuffer();
                                DwmFlush();
                                break;
                            }
                            Thread.Sleep(Math.Max(4, 18 - (int)probeIterSw.ElapsedMilliseconds));
                        }
                        else
                        {
                            Thread.Sleep(6);
                        }
                    }

                    Interlocked.Exchange(ref PerfTelemetry.LastSidebarColdLaunchTicks, sw.ElapsedTicks);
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

        internal static int ComputeMaxSidebarOuterWidthPx(int workW, double scale)
        {
            int expectedVisW = Math.Max(
                (int)Math.Round(MinWidthDip * scale),
                Math.Min((int)Math.Round(MaxWidthDip * scale), (int)Math.Round(workW * (WidthPercent / 100.0))));
            return expectedVisW + (int)Math.Round(32 * scale);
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
            int maxSidebarW = ComputeMaxSidebarOuterWidthPx(workW, scale);
            // Tightly bounded to actual configured sidebar width (~35% / <= MaxWidthDip) so Win+Right 50% desktop snap is NEVER mistaken for a sidebar!
            return (winW > 0) && (winW <= maxSidebarW) && (winH >= (int)(workH * 0.65)) && (rightGap <= (int)(55 * scale));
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

        // Strict validator for saving desktop NormalRect: must be genuinely on-screen AND wider than sidebar (supports Win+Right 50% snap even on 1280..1536 DIP monitors!)
        internal static bool IsPlausibleDesktopNormalRect(RECT rect, IntPtr hMon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi)) return false;

            double scale = GetMonitorScale(hMon);
            int workW = mi.rcWork.Right - mi.rcWork.Left;
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            int maxSidebarW = ComputeMaxSidebarOuterWidthPx(workW, scale);
            int minDesktopW = Math.Min((int)(workW * 0.80), maxSidebarW + (int)Math.Round(36 * scale));
            if (w < minDesktopW || h < (int)(360 * scale)) return false;

            // Reject off-screen parked windows!
            if (rect.Left >= mi.rcMonitor.Right - (int)(120 * scale) || rect.Right <= mi.rcMonitor.Left + (int)(120 * scale))
                return false;

            return !IsRectSidebarShaped(rect, hMon);
        }

        // Detects >=98% full-workarea unmaximized/maximized outer rects (e.g. Electron's cold-boot 1536x928 workArea placeholder
        // or -14,0,3082,1868 outer frame) so NormalRect never gets poisoned with pseudo-maximized bounds and Restore Down always works!
        internal static bool IsPseudoMaximizedWorkAreaRect(RECT rect, IntPtr hMon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi)) return false;
            int workW = mi.rcWork.Right - mi.rcWork.Left;
            int workH = mi.rcWork.Bottom - mi.rcWork.Top;
            if (workW <= 0 || workH <= 0) return false;
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            return (w >= (int)(workW * 0.98)) && (h >= (int)(workH * 0.98));
        }

        internal static bool IsCleanDesktopNormalRect(RECT rect, IntPtr hMon)
        {
            return IsPlausibleDesktopNormalRect(rect, hMon) && !IsPseudoMaximizedWorkAreaRect(rect, hMon);
        }

        internal static IntPtr ResolveMonitorForRect(RECT rect, IntPtr fallbackMon)
        {
            if (rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                var mid = new POINT
                {
                    X = (rect.Left + rect.Right) / 2,
                    Y = (rect.Top + rect.Bottom) / 2
                };
                IntPtr m = MonitorFromPoint(mid, MONITOR_DEFAULTTONEAREST);
                if (m != IntPtr.Zero) return m;
            }
            return fallbackMon;
        }

        internal static bool IsCleanDesktopNormalRectOnOwnMonitor(RECT rect, IntPtr fallbackMon)
        {
            IntPtr ownMon = ResolveMonitorForRect(rect, fallbackMon);
            return IsCleanDesktopNormalRect(rect, ownMon);
        }

        internal static void HealSavedStateIfPseudoMax(SavedState st)
        {
            if (st == null || !st.HasPlacement) return;
            POINT refPt;
            if (st.NormalRect.Right > st.NormalRect.Left)
            {
                refPt = new POINT
                {
                    X = (st.NormalRect.Left + st.NormalRect.Right) / 2,
                    Y = (st.NormalRect.Top + st.NormalRect.Bottom) / 2
                };
            }
            else
            {
                GetCursorPos(out refPt);
            }
            IntPtr hMon = MonitorFromPoint(refPt, MONITOR_DEFAULTTONEAREST);
            bool pseudoMax = IsPseudoMaximizedWorkAreaRect(st.NormalRect, hMon);
            if (pseudoMax || !IsPlausibleDesktopNormalRect(st.NormalRect, hMon))
            {
                if (pseudoMax && !st.WasMaximized)
                    st.WasMaximized = true;
                st.NormalRect = BuildDefaultNormalRect(hMon);
                SaveState(st);
            }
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
                if (IsCleanDesktopNormalRect(wp.rcNormalPosition, hMon))
                    st.NormalRect = wp.rcNormalPosition;
                else if (!IsCleanDesktopNormalRectOnOwnMonitor(st.NormalRect, hMon))
                    st.NormalRect = BuildDefaultNormalRect(hMon);
            }
            else if (IsCleanDesktopNormalRect(wp.rcNormalPosition, hMon))
            {
                st.HasPlacement = true;
                st.WasMaximized = false;
                st.NormalRect = wp.rcNormalPosition;
            }
            else if (IsPseudoMaximizedWorkAreaRect(wp.rcNormalPosition, hMon))
            {
                st.HasPlacement = true;
                st.WasMaximized = true;
                if (!IsCleanDesktopNormalRectOnOwnMonitor(st.NormalRect, hMon))
                    st.NormalRect = BuildDefaultNormalRect(hMon);
            }
            else if (!st.HasPlacement || !IsCleanDesktopNormalRectOnOwnMonitor(st.NormalRect, hMon))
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

        // Depth-aware top-level JSON property value locator (braceDepth == 1 && bracketDepth == 0):
        // completely immune to nested objects (e.g. "displayBounds":{"x":0,...}), escaped strings, minified JSON, and float values!
        private static bool TryFindTopLevelJsonValueSpan(string json, string key, out int valStart, out int valLen)
        {
            valStart = -1;
            valLen = 0;
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return false;

            int n = json.Length;
            int braceDepth = 0;
            int bracketDepth = 0;
            int i = 0;
            while (i < n)
            {
                char c = json[i];
                if (c == '"')
                {
                    int strStart = i + 1;
                    i++;
                    bool hasEscape = false;
                    while (i < n)
                    {
                        if (json[i] == '\\') { hasEscape = true; i += 2; continue; }
                        if (json[i] == '"') break;
                        i++;
                    }
                    int strEnd = i;
                    if (i < n) i++;

                    if (braceDepth == 1 && bracketDepth == 0)
                    {
                        int ws = i;
                        while (ws < n && char.IsWhiteSpace(json[ws])) ws++;
                        if (ws < n && json[ws] == ':')
                        {
                            string propName = json.Substring(strStart, Math.Max(0, strEnd - strStart));
                            if (!hasEscape && string.Equals(propName, key, StringComparison.Ordinal))
                            {
                                int vs = ws + 1;
                                while (vs < n && char.IsWhiteSpace(json[vs])) vs++;
                                if (vs >= n) return false;

                                if (json[vs] == '"')
                                {
                                    int ve = vs + 1;
                                    while (ve < n)
                                    {
                                        if (json[ve] == '\\') { ve += 2; continue; }
                                        if (json[ve] == '"') { ve++; break; }
                                        ve++;
                                    }
                                    valStart = vs;
                                    valLen = ve - vs;
                                    return valLen > 0;
                                }
                                if (json[vs] == '{' || json[vs] == '[')
                                {
                                    return false; // We only match scalar top-level primitives
                                }
                                int pe = vs;
                                while (pe < n && json[pe] != ',' && json[pe] != '}' && json[pe] != ']' && !char.IsWhiteSpace(json[pe]))
                                    pe++;
                                valStart = vs;
                                valLen = pe - vs;
                                return valLen > 0;
                            }
                        }
                    }
                    continue;
                }
                if (c == '{') braceDepth++;
                else if (c == '}') braceDepth--;
                else if (c == '[') bracketDepth++;
                else if (c == ']') bracketDepth--;
                i++;
            }
            return false;
        }

        private static bool TryReadTopLevelJsonInt(string json, string key, out int val)
        {
            val = 0;
            int vs, vl;
            if (!TryFindTopLevelJsonValueSpan(json, key, out vs, out vl)) return false;
            string tok = json.Substring(vs, vl);
            if (int.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
                return true;
            double dv;
            if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out dv))
            {
                val = (int)Math.Round(dv, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        private static bool TryReadTopLevelJsonBool(string json, string key, out bool val)
        {
            val = false;
            int vs, vl;
            if (!TryFindTopLevelJsonValueSpan(json, key, out vs, out vl)) return false;
            string tok = json.Substring(vs, vl);
            if (tok.Equals("true", StringComparison.OrdinalIgnoreCase)) { val = true; return true; }
            if (tok.Equals("false", StringComparison.OrdinalIgnoreCase)) { val = false; return true; }
            return false;
        }

        private static string ReplaceTopLevelJsonScalar(string json, string key, string newLiteral)
        {
            int vs, vl;
            if (!TryFindTopLevelJsonValueSpan(json, key, out vs, out vl)) return json;
            return json.Substring(0, vs) + newLiteral + json.Substring(vs + vl);
        }

        private static void ResolveMonitorForDipRect(int jx, int jy, int jw, int jh, IntPtr fallbackMon, out IntPtr bestMon, out RECT bestPxRect)
        {
            bool matched, mixed;
            ResolveMonitorForDipRect(jx, jy, jw, jh, fallbackMon, out bestMon, out bestPxRect, out matched, out mixed);
        }

        private static void ResolveMonitorForDipRect(
            int jx, int jy, int jw, int jh, IntPtr fallbackMon,
            out IntPtr bestMon, out RECT bestPxRect, out bool matchedMonitor, out bool hasMixedDpi)
        {
            var monitors = new List<IntPtr>(4);
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) =>
                {
                    monitors.Add(hMon);
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            bestMon = fallbackMon;
            double fbScale = Math.Max(1.0, GetMonitorScale(fallbackMon));
            bestPxRect = new RECT
            {
                Left = (int)Math.Round(jx * fbScale, MidpointRounding.AwayFromZero),
                Top = (int)Math.Round(jy * fbScale, MidpointRounding.AwayFromZero),
                Right = (int)Math.Round((jx + jw) * fbScale, MidpointRounding.AwayFromZero),
                Bottom = (int)Math.Round((jy + jh) * fbScale, MidpointRounding.AwayFromZero)
            };

            hasMixedDpi = false;
            double firstSc = -1.0;
            long bestArea = -1;
            for (int i = 0; i < monitors.Count; i++)
            {
                IntPtr cand = monitors[i];
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(cand, ref mi)) continue;
                double sc = Math.Max(1.0, GetMonitorScale(cand));
                if (firstSc < 0.0) firstSc = sc;
                else if (Math.Abs(sc - firstSc) > 0.01) hasMixedDpi = true;

                var candPx = new RECT
                {
                    Left = (int)Math.Round(jx * sc, MidpointRounding.AwayFromZero),
                    Top = (int)Math.Round(jy * sc, MidpointRounding.AwayFromZero),
                    Right = (int)Math.Round((jx + jw) * sc, MidpointRounding.AwayFromZero),
                    Bottom = (int)Math.Round((jy + jh) * sc, MidpointRounding.AwayFromZero)
                };
                int ixL = Math.Max(candPx.Left, mi.rcMonitor.Left);
                int ixT = Math.Max(candPx.Top, mi.rcMonitor.Top);
                int ixR = Math.Min(candPx.Right, mi.rcMonitor.Right);
                int ixB = Math.Min(candPx.Bottom, mi.rcMonitor.Bottom);
                if (ixR > ixL && ixB > ixT)
                {
                    long area = (long)(ixR - ixL) * (ixB - ixT);
                    if (area > bestArea)
                    {
                        bestArea = area;
                        bestMon = cand;
                        bestPxRect = candPx;
                    }
                }
            }
            matchedMonitor = (bestArea > 0);
        }

        // Fast (<0.1ms) non-locking summary reader for %APPDATA%\Antigravity\window_state.json so cold-launch shielding
        // knows Electron's persisted isMaximized intent BEFORE Electron's delayed async ShowWindow(SW_MAXIMIZE) runs!
        internal static bool TryReadElectronWindowStateSummary(
            IntPtr fallbackMon,
            out bool hasMaxFlag,
            out bool jsonIsMax,
            out RECT jsonPxRect,
            out bool jsonRectIsCleanNormal)
        {
            bool dummyPseudoMax;
            return TryReadElectronWindowStateSummary(fallbackMon, out hasMaxFlag, out jsonIsMax, out jsonPxRect, out jsonRectIsCleanNormal, out dummyPseudoMax);
        }

        internal static bool TryReadElectronWindowStateSummary(
            IntPtr fallbackMon,
            out bool hasMaxFlag,
            out bool jsonIsMax,
            out RECT jsonPxRect,
            out bool jsonRectIsCleanNormal,
            out bool jsonRectIsPseudoMax)
        {
            hasMaxFlag = false;
            jsonIsMax = false;
            jsonPxRect = new RECT();
            jsonRectIsCleanNormal = false;
            jsonRectIsPseudoMax = false;
            try
            {
                string wsPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Antigravity\window_state.json");
                if (!File.Exists(wsPath)) return false;

                byte[] rawBytes;
                using (var fs = new FileStream(wsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    int len = (int)fs.Length;
                    if (len <= 2 || len > 1048576) return false;
                    rawBytes = new byte[len];
                    int read = 0;
                    while (read < len)
                    {
                        int n = fs.Read(rawBytes, read, len - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read <= 2) return false;
                }

                int bomOff = (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF) ? 3 : 0;
                string raw = Encoding.UTF8.GetString(rawBytes, bomOff, rawBytes.Length - bomOff);
                if (string.IsNullOrEmpty(raw)) return false;

                int jx, jy, jw, jh;
                if (!TryReadTopLevelJsonInt(raw, "x", out jx) ||
                    !TryReadTopLevelJsonInt(raw, "y", out jy) ||
                    !TryReadTopLevelJsonInt(raw, "width", out jw) ||
                    !TryReadTopLevelJsonInt(raw, "height", out jh))
                {
                    return false;
                }

                hasMaxFlag = TryReadTopLevelJsonBool(raw, "isMaximized", out jsonIsMax);
                IntPtr jsonMon;
                bool matchedMon, mixedDpi;
                ResolveMonitorForDipRect(jx, jy, jw, jh, fallbackMon, out jsonMon, out jsonPxRect, out matchedMon, out mixedDpi);
                bool mixedDpiWideSecondary = (!matchedMon && mixedDpi && jw >= Math.Max(MaxWidthDip + 80, 720) && jh >= 360);
                jsonRectIsPseudoMax = !mixedDpiWideSecondary && IsPseudoMaximizedWorkAreaRect(jsonPxRect, jsonMon);
                jsonRectIsCleanNormal = mixedDpiWideSecondary || IsCleanDesktopNormalRect(jsonPxRect, jsonMon);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Heals %APPDATA%\Antigravity\window_state.json whenever sidebar mode polluted Electron's persisted normal bounds
        // (e.g. width=537 sidebar outline, off-screen x=1548, or 1536x928 full-workarea pseudo-maximized bounds),
        // while preserving multi-monitor coords, custom unmaximized desktop sizes, and nested JSON keys!
        internal static void HealElectronWindowStateFile(SavedState st, bool forceResetIfUnmaximizedFromSidebar)
        {
            HealSavedStateIfPseudoMax(st);

            string wsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Antigravity\window_state.json");

            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) Thread.Sleep(18 * attempt);
                string tmpPath = null;
                try
                {
                    if (!File.Exists(wsPath)) return;

                    byte[] rawBytes;
                    using (var fs = new FileStream(wsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        int len = (int)fs.Length;
                        if (len <= 2 || len > 1048576)
                        {
                            if (len == 0 && attempt < 2) continue; // torn concurrent write in progress
                            return;
                        }
                        rawBytes = new byte[len];
                        int read = 0;
                        while (read < len)
                        {
                            int n = fs.Read(rawBytes, read, len - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        if (read <= 2) continue;
                    }

                    bool hadUtf8Bom = (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
                    int bomOff = hadUtf8Bom ? 3 : 0;
                    string raw = Encoding.UTF8.GetString(rawBytes, bomOff, rawBytes.Length - bomOff);
                    if (string.IsNullOrEmpty(raw)) continue;

                    int jx, jy, jw, jh;
                    if (!TryReadTopLevelJsonInt(raw, "x", out jx) ||
                        !TryReadTopLevelJsonInt(raw, "y", out jy) ||
                        !TryReadTopLevelJsonInt(raw, "width", out jw) ||
                        !TryReadTopLevelJsonInt(raw, "height", out jh))
                    {
                        return;
                    }

                    bool jIsMax;
                    bool hasMax = TryReadTopLevelJsonBool(raw, "isMaximized", out jIsMax);

                    POINT savedRefPt;
                    if (st != null && st.HasPlacement && st.NormalRect.Right > st.NormalRect.Left)
                    {
                        savedRefPt = new POINT
                        {
                            X = (st.NormalRect.Left + st.NormalRect.Right) / 2,
                            Y = (st.NormalRect.Top + st.NormalRect.Bottom) / 2
                        };
                    }
                    else
                    {
                        GetCursorPos(out savedRefPt);
                    }

                    IntPtr savedMon = MonitorFromPoint(savedRefPt, MONITOR_DEFAULTTONEAREST);
                    IntPtr jsonMon;
                    RECT jsonPxRect;
                    bool matchedMon, mixedDpi;
                    ResolveMonitorForDipRect(jx, jy, jw, jh, savedMon, out jsonMon, out jsonPxRect, out matchedMon, out mixedDpi);

                    // Chromium ScreenWin virtual DIP coordinates on mixed-DPI positive secondary monitors (e.g. 200% primary + 100% right monitor):
                    // sidebar/offscreen parked windows NEVER have desktop width >= Max(MaxWidthDip + 80, 720)!
                    bool mixedDpiWideSecondary = (!matchedMon && mixedDpi && jw >= Math.Max(MaxWidthDip + 80, 720) && jh >= 360);
                    bool isPseudoMax = !mixedDpiWideSecondary && IsPseudoMaximizedWorkAreaRect(jsonPxRect, jsonMon);
                    bool badRect = !mixedDpiWideSecondary && (!IsPlausibleDesktopNormalRect(jsonPxRect, jsonMon) || isPseudoMax);
                    bool wantMax = isPseudoMax || (st == null || !st.HasPlacement || st.WasMaximized);
                    bool needMaxHeal = (forceResetIfUnmaximizedFromSidebar || isPseudoMax) && wantMax && hasMax && !jIsMax;

                    if (!badRect && !needMaxHeal)
                    {
                        // Genuinely clean desktop window_state.json -> sync SavedState so user's custom desktop resize/unmaximize is remembered!
                        if (st != null && !forceResetIfUnmaximizedFromSidebar && matchedMon)
                        {
                            bool nextMax = hasMax ? jIsMax : st.WasMaximized;
                            bool changed = !st.HasPlacement ||
                                           st.WasMaximized != nextMax ||
                                           Math.Abs(st.NormalRect.Left - jsonPxRect.Left) > 4 ||
                                           Math.Abs(st.NormalRect.Top - jsonPxRect.Top) > 4 ||
                                           Math.Abs(st.NormalRect.Right - jsonPxRect.Right) > 4 ||
                                           Math.Abs(st.NormalRect.Bottom - jsonPxRect.Bottom) > 4;
                            if (changed)
                            {
                                st.HasPlacement = true;
                                st.WasMaximized = nextMax;
                                st.NormalRect = jsonPxRect;
                                SaveState(st);
                            }
                        }

                        if (!hadUtf8Bom)
                            return;
                    }

                    double healScale = Math.Max(1.0, GetMonitorScale(savedMon));
                    RECT cleanPx = (st != null && st.HasPlacement && IsCleanDesktopNormalRect(st.NormalRect, savedMon))
                        ? st.NormalRect
                        : BuildDefaultNormalRect(savedMon);

                    string updated = raw;
                    if (badRect)
                    {
                        int dx = (int)Math.Round(cleanPx.Left / healScale, MidpointRounding.AwayFromZero);
                        int dy = (int)Math.Round(cleanPx.Top / healScale, MidpointRounding.AwayFromZero);
                        int dr = (int)Math.Round(cleanPx.Right / healScale, MidpointRounding.AwayFromZero);
                        int db = (int)Math.Round(cleanPx.Bottom / healScale, MidpointRounding.AwayFromZero);
                        int dw = Math.Max(560, dr - dx);
                        int dh = Math.Max(360, db - dy);

                        updated = ReplaceTopLevelJsonScalar(updated, "x", dx.ToString(CultureInfo.InvariantCulture));
                        updated = ReplaceTopLevelJsonScalar(updated, "y", dy.ToString(CultureInfo.InvariantCulture));
                        updated = ReplaceTopLevelJsonScalar(updated, "width", dw.ToString(CultureInfo.InvariantCulture));
                        updated = ReplaceTopLevelJsonScalar(updated, "height", dh.ToString(CultureInfo.InvariantCulture));
                    }

                    // Sidebar mode is never maximized: never clobber "isMaximized":true -> false when healing narrow normal bounds!
                    if (hasMax && (needMaxHeal || (badRect && !jIsMax)))
                    {
                        bool targetMax = (badRect && jIsMax && !forceResetIfUnmaximizedFromSidebar) ? true : wantMax;
                        updated = ReplaceTopLevelJsonScalar(updated, "isMaximized", targetMax ? "true" : "false");
                    }
                    else if (hasMax && badRect && jIsMax && st != null && !st.WasMaximized)
                    {
                        st.WasMaximized = true;
                        SaveState(st);
                    }

                    if (hadUtf8Bom || !string.Equals(updated, raw, StringComparison.Ordinal))
                    {
                        tmpPath = wsPath + "." + Process.GetCurrentProcess().Id + "_" + Environment.TickCount + ".agy_tmp";
                        File.WriteAllText(tmpPath, updated, new UTF8Encoding(false));
                        if (!MoveFileEx(tmpPath, wsPath, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
                        {
                            File.Copy(tmpPath, wsPath, true);
                        }
                    }
                    return;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch { return; }
                finally
                {
                    if (tmpPath != null)
                    {
                        try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    }
                }
            }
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

            // Fast <0.3us geometry & caption check BEFORE SHQueryUserNotificationState (~82us Shell IPC!)
            int style = GetWindowLong(fgHwnd, -16); // GWL_STYLE
            const int WS_CAPTION = 0x00C00000;
            if ((style & WS_CAPTION) != 0) return false; // Normal maximized apps with titlebar caption are NOT borderless fullscreen games!

            RECT r;
            if (!GetWindowRect(fgHwnd, out r)) return false;
            IntPtr hMon = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (!GetMonitorInfo(hMon, ref mi)) return false;

            // Covers full monitor bounds (exclusive or borderless fullscreen D3D/Vulkan game)
            if (r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top &&
                r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom)
            {
                int quns = 0;
                try { SHQueryUserNotificationState(out quns); } catch { }
                if (quns == 3) return true;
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

        private static readonly object _saveStateLock = new object();
        private static int _saveStateGen = 0;

        internal static void SaveState(SavedState st)
        {
            if (st == null) return;
            try
            {
                string payload = BuildSaveStatePayload(st);
                lock (_saveStateLock)
                {
                    File.WriteAllText(StateFile, payload, Encoding.ASCII);
                }
            }
            catch { }
        }

        internal static void SaveStateAsync(SavedState st)
        {
            if (st == null) return;
            string payload = BuildSaveStatePayload(st);
            int gen = Interlocked.Increment(ref _saveStateGen);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (gen != Volatile.Read(ref _saveStateGen)) return;
                try
                {
                    lock (_saveStateLock)
                    {
                        if (gen != Volatile.Read(ref _saveStateGen)) return;
                        File.WriteAllText(StateFile, payload, Encoding.ASCII);
                    }
                }
                catch { }
            });
        }

        private static string BuildSaveStatePayload(SavedState st)
        {
            var sb = new StringBuilder(192);
            sb.AppendLine("LastHwnd=" + st.LastHwnd);
            sb.AppendLine("PrevFg=" + st.PrevFg);
            sb.AppendLine("MinSidebarHwnd=" + st.MinSidebarHwnd);
            sb.AppendLine("HasPlacement=" + (st.HasPlacement ? "1" : "0"));
            sb.AppendLine("WasMaximized=" + (st.WasMaximized ? "1" : "0"));
            sb.AppendLine("Rect=" + st.NormalRect.Left + "," + st.NormalRect.Top + "," + st.NormalRect.Right + "," + st.NormalRect.Bottom);
            if (st.HasBorders)
                sb.AppendLine("Borders=" + st.BorderL + "," + st.BorderT + "," + st.BorderR + "," + st.BorderB);
            return sb.ToString();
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
                    else if (k == "MinSidebarHwnd") long.TryParse(v, out st.MinSidebarHwnd);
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
        private readonly Color _iconColor;
        private readonly Color _iconHoverColor;
        private readonly Color _iconHoverBg;
        private readonly Color _pinActiveColor;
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
        private IntPtr _dibDc = IntPtr.Zero;
        private IntPtr _hDib = IntPtr.Zero;
        private IntPtr _oldDibObj = IntPtr.Zero;
        private IntPtr _pDibBits = IntPtr.Zero;
        private Bitmap _dibWrapBmp;
        private Graphics _dibWrapG;
        private IntPtr _cachedFrameBytes = IntPtr.Zero;
        private IntPtr _cachedBaseBytes = IntPtr.Zero;
        private int _dibW = 0;
        private int _dibH = 0;
        private bool _baseLayerDirty = true;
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
            _iconColor = _light ? Color.FromArgb(54, 65, 83) : Color.FromArgb(209, 213, 220);
            _iconHoverColor = _light ? Color.FromArgb(30, 41, 57) : Color.FromArgb(243, 244, 246);
            _iconHoverBg = _light ? Color.FromArgb(235, 238, 244) : Color.FromArgb(49, 52, 60);
            _pinActiveColor = _light ? Color.FromArgb(63, 106, 228) : Color.FromArgb(130, 174, 252);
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
            _baseLayerDirty = true;
            if (Visible && _hasRenderedOnce) RenderLayered();
            else _dirty = true;
        }

        public void UpdateProjects(List<ProjectEntry> projects)
        {
            _projects = projects ?? new List<ProjectEntry>();
            if (_activeProj >= _projects.Count) _activeProj = -1;
            _scrollOffset = 0;
            _baseLayerDirty = true;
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
                _baseLayerDirty = true;
                if (redrawIfChanged && Visible && _hasRenderedOnce) RenderLayered();
                else _dirty = true;
            }
        }

        public void ShowAt(int visLeft, int visTop, int visW, IntPtr zOrder)
        {
            int newVisW = Math.Max(220, visW);
            bool sizeChanged = (newVisW != _visW);
            if (sizeChanged) _baseLayerDirty = true;
            bool needRender = !_hasRenderedOnce || _dirty || sizeChanged;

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

            if (needRender)
                RenderLayered();

            if (!Visible)
            {
                Bounds = new Rectangle(_winX, _winY, _winW, _winH);
                Show();
            }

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
                _baseLayerDirty = true;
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

        private void ReleaseDibBuffers()
        {
            if (_dibWrapG != null) { _dibWrapG.Dispose(); _dibWrapG = null; }
            if (_dibWrapBmp != null) { _dibWrapBmp.Dispose(); _dibWrapBmp = null; }
            if (_dibDc != IntPtr.Zero || _hDib != IntPtr.Zero)
            {
                Native.FreeGdiBitmapDc(_dibDc, _hDib, _oldDibObj);
                _dibDc = IntPtr.Zero;
                _hDib = IntPtr.Zero;
                _oldDibObj = IntPtr.Zero;
                _pDibBits = IntPtr.Zero;
            }
            if (_cachedFrameBytes != IntPtr.Zero) { Marshal.FreeHGlobal(_cachedFrameBytes); _cachedFrameBytes = IntPtr.Zero; }
            if (_cachedBaseBytes != IntPtr.Zero) { Marshal.FreeHGlobal(_cachedBaseBytes); _cachedBaseBytes = IntPtr.Zero; }
            _dibW = 0;
            _dibH = 0;
        }

        private bool EnsureDibAndCachedFrame()
        {
            if (_dibDc != IntPtr.Zero && _pDibBits != IntPtr.Zero && _dibW == _winW && _dibH == _winH &&
                _cachedFrameBytes != IntPtr.Zero && _cachedBaseBytes != IntPtr.Zero && _dibWrapG != null)
            {
                return true;
            }

            ReleaseDibBuffers();

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;
            try
            {
                _dibDc = Native.CreateCompatibleDC(screenDc);
                var bmi = new Native.BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = _winW;
                bmi.bmiHeader.biHeight = -_winH; // top-down 32bpp PArgb
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;

                _hDib = Native.CreateDIBSection(screenDc, ref bmi, 0, out _pDibBits, IntPtr.Zero, 0);
                if (_dibDc == IntPtr.Zero || _hDib == IntPtr.Zero || _pDibBits == IntPtr.Zero)
                {
                    ReleaseDibBuffers();
                    return false;
                }
                _oldDibObj = Native.SelectObject(_dibDc, _hDib);
                int byteLen = _winW * _winH * 4;
                _cachedFrameBytes = Marshal.AllocHGlobal(byteLen);
                _cachedBaseBytes = Marshal.AllocHGlobal(byteLen);
                _dibWrapBmp = new Bitmap(_winW, _winH, _winW * 4, PixelFormat.Format32bppPArgb, _pDibBits);
                _dibWrapG = Graphics.FromImage(_dibWrapBmp);
                _dibW = _winW;
                _dibH = _winH;

                Graphics g = _dibWrapG;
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
                g.ResetClip();
                g.Flush(FlushIntention.Flush);

                Native.CopyMemory(_cachedFrameBytes, _pDibBits, (UIntPtr)byteLen);
                _baseLayerDirty = true;
                return true;
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // Zero-copy persistent DIBSection renderer (~82us hover frame, ZERO Bitmap.Clone, ZERO GetHbitmap, ZERO MeasureString on hover!)
        public void RenderLayered()
        {
            if (!IsHandleCreated || _winW <= 0 || _winH <= 0) return;
            long t0 = Stopwatch.GetTimestamp();
            if (!EnsureDibAndCachedFrame()) return;

            int byteLen = _winW * _winH * 4;
            Graphics g = _dibWrapG;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float pillR = (float)(6.0 * _scale);
            int textPadX = Math.Max(3, (int)Math.Round(5 * _scale));

            if (_baseLayerDirty)
            {
                Native.CopyMemory(_pDibBits, _cachedFrameBytes, (UIntPtr)byteLen);
                RecalcLayout(g);

                using (var centerFmt = BuildCenterFormat())
                {
                    g.SetClip(_clipArea);
                    for (int i = 0; i < _projects.Count; i++)
                    {
                        Rectangle r = _projRects[i];
                        if (r.Right < _clipArea.Left || r.Left > _clipArea.Right) continue;

                        bool isAct = (_activeProj == i);
                        Color fill = isAct ? _accentBg : _btnBg;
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

                    // Ghost toolbar action buttons (borderless at rest, matching Antigravity's native Lucide header bar)
                    DrawPlusIcon(g, _addRect, _iconColor, _scale);
                    DrawSettingsIcon(g, _settingsRect, _iconColor, _scale);
                    DrawPinIcon(g, _pinRect, _isPinned ? _pinActiveColor : _iconColor, _isPinned, _scale);
                }
                g.Flush(FlushIntention.Flush);
                Native.CopyMemory(_cachedBaseBytes, _pDibBits, (UIntPtr)byteLen);
                _baseLayerDirty = false;
            }
            else
            {
                Native.CopyMemory(_pDibBits, _cachedBaseBytes, (UIntPtr)byteLen);
            }

            // Delta hover overlay: redraw ONLY the single hovered pill/button onto clean _bgColor interior!
            if (_hoverProj >= 0 && _hoverProj < _projects.Count && _hoverProj < _projRects.Count && _hoverProj != _activeProj)
            {
                Rectangle r = _projRects[_hoverProj];
                if (r.Right >= _clipArea.Left && r.Left <= _clipArea.Right)
                {
                    g.SetClip(_clipArea);
                    using (var bgBr = new SolidBrush(_bgColor))
                    {
                        g.FillRectangle(bgBr, r.Left - 1, r.Top - 1, r.Width + 2, r.Height + 2);
                    }
                    using (var pPath = CreatePillPath(r, pillR))
                    using (var pBr = new SolidBrush(_btnHoverBg))
                    {
                        g.FillPath(pBr, pPath);
                    }
                    var textRect = new RectangleF(r.Left + textPadX, r.Top, Math.Max(8, r.Width - textPadX * 2), r.Height);
                    using (var centerFmt = BuildCenterFormat())
                    using (var tBr = new SolidBrush(_textColor))
                    {
                        g.DrawString(_projects[_hoverProj].Label, _font, tBr, textRect, centerFmt);
                    }
                    g.ResetClip();
                }
            }
            else if (_hoverAdd)
            {
                using (var bgBr = new SolidBrush(_bgColor))
                    g.FillRectangle(bgBr, _addRect.Left - 1, _addRect.Top - 1, _addRect.Width + 2, _addRect.Height + 2);
                using (var aPath = CreatePillPath(_addRect, pillR))
                using (var aBr = new SolidBrush(_iconHoverBg))
                {
                    g.FillPath(aBr, aPath);
                    DrawPlusIcon(g, _addRect, _iconHoverColor, _scale);
                }
            }
            else if (_hoverSettings)
            {
                using (var bgBr = new SolidBrush(_bgColor))
                    g.FillRectangle(bgBr, _settingsRect.Left - 1, _settingsRect.Top - 1, _settingsRect.Width + 2, _settingsRect.Height + 2);
                using (var sPath = CreatePillPath(_settingsRect, pillR))
                using (var sBr = new SolidBrush(_iconHoverBg))
                {
                    g.FillPath(sBr, sPath);
                    DrawSettingsIcon(g, _settingsRect, _iconHoverColor, _scale);
                }
            }
            else if (_hoverPin)
            {
                using (var bgBr = new SolidBrush(_bgColor))
                    g.FillRectangle(bgBr, _pinRect.Left - 1, _pinRect.Top - 1, _pinRect.Width + 2, _pinRect.Height + 2);
                using (var pPath = CreatePillPath(_pinRect, pillR))
                using (var pBr = new SolidBrush(_isPinned ? _accentBg : _iconHoverBg))
                {
                    g.FillPath(pBr, pPath);
                    DrawPinIcon(g, _pinRect, _isPinned ? _pinActiveColor : _iconHoverColor, _isPinned, _scale);
                }
            }

            g.Flush(FlushIntention.Flush);
            PushDibToLayeredWindow();
            _hasRenderedOnce = true;
            _dirty = false;
            Interlocked.Exchange(ref Native.PerfTelemetry.LastBarRenderTicks, Stopwatch.GetTimestamp() - t0);
            Interlocked.Increment(ref Native.PerfTelemetry.BarRenderCount);
        }

        private static PointF RotateVec(float x, float y, double rad)
        {
            float c = (float)Math.Cos(rad);
            float s = (float)Math.Sin(rad);
            return new PointF(x * c - y * s, x * s + y * c);
        }

        private static void DrawPlusIcon(Graphics g, Rectangle rect, Color color, double scale)
        {
            float s = (float)scale;
            float u = s * (16.0f / 24.0f);
            float pw = Math.Max(1.15f, 1.13f * s);
            float cx = (float)Math.Round(rect.Left + rect.Width * 0.5f);
            float cy = (float)Math.Round(rect.Top + rect.Height * 0.5f);
            if (pw < 1.6f)
            {
                cx = (float)Math.Floor(rect.Left + rect.Width * 0.5f) + 0.5f;
                cy = (float)Math.Floor(rect.Top + rect.Height * 0.5f) + 0.5f;
            }
            float arm = 6.6f * u;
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
            GraphicsState st = g.Save();
            try
            {
                float s = (float)scale;
                float u = s * (16.0f / 24.0f);
                float pw = Math.Max(1.15f, 1.13f * s);
                float cx = rect.Left + rect.Width * 0.5f;
                float cy = rect.Top + rect.Height * 0.5f;

                g.TranslateTransform(cx, cy);

                // Single-contour 6-tooth Lucide 'settings' cog + r=3 center ring (16x16 DIP, viewBox 0 0 24 24)
                using (var cog = new GraphicsPath())
                {
                    float r2 = 2.0f * u;
                    for (int k = 0; k < 6; k++)
                    {
                        float deg = k * 60f;
                        double rad = deg * Math.PI / 180.0;

                        PointF cLeft = RotateVec(-0.22f * u, -8.0f * u, rad);
                        cog.AddArc(cLeft.X - r2, cLeft.Y - r2, r2 * 2f, r2 * 2f, 180f + deg, 90f);

                        PointF cRight = RotateVec(0.22f * u, -8.0f * u, rad);
                        cog.AddArc(cRight.X - r2, cRight.Y - r2, r2 * 2f, r2 * 2f, 270f + deg, 90f);

                        PointF cVal1 = RotateVec(4.22f * u, -7.82f * u, rad);
                        cog.AddArc(cVal1.X - r2, cVal1.Y - r2, r2 * 2f, r2 * 2f, 180f + deg, -60f);

                        PointF cVal2 = RotateVec(4.662319f * u, -7.564627f * u, rad);
                        cog.AddArc(cVal2.X - r2, cVal2.Y - r2, r2 * 2f, r2 * 2f, 120f + deg, -60f);
                    }
                    cog.CloseFigure();

                    using (var pen = new Pen(color, pw))
                    {
                        pen.LineJoin = LineJoin.Round;
                        g.DrawPath(pen, cog);
                        float rInner = 3.0f * u;
                        g.DrawEllipse(pen, -rInner, -rInner, rInner * 2f, rInner * 2f);
                    }
                }
            }
            finally
            {
                g.Restore(st);
            }
        }

        private static void DrawPinIcon(Graphics g, Rectangle rect, Color color, bool pinned, double scale)
        {
            GraphicsState st = g.Save();
            try
            {
                float s = (float)scale;
                float u = s * (16.0f / 24.0f);
                float pw = Math.Max(1.15f, 1.13f * s);
                float cx = rect.Left + rect.Width * 0.5f;
                float cy = rect.Top + rect.Height * 0.5f;

                g.TranslateTransform(cx, cy);
                if (!pinned)
                {
                    g.TranslateTransform(-0.35f * u, 0.25f * u);
                    g.RotateTransform(38f);
                }

                float rCap = 1.25f * u;
                float rNeckTop = 0.75f * u;
                float rFlareIn = 1.80f * u;
                float rSkirtOut = 1.50f * u;
                float rBase = 0.85f * u;
                float slopeDeg = 58f;
                float capCx = 3.30f * u;
                float capCy = -8.15f * u;
                float neckX = 2.55f * u;
                float skirtX = 6.35f * u;
                float shoulderCy = 2.30f * u;
                float baseY = 4.10f * u;

                using (var body = new GraphicsPath())
                {
                    body.AddArc(-capCx - rCap, capCy - rCap, rCap * 2f, rCap * 2f, 90f, 180f);
                    body.AddArc( capCx - rCap, capCy - rCap, rCap * 2f, rCap * 2f, 270f, 180f);
                    body.AddArc( neckX, -6.90f * u, rNeckTop * 2f, rNeckTop * 2f, 270f, -90f);
                    body.AddArc( neckX, -1.90f * u - rFlareIn, rFlareIn * 2f, rFlareIn * 2f, 180f, -slopeDeg);
                    body.AddArc( skirtX - rSkirtOut * 2f, shoulderCy - rSkirtOut, rSkirtOut * 2f, rSkirtOut * 2f, -slopeDeg, slopeDeg);
                    body.AddArc( skirtX - rBase * 2f, baseY - rBase * 2f, rBase * 2f, rBase * 2f, 0f, 90f);
                    body.AddArc(-skirtX, baseY - rBase * 2f, rBase * 2f, rBase * 2f, 90f, 90f);
                    body.AddArc(-skirtX, shoulderCy - rSkirtOut, rSkirtOut * 2f, rSkirtOut * 2f, 180f, slopeDeg);
                    body.AddArc(-neckX - rFlareIn * 2f, -1.90f * u - rFlareIn, rFlareIn * 2f, rFlareIn * 2f, slopeDeg, -slopeDeg);
                    body.AddArc(-neckX - rNeckTop * 2f, -6.90f * u, rNeckTop * 2f, rNeckTop * 2f, 0f, -90f);
                    body.CloseFigure();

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
                        g.DrawPath(pen, body);
                        g.DrawLine(pen, 0f, baseY + 0.10f * u, 0f, 9.60f * u);
                    }
                }
            }
            finally
            {
                g.Restore(st);
            }
        }

        private void PushDibToLayeredWindow()
        {
            if (_dibDc == IntPtr.Zero) return;
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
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

                Native.UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, _dibDc, ref srcPt, 0, ref blend, Native.ULW_ALPHA);
            }
            finally
            {
                if (screenDc != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (_maxScroll > 0)
            {
                int step = (int)Math.Round(48 * _scale);
                int nextScroll = Math.Max(0, Math.Min(_maxScroll, _scrollOffset - Math.Sign(e.Delta) * step));
                if (nextScroll != _scrollOffset)
                {
                    _scrollOffset = nextScroll;
                    _baseLayerDirty = true;
                    RenderLayered();
                }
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
                if (_activeProj != -1)
                {
                    _activeProj = -1;
                    _baseLayerDirty = true;
                    RenderLayered();
                }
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
                        if (_activeProj != i)
                        {
                            _activeProj = i;
                            _baseLayerDirty = true;
                            RenderLayered();
                        }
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
                ReleaseDibBuffers();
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

    // --- Native COM UIAutomationCore Interop (ZERO WPF / UIAutomationClient.dll / PresentationCore.dll dependency!) ---
    [StructLayout(LayoutKind.Sequential)]
    internal struct UiaPoint
    {
        public int x;
        public int y;
    }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomation
    {
        int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2);
        int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2);
        IUIAutomationElement GetRootElement();
        IUIAutomationElement ElementFromHandle(IntPtr hwnd);
        IUIAutomationElement ElementFromPoint(UiaPoint pt);
        IUIAutomationElement GetFocusedElement();
        IUIAutomationElement GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement ElementFromPointBuildCache(UiaPoint pt, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest);
        IUIAutomationTreeWalker CreateTreeWalker(IUIAutomationCondition pCondition);
        IUIAutomationTreeWalker ControlViewWalker { get; }
        IUIAutomationTreeWalker ContentViewWalker { get; }
        IUIAutomationTreeWalker RawViewWalker { get; }
        IUIAutomationCondition RawViewCondition { get; }
        IUIAutomationCondition ControlViewCondition { get; }
        IUIAutomationCondition ContentViewCondition { get; }
        IUIAutomationCacheRequest CreateCacheRequest();
        IUIAutomationCondition CreateTrueCondition();
        IUIAutomationCondition CreateFalseCondition();
        IUIAutomationCondition CreatePropertyCondition(int propertyId, [In] ref object value);
        IUIAutomationCondition CreatePropertyConditionEx(int propertyId, [In] ref object value, int flags);
        IUIAutomationCondition CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2);
        IUIAutomationCondition CreateAndConditionFromArray(IntPtr conditions);
        IUIAutomationCondition CreateAndConditionFromNativeArray(IntPtr conditions, int conditionCount);
        IUIAutomationCondition CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElement
    {
        void SetFocus();
        IntPtr GetRuntimeId();
        IUIAutomationElement FindFirst(int scope, IUIAutomationCondition condition);
        IUIAutomationElementArray FindAll(int scope, IUIAutomationCondition condition);
        IUIAutomationElement FindFirstBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElementArray FindAllBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest);
        [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int propertyId);
        [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue);
        [return: MarshalAs(UnmanagedType.Struct)] object GetCachedPropertyValue(int propertyId);
        [return: MarshalAs(UnmanagedType.Struct)] object GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue);
        IntPtr GetCurrentPatternAs(int patternId, ref Guid riid);
        IntPtr GetCachedPatternAs(int patternId, ref Guid riid);
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int patternId);
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCachedPattern(int patternId);
        IUIAutomationElement GetCachedParent();
        IUIAutomationElementArray GetCachedChildren();
        int CurrentProcessId { get; }
        int CurrentControlType { get; }
        string CurrentLocalizedControlType { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CurrentName { [return: MarshalAs(UnmanagedType.BStr)] get; }
    }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElementArray
    {
        int Length { get; }
        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationCondition
    {
    }

    [ComImport, Guid("B32A92B5-BC25-4078-9C08-D7EE95C48E03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationCacheRequest
    {
        void AddProperty(int propertyId);
        void AddPattern(int patternId);
        IUIAutomationCacheRequest Clone();
        int TreeScope { get; set; }
        IUIAutomationCondition TreeFilter { get; set; }
        int AutomationElementMode { get; set; }
    }

    [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationTreeWalker
    {
        IUIAutomationElement GetParentElement(IUIAutomationElement element);
        IUIAutomationElement GetFirstChildElement(IUIAutomationElement element);
        IUIAutomationElement GetLastChildElement(IUIAutomationElement element);
        IUIAutomationElement GetNextSiblingElement(IUIAutomationElement element);
        IUIAutomationElement GetPreviousSiblingElement(IUIAutomationElement element);
        IUIAutomationElement NormalizeElement(IUIAutomationElement element);
    }

    [ComImport, Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationInvokePattern
    {
        void Invoke();
    }

    [ComImport, Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationValuePattern
    {
        void SetValue([In, MarshalAs(UnmanagedType.BStr)] string val);
        string CurrentValue { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentIsReadOnly { get; }
        string CachedValue { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CachedIsReadOnly { get; }
    }

    // --- Tier-0 O(1) Pre-Indexed Native COM Router (~55us!) + Tier-1 Scoped Bulk Cache (~6.8ms) + Tier-2 Hardware-Curtained Modal Fallback ---
    internal static class UiaProjectSwitcher
    {
        private const int TreeScope_Children = 2;
        private const int TreeScope_Descendants = 4;

        private const int UIA_InvokePatternId = 10000;
        private const int UIA_ValuePatternId = 10002;
        private const int UIA_TextPatternId = 10014;

        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_NamePropertyId = 30005;
        private const int UIA_ValueValuePropertyId = 30045;

        private const int UIA_ButtonControlTypeId = 50000;
        private const int UIA_ComboBoxControlTypeId = 50003;
        private const int UIA_EditControlTypeId = 50004;
        private const int UIA_HyperlinkControlTypeId = 50005;
        private const int UIA_ListItemControlTypeId = 50007;
        private const int UIA_DocumentControlTypeId = 50030;
        private const int UIA_WindowControlTypeId = 50032;

        private enum DirectSwitchResult
        {
            AlreadyActive = 0,
            Switched = 1,
            NeedModalFallback = 2
        }

        private struct SidebarLinkCandidate
        {
            public IUIAutomationElement Element;
            public IUIAutomationInvokePattern InvokePat;
            public string Name;
            public string Url;
            public string ConvId;
            public string NewChatProjectId;
            public string OwnerProjectId;
        }

        private sealed class HotSidebarIndex
        {
            public IntPtr Hwnd;
            public IUIAutomationElement Root;
            public IUIAutomationElement SidebarScope;
            public IUIAutomationElement MainDoc;
            public List<SidebarLinkCandidate> Candidates;
            public Dictionary<string, int> IndexByConvId;
            public string BreadcrumbProjId;
        }

        private static readonly object _uiaInitLock = new object();
        private static IUIAutomation _uia;
        private static IUIAutomationCondition _condWindow;
        private static IUIAutomationCondition _condDocument;
        private static IUIAutomationCondition _condHyperlink;
        private static IUIAutomationCondition _condListItem;
        private static IUIAutomationCondition _condComboBox;
        private static IUIAutomationCondition _condEdit;
        private static IUIAutomationCondition _condWebDomProbe;
        private static IUIAutomationCondition _condSearchBtn;
        private static IUIAutomationCacheRequest _linkCacheReq;
        private static IUIAutomationCacheRequest _docCacheReq;
        private static IUIAutomationCacheRequest _listItemCacheReq;
        private static IUIAutomationCacheRequest _comboCacheReq;

        private static HotSidebarIndex _hotIndex;
        private static int _warmUpInFlight = 0;
        private static int _indexRefreshInFlight = 0;
        private static IntPtr _lastWarmedHwnd = IntPtr.Zero;

        private static IUIAutomation EnsureUia()
        {
            if (_uia != null) return _uia;
            lock (_uiaInitLock)
            {
                if (_uia != null) return _uia;
                try
                {
                    Type comType = Type.GetTypeFromCLSID(new Guid("E22AD333-B25F-460C-83D0-0581107395C9"))
                                ?? Type.GetTypeFromCLSID(new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E"));
                    if (comType == null) return null;
                    var inst = (IUIAutomation)Activator.CreateInstance(comType);

                    object vWin = UIA_WindowControlTypeId;
                    object vDoc = UIA_DocumentControlTypeId;
                    object vLink = UIA_HyperlinkControlTypeId;
                    object vItem = UIA_ListItemControlTypeId;
                    object vCombo = UIA_ComboBoxControlTypeId;
                    object vEdit = UIA_EditControlTypeId;
                    object vBtn = UIA_ButtonControlTypeId;
                    object vSearchZh = "搜索对话";
                    object vSearchEn = "Search Conversations";

                    _condWindow = inst.CreatePropertyCondition(UIA_ControlTypePropertyId, ref vWin);
                    _condDocument = inst.CreatePropertyCondition(UIA_ControlTypePropertyId, ref vDoc);
                    _condHyperlink = inst.CreatePropertyCondition(UIA_ControlTypePropertyId, ref vLink);
                    _condListItem = inst.CreatePropertyCondition(UIA_ControlTypePropertyId, ref vItem);
                    _condComboBox = inst.CreatePropertyCondition(UIA_ControlTypePropertyId, ref vCombo);
                    _condEdit = inst.CreatePropertyCondition(UIA_ControlTypePropertyId, ref vEdit);
                    _condWebDomProbe = inst.CreateOrCondition(_condHyperlink, _condWindow);

                    IUIAutomationCondition cBtn = inst.CreatePropertyCondition(UIA_ControlTypePropertyId, ref vBtn);
                    IUIAutomationCondition cZh = inst.CreatePropertyCondition(UIA_NamePropertyId, ref vSearchZh);
                    IUIAutomationCondition cEn = inst.CreatePropertyCondition(UIA_NamePropertyId, ref vSearchEn);
                    _condSearchBtn = inst.CreateAndCondition(cBtn, inst.CreateOrCondition(cZh, cEn));

                    var linkReq = inst.CreateCacheRequest();
                    linkReq.AddProperty(UIA_NamePropertyId);
                    linkReq.AddProperty(UIA_ValueValuePropertyId);
                    linkReq.AddPattern(UIA_InvokePatternId);
                    _linkCacheReq = linkReq;

                    var docReq = inst.CreateCacheRequest();
                    docReq.AddProperty(UIA_NamePropertyId);
                    docReq.AddProperty(UIA_ValueValuePropertyId);
                    _docCacheReq = docReq;

                    var itemReq = inst.CreateCacheRequest();
                    itemReq.AddProperty(UIA_NamePropertyId);
                    itemReq.AddPattern(UIA_InvokePatternId);
                    _listItemCacheReq = itemReq;

                    var comboReq = inst.CreateCacheRequest();
                    comboReq.AddProperty(UIA_NamePropertyId);
                    comboReq.AddPattern(UIA_ValuePatternId);
                    comboReq.AddPattern(UIA_TextPatternId);
                    _comboCacheReq = comboReq;

                    _uia = inst;
                }
                catch { }
                return _uia;
            }
        }

        // Pre-warms Chromium's lazy Blink Accessibility Tree AND builds the O(1) ConvId -> InvokePattern hot table off the UI thread!
        internal static void WarmUpAccessibilityAsync(IntPtr hwnd, bool trimIdleAfter = false)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
            if (Interlocked.CompareExchange(ref _warmUpInFlight, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    IUIAutomationElement root = EnsureWebAccessibilityReady(hwnd, 420);
                    if (root != null)
                        RebuildHotSidebarIndex(hwnd, root, forceFullRootDiscovery: false);
                    if (trimIdleAfter)
                        Native.TrimIdleMemory();
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _warmUpInFlight, 0);
                }
            });
        }

        internal static void RefreshHotIndexAsync(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
            if (Interlocked.CompareExchange(ref _indexRefreshInFlight, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    HotSidebarIndex prev = Volatile.Read(ref _hotIndex);
                    IUIAutomationElement root = (prev != null && prev.Hwnd == hwnd && prev.Root != null)
                        ? prev.Root
                        : EnsureWebAccessibilityReady(hwnd, 60);
                    if (root != null)
                        RebuildHotSidebarIndex(hwnd, root, forceFullRootDiscovery: false);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _indexRefreshInFlight, 0);
                }
            });
        }

        private static HotSidebarIndex RebuildHotSidebarIndex(IntPtr hwnd, IUIAutomationElement root, bool forceFullRootDiscovery)
        {
            IUIAutomation uia = EnsureUia();
            if (uia == null || root == null || hwnd == IntPtr.Zero) return null;

            HotSidebarIndex prev = Volatile.Read(ref _hotIndex);
            IUIAutomationElement sidebarScope = (!forceFullRootDiscovery && prev != null && prev.Hwnd == hwnd) ? prev.SidebarScope : null;
            IUIAutomationElement mainDoc = (!forceFullRootDiscovery && prev != null && prev.Hwnd == hwnd) ? prev.MainDoc : null;

            IUIAutomationElementArray rawLinks = null;
            if (sidebarScope != null)
            {
                rawLinks = SafeFindAllBuildCache(sidebarScope, _condHyperlink, _linkCacheReq);
                if (rawLinks == null || rawLinks.Length == 0)
                {
                    sidebarScope = null;
                    rawLinks = null;
                }
            }

            if (rawLinks == null)
            {
                rawLinks = SafeFindAllBuildCache(root, _condHyperlink, _linkCacheReq);
            }

            string breadcrumbProjId;
            IUIAutomationElement firstConvLinkEl;
            int totalConvLinks;
            Dictionary<string, int> byCid;
            List<SidebarLinkCandidate> candidates = BuildSidebarCandidatesCached(rawLinks, out breadcrumbProjId, out firstConvLinkEl, out totalConvLinks, out byCid);

            // Narrow future cache refreshes strictly to the left sidebar container (~30 nodes instead of 5,000+ chat transcript nodes!)
            if (sidebarScope == null && firstConvLinkEl != null && totalConvLinks > 0 && rawLinks != null)
            {
                try
                {
                    IUIAutomationTreeWalker walker = uia.ControlViewWalker;
                    IUIAutomationElement cur = firstConvLinkEl;
                    int rawTotal = rawLinks.Length;
                    for (int up = 0; up < 5; up++)
                    {
                        IUIAutomationElement parent = walker.GetParentElement(cur);
                        if (parent == null) break;
                        cur = parent;
                        if (up >= 2)
                        {
                            IUIAutomationElementArray probeSub = SafeFindAllBuildCache(cur, _condHyperlink, _linkCacheReq);
                            if (probeSub != null && probeSub.Length >= totalConvLinks && probeSub.Length <= rawTotal)
                            {
                                sidebarScope = cur;
                                if (up >= 3) break;
                            }
                        }
                    }
                }
                catch { }
            }

            if (mainDoc == null)
            {
                string dummyUrl, dummyName;
                TryFindMainDocument(root, null, out mainDoc, out dummyUrl, out dummyName);
            }

            var built = new HotSidebarIndex
            {
                Hwnd = hwnd,
                Root = root,
                SidebarScope = sidebarScope,
                MainDoc = mainDoc,
                Candidates = candidates,
                IndexByConvId = byCid,
                BreadcrumbProjId = breadcrumbProjId
            };
            Volatile.Write(ref _hotIndex, built);
            return built;
        }

        private static IUIAutomationElement EnsureWebAccessibilityReady(IntPtr hwnd, int maxWaitMs)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return null;
            IUIAutomation uia = EnsureUia();
            if (uia == null) return null;

            HotSidebarIndex hot = Volatile.Read(ref _hotIndex);
            if (_lastWarmedHwnd == hwnd && hot != null && hot.Hwnd == hwnd && hot.Root != null)
            {
                try
                {
                    int unusedCt = hot.Root.CurrentControlType;
                    return hot.Root;
                }
                catch { }
            }

            IUIAutomationElement root = null;
            try { root = uia.ElementFromHandle(hwnd); }
            catch { return null; }
            if (root == null) return null;

            if (_lastWarmedHwnd == hwnd && SafeFindFirst(root, _condWebDomProbe) != null)
                return root;

            PingRenderWidgetChildren(uia, hwnd);
            if (SafeFindFirst(root, _condWebDomProbe) != null)
            {
                _lastWarmedHwnd = hwnd;
                return root;
            }

            if (maxWaitMs <= 0) return root;

            var sw = Stopwatch.StartNew();
            bool repinged = false;
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                Thread.Sleep(10);
                if (!repinged && sw.ElapsedMilliseconds >= 120)
                {
                    repinged = true;
                    PingRenderWidgetChildren(uia, hwnd);
                }
                if (SafeFindFirst(root, _condWebDomProbe) != null)
                {
                    _lastWarmedHwnd = hwnd;
                    return root;
                }
            }
            return root;
        }

        private static void PingRenderWidgetChildren(IUIAutomation uia, IntPtr hwnd)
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
                        IUIAutomationElement cel = uia.ElementFromHandle(renderChildren[i]);
                        if (cel != null)
                        {
                            int unused = cel.CurrentControlType;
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
            IUIAutomationElement root = EnsureWebAccessibilityReady(hwnd, 80);
            if (root == null)
                return BuildFallbackRouteFromWindowTitle(hwnd, winTitle);

            HotSidebarIndex hot = Volatile.Read(ref _hotIndex);
            IUIAutomationElement cachedDoc = (hot != null && hot.Hwnd == hwnd) ? hot.MainDoc : null;

            IUIAutomationElement mainDoc;
            string docUrl;
            string docName;
            if (TryFindMainDocument(root, cachedDoc, out mainDoc, out docUrl, out docName))
            {
                if (hot != null && hot.Hwnd == hwnd && hot.MainDoc == null && mainDoc != null)
                    hot.MainDoc = mainDoc;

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
                        Thread.Sleep(24);
                        winTitle = Native.GetTitle(hwnd);
                        TryFindMainDocument(root, mainDoc, out mainDoc, out docUrl, out docName);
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
            Action ensureCurtainFrozen,
            long clickStartTicks)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd) || entry == null)
                return null;
            if (string.IsNullOrEmpty(entry.Query) && string.IsNullOrEmpty(entry.ConversationId) && string.IsNullOrEmpty(entry.ProjectId))
                return null;

            long tStart = (clickStartTicks > 0) ? clickStartTicks : Stopwatch.GetTimestamp();
            IUIAutomationElement root = EnsureWebAccessibilityReady(hwnd, 260);

            // TIER 0 (~55us O(1) Pre-Indexed Direct COM Invoke!) & TIER 1 (~6.8ms Scoped FindAllBuildCache):
            // Zero-Modal, Zero-Curtain, Zero-Keystroke Direct React-Router SPA Navigation!
            if (root != null)
            {
                ActiveRouteInfo directRoute;
                DirectSwitchResult directResult = TrySwitchDirectViaHyperlink(hwnd, root, entry, preferredConvId, oldTitle, titleChangedSignal, tStart, out directRoute);
                if (directResult == DirectSwitchResult.AlreadyActive || directResult == DirectSwitchResult.Switched)
                {
                    RefreshHotIndexAsync(hwnd);
                    return directRoute ?? QueryActiveRouteFromRoot(hwnd, root);
                }
            }

            // TIER 2: Fallback for collapsed project groups or deep older conversations not mounted in sidebar links.
            // Raise hardware-synchronized ULW_OPAQUE curtain ONLY when we actually need to open the search modal!
            Volatile.Write(ref Native.PerfTelemetry.LastSwitchTier, 2);
            if (ensureCurtainFrozen != null)
                ensureCurtainFrozen();

            bool invoked = false;
            if (root != null)
            {
                try
                {
                    invoked = TrySwitchViaUiaModal(hwnd, root, entry, tStart);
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
                if (Native.GetForegroundWindow() != hwnd)
                {
                    Native.ForceFocus(hwnd);
                    Thread.Sleep(15);
                }
                Native.SwitchAntigravityTo(hwnd, entry);
                Interlocked.Exchange(ref Native.PerfTelemetry.LastSwitchDispatchTicks, Stopwatch.GetTimestamp() - tStart);
                Interlocked.Increment(ref Native.PerfTelemetry.SwitchCount);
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
                    titleChangedSignal.Wait(140);

                Native.DwmFlush();

                var paintSw = Stopwatch.StartNew();
                while (paintSw.ElapsedMilliseconds < 220)
                {
                    if (Native.ProbeCanvasHasContent(hwnd, light))
                        break;
                    Thread.Sleep(10);
                }
                Native.DwmFlush();
            }
            else
            {
                Native.DwmFlush();
                Thread.Sleep(16);
                Native.DwmFlush();
            }

            RefreshHotIndexAsync(hwnd);
            return (root != null) ? QueryActiveRouteFromRoot(hwnd, root) : BuildFallbackRouteFromWindowTitle(hwnd, Native.GetTitle(hwnd));
        }

        private static ActiveRouteInfo QueryActiveRouteFromRoot(IntPtr hwnd, IUIAutomationElement root)
        {
            string winTitle = Native.GetTitle(hwnd);
            HotSidebarIndex hot = Volatile.Read(ref _hotIndex);
            IUIAutomationElement cachedDoc = (hot != null && hot.Hwnd == hwnd) ? hot.MainDoc : null;
            IUIAutomationElement doc;
            string url;
            string docName;
            if (root != null && TryFindMainDocument(root, cachedDoc, out doc, out url, out docName))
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

        private static bool ConfirmDirectRouteSwitched(
            IntPtr hwnd,
            IUIAutomationElement root,
            IUIAutomationElement cachedDoc,
            SidebarLinkCandidate chosen,
            ProjectEntry entry,
            string resolvedProjId,
            string resolvedConvTitle,
            string oldTitle,
            ManualResetEventSlim titleChangedSignal,
            int waitBudgetMs,
            out ActiveRouteInfo resolvedRoute)
        {
            resolvedRoute = null;
            var sw = Stopwatch.StartNew();
            int nextDocCheckMs = 2;
            while (sw.ElapsedMilliseconds < waitBudgetMs)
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
                    return true;
                }

                // React Router history.pushState updates MainDoc URL in ~1-4ms (10x earlier than Electron's async Win32 SetWindowText!)
                if (!string.IsNullOrEmpty(chosen.ConvId) && sw.ElapsedMilliseconds >= nextDocCheckMs)
                {
                    nextDocCheckMs += 10;
                    IUIAutomationElement docEl;
                    string nowUrl;
                    string nowDocName;
                    if (TryFindMainDocument(root, cachedDoc, out docEl, out nowUrl, out nowDocName))
                    {
                        string nowCid = ExtractConversationIdFromUrl(nowUrl);
                        if (string.Equals(nowCid, chosen.ConvId, StringComparison.OrdinalIgnoreCase))
                        {
                            resolvedRoute = new ActiveRouteInfo
                            {
                                Hwnd = hwnd,
                                ConversationId = nowCid,
                                ProjectId = !string.IsNullOrEmpty(resolvedProjId) ? resolvedProjId : ExtractProjectIdFromUrl(nowUrl),
                                ConversationTitle = resolvedConvTitle,
                                ProjectName = entry.ProjectName ?? string.Empty,
                                WindowTitle = Native.GetTitle(hwnd)
                            };
                            return true;
                        }
                    }
                }

                if (titleChangedSignal != null)
                    titleChangedSignal.Wait(2);
                else
                    Thread.Sleep(2);
            }
            return false;
        }

        private static DirectSwitchResult TrySwitchDirectViaHyperlink(
            IntPtr hwnd,
            IUIAutomationElement root,
            ProjectEntry entry,
            string preferredConvId,
            string oldTitle,
            ManualResetEventSlim titleChangedSignal,
            long tStart,
            out ActiveRouteInfo resolvedRoute)
        {
            resolvedRoute = null;
            try
            {
                // --- TIER 0: ~55us Hot Pre-Indexed O(1) Direct COM Invoke (ZERO DOM tree walk!) ---
                HotSidebarIndex hot = Volatile.Read(ref _hotIndex);
                if (hot != null && hot.Hwnd == hwnd && hot.Candidates != null && hot.Candidates.Count > 0)
                {
                    if (entry.IsProjectGroup && !string.IsNullOrEmpty(entry.ProjectId) &&
                        !string.IsNullOrEmpty(hot.BreadcrumbProjId) &&
                        string.Equals(entry.ProjectId, hot.BreadcrumbProjId, StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Exchange(ref Native.PerfTelemetry.LastSwitchDispatchTicks, Stopwatch.GetTimestamp() - tStart);
                        Volatile.Write(ref Native.PerfTelemetry.LastSwitchTier, 0);
                        Interlocked.Increment(ref Native.PerfTelemetry.SwitchCount);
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

                    int hotPick = ChooseBestSidebarLink(hot.Candidates, hot.IndexByConvId, entry, preferredConvId);
                    if (hotPick >= 0)
                    {
                        SidebarLinkCandidate hotChosen = hot.Candidates[hotPick];
                        if (TryInvokeCandidate(hotChosen))
                        {
                            Interlocked.Exchange(ref Native.PerfTelemetry.LastSwitchDispatchTicks, Stopwatch.GetTimestamp() - tStart);
                            Volatile.Write(ref Native.PerfTelemetry.LastSwitchTier, 0);
                            Interlocked.Increment(ref Native.PerfTelemetry.SwitchCount);

                            string hotProjId = !string.IsNullOrEmpty(entry.ProjectId)
                                ? entry.ProjectId
                                : (!string.IsNullOrEmpty(hotChosen.OwnerProjectId) ? hotChosen.OwnerProjectId : hotChosen.NewChatProjectId);
                            string hotConvTitle = !string.IsNullOrEmpty(hotChosen.Name)
                                ? hotChosen.Name
                                : (entry.ActiveConvTitle ?? entry.Query ?? string.Empty);

                            if (ConfirmDirectRouteSwitched(hwnd, root, hot.MainDoc, hotChosen, entry, hotProjId, hotConvTitle, oldTitle, titleChangedSignal, 36, out resolvedRoute))
                                return DirectSwitchResult.Switched;
                        }
                    }
                }

                // --- TIER 1: Scoped Bulk FindAllBuildCache (~6.8ms vs 80ms Managed UIA!) ---
                // Check for open modal dialog only if Tier-0 missed!
                if (HasOpenModalDialog(root, hot != null && hot.Hwnd == hwnd ? hot.MainDoc : null))
                    return DirectSwitchResult.NeedModalFallback;

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    HotSidebarIndex refreshed = RebuildHotSidebarIndex(hwnd, root, forceFullRootDiscovery: attempt > 0);
                    if (refreshed == null || refreshed.Candidates == null || refreshed.Candidates.Count == 0)
                        break;

                    if (entry.IsProjectGroup && !string.IsNullOrEmpty(entry.ProjectId) &&
                        !string.IsNullOrEmpty(refreshed.BreadcrumbProjId) &&
                        string.Equals(entry.ProjectId, refreshed.BreadcrumbProjId, StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Exchange(ref Native.PerfTelemetry.LastSwitchDispatchTicks, Stopwatch.GetTimestamp() - tStart);
                        Volatile.Write(ref Native.PerfTelemetry.LastSwitchTier, 1);
                        Interlocked.Increment(ref Native.PerfTelemetry.SwitchCount);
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

                    int pickIdx = ChooseBestSidebarLink(refreshed.Candidates, refreshed.IndexByConvId, entry, preferredConvId);
                    if (pickIdx < 0)
                        break;

                    SidebarLinkCandidate chosen = refreshed.Candidates[pickIdx];
                    if (!TryInvokeCandidate(chosen))
                        continue;

                    Interlocked.Exchange(ref Native.PerfTelemetry.LastSwitchDispatchTicks, Stopwatch.GetTimestamp() - tStart);
                    Volatile.Write(ref Native.PerfTelemetry.LastSwitchTier, 1);
                    Interlocked.Increment(ref Native.PerfTelemetry.SwitchCount);

                    string resolvedProjId = !string.IsNullOrEmpty(entry.ProjectId)
                        ? entry.ProjectId
                        : (!string.IsNullOrEmpty(chosen.OwnerProjectId) ? chosen.OwnerProjectId : chosen.NewChatProjectId);
                    string resolvedConvTitle = !string.IsNullOrEmpty(chosen.Name)
                        ? chosen.Name
                        : (entry.ActiveConvTitle ?? entry.Query ?? string.Empty);

                    int waitBudgetMs = (attempt == 0) ? 75 : 120;
                    if (ConfirmDirectRouteSwitched(hwnd, root, refreshed.MainDoc, chosen, entry, resolvedProjId, resolvedConvTitle, oldTitle, titleChangedSignal, waitBudgetMs, out resolvedRoute))
                        return DirectSwitchResult.Switched;
                }

                return DirectSwitchResult.NeedModalFallback;
            }
            catch
            {
                return DirectSwitchResult.NeedModalFallback;
            }
        }

        private static bool HasOpenModalDialog(IUIAutomationElement root, IUIAutomationElement cachedDoc)
        {
            if (cachedDoc != null)
            {
                try
                {
                    if (cachedDoc.FindFirst(TreeScope_Children, _condWindow) != null)
                        return true;
                }
                catch { }
            }
            return SafeFindFirst(root, _condWindow) != null;
        }

        private static List<SidebarLinkCandidate> BuildSidebarCandidatesCached(
            IUIAutomationElementArray rawLinks,
            out string breadcrumbProjId,
            out IUIAutomationElement firstConvLinkEl,
            out int totalConvLinks,
            out Dictionary<string, int> indexByConvId)
        {
            breadcrumbProjId = string.Empty;
            firstConvLinkEl = null;
            totalConvLinks = 0;
            int rawCount = 0;
            try { if (rawLinks != null) rawCount = rawLinks.Length; } catch { rawCount = 0; }
            var candidates = new List<SidebarLinkCandidate>(rawCount);
            indexByConvId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (rawCount <= 0) return candidates;

            string runningOwnerProjId = string.Empty;
            for (int i = 0; i < rawCount; i++)
            {
                IUIAutomationElement link = null;
                try { link = rawLinks.GetElement(i); } catch { }
                if (link == null) continue;

                string url = GetCachedOrCurrentStringProp(link, UIA_ValueValuePropertyId);
                if (string.IsNullOrEmpty(url)) continue;

                string nm = (GetCachedOrCurrentStringProp(link, UIA_NamePropertyId) ?? string.Empty).Trim();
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

                IUIAutomationInvokePattern invPat = null;
                try { invPat = link.GetCachedPattern(UIA_InvokePatternId) as IUIAutomationInvokePattern; } catch { }

                if (!string.IsNullOrEmpty(cid))
                {
                    totalConvLinks++;
                    if (firstConvLinkEl == null)
                        firstConvLinkEl = link;
                }

                int idx = candidates.Count;
                candidates.Add(new SidebarLinkCandidate
                {
                    Element = link,
                    InvokePat = invPat,
                    Name = nm,
                    Url = url,
                    ConvId = cid,
                    NewChatProjectId = newChatPid,
                    OwnerProjectId = !string.IsNullOrEmpty(cid) ? runningOwnerProjId : string.Empty
                });

                if (!string.IsNullOrEmpty(cid) && !indexByConvId.ContainsKey(cid))
                    indexByConvId[cid] = idx;
            }
            return candidates;
        }

        private static string GetCachedOrCurrentStringProp(IUIAutomationElement el, int propId)
        {
            if (el == null) return string.Empty;
            try
            {
                object v = el.GetCachedPropertyValue(propId);
                string s = v as string;
                if (s != null) return s;
            }
            catch { }
            try
            {
                object v = el.GetCurrentPropertyValue(propId);
                return (v as string) ?? string.Empty;
            }
            catch { }
            return string.Empty;
        }

        private static int ChooseBestSidebarLink(List<SidebarLinkCandidate> list, Dictionary<string, int> byCid, ProjectEntry entry, string preferredConvId)
        {
            int hitIdx;
            // Priority 1: O(1) dictionary lookup for runtime last-visited conversation ID in this project
            if (!string.IsNullOrEmpty(preferredConvId))
            {
                if (byCid != null && byCid.TryGetValue(preferredConvId, out hitIdx))
                    return hitIdx;
                for (int i = 0; i < list.Count; i++)
                {
                    if (!string.IsNullOrEmpty(list[i].ConvId) &&
                        string.Equals(list[i].ConvId, preferredConvId, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            // Priority 2: O(1) dictionary lookup for summary-bound ConversationId UUID
            if (!string.IsNullOrEmpty(entry.ConversationId))
            {
                if (byCid != null && byCid.TryGetValue(entry.ConversationId, out hitIdx))
                    return hitIdx;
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
                        return i;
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

        private static bool IsValidMainDocUrl(string val)
        {
            return !string.IsNullOrEmpty(val) &&
                   (val.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
                    val.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryFindMainDocument(
            IUIAutomationElement root,
            IUIAutomationElement cachedDoc,
            out IUIAutomationElement bestDoc,
            out string bestUrl,
            out string bestName)
        {
            bestDoc = null;
            bestUrl = string.Empty;
            bestName = string.Empty;

            // Fast O(1) direct read on cached MainDoc (~120us vs 25ms full-DOM walk!)
            if (cachedDoc != null)
            {
                try
                {
                    string cUrl = (cachedDoc.GetCurrentPropertyValue(UIA_ValueValuePropertyId) as string) ?? string.Empty;
                    if (IsValidMainDocUrl(cUrl))
                    {
                        bestDoc = cachedDoc;
                        bestUrl = cUrl;
                        bestName = cachedDoc.CurrentName ?? string.Empty;
                        return true;
                    }
                }
                catch { }
            }

            if (root == null) return false;
            IUIAutomationElementArray docs = SafeFindAllBuildCache(root, _condDocument, _docCacheReq);
            int docCount = 0;
            try { if (docs != null) docCount = docs.Length; } catch { docCount = 0; }
            if (docCount <= 0) return false;

            for (int i = 0; i < docCount; i++)
            {
                IUIAutomationElement d = null;
                try { d = docs.GetElement(i); } catch { }
                if (d == null) continue;
                string val = GetCachedOrCurrentStringProp(d, UIA_ValueValuePropertyId);
                if (!IsValidMainDocUrl(val)) continue;

                string nm = GetCachedOrCurrentStringProp(d, UIA_NamePropertyId);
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

        private static bool TrySwitchViaUiaModal(IntPtr hwnd, IUIAutomationElement root, ProjectEntry entry, long tStart)
        {
            IUIAutomationElement modal = SafeFindFirst(root, _condWindow);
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
                if (Native.GetForegroundWindow() == hwnd)
                    Native.SendEscKey();
                return false;
            }

            // FAST PATH (0 characters typed!): bulk-fetch pre-populated modal items via FindAllBuildCache!
            var listSw = Stopwatch.StartNew();
            IUIAutomationElementArray initialItems = null;
            while (listSw.ElapsedMilliseconds < 65)
            {
                initialItems = SafeFindAllBuildCache(modal, _condListItem, _listItemCacheReq);
                int cnt = 0;
                try { if (initialItems != null) cnt = initialItems.Length; } catch { }
                if (cnt > 0) break;
                Thread.Sleep(4);
            }

            IUIAutomationElement matched = FindBestMatchingModalItem(initialItems, entry, allowBroadProjectMatch: string.IsNullOrEmpty(entry.ActiveConvTitle));
            if (matched != null && TryInvokeElement(matched))
            {
                Interlocked.Exchange(ref Native.PerfTelemetry.LastSwitchDispatchTicks, Stopwatch.GetTimestamp() - tStart);
                Interlocked.Increment(ref Native.PerfTelemetry.SwitchCount);
                return true;
            }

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

                Thread.Sleep(20);
                var filterSw = Stopwatch.StartNew();
                while (filterSw.ElapsedMilliseconds < 220)
                {
                    IUIAutomationElementArray filteredItems = SafeFindAllBuildCache(modal, _condListItem, _listItemCacheReq);
                    matched = FindBestMatchingModalItem(filteredItems, entry, allowBroadProjectMatch: true);
                    if (matched != null && TryInvokeElement(matched))
                    {
                        Interlocked.Exchange(ref Native.PerfTelemetry.LastSwitchDispatchTicks, Stopwatch.GetTimestamp() - tStart);
                        Interlocked.Increment(ref Native.PerfTelemetry.SwitchCount);
                        return true;
                    }
                    Thread.Sleep(5);
                }
            }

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

        private static bool TryInvokeSearchButton(IUIAutomationElement root)
        {
            IUIAutomationElement btn = SafeFindFirst(root, _condSearchBtn);
            return (btn != null && TryInvokeElement(btn));
        }

        private static IUIAutomationElement WaitForModal(IUIAutomationElement root, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                IUIAutomationElement m = SafeFindFirst(root, _condWindow);
                if (m != null) return m;
                Thread.Sleep(4);
            }
            return null;
        }

        private static void WaitUntilModalCompletelyGone(IntPtr hwnd, IUIAutomationElement root)
        {
            var sw = Stopwatch.StartNew();
            bool sentEscFallback = false;
            while (sw.ElapsedMilliseconds < 750)
            {
                if (SafeFindFirst(root, _condWindow) == null)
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

        private static void DismissModalCleanly(IntPtr hwnd, IUIAutomationElement root)
        {
            if (SafeFindFirst(root, _condWindow) == null) return;
            if (Native.GetForegroundWindow() != hwnd)
            {
                Native.ForceFocus(hwnd);
                Thread.Sleep(10);
            }
            Native.SendEscKey();
            WaitUntilModalCompletelyGone(hwnd, root);
        }

        private static bool TrySetSearchFilterValue(IUIAutomationElement modal, string query)
        {
            try
            {
                IUIAutomationValuePattern namedVp = null;
                IUIAutomationValuePattern textCapableVp = null;
                IUIAutomationValuePattern fallbackVp = null;

                IUIAutomationElementArray combos = SafeFindAllBuildCache(modal, _condComboBox, _comboCacheReq);
                int cnt = 0;
                try { if (combos != null) cnt = combos.Length; } catch { }
                for (int i = 0; i < cnt; i++)
                {
                    IUIAutomationElement c = null;
                    try { c = combos.GetElement(i); } catch { }
                    if (c == null) continue;

                    IUIAutomationValuePattern vp = null;
                    try { vp = (c.GetCachedPattern(UIA_ValuePatternId) ?? c.GetCurrentPattern(UIA_ValuePatternId)) as IUIAutomationValuePattern; } catch { }
                    if (vp == null) continue;

                    string nm = GetCachedOrCurrentStringProp(c, UIA_NamePropertyId);
                    if (nm.IndexOf("搜索", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        nm.IndexOf("Search", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        namedVp = vp;
                        break;
                    }

                    if (textCapableVp == null)
                    {
                        object txtPat = null;
                        try { txtPat = c.GetCachedPattern(UIA_TextPatternId) ?? c.GetCurrentPattern(UIA_TextPatternId); } catch { }
                        if (txtPat != null) textCapableVp = vp;
                        else if (fallbackVp == null) fallbackVp = vp;
                    }
                }

                IUIAutomationValuePattern targetVp = namedVp ?? textCapableVp;
                if (targetVp == null)
                {
                    IUIAutomationElement ed = SafeFindFirst(modal, _condEdit);
                    if (ed != null)
                    {
                        try { targetVp = ed.GetCurrentPattern(UIA_ValuePatternId) as IUIAutomationValuePattern; } catch { }
                    }
                }
                if (targetVp == null)
                    targetVp = fallbackVp;

                if (targetVp != null)
                {
                    targetVp.SetValue(query);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static IUIAutomationElement FindBestMatchingModalItem(IUIAutomationElementArray items, ProjectEntry entry, bool allowBroadProjectMatch)
        {
            int cnt = 0;
            try { if (items != null) cnt = items.Length; } catch { }
            if (cnt <= 0 || entry == null) return null;

            if (!string.IsNullOrEmpty(entry.ActiveConvTitle))
            {
                IUIAutomationElement hit = FindBestMatchingItemByKeyword(items, cnt, entry.ActiveConvTitle);
                if (hit != null) return hit;
            }
            if (!entry.IsProjectGroup && !string.IsNullOrEmpty(entry.Query) &&
                !string.Equals(entry.Query, entry.ActiveConvTitle, StringComparison.OrdinalIgnoreCase))
            {
                IUIAutomationElement hit = FindBestMatchingItemByKeyword(items, cnt, entry.Query);
                if (hit != null) return hit;
            }
            if (allowBroadProjectMatch)
            {
                if (!string.IsNullOrEmpty(entry.ProjectName))
                {
                    IUIAutomationElement hit = FindBestMatchingItemByKeyword(items, cnt, entry.ProjectName);
                    if (hit != null) return hit;
                }
                if (!string.IsNullOrEmpty(entry.Query))
                {
                    IUIAutomationElement hit = FindBestMatchingItemByKeyword(items, cnt, entry.Query);
                    if (hit != null) return hit;
                }
                if (!string.IsNullOrEmpty(entry.Label) && entry.Label.Length >= 2)
                {
                    IUIAutomationElement hit = FindBestMatchingItemByKeyword(items, cnt, entry.Label);
                    if (hit != null) return hit;
                }
            }
            return null;
        }

        private static IUIAutomationElement FindBestMatchingItemByKeyword(IUIAutomationElementArray items, int cnt, string query)
        {
            if (items == null || cnt <= 0 || string.IsNullOrEmpty(query)) return null;
            IUIAutomationElement startsMatch = null;
            IUIAutomationElement containsMatch = null;
            for (int i = 0; i < cnt; i++)
            {
                try
                {
                    IUIAutomationElement it = items.GetElement(i);
                    if (it == null) continue;
                    string nm = GetCachedOrCurrentStringProp(it, UIA_NamePropertyId);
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

        private static bool TryInvokeCandidate(SidebarLinkCandidate cand)
        {
            try
            {
                if (cand.InvokePat != null)
                {
                    cand.InvokePat.Invoke();
                    return true;
                }
            }
            catch { }
            return TryInvokeElement(cand.Element);
        }

        private static bool TryInvokeElement(IUIAutomationElement el)
        {
            if (el == null) return false;
            try
            {
                IUIAutomationInvokePattern pat = null;
                try { pat = el.GetCachedPattern(UIA_InvokePatternId) as IUIAutomationInvokePattern; } catch { }
                if (pat == null)
                    pat = el.GetCurrentPattern(UIA_InvokePatternId) as IUIAutomationInvokePattern;
                if (pat != null)
                {
                    pat.Invoke();
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static IUIAutomationElement SafeFindFirst(IUIAutomationElement scopeEl, IUIAutomationCondition cond)
        {
            if (scopeEl == null || cond == null) return null;
            try { return scopeEl.FindFirst(TreeScope_Descendants, cond); }
            catch { return null; }
        }

        private static IUIAutomationElementArray SafeFindAllBuildCache(IUIAutomationElement scopeEl, IUIAutomationCondition cond, IUIAutomationCacheRequest req)
        {
            if (scopeEl == null || cond == null) return null;
            try
            {
                if (req != null)
                    return scopeEl.FindAllBuildCache(TreeScope_Descendants, cond, req);
                return scopeEl.FindAll(TreeScope_Descendants, cond);
            }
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
        private bool _hasPreStaged = false;
        private Rectangle _preStagedRect = Rectangle.Empty;
        private Rectangle _shownRect = Rectangle.Empty;
        private long _preStagedTicks = 0;

        public bool HasPreStagedSnapshot { get { return _hasPreStaged; } }
        public Rectangle PreStagedRect { get { return _preStagedRect; } }
        public Rectangle ShownRect { get { return _shownRect; } }
        // CRITICAL: TryShowPreStaged uses direct Win32 SWP_SHOWWINDOW (~0.35ms) without WinForms Form.Show(),
        // so WinForms Control.Visible stays false; Z-order & visibility checks MUST query IsNativeVisible!
        public bool IsNativeVisible { get { return IsHandleCreated && !IsDisposed && Native.IsWindowVisible(Handle); } }

        public void InvalidatePreStaged()
        {
            _hasPreStaged = false;
        }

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
            // CRITICAL: Do NOT set WinForms TopMost=true here! In .NET Framework 4.x, Form.CreateHandle() checks TopMost
            // and calls SetWindowPos(HWND_TOPMOST) WITHOUT SWP_NOACTIVATE, stealing foreground focus before BitBlt!
            // CreateParams already sets WS_EX_TOPMOST | WS_EX_NOACTIVATE, and FreezeRegion sets HWND_TOPMOST | SWP_NOACTIVATE.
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
            _hasPreStaged = false;
            _preStagedRect = Rectangle.Empty;
            if (_memDc != IntPtr.Zero)
            {
                Native.FreeGdiBitmapDc(_memDc, _hBmp, _oldBmp);
                _memDc = IntPtr.Zero;
                _hBmp = IntPtr.Zero;
                _oldBmp = IntPtr.Zero;
                _capW = 0;
                _capH = 0;
            }
        }

        // Commits an off-thread captured 32-bpp DIBSection into the hidden ULW_OPAQUE kernel surface (~2.1ms on UI thread, ZERO BitBlt stall!).
        // Takes ownership of (newMemDc, newHBmp, newOldBmp) and frees them on any failure so 0 GDI handles can ever leak.
        public bool CommitPreStagedBuffer(Rectangle rect, IntPtr newMemDc, IntPtr newHBmp, IntPtr newOldBmp)
        {
            if (newMemDc == IntPtr.Zero || newHBmp == IntPtr.Zero || rect.Width <= 4 || rect.Height <= 4 || IsDisposed)
            {
                Native.FreeGdiBitmapDc(newMemDc, newHBmp, newOldBmp);
                return false;
            }
            IntPtr h = Handle;
            if (Native.IsWindowVisible(h))
            {
                Native.FreeGdiBitmapDc(newMemDc, newHBmp, newOldBmp);
                return false;
            }
            if (!_ncDisabled)
            {
                Native.DisableDwmNcRendering(h);
                _ncDisabled = true;
            }

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                Native.FreeGdiBitmapDc(newMemDc, newHBmp, newOldBmp);
                return false;
            }
            try
            {
                var size = new Native.SIZE { cx = rect.Width, cy = rect.Height };
                var srcPt = new Native.POINT { X = 0, Y = 0 };
                var parkedPt = new Native.POINT { X = 32000, Y = 32000 };
                var blend = new Native.BLENDFUNCTION
                {
                    BlendOp = Native.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = 0
                };
                if (!Native.UpdateLayeredWindow(h, screenDc, ref parkedPt, ref size, newMemDc, ref srcPt, 0, ref blend, Native.ULW_OPAQUE))
                {
                    Native.FreeGdiBitmapDc(newMemDc, newHBmp, newOldBmp);
                    return false;
                }

                if (_memDc != IntPtr.Zero)
                    Native.FreeGdiBitmapDc(_memDc, _hBmp, _oldBmp);

                _memDc = newMemDc;
                _hBmp = newHBmp;
                _oldBmp = newOldBmp;
                _capW = rect.Width;
                _capH = rect.Height;
                _preStagedRect = rect;
                _shownRect = Rectangle.Empty;
                _preStagedTicks = Stopwatch.GetTimestamp();
                _hasPreStaged = true;
                return true;
            }
            catch
            {
                if (_memDc != newMemDc)
                    Native.FreeGdiBitmapDc(newMemDc, newHBmp, newOldBmp);
                return false;
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // Pre-captures clean desktop into _memDc AND pre-uploads the ULW_OPAQUE kernel surface while hidden at (32000,32000).
        // Kept public for direct synchronous tests; live daemon uses background CaptureScreenRegionOffThread + CommitPreStagedBuffer!
        public bool PreStageRegion(Rectangle rect)
        {
            if (rect.Width <= 4 || rect.Height <= 4 || IsDisposed) return false;
            IntPtr h = Handle;
            if (Native.IsWindowVisible(h)) return false;
            if (!_ncDisabled)
            {
                Native.DisableDwmNcRendering(h);
                _ncDisabled = true;
            }

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;
            try
            {
                EnsureBuffer(screenDc, rect.Width, rect.Height);
                if (_memDc == IntPtr.Zero || _hBmp == IntPtr.Zero) return false;
                Native.BitBlt(_memDc, 0, 0, rect.Width, rect.Height, screenDc, rect.Left, rect.Top, Native.SRCCOPY);

                var size = new Native.SIZE { cx = rect.Width, cy = rect.Height };
                var srcPt = new Native.POINT { X = 0, Y = 0 };
                var parkedPt = new Native.POINT { X = 32000, Y = 32000 };
                var blend = new Native.BLENDFUNCTION
                {
                    BlendOp = Native.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = 0
                };
                if (!Native.UpdateLayeredWindow(h, screenDc, ref parkedPt, ref size, _memDc, ref srcPt, 0, ref blend, Native.ULW_OPAQUE))
                {
                    _hasPreStaged = false;
                    return false;
                }
                _preStagedRect = rect;
                _shownRect = Rectangle.Empty;
                _preStagedTicks = Stopwatch.GetTimestamp();
                _hasPreStaged = true;
                return true;
            }
            catch
            {
                _hasPreStaged = false;
                return false;
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public bool TryShowPreStaged(Rectangle rect, int maxAgeMs)
        {
            if (!_hasPreStaged || IsDisposed || _memDc == IntPtr.Zero || _preStagedRect != rect)
                return false;
            if (maxAgeMs > 0 && maxAgeMs < int.MaxValue)
            {
                double ageMs = (Stopwatch.GetTimestamp() - _preStagedTicks) * 1000.0 / Stopwatch.Frequency;
                if (ageMs < 0 || ageMs > maxAgeMs)
                {
                    _hasPreStaged = false;
                    return false;
                }
            }

            _hasPreStaged = false;
            IntPtr h = Handle;
            if (Native.SetWindowPos(h, Native.HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE))
            {
                _shownRect = rect;
                return true;
            }
            return false;
        }

        public bool TryShowPreStagedFast(out Rectangle shownRect)
        {
            shownRect = Rectangle.Empty;
            if (!_hasPreStaged || IsDisposed || _memDc == IntPtr.Zero || _preStagedRect.Width <= 4 || _preStagedRect.Height <= 4)
                return false;
            Rectangle r = _preStagedRect;
            if (TryShowPreStaged(r, int.MaxValue))
            {
                shownRect = r;
                return true;
            }
            return false;
        }

        // Parks an unclaimed anticipatory curtain back to (32000,32000) WITHOUT freeing its ULW_OPAQUE kernel surface,
        // so the clean pre-staged snapshot stays armed for instant 0.35ms re-show!
        public void ParkKeepPreStaged()
        {
            _shownRect = Rectangle.Empty;
            if (IsHandleCreated && !IsDisposed)
                Native.SetWindowPos(Handle, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            if (Visible && !IsDisposed) Hide();
            _hasPreStaged = !IsDisposed && (_memDc != IntPtr.Zero) && (_hBmp != IntPtr.Zero) && (_preStagedRect.Width > 4) && (_preStagedRect.Height > 4);
        }

        public void FreezeRegion(Rectangle rect)
        {
            bool dummyVis;
            FreezeRegion(rect, IntPtr.Zero, out dummyVis);
        }

        public void FreezeRegion(Rectangle rect, IntPtr checkVisibleAfterBltHwnd, out bool wasVisibleAfterBlt)
        {
            _hasPreStaged = false;
            wasVisibleAfterBlt = false;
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
                if (checkVisibleAfterBltHwnd != IntPtr.Zero && Native.IsWindowVisible(checkVisibleAfterBltHwnd))
                    wasVisibleAfterBlt = true;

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
                _shownRect = rect;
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
            _hasPreStaged = false;
            _shownRect = Rectangle.Empty;
            if (IsHandleCreated && !IsDisposed)
                Native.SetWindowPos(Handle, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            if (Visible && !IsDisposed) Hide();
            ReleaseBuffer(); // Frees ~7.5MB uncompressed GDI HBITMAP immediately when sidebar closes!
        }

        public void InstantHide()
        {
            _hasPreStaged = false;
            _shownRect = Rectangle.Empty;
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
        public event Action PreStageRequested;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY || m.Msg == Native.WM_APP_TOGGLE)
            {
                if (HotkeyPressed != null) HotkeyPressed();
                return;
            }
            if (m.Msg == Native.WM_APP_PRESTAGE)
            {
                if (PreStageRequested != null) PreStageRequested();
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
        private readonly EventWaitHandle _perfEvent;
        private readonly bool _startHidden;
        private readonly uint _selfPid = (uint)Process.GetCurrentProcess().Id;
        private readonly MessageHostControl _marshalCtrl;
        private readonly Thread _signalThread;
        private readonly System.Windows.Forms.Timer _watchTimer;
        private System.Windows.Forms.Timer _focusLostVerifyTimer;
        private readonly ManualResetEventSlim _titleChangedSignal = new ManualResetEventSlim(false);
        private readonly Stopwatch _openWatch = new Stopwatch();
        private readonly Stopwatch _lastToggleWatch = new Stopwatch();
        private readonly Stopwatch _busyWatch = new Stopwatch();
        private readonly Stopwatch _guardDebounceWatch = new Stopwatch();
        private readonly Stopwatch _postSwitchGraceWatch = new Stopwatch();

        private string _registeredHotkeySpec = string.Empty;
        private bool _hotkeyRegistered = false;
        private Native.LowLevelMouseProc _mouseHookDelegate;
        private IntPtr _mouseThunkCode = IntPtr.Zero;
        private IntPtr _mouseThunkData = IntPtr.Zero;
        private IntPtr _mouseHook = IntPtr.Zero;
        private Thread _mouseHookThread;
        private uint _mouseHookThreadId = 0;
        private IntPtr _marshalHwnd = IntPtr.Zero;
        private volatile int _hookedMouseButton = 0;
        private volatile bool _bypassMouseForGame = false;
        private volatile bool _bypassMouseForDesktopAgy = false;
        private bool _passThroughXButton = false;

        private ProjectStripBar _bar;
        private SwitchCurtainForm _curtain;
        private SidebarSettingsForm _settingsForm;
        private ContextMenuStrip _barContextMenu;
        private FileSystemWatcher _configWatcher;
        private FileSystemWatcher _projectsFileWatcher;
        private FileSystemWatcher _protoFileWatcher;
        private FileSystemWatcher _projectsJsonDirWatcher;
        private int _configReloadPending = 0;
        private int _projectsReloadPending = 0;
        private volatile bool _projectsDirty = false;
        private volatile bool _projectsWatchersComplete = false;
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
        private readonly HashSet<IntPtr> _warmDesktopHwnds = new HashSet<IntPtr>();
        private readonly StringBuilder _guardClsBuf = new StringBuilder(64);
        private readonly Stopwatch _desktopShieldWatch = new Stopwatch();
        private volatile bool _desktopShieldActive = false;
        private volatile IntPtr _desktopShieldHwnd = IntPtr.Zero;
        private volatile IntPtr _activeShieldCloakedHwnd = IntPtr.Zero;
        private volatile bool _activeShieldAddedLayered = false;
        private int _desktopShieldGen = 0;
        private int _curtainOwnerGen = 0;
        private int _windowStateHealGen = 0;
        private int _latchedForceResetMax = 0;
        private volatile bool _desktopColdPreStageArmed = false;
        private volatile bool _mouseHookPreStageInstalled = false;
        private volatile int _lastPreStagePostTick = 0;
        private int _preStageScheduleGen = 0;
        private int _bgPreStageInFlight = 0;
        private Rectangle _cachedPreStageWorkRect = Rectangle.Empty;
        private volatile bool _prePoppedCurtainActive = false;
        private int _prePoppedCurtainGen = 0;
        private System.Windows.Forms.Timer _prePopSafetyTimer;

        private volatile bool _sidebarOpen = false;
        private IntPtr _minimizedFromSidebarHwnd = IntPtr.Zero;
        private bool _isPinned = false;
        private bool _hasAcquiredFocusSinceOpen = false;
        private bool _openedViaColdLaunch = false;
        private int _dockTargetX, _dockTargetY, _dockActualW, _dockActualH;
        private int _slideAnimGen = 0;
        private volatile bool _slideAnimRunning = false;
        private volatile bool _isBusy = false;
        private volatile bool _isSwitchingProject = false;
        private volatile bool _isModalUiOpen = false;
        private volatile bool _isCapturingHotkey = false;
        private volatile bool _closeRequestedAfterSwitch = false;
        private ProjectEntry _pendingSwitchEntry = null;
        private volatile bool _expectingTitleChange = false;
        private volatile string _oldTitleBeforeSwitch = string.Empty;
        private bool _disposed = false;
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

        public SidebarDaemon(EventWaitHandle toggleEvent, EventWaitHandle exitEvent, EventWaitHandle perfEvent, bool startHidden)
        {
            _toggleEvent = toggleEvent;
            _exitEvent = exitEvent;
            _perfEvent = perfEvent;
            _startHidden = startHidden;

            // Hidden message host whose handle receives direct WM_HOTKEY (<1ms) and marshals background signals
            _marshalCtrl = new MessageHostControl();
            _marshalCtrl.HotkeyPressed += HandleToggle;
            _marshalCtrl.PreStageRequested += OnMousePreStageRequested;
            _marshalHwnd = _marshalCtrl.Handle;

            // Pre-warm _curtain HWND (0 KB GDI buffer while hidden at 32000,32000) so EVENT_OBJECT_CREATE never pays WinForms CreateHandle() cost!
            _curtain = new SwitchCurtainForm();
            IntPtr warmCurtainHwnd = _curtain.Handle;
            if (warmCurtainHwnd != IntPtr.Zero)
                _curtain.InstantHideAndFreeBuffer();

            _prePopSafetyTimer = new System.Windows.Forms.Timer { Interval = 950 };
            _prePopSafetyTimer.Tick += delegate
            {
                _prePopSafetyTimer.Stop();
                RetractPrePoppedCurtainKeepSnapshot();
            };

            _focusLostVerifyTimer = new System.Windows.Forms.Timer { Interval = 35 };
            _focusLostVerifyTimer.Tick += OnFocusLostVerifyTick;

            _savedState = Native.LoadState();
            Native.HealSavedStateIfPseudoMax(_savedState);
            SeedExistingWarmAntigravityWindows(startHidden);
            ReloadFilesIfChanged(force: true);
            foreach (IntPtr warmH in _warmDesktopHwnds)
            {
                if (Native.IsZoomed(warmH) || (startHidden && !Native.IsWindowTopMost(warmH)))
                    RescueDesktopWindowIfNeeded(warmH);
            }
            if (_hwnd == IntPtr.Zero || !Native.IsCurrentlyDockedSidebar(_hwnd))
                Native.HealElectronWindowStateFile(_savedState, forceResetIfUnmaximizedFromSidebar: _minimizedFromSidebarHwnd != IntPtr.Zero);
            PreJitColdLaunchPaths();
            RefreshMouseBypassFlags(Native.GetForegroundWindow());
            SyncRegisteredHotkey();
            SyncPreStageArmState(scheduleBaselineCapture: _warmDesktopHwnds.Count == 0);
            SyncMouseHook();
            InstallDesktopGuardHook();
            InstallConfigWatcher();
            InstallProjectWatchers();

            // Event-driven focus/move/route hooks handle <0.5ms realtime transitions; 1200ms timer is strictly a 0.00%-CPU safety watchdog!
            _watchTimer = new System.Windows.Forms.Timer { Interval = 1200 };
            _watchTimer.Tick += OnWatchTick;

            _signalThread = new Thread(WaitSignalLoop) { IsBackground = true };
        }

        private void ArmFocusLostVerifyTimer(int intervalMs)
        {
            if (_disposed || _focusLostVerifyTimer == null) return;
            _focusLostVerifyTimer.Stop();
            _focusLostVerifyTimer.Interval = Math.Max(15, intervalMs);
            _focusLostVerifyTimer.Start();
        }

        private void StopFocusLostVerifyTimer()
        {
            if (_focusLostVerifyTimer != null)
                _focusLostVerifyTimer.Stop();
        }

        private void OnFocusLostVerifyTick(object sender, EventArgs e)
        {
            StopFocusLostVerifyTimer();
            if (_disposed || !_sidebarOpen || _isBusy || _isSwitchingProject || !Native.HideOnFocusLost || _isPinned || _isModalUiOpen)
                return;
            IntPtr curFg = Native.GetForegroundWindow();
            if (!IsFocusInsideSidebarFamily(curFg))
            {
                CloseSidebar(restorePrevFocus: false);
            }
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

        // Zero-CPU background watchers for agyhub_summaries_proto.pb, projects/*.json, and projects.txt
        // so HandleToggle & OnProjectClicked read pre-parsed project snapshots in ~2ns with ZERO critical-path disk I/O!
        private void InstallProjectWatchers()
        {
            bool protoOk = false;
            try
            {
                if (Directory.Exists(Native.BaseDir))
                {
                    _projectsFileWatcher = new FileSystemWatcher(Native.BaseDir, "projects.txt");
                    _projectsFileWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                    FileSystemEventHandler onChg = delegate { ScheduleBackgroundProjectsReload(); };
                    RenamedEventHandler onRen = delegate { ScheduleBackgroundProjectsReload(); };
                    _projectsFileWatcher.Changed += onChg;
                    _projectsFileWatcher.Created += onChg;
                    _projectsFileWatcher.Renamed += onRen;
                    _projectsFileWatcher.EnableRaisingEvents = true;
                }
            }
            catch { }

            try
            {
                string protoDir = Path.GetDirectoryName(Native.AntigravitySummariesProtoFile);
                string protoName = Path.GetFileName(Native.AntigravitySummariesProtoFile);
                if (!string.IsNullOrEmpty(protoDir) && Directory.Exists(protoDir))
                {
                    _protoFileWatcher = new FileSystemWatcher(protoDir, protoName);
                    _protoFileWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                    FileSystemEventHandler onChg = delegate { ScheduleBackgroundProjectsReload(); };
                    RenamedEventHandler onRen = delegate { ScheduleBackgroundProjectsReload(); };
                    _protoFileWatcher.Changed += onChg;
                    _protoFileWatcher.Created += onChg;
                    _protoFileWatcher.Renamed += onRen;
                    _protoFileWatcher.EnableRaisingEvents = true;
                    protoOk = true;
                }
            }
            catch { }

            try
            {
                if (Directory.Exists(Native.AntigravityProjectsConfigDir))
                {
                    _projectsJsonDirWatcher = new FileSystemWatcher(Native.AntigravityProjectsConfigDir, "*.json");
                    _projectsJsonDirWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                    FileSystemEventHandler onChg = delegate { ScheduleBackgroundProjectsReload(); };
                    RenamedEventHandler onRen = delegate { ScheduleBackgroundProjectsReload(); };
                    _projectsJsonDirWatcher.Changed += onChg;
                    _projectsJsonDirWatcher.Created += onChg;
                    _projectsJsonDirWatcher.Deleted += onChg;
                    _projectsJsonDirWatcher.Renamed += onRen;
                    _projectsJsonDirWatcher.EnableRaisingEvents = true;
                }
            }
            catch { }

            _projectsWatchersComplete = protoOk;
        }

        private void ScheduleBackgroundProjectsReload()
        {
            if (_disposed) return;
            _projectsDirty = true;
            if (Interlocked.CompareExchange(ref _projectsReloadPending, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(65);
                Interlocked.Exchange(ref _projectsReloadPending, 0);
                if (_disposed) return;
                try
                {
                    DateTime aw;
                    long alen;
                    bool hasAutoStamp = Native.GetAutoProjectsFileStamp(out aw, out alen);
                    DateTime pw = File.Exists(Native.ProjectsFile) ? File.GetLastWriteTimeUtc(Native.ProjectsFile) : DateTime.MinValue;
                    bool curAuto = Native.AutoSyncTopProjects;
                    int curCount = Native.AutoProjectCount;
                    List<ProjectEntry> parsed = Native.LoadEffectiveProjects();

                    SafeBeginInvoke(() =>
                    {
                        if (_disposed) return;
                        if (hasAutoStamp) { _autoProjLastWriteUtc = aw; _autoProjLastLength = alen; }
                        if (pw != DateTime.MinValue) _projectsLastWriteUtc = pw;
                        _lastLoadedAutoSync = curAuto;
                        _lastLoadedAutoCount = curCount;
                        _projectsDirty = false;

                        bool visDiff = !Native.AreProjectListsEqual(_projects, parsed);
                        bool routeDiff = visDiff || !Native.AreProjectListsRoutingEqual(_projects, parsed);
                        if (routeDiff)
                            _projects = parsed;
                        if (visDiff && _sidebarOpen && _bar != null && !_bar.IsDisposed)
                        {
                            _bar.UpdateProjects(_projects);
                            if (Native.IsWindow(_hwnd))
                                _bar.SyncActiveState(_cachedRoute, Native.GetTitle(_hwnd), redrawIfChanged: true);
                        }
                        if (routeDiff && _sidebarOpen && Native.IsWindow(_hwnd))
                            UiaProjectSwitcher.RefreshHotIndexAsync(_hwnd);
                    });
                }
                catch { }
            });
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

        private void SeedExistingWarmAntigravityWindows(bool startHidden)
        {
            _warmDesktopHwnds.Clear();
            if (_savedState != null && _savedState.MinSidebarHwnd != 0)
            {
                IntPtr minH = new IntPtr(_savedState.MinSidebarHwnd);
                if (Native.IsValidAntigravityWindow(minH) &&
                    (Native.IsIconic(minH) || !Native.IsWindowVisible(minH) || Native.IsWindowParkedOffscreen(minH)))
                {
                    _minimizedFromSidebarHwnd = minH;
                }
                else
                {
                    _savedState.MinSidebarHwnd = 0;
                }
            }

            List<IntPtr> existing = Native.EnumerateLiveAntigravityMainWindows();
            for (int i = 0; i < existing.Count; i++)
            {
                IntPtr eh = existing[i];
                if (Native.IsWindowVisible(eh) && !Native.IsIconic(eh) && !Native.IsWindowParkedOffscreen(eh) && eh != _minimizedFromSidebarHwnd)
                    _warmDesktopHwnds.Add(eh);
            }

            IntPtr best = Native.FindAntigravityWindow(_savedState);
            if (best != IntPtr.Zero)
            {
                _hwnd = best;
                if (Native.IsWindowVisible(best) && !Native.IsIconic(best) && !Native.IsWindowParkedOffscreen(best) && best != _minimizedFromSidebarHwnd)
                    _warmDesktopHwnds.Add(best);
                uint cPid;
                Native.GetWindowThreadProcessId(best, out cPid);
                _agyPid = cPid;
                // Do NOT activate Chromium Blink Accessibility while in standby on Desktop Antigravity (0% AX serialization tax during desktop streaming!);
                // OpenSidebar pre-warms Blink AX & hot COM index on demand when the sidebar actually opens!
                if (!startHidden)
                    UiaProjectSwitcher.WarmUpAccessibilityAsync(best, trimIdleAfter: false);
            }
        }

        private void SetMinimizedFromSidebarHwnd(IntPtr h)
        {
            _minimizedFromSidebarHwnd = h;
            if (_savedState != null)
            {
                long nextVal = h.ToInt64();
                if (_savedState.MinSidebarHwnd != nextVal)
                {
                    _savedState.MinSidebarHwnd = nextVal;
                    Native.SaveStateAsync(_savedState);
                }
            }
        }

        private void ScheduleHealElectronWindowState(bool forceResetMax, int delay1Ms, int delay2Ms, int delay3Ms = 0)
        {
            if (forceResetMax)
                Interlocked.Exchange(ref _latchedForceResetMax, 1);

            int gen = Interlocked.Increment(ref _windowStateHealGen);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int[] delays = new int[] { delay1Ms, delay2Ms, delay3Ms };
                int elapsed = 0;
                for (int i = 0; i < delays.Length; i++)
                {
                    int target = delays[i];
                    if (target <= 0 || (i > 0 && target <= elapsed)) continue;
                    Thread.Sleep(target - elapsed);
                    elapsed = target;
                    if (_disposed || gen != Volatile.Read(ref _windowStateHealGen)) return;

                    bool isLastPass = (i == delays.Length - 1) || (delays[i + 1] <= elapsed);
                    bool effectiveForce = forceResetMax || (Volatile.Read(ref _latchedForceResetMax) != 0);
                    if (isLastPass)
                        Interlocked.Exchange(ref _latchedForceResetMax, 0);

                    SafeBeginInvoke(() =>
                    {
                        if (!_disposed && !_sidebarOpen && !_isBusy && !_desktopShieldActive)
                            Native.HealElectronWindowStateFile(_savedState, effectiveForce);
                    });
                }
            });
        }

        // Permanent 0%-CPU foreground, un-minimize, create, destroy, show & hide guard:
        // intercepts cold-starting Desktop Antigravity windows BEFORE ShowWindow (plus tray SW_HIDE/SW_SHOW cycles)
        // to eliminate both the narrow sidebar outline AND the #000000/#262626 black boot flash!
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
                IntPtr.Zero, _desktopGuardDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
            _hookDesktopShow = Native.SetWinEventHook(
                Native.EVENT_OBJECT_CREATE,
                Native.EVENT_OBJECT_HIDE,
                IntPtr.Zero, _desktopGuardDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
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
            if (_sidebarOpen || _isBusy || _desktopShieldActive || _disposed || targetHwnd == IntPtr.Zero || !Native.IsWindow(targetHwnd)) return;
            if (!Native.IsMainAppWindowStyle(targetHwnd)) return;
            if (!Native.IsWindowVisible(targetHwnd) || Native.IsIconic(targetHwnd)) return;

            IntPtr hMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
            var wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT)) };
            if (!Native.GetWindowPlacement(targetHwnd, ref wp)) return;

            Native.RECT desktopRect = (_savedState != null && _savedState.HasPlacement && Native.IsCleanDesktopNormalRectOnOwnMonitor(_savedState.NormalRect, hMon))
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
            else if (Native.IsZoomed(targetHwnd) && !Native.IsCleanDesktopNormalRect(wp.rcNormalPosition, hMon))
            {
                // Already maximized, silently heal stale narrow/offscreen/pseudo-max rcNormalPosition (Electron sometimes rewrites norm on SW_RESTORE/MAXIMIZE!)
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
                UpdateMouseThunkArmFlag();
                return;
            }
            _bypassMouseForGame = (fgHwnd != IntPtr.Zero) && Native.PauseMouseInFullscreenGame && Native.IsFullscreenGameWindow(fgHwnd);
            _bypassMouseForDesktopAgy = IsDesktopAntigravityForegroundCore(fgHwnd);
            UpdateMouseThunkArmFlag();
        }

        private static Rectangle GetWorkAreaForRect(Native.RECT preferredRect, IntPtr fallbackHwnd)
        {
            IntPtr hMon = IntPtr.Zero;
            if (preferredRect.Right > preferredRect.Left && preferredRect.Bottom > preferredRect.Top)
                hMon = Native.ResolveMonitorForRect(preferredRect, IntPtr.Zero);
            if (hMon == IntPtr.Zero && fallbackHwnd != IntPtr.Zero && Native.IsWindow(fallbackHwnd))
                hMon = Native.MonitorFromWindow(fallbackHwnd, Native.MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero)
            {
                Native.POINT cpt;
                Native.GetCursorPos(out cpt);
                hMon = Native.MonitorFromPoint(cpt, Native.MONITOR_DEFAULTTONEAREST);
            }

            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (Native.GetMonitorInfo(hMon, ref mi))
            {
                return new Rectangle(
                    mi.rcWork.Left,
                    mi.rcWork.Top,
                    mi.rcWork.Right - mi.rcWork.Left,
                    mi.rcWork.Bottom - mi.rcWork.Top);
            }
            return Screen.PrimaryScreen.WorkingArea;
        }

        private Rectangle GetTargetDesktopWorkArea(IntPtr targetHwnd)
        {
            bool hasSaved = (_savedState != null && _savedState.HasPlacement);
            Native.RECT pref = hasSaved ? _savedState.NormalRect : new Native.RECT();
            if (_minimizedFromSidebarHwnd == IntPtr.Zero)
            {
                IntPtr hintMon = IntPtr.Zero;
                if (pref.Right > pref.Left && pref.Bottom > pref.Top)
                    hintMon = Native.ResolveMonitorForRect(pref, IntPtr.Zero);
                if (hintMon == IntPtr.Zero && targetHwnd != IntPtr.Zero && Native.IsWindow(targetHwnd))
                    hintMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
                if (hintMon == IntPtr.Zero)
                {
                    Native.POINT cpt;
                    if (Native.GetCursorPos(out cpt))
                        hintMon = Native.MonitorFromPoint(cpt, Native.MONITOR_DEFAULTTONEAREST);
                }
                bool jsonHasMax, jsonIsMax, jsonRectClean, jsonRectPseudoMax;
                Native.RECT jsonPxRect;
                if (Native.TryReadElectronWindowStateSummary(hintMon, out jsonHasMax, out jsonIsMax, out jsonPxRect, out jsonRectClean, out jsonRectPseudoMax))
                {
                    if (jsonHasMax && jsonRectClean)
                        pref = jsonPxRect;
                }
            }
            return GetWorkAreaForRect(pref, targetHwnd);
        }

        private static bool HasVisibleTopLevelClass(string className)
        {
            IntPtr cur = IntPtr.Zero;
            for (int guard = 0; guard < 16; guard++)
            {
                cur = Native.FindWindowEx(IntPtr.Zero, cur, className, null);
                if (cur == IntPtr.Zero) break;
                if (Native.IsWindowVisible(cur))
                {
                    Native.RECT r;
                    if (Native.GetWindowRect(cur, out r) && (r.Right - r.Left) > 4 && (r.Bottom - r.Top) > 4)
                        return true;
                }
            }
            return false;
        }

        // Fast <4us kernel class-atom probe for WS_EX_NOACTIVATE menus/flyouts/Alt+Tab overlays that never become GetForegroundWindow()
        private static bool HasVisiblePopupOrFlyoutWindow()
        {
            return HasVisibleTopLevelClass("#32768") ||
                   HasVisibleTopLevelClass("Xaml_WindowedPopupClass") ||
                   HasVisibleTopLevelClass("TopLevelWindowForOverflowXamlIsland") ||
                   HasVisibleTopLevelClass("NotifyIconOverflowWindow") ||
                   HasVisibleTopLevelClass("XamlExplorerHostIslandWindow") ||
                   HasVisibleTopLevelClass("MultitaskingViewFrame") ||
                   HasVisibleTopLevelClass("Shell_InputSwitchTopLevelWindow");
        }

        private static bool IsTaskbarWindowClass(string c)
        {
            return c.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsShellFlyoutOrMenuClass(string c)
        {
            return c.Equals("#32768", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("Xaml_WindowedPopupClass", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("MultitaskingViewFrame", StringComparison.OrdinalIgnoreCase) ||
                   c.Equals("Shell_InputSwitchTopLevelWindow", StringComparison.OrdinalIgnoreCase) ||
                   c.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   c.IndexOf("JumpView", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsShellFlyoutOrMenuWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            var cls = new StringBuilder(96);
            Native.GetClassName(hwnd, cls, cls.Capacity);
            if (IsShellFlyoutOrMenuClass(cls.ToString()))
                return true;
            IntPtr root = Native.GetAncestor(hwnd, Native.GA_ROOTOWNER);
            if (root != IntPtr.Zero && root != hwnd)
            {
                cls.Length = 0;
                Native.GetClassName(root, cls, cls.Capacity);
                if (IsShellFlyoutOrMenuClass(cls.ToString()))
                    return true;
            }
            return false;
        }

        private void PreJitColdLaunchPaths()
        {
            try
            {
                Native.IsAntigravityProcessFast((uint)Process.GetCurrentProcess().Id);
                Native.IsMainAppWindowStyle(_marshalHwnd);
                Type dt = typeof(SidebarDaemon);
                Type ct = typeof(SwitchCurtainForm);
                Type nt = typeof(Native);
                string[] daemonMethods = new string[]
                {
                    "OnGlobalDesktopGuardEvent",
                    "TryPrePopCurtain",
                    "TryAdoptOrPopPreStagedCurtainFast",
                    "TryAdoptOrShowPreStagedCurtainWithGen",
                    "RetractPrePoppedCurtainKeepSnapshot",
                    "ParkCurtainIfGenKeepPreStaged",
                    "StartDesktopColdLaunchShield",
                    "StartDesktopWarmRestoreShield",
                    "EnsureCurtainTopMost",
                    "HandleToggle",
                    "OpenSidebar",
                    "CloseSidebar",
                    "MoveSidebarPairStep",
                    "OnProjectClicked",
                    "IsFocusInsideSidebarFamily"
                };
                for (int i = 0; i < daemonMethods.Length; i++)
                {
                    var mi = dt.GetMethod(daemonMethods[i], System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                    if (mi != null) RuntimeHelpers.PrepareMethod(mi.MethodHandle);
                }
                string[] curtainMethods = new string[] { "TryShowPreStaged", "TryShowPreStagedFast", "ParkKeepPreStaged", "CommitPreStagedBuffer" };
                for (int i = 0; i < curtainMethods.Length; i++)
                {
                    var mi = ct.GetMethod(curtainMethods[i], System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                    if (mi != null) RuntimeHelpers.PrepareMethod(mi.MethodHandle);
                }
                string[] nativeMethods = new string[] { "IsAntigravityProcessFast", "IsMainAppWindowStyle" };
                for (int i = 0; i < nativeMethods.Length; i++)
                {
                    var mi = nt.GetMethod(nativeMethods[i], System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                    if (mi != null) RuntimeHelpers.PrepareMethod(mi.MethodHandle);
                }
            }
            catch { }
        }

        private void RefreshCachedPreStageWorkRect()
        {
            try
            {
                Rectangle r = GetTargetDesktopWorkArea(IntPtr.Zero);
                if (r.Width > 4 && r.Height > 4)
                    _cachedPreStageWorkRect = r;
            }
            catch { }
        }

        private void OnMousePreStageRequested()
        {
            if (_disposed || !_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive || _prePoppedCurtainActive)
                return;
            // CRITICAL FOR 165Hz ZERO-FLASH:
            // NEVER run synchronous 43ms BitBlt on the UI thread during a mouse click (which blocks EVENT_OBJECT_CREATE when waking warm tray Antigravity)!
            // When a clean snapshot is already armed, defer background refresh by 135ms so 0 CPU/GPU/DWM/UI work happens during window launch!
            bool alreadyHasSnapshot = (_curtain != null && !_curtain.IsDisposed && _curtain.HasPreStagedSnapshot);
            ScheduleBackgroundPreStage(alreadyHasSnapshot ? 135 : 0);
        }

        private void ScheduleBackgroundPreStage(int delayMs)
        {
            if (_disposed || !_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive)
                return;

            int schedGen = Interlocked.Increment(ref _preStageScheduleGen);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (delayMs > 0)
                    Thread.Sleep(delayMs);
                if (_disposed || schedGen != Volatile.Read(ref _preStageScheduleGen))
                    return;

                if (Interlocked.CompareExchange(ref _bgPreStageInFlight, 1, 0) != 0)
                    return;

                try
                {
                    while (!_disposed)
                    {
                        int activeGen = Volatile.Read(ref _preStageScheduleGen);
                        if (!_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive || _prePoppedCurtainActive)
                            return;
                        if (Native.HasAnyVisibleMainAntigravityWindow())
                            return;

                        Rectangle capRect = _cachedPreStageWorkRect;
                        if (capRect.Width <= 4 || capRect.Height <= 4)
                        {
                            try { capRect = GetTargetDesktopWorkArea(IntPtr.Zero); }
                            catch { return; }
                        }
                        if (capRect.Width <= 4 || capRect.Height <= 4)
                            return;

                        IntPtr bgDc, bgBmp, bgOld;
                        if (!Native.CaptureScreenRegionOffThread(capRect, out bgDc, out bgBmp, out bgOld))
                            return;

                        // Abort & discard immediately if Antigravity started emerging or a menu popped up DURING the 40ms off-thread BitBlt!
                        if (_disposed || !_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive ||
                            _prePoppedCurtainActive || Native.HasAnyVisibleMainAntigravityWindow())
                        {
                            Native.FreeGdiBitmapDc(bgDc, bgBmp, bgOld);
                            return;
                        }

                        IntPtr handoffDc = bgDc, handoffBmp = bgBmp, handoffOld = bgOld;
                        Rectangle handoffRect = capRect;
                        bool marshaled = TryBeginInvoke(() =>
                        {
                            if (_disposed || !_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive || _prePoppedCurtainActive)
                            {
                                Native.FreeGdiBitmapDc(handoffDc, handoffBmp, handoffOld);
                                return;
                            }
                            PruneDeadWarmDesktopHwnds();
                            if (_warmDesktopHwnds.Count > 0)
                            {
                                Native.FreeGdiBitmapDc(handoffDc, handoffBmp, handoffOld);
                                SyncPreStageArmState(scheduleBaselineCapture: false);
                                return;
                            }
                            if (_curtain == null || _curtain.IsDisposed)
                                _curtain = new SwitchCurtainForm();
                            if (_curtain.IsNativeVisible)
                            {
                                Native.FreeGdiBitmapDc(handoffDc, handoffBmp, handoffOld);
                                return;
                            }
                            IntPtr fg = Native.GetForegroundWindow();
                            if (IsShellFlyoutOrMenuWindow(fg) || HasVisiblePopupOrFlyoutWindow() || Native.HasAnyVisibleMainAntigravityWindow())
                            {
                                Native.FreeGdiBitmapDc(handoffDc, handoffBmp, handoffOld);
                                return;
                            }
                            _cachedPreStageWorkRect = handoffRect;
                            _curtain.CommitPreStagedBuffer(handoffRect, handoffDc, handoffBmp, handoffOld);
                        });
                        if (!marshaled)
                        {
                            Native.FreeGdiBitmapDc(handoffDc, handoffBmp, handoffOld);
                            return;
                        }

                        if (activeGen == Volatile.Read(ref _preStageScheduleGen))
                            break;
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _bgPreStageInFlight, 0);
                }
            });
        }

        private void SyncPreStageArmState(bool scheduleBaselineCapture)
        {
            PruneDeadWarmDesktopHwnds();
            bool shouldArm = !_disposed && !_sidebarOpen && !_isBusy && !_desktopShieldActive && (_warmDesktopHwnds.Count == 0);
            _desktopColdPreStageArmed = shouldArm;
            if (!shouldArm)
            {
                Interlocked.Increment(ref _preStageScheduleGen);
                _prePoppedCurtainActive = false;
                _prePoppedCurtainGen = 0;
                if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
                if (!_desktopShieldActive && !_isBusy && !_isSwitchingProject &&
                    _curtain != null && !_curtain.IsDisposed && (_curtain.HasPreStagedSnapshot || _curtain.IsNativeVisible))
                {
                    _curtain.InstantHideAndFreeBuffer();
                }
            }
            else
            {
                RefreshCachedPreStageWorkRect();
                if (scheduleBaselineCapture)
                {
                    ScheduleBackgroundPreStage(210);
                }
            }
            SyncMouseHook();
        }

        // Anticipatory 0.35ms curtain lock: raises the pre-uploaded ULW_OPAQUE curtain BEFORE Electron even calls CreateWindowExW(Chrome_WidgetWin_1)!
        private bool TryPrePopCurtain(int safetyTimeoutMs)
        {
            if (_disposed || !_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive)
                return false;
            if (_curtain == null || _curtain.IsDisposed)
                return false;
            if (_prePoppedCurtainActive && _curtain.IsNativeVisible)
            {
                if (_prePopSafetyTimer != null)
                {
                    _prePopSafetyTimer.Stop();
                    _prePopSafetyTimer.Interval = Math.Max(120, safetyTimeoutMs);
                    _prePopSafetyTimer.Start();
                }
                EnsureCurtainTopMost();
                return true;
            }
            if (!_curtain.HasPreStagedSnapshot)
                return false;

            int nextGen = Interlocked.Increment(ref _curtainOwnerGen);
            Rectangle shownR;
            if (_curtain.TryShowPreStagedFast(out shownR))
            {
                _prePoppedCurtainActive = true;
                _prePoppedCurtainGen = nextGen;
                if (_prePopSafetyTimer != null)
                {
                    _prePopSafetyTimer.Stop();
                    _prePopSafetyTimer.Interval = Math.Max(120, safetyTimeoutMs);
                    _prePopSafetyTimer.Start();
                }
                return true;
            }
            return false;
        }

        private void RetractPrePoppedCurtainKeepSnapshot()
        {
            if (!_prePoppedCurtainActive)
                return;
            int gen = _prePoppedCurtainGen;
            _prePoppedCurtainActive = false;
            _prePoppedCurtainGen = 0;
            if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
            ParkCurtainIfGenKeepPreStaged(gen);
        }

        private void ParkCurtainIfGenKeepPreStaged(int expectedGen)
        {
            if (expectedGen <= 0 || expectedGen != Volatile.Read(ref _curtainOwnerGen))
                return;
            try
            {
                if (_curtain != null && !_curtain.IsDisposed)
                    _curtain.ParkKeepPreStaged();
            }
            catch { }
        }

        private bool TryAdoptOrPopPreStagedCurtainFast(out int gen, out Rectangle shownRect)
        {
            gen = 0;
            shownRect = Rectangle.Empty;
            if (_curtain == null || _curtain.IsDisposed)
                return false;

            if (_prePoppedCurtainActive && _curtain.IsNativeVisible)
            {
                if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
                gen = _prePoppedCurtainGen;
                _prePoppedCurtainActive = false;
                _prePoppedCurtainGen = 0;
                shownRect = _curtain.ShownRect;
                EnsureCurtainTopMost();
                return shownRect.Width > 4 && shownRect.Height > 4;
            }

            _prePoppedCurtainActive = false;
            _prePoppedCurtainGen = 0;
            if (!_curtain.HasPreStagedSnapshot)
                return false;

            int nextGen = Interlocked.Increment(ref _curtainOwnerGen);
            if (_curtain.TryShowPreStagedFast(out shownRect))
            {
                if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
                gen = nextGen;
                return true;
            }
            return false;
        }

        private bool TryAdoptOrShowPreStagedCurtainWithGen(Rectangle rect, out int gen)
        {
            gen = 0;
            if (_curtain == null || _curtain.IsDisposed)
                return false;

            if (_prePoppedCurtainActive && _curtain.IsNativeVisible)
            {
                int adoptedGen = _prePoppedCurtainGen;
                _prePoppedCurtainActive = false;
                _prePoppedCurtainGen = 0;
                if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
                if (_curtain.ShownRect == rect)
                {
                    gen = adoptedGen;
                    EnsureCurtainTopMost();
                    return true;
                }
                ParkCurtainIfGenKeepPreStaged(adoptedGen);
            }

            if (!_curtain.HasPreStagedSnapshot)
                return false;
            int nextGen = Interlocked.Increment(ref _curtainOwnerGen);
            if (_curtain.TryShowPreStaged(rect, int.MaxValue))
            {
                if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
                gen = nextGen;
                return true;
            }
            return false;
        }

        private int FreezeCurtainWithGen(Rectangle rect)
        {
            bool dummyVis;
            return FreezeCurtainWithGen(rect, IntPtr.Zero, out dummyVis);
        }

        private int FreezeCurtainWithGen(Rectangle rect, IntPtr checkVisibleAfterBltHwnd, out bool wasVisibleAfterBlt)
        {
            wasVisibleAfterBlt = false;
            int gen = Interlocked.Increment(ref _curtainOwnerGen);
            try
            {
                if (rect.Width <= 4 || rect.Height <= 4) return gen;
                if (_curtain == null || _curtain.IsDisposed) _curtain = new SwitchCurtainForm();
                _curtain.FreezeRegion(rect, checkVisibleAfterBltHwnd, out wasVisibleAfterBlt);
            }
            catch { }
            return gen;
        }

        private void HideCurtainIfGen(int expectedGen, bool freeBuffer)
        {
            if (expectedGen <= 0 || expectedGen != Volatile.Read(ref _curtainOwnerGen))
                return;
            try
            {
                if (_curtain != null && !_curtain.IsDisposed)
                {
                    if (freeBuffer) _curtain.InstantHideAndFreeBuffer();
                    else _curtain.InstantHide();
                }
            }
            catch { }
            if (freeBuffer)
                Native.FreeProbeScratchBuffer();
        }

        private void EnsureCurtainTopMost()
        {
            try
            {
                if (_curtain != null && !_curtain.IsDisposed && _curtain.IsNativeVisible)
                    Native.SetWindowPos(_curtain.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            catch { }
        }

        private static void ResolveTargetDesktopPlacement(
            IntPtr targetHwnd,
            bool hasSaved,
            bool savedWasMax,
            Native.RECT savedNorm,
            out Native.RECT desktopRect,
            out bool wantMaximized)
        {
            IntPtr hMon;
            if (hasSaved && savedNorm.Right > savedNorm.Left)
            {
                var mid = new Native.POINT
                {
                    X = (savedNorm.Left + savedNorm.Right) / 2,
                    Y = (savedNorm.Top + savedNorm.Bottom) / 2
                };
                hMon = Native.MonitorFromPoint(mid, Native.MONITOR_DEFAULTTONEAREST);
            }
            else
            {
                hMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
            }

            desktopRect = (hasSaved && Native.IsCleanDesktopNormalRect(savedNorm, hMon))
                ? savedNorm
                : Native.BuildDefaultNormalRect(hMon);
            wantMaximized = (!hasSaved || savedWasMax);
        }

        private static void ApplyTargetDesktopPlacementStatic(
            IntPtr targetHwnd,
            Native.RECT desktopRect,
            bool wantMaximized,
            bool syncNormalBoundsFirst)
        {
            if (targetHwnd == IntPtr.Zero || !Native.IsWindow(targetHwnd)) return;
            try
            {
                Native.SetRoundedCorners(targetHwnd);

                int dw = Math.Max(640, desktopRect.Right - desktopRect.Left);
                int dh = Math.Max(360, desktopRect.Bottom - desktopRect.Top);

                var wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT)) };
                bool hasWp = Native.GetWindowPlacement(targetHwnd, ref wp);
                IntPtr curWinMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
                IntPtr targetMon = Native.ResolveMonitorForRect(desktopRect, curWinMon);
                bool curZoomed = Native.IsZoomed(targetHwnd);
                bool curIconic = Native.IsIconic(targetHwnd);
                bool isHidden = !Native.IsWindowVisible(targetHwnd);
                Native.RECT curVis = Native.GetVisibleRect(targetHwnd);
                bool offscreenOrWrongMon = (curVis.Left >= 24000 || curVis.Top >= 24000) ||
                                           Native.IsRectOffscreenParked(curVis, targetMon) ||
                                           (curWinMon != targetMon);
                bool normAlreadyClean = hasWp && Native.IsCleanDesktopNormalRect(wp.rcNormalPosition, targetMon);
                bool visAlreadyClean = !isHidden && !curIconic && !offscreenOrWrongMon &&
                                       (curZoomed || Native.IsCleanDesktopNormalRect(curVis, targetMon));

                if ((syncNormalBoundsFirst && (!normAlreadyClean || !visAlreadyClean)) || offscreenOrWrongMon)
                {
                    // Push normal desktop bounds on targetMon first (essential both to purge Electron's cached narrow bounds
                    // AND to un-park from (32000,32000) back onto targetMon before SW_SHOWMAXIMIZED runs!)
                    if ((curZoomed || curIconic) && hasWp)
                    {
                        wp.flags = 0;
                        wp.rcNormalPosition = desktopRect;
                        wp.showCmd = Native.SW_SHOWNORMAL;
                        Native.SetWindowPlacement(targetHwnd, ref wp);
                    }
                    uint preFlags = Native.SWP_NOACTIVATE | ((!wantMaximized && !Native.IsWindowVisible(targetHwnd)) ? Native.SWP_SHOWWINDOW : 0);
                    Native.SetWindowPos(targetHwnd, Native.HWND_NOTOPMOST, desktopRect.Left, desktopRect.Top, dw, dh, preFlags);
                    hasWp = Native.GetWindowPlacement(targetHwnd, ref wp);
                }

                if (hasWp && (!normAlreadyClean || (wantMaximized != Native.IsZoomed(targetHwnd)) || Native.IsIconic(targetHwnd) || !Native.IsWindowVisible(targetHwnd) || offscreenOrWrongMon))
                {
                    wp.flags = 0;
                    wp.rcNormalPosition = desktopRect;
                    wp.showCmd = wantMaximized ? Native.SW_SHOWMAXIMIZED : Native.SW_SHOWNORMAL;
                    Native.SetWindowPlacement(targetHwnd, ref wp);
                }

                uint showIfHidden = !Native.IsWindowVisible(targetHwnd) ? Native.SWP_SHOWWINDOW : 0;
                if (!wantMaximized && (!normAlreadyClean || !visAlreadyClean || curZoomed || showIfHidden != 0))
                    Native.SetWindowPos(targetHwnd, Native.HWND_NOTOPMOST, desktopRect.Left, desktopRect.Top, dw, dh, Native.SWP_NOACTIVATE | showIfHidden);
                else
                    Native.SetWindowPos(targetHwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | showIfHidden);
            }
            catch { }
        }

        private static bool NeedsDesktopPlacementCorrectionStatic(IntPtr targetHwnd, bool wantMaximized)
        {
            return NeedsDesktopPlacementCorrectionStatic(targetHwnd, new Native.RECT(), wantMaximized);
        }

        private static bool NeedsDesktopPlacementCorrectionStatic(IntPtr targetHwnd, Native.RECT desktopRect, bool wantMaximized)
        {
            if (targetHwnd == IntPtr.Zero || !Native.IsWindow(targetHwnd)) return false;
            if (!Native.IsWindowVisible(targetHwnd)) return true;
            bool zoomed = Native.IsZoomed(targetHwnd);
            if (wantMaximized && !zoomed) return true;
            if (!wantMaximized && zoomed) return true;
            IntPtr curMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
            IntPtr targetMon = Native.ResolveMonitorForRect(desktopRect, curMon);
            Native.RECT vis = Native.GetVisibleRect(targetHwnd);
            if (vis.Left >= 24000 || vis.Top >= 24000 || Native.IsRectOffscreenParked(vis, targetMon))
                return true;
            if (wantMaximized && desktopRect.Right > desktopRect.Left && curMon != targetMon)
                return true;
            if (!zoomed && Native.IsCurrentlyDockedSidebar(targetHwnd))
                return true;
            return false;
        }

        // Zero-outline, zero-ghost, zero-black-flash cold-start pipeline for Desktop Antigravity:
        //   1. <36us QueryFullProcessImageName catches Chrome_WidgetWin_1 at EVENT_OBJECT_CREATE before ShowWindow
        //   2. If ShowWindow/SW_MAXIMIZE already started a Win11 uDWM.dll opening storyboard, aborts & evicts the detached
        //      storyboard via SWP_HIDEWINDOW + (32000,32000) + DwmFlush() BEFORE BitBlt (proven MaxChannelDiff=0 cross-process!)
        //   3. Consults window_state.json + SavedState so cold-boot pre-maximize curZoomed==false at +36ms NEVER cancels maximization!
        //   4. Reveals in 1 VSync frame once ProbeDesktopColdWindowPainted confirms main right-pane greeting/body has hydrated!
        private void StartDesktopColdLaunchShield(IntPtr targetHwnd, uint targetPid, bool preShownFast, int preShownGen, Rectangle preShownRect)
        {
            int myShieldGen = Interlocked.Increment(ref _desktopShieldGen);
            bool wasFromMinSidebar = (_minimizedFromSidebarHwnd == targetHwnd);
            if (wasFromMinSidebar) SetMinimizedFromSidebarHwnd(IntPtr.Zero);

            _warmDesktopHwnds.Add(targetHwnd);
            _desktopShieldActive = true;
            _desktopShieldHwnd = targetHwnd;
            _desktopShieldWatch.Restart();
            _hwnd = targetHwnd;
            if (targetPid != 0) _agyPid = targetPid;
            _desktopColdPreStageArmed = false;
            Interlocked.Increment(ref _preStageScheduleGen);
            if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
            _prePoppedCurtainActive = false;
            _prePoppedCurtainGen = 0;

            // Capture initial monitor & bounds BEFORE any off-screen park so multi-monitor placement is 100% preserved!
            IntPtr initMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
            Native.RECT initR;
            bool hasInitR = Native.GetWindowRect(targetHwnd, out initR);
            Native.RECT initVis = Native.GetVisibleRect(targetHwnd);
            bool initZoomed = Native.IsZoomed(targetHwnd);

            bool hasSaved = (_savedState != null && _savedState.HasPlacement);
            bool savedWasMax = (_savedState == null || !_savedState.HasPlacement || _savedState.WasMaximized);
            Native.RECT savedNorm = hasSaved ? _savedState.NormalRect : new Native.RECT();

            Native.RECT desktopRect;
            bool wantMaximized;
            ResolveTargetDesktopPlacement(targetHwnd, hasSaved, savedWasMax, savedNorm, out desktopRect, out wantMaximized);

            bool didRescueBadBounds = wasFromMinSidebar;
            if (!wasFromMinSidebar)
            {
                bool jsonHasMax, jsonIsMax, jsonRectClean, jsonRectPseudoMax;
                Native.RECT jsonPxRect;
                if (Native.TryReadElectronWindowStateSummary(initMon, out jsonHasMax, out jsonIsMax, out jsonPxRect, out jsonRectClean, out jsonRectPseudoMax))
                {
                    if (jsonHasMax && jsonIsMax)
                    {
                        wantMaximized = true;
                        if (jsonRectClean) desktopRect = jsonPxRect;
                        else if (jsonRectPseudoMax) didRescueBadBounds = true;
                    }
                    else if (jsonHasMax && !jsonIsMax)
                    {
                        if (jsonRectClean)
                        {
                            wantMaximized = false;
                            desktopRect = jsonPxRect;
                        }
                        else
                        {
                            didRescueBadBounds = true;
                            if (jsonRectPseudoMax) wantMaximized = true;
                        }
                    }
                }
            }

            Rectangle curtainRect = GetWorkAreaForRect(desktopRect, targetHwnd);
            _cachedPreStageWorkRect = curtainRect;

            bool alreadyVis = Native.IsWindowVisible(targetHwnd);
            int parkedByUsState = 0; // 1 while hidden/parked by us before worker thread restores it
            int cloakedState = 0; // 1 while LWA_ALPHA=0 is active (mutated on worker thread + Interlocked)
            int addedLayeredState = 0; // 1 if we added WS_EX_LAYERED
            int myCurtainGen = 0;

            IntPtr targetDesktopMon = Native.ResolveMonitorForRect(desktopRect, initMon);

            // FAST PATH (~0.35ms or ALREADY ON SCREEN at t = -100ms via Layer 2 anticipatory pre-pop!):
            bool usedPreStaged = false;
            if (preShownFast && preShownGen > 0)
            {
                if (preShownRect == curtainRect && _curtain != null && !_curtain.IsDisposed && _curtain.IsNativeVisible)
                {
                    usedPreStaged = true;
                    myCurtainGen = preShownGen;
                }
                else
                {
                    ParkCurtainIfGenKeepPreStaged(preShownGen);
                }
            }
            if (!usedPreStaged)
            {
                usedPreStaged = TryAdoptOrShowPreStagedCurtainWithGen(curtainRect, out myCurtainGen);
            }

            if (usedPreStaged)
            {
                try
                {
                    Native.SetDwmTransitionsDisabled(targetHwnd, true);
                    Native.SuppressWindowBorder(targetHwnd);
                    EnsureCurtainTopMost();
                    if (initMon != targetDesktopMon && alreadyVis)
                    {
                        Native.SetWindowPos(targetHwnd, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                        Interlocked.Exchange(ref parkedByUsState, 1);
                    }
                }
                catch { }
            }
            else if (!alreadyVis)
            {
                bool racedDuringBitBlt;
                myCurtainGen = FreezeCurtainWithGen(curtainRect, targetHwnd, out racedDuringBitBlt);
                try
                {
                    if (racedDuringBitBlt)
                    {
                        Native.SetDwmTransitionsDisabled(targetHwnd, true);
                        Native.SuppressWindowBorder(targetHwnd);
                        Native.SetWindowPos(targetHwnd, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                        Interlocked.Exchange(ref parkedByUsState, 1);
                        alreadyVis = true;
                        if (_curtain != null && !_curtain.IsDisposed)
                            _curtain.InstantHide();
                        Native.DwmFlush();
                        if (_curtain != null && !_curtain.IsDisposed)
                            _curtain.FreezeRegion(curtainRect);
                    }
                    else
                    {
                        if (Native.IsWindowVisible(targetHwnd))
                            alreadyVis = true;
                        Native.SetDwmTransitionsDisabled(targetHwnd, true);
                        Native.SuppressWindowBorder(targetHwnd);
                    }
                }
                catch { }
            }
            else
            {
                try
                {
                    Native.SetDwmTransitionsDisabled(targetHwnd, true);
                    Native.SuppressWindowBorder(targetHwnd);
                    Native.SetWindowPos(targetHwnd, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                    Interlocked.Exchange(ref parkedByUsState, 1);
                    Native.DwmFlush();
                }
                catch { }
                myCurtainGen = FreezeCurtainWithGen(curtainRect);
            }

            bool needCrossMonitorCloak = !usedPreStaged || (initMon != targetDesktopMon);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (_disposed || myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy || !Native.IsWindow(targetHwnd))
                        return;

                    // Configure targetHwnd off the UI thread while opaque HWND_TOPMOST _curtain is ALREADY locked over rcWork!
                    // When usedPreStaged && same monitor, skip WS_EX_LAYERED toggle completely (zero WM_STYLECHANGING stall, zero DirectComposition surface rebuild)!
                    try
                    {
                        Native.SetDwmTransitionsDisabled(targetHwnd, true);
                        Native.SuppressWindowBorder(targetHwnd);
                        if (needCrossMonitorCloak)
                        {
                            int origEx = Native.GetWindowLong(targetHwnd, Native.GWL_EXSTYLE);
                            if ((origEx & Native.WS_EX_LAYERED) == 0)
                            {
                                Native.SetWindowLong(targetHwnd, Native.GWL_EXSTYLE, origEx | Native.WS_EX_LAYERED);
                                Interlocked.Exchange(ref addedLayeredState, 1);
                            }
                            Native.SetLayeredWindowAttributes(targetHwnd, 0, 0, Native.LWA_ALPHA);
                            Interlocked.Exchange(ref cloakedState, 1);
                            _activeShieldAddedLayered = (Volatile.Read(ref addedLayeredState) != 0);
                            _activeShieldCloakedHwnd = targetHwnd;
                        }

                        if (Volatile.Read(ref parkedByUsState) != 0 && Native.IsWindow(targetHwnd))
                        {
                            if (initZoomed || wantMaximized)
                            {
                                ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized: true, syncNormalBoundsFirst: true);
                            }
                            else if (hasInitR && Native.IsCleanDesktopNormalRect(initVis, initMon))
                            {
                                int iw = Math.Max(640, initR.Right - initR.Left);
                                int ih = Math.Max(360, initR.Bottom - initR.Top);
                                Native.SetWindowPos(targetHwnd, Native.HWND_NOTOPMOST, initR.Left, initR.Top, iw, ih, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                            }
                            else
                            {
                                didRescueBadBounds = true;
                                int dw = Math.Max(640, desktopRect.Right - desktopRect.Left);
                                int dh = Math.Max(360, desktopRect.Bottom - desktopRect.Top);
                                Native.SetWindowPos(targetHwnd, Native.HWND_NOTOPMOST, desktopRect.Left, desktopRect.Top, dw, dh, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                            }
                            Interlocked.Exchange(ref parkedByUsState, 0);
                            SafeBeginInvoke(EnsureCurtainTopMost);
                        }
                        else if (!alreadyVis && !Native.IsWindowVisible(targetHwnd) && hasInitR && !Native.IsCleanDesktopNormalRect(initR, initMon))
                        {
                            didRescueBadBounds = true;
                            int dw = Math.Max(640, desktopRect.Right - desktopRect.Left);
                            int dh = Math.Max(360, desktopRect.Bottom - desktopRect.Top);
                            Native.SetWindowPos(targetHwnd, IntPtr.Zero, desktopRect.Left, desktopRect.Top, dw, dh, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
                        }
                    }
                    catch { }

                    var visSw = Stopwatch.StartNew();
                    bool becameVis = alreadyVis;
                    while (!becameVis && visSw.ElapsedMilliseconds < 3600 && !_disposed)
                    {
                        if (myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy) return;
                        if (!Native.IsWindow(targetHwnd)) break;
                        if (Native.IsWindowVisible(targetHwnd))
                        {
                            becameVis = true;
                            break;
                        }
                        Thread.Sleep(3);
                    }

                    if (!Native.IsWindow(targetHwnd) || !becameVis || _disposed ||
                        myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy)
                    {
                        return;
                    }

                    // Wait up to 125ms off the UI thread for Electron's createWindow() (4x WebContentsView + win.maximize()) to complete
                    // so we NEVER block our UI message pump on cross-process SetWindowPos while Electron's constructor is busy!
                    var settleMaxSw = Stopwatch.StartNew();
                    while (settleMaxSw.ElapsedMilliseconds < 125 && !_disposed)
                    {
                        if (myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy || !Native.IsWindow(targetHwnd))
                            return;
                        if (wantMaximized && Native.IsZoomed(targetHwnd))
                            break;
                        if (!wantMaximized && settleMaxSw.ElapsedMilliseconds >= 28)
                            break;
                        Thread.Sleep(3);
                    }

                    if (!Native.IsWindow(targetHwnd) || _disposed ||
                        myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy)
                    {
                        return;
                    }

                    try
                    {
                        IntPtr curMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
                        IntPtr targetMon = Native.ResolveMonitorForRect(desktopRect, curMon);
                        bool curZoomed = Native.IsZoomed(targetHwnd);
                        bool curIconic = Native.IsIconic(targetHwnd);
                        Native.RECT curVis = Native.GetVisibleRect(targetHwnd);
                        bool curOffscreen = (curVis.Left >= 24000 || curVis.Top >= 24000) || Native.IsRectOffscreenParked(curVis, targetMon);
                        var curWp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT)) };
                        bool hasWp = Native.GetWindowPlacement(targetHwnd, ref curWp);

                        if (curZoomed)
                        {
                            wantMaximized = true;
                            if (!didRescueBadBounds && !wasFromMinSidebar && !curOffscreen && hasWp && Native.IsCleanDesktopNormalRect(curWp.rcNormalPosition, curMon))
                                desktopRect = curWp.rcNormalPosition;
                        }
                        else if (!wantMaximized && !didRescueBadBounds && !wasFromMinSidebar && !curIconic && !curOffscreen &&
                                 Native.IsCleanDesktopNormalRect(curVis, curMon))
                        {
                            // Preserve user's genuine unmaximized / Win+Right 50% snap desktop placement,
                            // while NEVER letting cold-boot pre-maximize curZoomed==false cancel wantMaximized==true!
                            Native.RECT curFull;
                            if (hasWp && Native.IsCleanDesktopNormalRect(curWp.rcNormalPosition, curMon))
                                desktopRect = curWp.rcNormalPosition;
                            else if (Native.GetWindowRect(targetHwnd, out curFull) && Native.IsCleanDesktopNormalRect(curFull, curMon))
                                desktopRect = curFull;
                            else
                                desktopRect = curVis;
                        }
                        else
                        {
                            didRescueBadBounds = true;
                        }

                        ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: true);
                        Native.SetWindowBorderColor(targetHwnd, null);
                        Native.SafeUncloakAndRestoreWindow(targetHwnd, stripLayered: Interlocked.Exchange(ref addedLayeredState, 0) != 0, restoreDwmTransitions: false);
                        Interlocked.Exchange(ref cloakedState, 0);
                        if (_activeShieldCloakedHwnd == targetHwnd) _activeShieldCloakedHwnd = IntPtr.Zero;
                        SafeBeginInvoke(EnsureCurtainTopMost);
                    }
                    catch { }

                    if (_disposed || myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy || !Native.IsWindow(targetHwnd))
                        return;

                    if (Volatile.Read(ref cloakedState) != 0)
                    {
                        Native.SafeUncloakAndRestoreWindow(targetHwnd, stripLayered: Interlocked.Exchange(ref addedLayeredState, 0) != 0, restoreDwmTransitions: false);
                        Interlocked.Exchange(ref cloakedState, 0);
                        if (_activeShieldCloakedHwnd == targetHwnd) _activeShieldCloakedHwnd = IntPtr.Zero;
                    }

                    var paintSw = Stopwatch.StartNew();
                    var iterSw = new Stopwatch();
                    long toolbarMountedAtMs = 0;
                    long composerMountedAtMs = 0;
                    while (paintSw.ElapsedMilliseconds < 5200 && !_disposed)
                    {
                        if (myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy) return;
                        if (!Native.IsWindow(targetHwnd)) break;

                        if (NeedsDesktopPlacementCorrectionStatic(targetHwnd, desktopRect, wantMaximized))
                        {
                            didRescueBadBounds = true;
                            ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: false);
                            SafeBeginInvoke(EnsureCurtainTopMost);
                            toolbarMountedAtMs = 0;
                            composerMountedAtMs = 0;
                            Thread.Sleep(20);
                            continue;
                        }

                        long pElapsed = paintSw.ElapsedMilliseconds;
                        if (pElapsed >= 12)
                        {
                            iterSw.Restart();
                            bool painted = Native.ProbeDesktopColdWindowPainted(targetHwnd, ref toolbarMountedAtMs, ref composerMountedAtMs, pElapsed, false);
                            iterSw.Stop();
                            if (painted)
                            {
                                break;
                            }
                            int remainSleep = Math.Max(4, 20 - (int)iterSw.ElapsedMilliseconds);
                            Thread.Sleep(remainSleep);
                        }
                        else
                        {
                            Thread.Sleep(6);
                        }
                    }
                }
                catch { }
                finally
                {
                    bool invoked = TryBeginInvoke(() =>
                    {
                        bool stillOwner = (myShieldGen == Volatile.Read(ref _desktopShieldGen)) && !_sidebarOpen && !_isBusy;
                        try
                        {
                            bool hadCloak = Interlocked.Exchange(ref cloakedState, 0) != 0;
                            bool hadLay = Interlocked.Exchange(ref addedLayeredState, 0) != 0;
                            bool wasParkedByUs = Interlocked.Exchange(ref parkedByUsState, 0) != 0;
                            if (_activeShieldCloakedHwnd == targetHwnd) _activeShieldCloakedHwnd = IntPtr.Zero;
                            if (Native.IsWindow(targetHwnd))
                            {
                                if (hadCloak || hadLay)
                                    Native.SafeUncloakAndRestoreWindow(targetHwnd, stripLayered: hadLay, restoreDwmTransitions: false);
                                // Never forcibly pop open an intentionally hidden show:false window that never became visible unless WE parked/hid it!
                                if (stillOwner && (Native.IsWindowVisible(targetHwnd) || wasParkedByUs) &&
                                    NeedsDesktopPlacementCorrectionStatic(targetHwnd, desktopRect, wantMaximized))
                                {
                                    didRescueBadBounds = true;
                                    ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: false);
                                }
                                if (stillOwner)
                                {
                                    Native.SetWindowBorderColor(targetHwnd, null);

                                    // Activate & bring targetHwnd to top of normal Z-order BEHIND opaque HWND_TOPMOST _curtain BEFORE lifting _curtain
                                    // so reveal never blinks 1 unfocused/lower-Z frame!
                                    if (!_disposed && Native.IsWindowVisible(targetHwnd) && !Native.IsIconic(targetHwnd))
                                    {
                                        Native.ForceFocus(targetHwnd);
                                        EnsureCurtainTopMost();
                                        Native.DwmFlush();
                                    }
                                    if (Native.IsWindowVisible(targetHwnd))
                                        Native.SetDwmTransitionsDisabled(targetHwnd, false);
                                }
                            }
                        }
                        catch { }
                        finally
                        {
                            HideCurtainIfGen(myCurtainGen, freeBuffer: true);
                            Interlocked.Exchange(ref Native.PerfTelemetry.LastDesktopColdShieldTicks, _desktopShieldWatch.ElapsedTicks);
                            if (myShieldGen == Volatile.Read(ref _desktopShieldGen))
                            {
                                _desktopShieldHwnd = IntPtr.Zero;
                                _desktopShieldActive = false;
                            }
                            if (!Native.IsWindow(targetHwnd) || !Native.IsWindowVisible(targetHwnd) || Native.IsIconic(targetHwnd))
                                _warmDesktopHwnds.Remove(targetHwnd);
                            SyncPreStageArmState(scheduleBaselineCapture: _warmDesktopHwnds.Count == 0);
                        }

                        if (stillOwner && !_disposed && Native.IsWindow(targetHwnd) && Native.IsWindowVisible(targetHwnd) && !Native.IsIconic(targetHwnd))
                        {
                            _hwnd = targetHwnd;
                            if (targetPid != 0) _agyPid = targetPid;
                            if (_savedState != null)
                            {
                                Native.CaptureNormalPlacementIfNotSidebar(targetHwnd, _savedState);
                                Native.SaveStateAsync(_savedState);
                            }
                            if (Native.GetForegroundWindow() != targetHwnd)
                                Native.ForceFocus(targetHwnd);
                            RefreshMouseBypassFlags(Native.GetForegroundWindow());
                            ScheduleHealElectronWindowState(forceResetMax: didRescueBadBounds, delay1Ms: 220, delay2Ms: 620, delay3Ms: 1180);
                        }
                    });
                    if (!invoked)
                    {
                        bool hadCloak = Interlocked.Exchange(ref cloakedState, 0) != 0;
                        bool hadLay = Interlocked.Exchange(ref addedLayeredState, 0) != 0;
                        bool wasParkedByUs = Interlocked.Exchange(ref parkedByUsState, 0) != 0;
                        if (_activeShieldCloakedHwnd == targetHwnd) _activeShieldCloakedHwnd = IntPtr.Zero;
                        if (myShieldGen == Volatile.Read(ref _desktopShieldGen))
                        {
                            _desktopShieldHwnd = IntPtr.Zero;
                            _desktopShieldActive = false;
                        }
                        if (Native.IsWindow(targetHwnd))
                        {
                            if (wasParkedByUs && !Native.IsWindowVisible(targetHwnd))
                                ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: false);
                            if (hadCloak || hadLay)
                                Native.SafeUncloakAndRestoreWindow(targetHwnd, stripLayered: hadLay, restoreDwmTransitions: Native.IsWindowVisible(targetHwnd));
                            else if (Native.IsWindowVisible(targetHwnd))
                                Native.SetDwmTransitionsDisabled(targetHwnd, false);
                        }
                        Native.FreeProbeScratchBuffer();
                    }
                }
            });
        }

        // Shields warm taskbar / tray / shortcut un-minimize of a window previously minimized/hidden from narrow sidebar mode,
        // hiding both Electron's tray narrow-bounds restore and Chromium's 1074px -> 3072px swapchain reallocation frame!
        private void StartDesktopWarmRestoreShield(IntPtr targetHwnd, uint targetPid)
        {
            int myShieldGen = Interlocked.Increment(ref _desktopShieldGen);
            if (_minimizedFromSidebarHwnd == targetHwnd)
                SetMinimizedFromSidebarHwnd(IntPtr.Zero);

            _warmDesktopHwnds.Add(targetHwnd);
            _desktopShieldActive = true;
            _desktopShieldHwnd = targetHwnd;
            _desktopShieldWatch.Restart();
            _hwnd = targetHwnd;
            if (targetPid != 0) _agyPid = targetPid;

            bool hasSaved = (_savedState != null && _savedState.HasPlacement);
            bool savedWasMax = (_savedState == null || !_savedState.HasPlacement || _savedState.WasMaximized);
            Native.RECT savedNorm = hasSaved ? _savedState.NormalRect : new Native.RECT();
            Native.RECT desktopRect;
            bool wantMaximized;
            ResolveTargetDesktopPlacement(targetHwnd, hasSaved, savedWasMax, savedNorm, out desktopRect, out wantMaximized);
            Rectangle curtainRect = GetWorkAreaForRect(desktopRect, targetHwnd);
            _cachedPreStageWorkRect = curtainRect;
            _desktopColdPreStageArmed = false;
            Interlocked.Increment(ref _preStageScheduleGen);
            if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();

            int myCurtainGen = 0;
            try
            {
                bool usedPreStaged = TryAdoptOrShowPreStagedCurtainWithGen(curtainRect, out myCurtainGen);
                Native.SetDwmTransitionsDisabled(targetHwnd, true);
                Native.SetWindowBorderColor(targetHwnd, null);

                if (usedPreStaged)
                {
                    ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: true);
                    EnsureCurtainTopMost();
                }
                else
                {
                    bool alreadyUnminVis = Native.IsWindowVisible(targetHwnd) && !Native.IsIconic(targetHwnd);
                    bool alreadyOffscreenParked = alreadyUnminVis && Native.IsWindowParkedOffscreen(targetHwnd);
                    bool tempCloaked = false;
                    bool tempAddedLayered = false;
                    try
                    {
                        // Evict via SWP_HIDEWINDOW + (32000,32000) BEFORE SetWindowLong ONLY if window was actually on-screen (skip when already hot-parked at 32000,32000!)
                        if (alreadyUnminVis && !alreadyOffscreenParked)
                        {
                            Native.SetWindowPos(targetHwnd, IntPtr.Zero, 32000, 32000, 0, 0, Native.SWP_HIDEWINDOW | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                            Native.DwmFlush();
                            int origEx = Native.GetWindowLong(targetHwnd, Native.GWL_EXSTYLE);
                            tempAddedLayered = (origEx & Native.WS_EX_LAYERED) == 0;
                            if (tempAddedLayered)
                                Native.SetWindowLong(targetHwnd, Native.GWL_EXSTYLE, origEx | Native.WS_EX_LAYERED);
                            Native.SetLayeredWindowAttributes(targetHwnd, 0, 0, Native.LWA_ALPHA);
                            tempCloaked = true;
                        }

                        myCurtainGen = FreezeCurtainWithGen(curtainRect);
                        ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: true);
                    }
                    finally
                    {
                        if (tempCloaked || tempAddedLayered)
                            Native.SafeUncloakAndRestoreWindow(targetHwnd, stripLayered: tempAddedLayered, restoreDwmTransitions: false);
                    }
                    EnsureCurtainTopMost();
                }
            }
            catch { }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var paintSw = Stopwatch.StartNew();
                    var iterSw = new Stopwatch();
                    long toolbarMountedAtMs = 0;
                    long composerMountedAtMs = 0;
                    while (paintSw.ElapsedMilliseconds < 680 && !_disposed)
                    {
                        if (myShieldGen != Volatile.Read(ref _desktopShieldGen) || _sidebarOpen || _isBusy) return;
                        if (!Native.IsWindow(targetHwnd)) break;
                        if (NeedsDesktopPlacementCorrectionStatic(targetHwnd, desktopRect, wantMaximized))
                        {
                            ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: false);
                            SafeBeginInvoke(EnsureCurtainTopMost);
                            toolbarMountedAtMs = 0;
                            composerMountedAtMs = 0;
                            Thread.Sleep(20);
                            continue;
                        }
                        long pElapsed = paintSw.ElapsedMilliseconds;
                        if (pElapsed >= 24)
                        {
                            iterSw.Restart();
                            bool painted = Native.ProbeDesktopColdWindowPainted(targetHwnd, ref toolbarMountedAtMs, ref composerMountedAtMs, pElapsed, true);
                            iterSw.Stop();
                            if (painted)
                            {
                                Native.DwmFlush();
                                break;
                            }
                            Thread.Sleep(Math.Max(4, 18 - (int)iterSw.ElapsedMilliseconds));
                        }
                        else
                        {
                            Thread.Sleep(10);
                        }
                    }
                }
                catch { }
                finally
                {
                    bool invoked = TryBeginInvoke(() =>
                    {
                        bool stillOwner = (myShieldGen == Volatile.Read(ref _desktopShieldGen)) && !_sidebarOpen && !_isBusy;
                        try
                        {
                            if (stillOwner && Native.IsWindow(targetHwnd))
                            {
                                if (NeedsDesktopPlacementCorrectionStatic(targetHwnd, desktopRect, wantMaximized))
                                    ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: false);
                                Native.SetWindowBorderColor(targetHwnd, null);
                                if (!_disposed && Native.IsWindowVisible(targetHwnd) && !Native.IsIconic(targetHwnd))
                                {
                                    Native.ForceFocus(targetHwnd);
                                    EnsureCurtainTopMost();
                                    Native.DwmFlush();
                                }
                                if (Native.IsWindowVisible(targetHwnd))
                                    Native.SetDwmTransitionsDisabled(targetHwnd, false);
                            }
                        }
                        catch { }
                        finally
                        {
                            HideCurtainIfGen(myCurtainGen, freeBuffer: true);
                            Interlocked.Exchange(ref Native.PerfTelemetry.LastDesktopColdShieldTicks, _desktopShieldWatch.ElapsedTicks);
                            if (myShieldGen == Volatile.Read(ref _desktopShieldGen))
                            {
                                _desktopShieldHwnd = IntPtr.Zero;
                                _desktopShieldActive = false;
                            }
                            if (!Native.IsWindow(targetHwnd) || !Native.IsWindowVisible(targetHwnd) || Native.IsIconic(targetHwnd))
                                _warmDesktopHwnds.Remove(targetHwnd);
                            SyncPreStageArmState(scheduleBaselineCapture: _warmDesktopHwnds.Count == 0);
                        }

                        if (stillOwner && !_disposed && Native.IsWindow(targetHwnd) && Native.IsWindowVisible(targetHwnd) && !Native.IsIconic(targetHwnd))
                        {
                            if (Native.GetForegroundWindow() != targetHwnd)
                                Native.ForceFocus(targetHwnd);
                            RefreshMouseBypassFlags(Native.GetForegroundWindow());
                            ScheduleHealElectronWindowState(forceResetMax: true, delay1Ms: 220, delay2Ms: 600, delay3Ms: 1150);
                        }
                    });
                    if (!invoked)
                    {
                        if (myShieldGen == Volatile.Read(ref _desktopShieldGen))
                        {
                            _desktopShieldHwnd = IntPtr.Zero;
                            _desktopShieldActive = false;
                        }
                        if (Native.IsWindow(targetHwnd))
                        {
                            if (!Native.IsWindowVisible(targetHwnd))
                                ApplyTargetDesktopPlacementStatic(targetHwnd, desktopRect, wantMaximized, syncNormalBoundsFirst: false);
                            Native.SetDwmTransitionsDisabled(targetHwnd, false);
                        }
                        Native.FreeProbeScratchBuffer();
                    }
                }
            });
        }

        private void PruneDeadWarmDesktopHwnds()
        {
            if (_warmDesktopHwnds.Count == 0) return;
            List<IntPtr> dead = null;
            foreach (IntPtr wh in _warmDesktopHwnds)
            {
                bool activeShieldTarget = _desktopShieldActive && (wh == _desktopShieldHwnd);
                if (!Native.IsWindow(wh) || (!activeShieldTarget && (!Native.IsWindowVisible(wh) || Native.IsIconic(wh))))
                {
                    if (dead == null) dead = new List<IntPtr>(2);
                    dead.Add(wh);
                }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                    _warmDesktopHwnds.Remove(dead[i]);
            }
        }

        private void OnGlobalDesktopGuardEvent(IntPtr hWinEventHook, uint eventType, IntPtr targetHwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (_disposed || targetHwnd == IntPtr.Zero || idObject != Native.OBJID_WINDOW || idChild != 0) return;

            if (eventType == Native.EVENT_OBJECT_DESTROY)
            {
                if (_prePoppedCurtainActive)
                {
                    _guardClsBuf.Length = 0;
                    Native.GetClassName(targetHwnd, _guardClsBuf, _guardClsBuf.Capacity);
                    if (_guardClsBuf.Length == 29 && _guardClsBuf.ToString().Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase))
                        RetractPrePoppedCurtainKeepSnapshot();
                }

                bool wasTrackedMain = _warmDesktopHwnds.Remove(targetHwnd) || (targetHwnd == _hwnd) || (targetHwnd == _minimizedFromSidebarHwnd);
                if (!wasTrackedMain)
                    return;

                bool wasFromSidebar = (targetHwnd == _minimizedFromSidebarHwnd) || (_sidebarOpen && targetHwnd == _hwnd);
                if (targetHwnd == _hwnd)
                    _hwnd = IntPtr.Zero;
                if (targetHwnd == _minimizedFromSidebarHwnd)
                    SetMinimizedFromSidebarHwnd(IntPtr.Zero);
                PruneDeadWarmDesktopHwnds();
                if (_hwnd == IntPtr.Zero && _warmDesktopHwnds.Count == 0 && _minimizedFromSidebarHwnd == IntPtr.Zero)
                    _agyPid = 0;

                if (!_isBusy)
                {
                    if (_sidebarOpen && _hwnd == IntPtr.Zero)
                        LeaveSidebarWithoutSlide(restorePlacementIfMinimized: false);
                    else
                    {
                        ScheduleHealElectronWindowState(forceResetMax: wasFromSidebar, delay1Ms: 220, delay2Ms: 640, delay3Ms: 1180);
                        SyncPreStageArmState(scheduleBaselineCapture: true);
                    }
                }
                return;
            }

            if (eventType == Native.EVENT_OBJECT_HIDE)
            {
                bool maybeInteresting = (targetHwnd == _hwnd) ||
                                        (targetHwnd == _minimizedFromSidebarHwnd) ||
                                        _warmDesktopHwnds.Contains(targetHwnd) ||
                                        (_desktopColdPreStageArmed && !_prePoppedCurtainActive);
                if (!maybeInteresting)
                    return;

                if (_sidebarOpen && !_isBusy && targetHwnd == _hwnd && !Native.IsWindowVisible(targetHwnd))
                {
                    LeaveSidebarWithoutSlide(restorePlacementIfMinimized: false);
                }
                else if (!_sidebarOpen && !_isBusy && !_desktopShieldActive && !Native.IsWindowVisible(targetHwnd))
                {
                    bool wasWarm = _warmDesktopHwnds.Remove(targetHwnd);
                    if (wasWarm || targetHwnd == _hwnd || targetHwnd == _minimizedFromSidebarHwnd)
                    {
                        // Pre-disable DWM open animation while hidden in tray so future SW_SHOW never spawns a 150ms fade storyboard!
                        Native.SetDwmTransitionsDisabled(targetHwnd, true);
                        bool resetMax = (targetHwnd == _minimizedFromSidebarHwnd);
                        ScheduleHealElectronWindowState(forceResetMax: resetMax, delay1Ms: 220, delay2Ms: 640, delay3Ms: 1180);
                        SyncPreStageArmState(scheduleBaselineCapture: true);
                    }
                    else if (_desktopColdPreStageArmed && !_prePoppedCurtainActive)
                    {
                        // When user clicks "Open Antigravity" on the system-tray #32768 context menu, Win32 hides #32768
                        // BEFORE TrackPopupMenu returns the command to Electron JS -> pre-pop _curtain before BaseWindow(show:true)!
                        _guardClsBuf.Length = 0;
                        Native.GetClassName(targetHwnd, _guardClsBuf, _guardClsBuf.Capacity);
                        if (_guardClsBuf.Length == 6 && _guardClsBuf.ToString().Equals("#32768", StringComparison.Ordinal))
                        {
                            IntPtr curFg = Native.GetForegroundWindow();
                            if (curFg != IntPtr.Zero)
                            {
                                _guardClsBuf.Length = 0;
                                Native.GetClassName(curFg, _guardClsBuf, _guardClsBuf.Capacity);
                                if (_guardClsBuf.Length == 29 && _guardClsBuf.ToString().Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase))
                                {
                                    uint trayPid;
                                    Native.GetWindowThreadProcessId(curFg, out trayPid);
                                    if (trayPid != 0 && ((trayPid == _agyPid && _agyPid != 0) || Native.IsAntigravityProcessFast(trayPid)))
                                        TryPrePopCurtain(240);
                                }
                            }
                        }
                    }
                }
                return;
            }

            if (eventType == Native.EVENT_SYSTEM_FOREGROUND)
            {
                long fgEvTicks = Stopwatch.GetTimestamp();
                // Update precomputed 0-cost flags on foreground changes so WH_MOUSE_LL never runs cross-process IPC!
                RefreshMouseBypassFlags(targetHwnd);

                // While armed for cold desktop open, handle tray left-click anticipatory pre-pop AND Alt+Tab snapshot freshness!
                if (_desktopColdPreStageArmed && !_sidebarOpen && !_isBusy && !_desktopShieldActive &&
                    targetHwnd != _hwnd && targetHwnd != _minimizedFromSidebarHwnd)
                {
                    _guardClsBuf.Length = 0;
                    Native.GetClassName(targetHwnd, _guardClsBuf, _guardClsBuf.Capacity);
                    string fgCls = _guardClsBuf.ToString();
                    if (fgCls.Length == 29 && fgCls.Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase))
                    {
                        if ((Native.GetAsyncKeyState(0x02) & 0x8000) == 0 && !HasVisiblePopupOrFlyoutWindow())
                        {
                            uint trayPid;
                            Native.GetWindowThreadProcessId(targetHwnd, out trayPid);
                            if (trayPid != 0 && ((trayPid == _agyPid && _agyPid != 0) || Native.IsAntigravityProcessFast(trayPid)))
                                TryPrePopCurtain(240);
                        }
                    }
                    else if (!IsTaskbarWindowClass(fgCls) && !IsShellFlyoutOrMenuClass(fgCls))
                    {
                        uint fgSwitchPid;
                        Native.GetWindowThreadProcessId(targetHwnd, out fgSwitchPid);
                        bool isAgyFg = (fgSwitchPid != 0) && ((fgSwitchPid == _agyPid && _agyPid != 0) || Native.IsAntigravityProcessFast(fgSwitchPid));
                        if (!isAgyFg && !_prePoppedCurtainActive)
                        {
                            if (unchecked(Environment.TickCount - _lastPreStagePostTick) >= 250 &&
                                _curtain != null && !_curtain.IsDisposed)
                            {
                                _curtain.InvalidatePreStaged();
                            }
                            ScheduleBackgroundPreStage(140);
                        }
                    }
                }

                // Pure Event-Driven Focus-Lost Auto-Collapse (<0.35ms reaction vs 160-240ms polling!) + Pinned PrevFg Tracking:
                if (_sidebarOpen)
                {
                    bool insideFamily = IsFocusInsideSidebarFamily(targetHwnd);
                    if (insideFamily)
                    {
                        _hasAcquiredFocusSinceOpen = true;
                        StopFocusLostVerifyTimer();
                    }
                    else
                    {
                        if (Native.IsWindowVisible(targetHwnd) && !Native.IsIconic(targetHwnd))
                        {
                            _guardClsBuf.Length = 0;
                            Native.GetClassName(targetHwnd, _guardClsBuf, _guardClsBuf.Capacity);
                            string ec = _guardClsBuf.ToString();
                            if (!ec.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) &&
                                !ec.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) &&
                                !ec.Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase) &&
                                ec.IndexOf("XamlIsland", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                if (_savedState != null) _savedState.PrevFg = targetHwnd.ToInt64();
                            }
                        }

                        if (Native.HideOnFocusLost && !_isPinned && !_isModalUiOpen && !_isSwitchingProject && !_isBusy &&
                            (_hasAcquiredFocusSinceOpen || _openWatch.ElapsedMilliseconds > 220))
                        {
                            uint extPid;
                            Native.GetWindowThreadProcessId(targetHwnd, out extPid);
                            if (targetHwnd != IntPtr.Zero && extPid != 0 && extPid != _agyPid && extPid != _selfPid &&
                                Native.IsWindowVisible(targetHwnd))
                            {
                                StopFocusLostVerifyTimer();
                                Interlocked.Exchange(ref Native.PerfTelemetry.LastFocusLostReactionTicks, Stopwatch.GetTimestamp() - fgEvTicks);
                                CloseSidebar(restorePrevFocus: false);
                                return;
                            }
                            ArmFocusLostVerifyTimer(35);
                        }
                    }
                }
            }

            if (_sidebarOpen || _isBusy) return;

            if (_desktopShieldActive)
            {
                if (!_desktopShieldWatch.IsRunning || _desktopShieldWatch.ElapsedMilliseconds < 12000)
                {
                    if (targetHwnd == _desktopShieldHwnd)
                        EnsureCurtainTopMost();
                    return;
                }
                _desktopShieldActive = false;
            }

            // Ultra-fast <0.2us zero-allocation style & class filter (99.9% of OS events exit on line 1!)
            if (!Native.IsMainAppWindowStyle(targetHwnd))
            {
                if (_desktopColdPreStageArmed)
                {
                    if (_prePoppedCurtainActive && eventType == Native.EVENT_OBJECT_SHOW)
                    {
                        _guardClsBuf.Length = 0;
                        Native.GetClassName(targetHwnd, _guardClsBuf, _guardClsBuf.Capacity);
                        if (_guardClsBuf.Length == 6 && _guardClsBuf.ToString().Equals("#32768", StringComparison.Ordinal))
                            RetractPrePoppedCurtainKeepSnapshot();
                    }
                    else if (eventType == Native.EVENT_OBJECT_CREATE)
                    {
                        // Whenever Antigravity launches from Taskbar / Desktop / Start Menu / Search (both full cold boot AND warm-tray
                        // second-instance launcher stub!), the new Antigravity.exe creates Base_PowerMessageWindow / Chrome_WidgetWin_0 /
                        // Electron_NotifyIconHostWindow ~50-600ms BEFORE BaseWindow(show:true) -> pre-pop _curtain ahead of CreateWindowExW!
                        _guardClsBuf.Length = 0;
                        Native.GetClassName(targetHwnd, _guardClsBuf, _guardClsBuf.Capacity);
                        int cLen = _guardClsBuf.Length;
                        bool isEarlyAgyHelper = false;
                        if (cLen == 18 || cLen == 23 || cLen == 29)
                        {
                            string helperCls = _guardClsBuf.ToString();
                            isEarlyAgyHelper =
                                (cLen == 18 && helperCls.Equals("Chrome_WidgetWin_0", StringComparison.OrdinalIgnoreCase)) ||
                                (cLen == 23 && helperCls.Equals("Base_PowerMessageWindow", StringComparison.OrdinalIgnoreCase)) ||
                                (cLen == 29 && helperCls.Equals("Electron_NotifyIconHostWindow", StringComparison.OrdinalIgnoreCase));
                        }
                        if (isEarlyAgyHelper)
                        {
                            uint earlyPid;
                            Native.GetWindowThreadProcessId(targetHwnd, out earlyPid);
                            if (earlyPid != 0 && Native.IsAntigravityProcessFast(earlyPid) && (_agyPid == 0 || earlyPid != _agyPid))
                            {
                                IntPtr curFg = Native.GetForegroundWindow();
                                if (!IsShellFlyoutOrMenuWindow(curFg) && !HasVisiblePopupOrFlyoutWindow())
                                {
                                    if (!TryPrePopCurtain(1400))
                                        ScheduleBackgroundPreStage(0);
                                }
                                else
                                {
                                    // Start Menu / Search flyout is dismissing right after user clicked Antigravity -> pop as soon as it closes!
                                    ThreadPool.QueueUserWorkItem(_ =>
                                    {
                                        int[] waits = new int[] { 45, 70 };
                                        for (int wi = 0; wi < waits.Length; wi++)
                                        {
                                            Thread.Sleep(waits[wi]);
                                            if (_disposed || !_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive)
                                                return;
                                            SafeBeginInvoke(() =>
                                            {
                                                if (_disposed || !_desktopColdPreStageArmed || _sidebarOpen || _isBusy || _desktopShieldActive)
                                                    return;
                                                if (!IsShellFlyoutOrMenuWindow(Native.GetForegroundWindow()) && !HasVisiblePopupOrFlyoutWindow())
                                                {
                                                    if (!TryPrePopCurtain(1350))
                                                        ScheduleBackgroundPreStage(0);
                                                }
                                            });
                                        }
                                    });
                                }
                            }
                        }
                    }
                }
                return;
            }

            _guardClsBuf.Length = 0;
            Native.GetClassName(targetHwnd, _guardClsBuf, _guardClsBuf.Capacity);
            if (_guardClsBuf.Length != 18 || !_guardClsBuf.ToString().Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase))
                return;

            uint gPid;
            Native.GetWindowThreadProcessId(targetHwnd, out gPid);
            if (gPid == 0) return;
            // Always verify via <36us QueryFullProcessImageName on EVENT_OBJECT_CREATE or unknown PID so OS PID recycling can NEVER cause false positives or false negatives!
            if (eventType == Native.EVENT_OBJECT_CREATE || gPid != _agyPid || _hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd))
            {
                if (!Native.IsAntigravityProcessFast(gPid))
                    return;
            }

            PruneDeadWarmDesktopHwnds();
            if (eventType == Native.EVENT_OBJECT_CREATE)
            {
                // Guard against Win32 16-bit HWND index recycling
                _warmDesktopHwnds.Remove(targetHwnd);
                if (targetHwnd == _minimizedFromSidebarHwnd)
                    SetMinimizedFromSidebarHwnd(IntPtr.Zero);
            }

            // Path 1: Cold-starting Desktop Antigravity window (or Tray-hidden window re-showing after EVENT_OBJECT_HIDE)
            if ((eventType == Native.EVENT_OBJECT_CREATE || eventType == Native.EVENT_OBJECT_SHOW) &&
                !_warmDesktopHwnds.Contains(targetHwnd) &&
                targetHwnd != _minimizedFromSidebarHwnd)
            {
                // FIRST-LINE <0.35ms CURTAIN POP: adopt pre-popped curtain OR pop pre-staged ULW_OPAQUE surface BEFORE EnumWindows / disk JSON read!
                int fastGen = 0;
                Rectangle fastRect = Rectangle.Empty;
                bool fastShown = (_warmDesktopHwnds.Count == 0) && TryAdoptOrPopPreStagedCurtainFast(out fastGen, out fastRect);

                if (!Native.HasOtherVisibleMainAntigravityWindow(targetHwnd))
                {
                    bool alreadyHydratedDesktop = false;
                    if (eventType == Native.EVENT_OBJECT_SHOW &&
                        Native.IsWindowVisible(targetHwnd) &&
                        !Native.IsIconic(targetHwnd) &&
                        !Native.IsCurrentlyDockedSidebar(targetHwnd) &&
                        Native.GetTitle(targetHwnd).Length > 0)
                    {
                        long dummyTb = 1;
                        alreadyHydratedDesktop = Native.ProbeDesktopColdWindowPainted(targetHwnd, ref dummyTb, 600);
                        if (alreadyHydratedDesktop)
                            Native.FreeProbeScratchBuffer();
                    }

                    if (!alreadyHydratedDesktop)
                    {
                        StartDesktopColdLaunchShield(targetHwnd, gPid, fastShown, fastGen, fastRect);
                        return;
                    }
                }

                if (fastShown)
                    ParkCurtainIfGenKeepPreStaged(fastGen);
            }

            // Path 2: Warm taskbar / tray / shortcut un-minimize of the specific HWND previously minimized/hidden from narrow sidebar mode
            // Requires EVENT_SYSTEM_MINIMIZEEND or (!IsIconic && IsWindowVisible) so right-clicking a minimized taskbar button NEVER pops it open!
            if (targetHwnd == _minimizedFromSidebarHwnd &&
                Native.IsWindowVisible(targetHwnd) &&
                (eventType == Native.EVENT_SYSTEM_MINIMIZEEND ||
                 ((eventType == Native.EVENT_OBJECT_SHOW || eventType == Native.EVENT_SYSTEM_FOREGROUND) && !Native.IsIconic(targetHwnd))))
            {
                StartDesktopWarmRestoreShield(targetHwnd, gPid);
                return;
            }

            // Ignore pre-show EVENT_OBJECT_CREATE for secondary windows while a warm desktop window is already visible,
            // except pre-correcting any narrow sidebar bounds while still Vis==0!
            if (eventType == Native.EVENT_OBJECT_CREATE && !Native.IsWindowVisible(targetHwnd))
            {
                Native.RECT secR;
                IntPtr secMon = Native.MonitorFromWindow(targetHwnd, Native.MONITOR_DEFAULTTONEAREST);
                if (Native.GetWindowRect(targetHwnd, out secR) && Native.IsRectSidebarShaped(secR, secMon))
                {
                    Native.RECT cleanDef = Native.BuildDefaultNormalRect(secMon);
                    Native.SetWindowPos(targetHwnd, IntPtr.Zero, cleanDef.Left, cleanDef.Top, cleanDef.Right - cleanDef.Left, cleanDef.Bottom - cleanDef.Top, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
                }
                return;
            }

            if (!Native.IsWindowVisible(targetHwnd) || Native.IsIconic(targetHwnd) || Native.IsWindowParkedOffscreen(targetHwnd))
                return;

            _warmDesktopHwnds.Add(targetHwnd);
            if (targetHwnd == _minimizedFromSidebarHwnd)
                SetMinimizedFromSidebarHwnd(IntPtr.Zero);
            SyncPreStageArmState(scheduleBaselineCapture: false);
            _hwnd = targetHwnd;
            _agyPid = gPid;
            RefreshMouseBypassFlags(Native.GetForegroundWindow());

            RescueDesktopWindowIfNeeded(targetHwnd);
            Native.SetDwmTransitionsDisabled(targetHwnd, false);

            // Live-sync user's custom desktop placement (e.g. Restore Down / resize / Win+Right 50% snap) so SavedState is never stale!
            if (_savedState != null && eventType == Native.EVENT_SYSTEM_FOREGROUND && !Native.IsCurrentlyDockedSidebar(targetHwnd))
            {
                bool prevMax = _savedState.WasMaximized;
                Native.RECT prevNorm = _savedState.NormalRect;
                Native.CaptureNormalPlacementIfNotSidebar(targetHwnd, _savedState);
                if (_savedState.WasMaximized != prevMax ||
                    _savedState.NormalRect.Left != prevNorm.Left ||
                    _savedState.NormalRect.Top != prevNorm.Top ||
                    _savedState.NormalRect.Right != prevNorm.Right ||
                    _savedState.NormalRect.Bottom != prevNorm.Bottom)
                {
                    Native.SaveStateAsync(_savedState);
                }
            }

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

        private void UpdateMouseThunkArmFlag()
        {
            IntPtr dataPtr = _mouseThunkData;
            if (dataPtr == IntPtr.Zero) return;
            byte armed = (!_sidebarOpen && _desktopColdPreStageArmed && !_bypassMouseForGame && !_isCapturingHotkey) ? (byte)1 : (byte)0;
            Marshal.WriteByte(dataPtr, 0, armed);
        }

        // Builds an immutable PAGE_EXECUTE_READ 89-byte x64 native fast-bypass thunk for WH_MOUSE_LL:
        // Filters out 1000Hz WM_MOUSEMOVE (0x0200) and disarmed clicks in ~20ns straight to CallNextHookEx WITHOUT entering the CLR or GC!
        private IntPtr EnsureMouseNativeThunk(Native.LowLevelMouseProc managedProc)
        {
            if (IntPtr.Size != 8) return IntPtr.Zero;
            if (_mouseThunkCode != IntPtr.Zero && _mouseThunkData != IntPtr.Zero)
            {
                UpdateMouseThunkArmFlag();
                return _mouseThunkCode;
            }

            try
            {
                IntPtr hUser32 = Native.GetModuleHandle("user32.dll");
                IntPtr pCallNext = (hUser32 != IntPtr.Zero) ? Native.GetProcAddress(hUser32, "CallNextHookEx") : IntPtr.Zero;
                if (pCallNext == IntPtr.Zero) return IntPtr.Zero;

                IntPtr pManaged = Marshal.GetFunctionPointerForDelegate(managedProc);
                if (_mouseThunkData == IntPtr.Zero)
                {
                    _mouseThunkData = Marshal.AllocHGlobal(16);
                    Marshal.WriteByte(_mouseThunkData, 0, 0);
                    Marshal.WriteIntPtr(_mouseThunkData, 8, IntPtr.Zero);
                }
                UpdateMouseThunkArmFlag();

                IntPtr mem = Native.VirtualAlloc(IntPtr.Zero, (UIntPtr)4096, 0x3000 /*MEM_COMMIT|MEM_RESERVE*/, 0x04 /*PAGE_READWRITE*/);
                if (mem == IntPtr.Zero) return IntPtr.Zero;

                var code = new List<byte>(128);
                // Entry: ECX=nCode, RDX=wParam, R8=lParam
                // test ecx, ecx; jl .next
                code.AddRange(new byte[] { 0x85, 0xC9, 0x7C }); int jNext1 = code.Count; code.Add(0);
                // cmp edx, 0x020B (WM_XBUTTONDOWN); je .managed
                code.AddRange(new byte[] { 0x81, 0xFA, 0x0B, 0x02, 0x00, 0x00, 0x74 }); int jMan1 = code.Count; code.Add(0);
                // cmp edx, 0x020C (WM_XBUTTONUP); je .managed
                code.AddRange(new byte[] { 0x81, 0xFA, 0x0C, 0x02, 0x00, 0x00, 0x74 }); int jMan2 = code.Count; code.Add(0);
                // cmp edx, 0x0201 (WM_LBUTTONDOWN); jne .next
                code.AddRange(new byte[] { 0x81, 0xFA, 0x01, 0x02, 0x00, 0x00, 0x75 }); int jNext2 = code.Count; code.Add(0);
                // mov rax, _mouseThunkData; cmp byte ptr [rax], 0; je .next
                code.AddRange(new byte[] { 0x48, 0xB8 }); code.AddRange(BitConverter.GetBytes(_mouseThunkData.ToInt64()));
                code.AddRange(new byte[] { 0x80, 0x38, 0x00, 0x74 }); int jNext3 = code.Count; code.Add(0);

                int offManaged = code.Count;
                code.AddRange(new byte[] { 0x48, 0xB8 }); code.AddRange(BitConverter.GetBytes(pManaged.ToInt64()));
                code.AddRange(new byte[] { 0xFF, 0xE0 }); // jmp rax

                int offNext = code.Count;
                code.AddRange(new byte[] { 0x48, 0xB8 }); code.AddRange(BitConverter.GetBytes(_mouseThunkData.ToInt64()));
                code.AddRange(new byte[] { 0x4D, 0x89, 0xC1 }); // mov r9, r8
                code.AddRange(new byte[] { 0x49, 0x89, 0xD0 }); // mov r8, rdx
                code.AddRange(new byte[] { 0x89, 0xCA });       // mov edx, ecx
                code.AddRange(new byte[] { 0x48, 0x8B, 0x48, 0x08 }); // mov rcx, [rax+8]
                code.AddRange(new byte[] { 0x48, 0xB8 }); code.AddRange(BitConverter.GetBytes(pCallNext.ToInt64()));
                code.AddRange(new byte[] { 0xFF, 0xE0 });       // jmp rax

                code[jNext1] = (byte)(offNext - (jNext1 + 1));
                code[jNext2] = (byte)(offNext - (jNext2 + 1));
                code[jNext3] = (byte)(offNext - (jNext3 + 1));
                code[jMan1] = (byte)(offManaged - (jMan1 + 1));
                code[jMan2] = (byte)(offManaged - (jMan2 + 1));

                Marshal.Copy(code.ToArray(), 0, mem, code.Count);
                uint oldProt;
                if (!Native.VirtualProtect(mem, (UIntPtr)4096, 0x20 /*PAGE_EXECUTE_READ*/, out oldProt))
                {
                    Native.VirtualFree(mem, UIntPtr.Zero, 0x8000 /*MEM_RELEASE*/);
                    return IntPtr.Zero;
                }
                _mouseThunkCode = mem;
                return _mouseThunkCode;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private void FreeMouseNativeThunk()
        {
            if (_mouseThunkCode != IntPtr.Zero)
            {
                try { Native.VirtualFree(_mouseThunkCode, UIntPtr.Zero, 0x8000 /*MEM_RELEASE*/); } catch { }
                _mouseThunkCode = IntPtr.Zero;
            }
            if (_mouseThunkData != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(_mouseThunkData); } catch { }
                _mouseThunkData = IntPtr.Zero;
            }
        }

        // Dedicated zero-blocking thread for WH_MOUSE_LL so sidebar animations or Antigravity cold-launch NEVER stall mouse or trigger LowLevelHooksTimeout!
        private void SyncMouseHook()
        {
            UpdateMouseThunkArmFlag();
            int desired = Native.MouseSideButton;
            bool needHook = (desired == 1 || desired == 2) || _desktopColdPreStageArmed;
            if (desired == _hookedMouseButton && needHook == _mouseHookPreStageInstalled &&
                (!needHook || (_mouseHookThread != null && _mouseHookThread.IsAlive)))
            {
                return;
            }

            UninstallMouseHook();
            if (needHook)
            {
                _hookedMouseButton = desired;
                _mouseHookPreStageInstalled = true;
                if (_mouseHookDelegate == null)
                    _mouseHookDelegate = MouseHookCallback;
                Native.LowLevelMouseProc pinnedProc = _mouseHookDelegate;
                IntPtr nativeThunk = EnsureMouseNativeThunk(pinnedProc);

                var ready = new ManualResetEventSlim(false);
                _mouseHookThread = new Thread(() =>
                {
                    uint localTid = Native.GetCurrentThreadId();
                    _mouseHookThreadId = localTid;
                    IntPtr hMod = Native.GetModuleHandle(null);
                    IntPtr localHook = (nativeThunk != IntPtr.Zero)
                        ? Native.SetWindowsHookExPtr(Native.WH_MOUSE_LL, nativeThunk, hMod, 0)
                        : Native.SetWindowsHookEx(Native.WH_MOUSE_LL, pinnedProc, hMod, 0);
                    _mouseHook = localHook;
                    if (_mouseThunkData != IntPtr.Zero)
                        Marshal.WriteIntPtr(_mouseThunkData, 8, localHook);
                    if (localHook == IntPtr.Zero)
                    {
                        _hookedMouseButton = 0;
                        _mouseHookPreStageInstalled = false;
                        ready.Set();
                        return;
                    }
                    ready.Set();
                    Application.Run();
                    if (localHook != IntPtr.Zero)
                    {
                        Native.UnhookWindowsHookEx(localHook);
                        if (_mouseHook == localHook)
                            _mouseHook = IntPtr.Zero;
                    }
                    if (_mouseThunkData != IntPtr.Zero)
                        Marshal.WriteIntPtr(_mouseThunkData, 8, IntPtr.Zero);
                    if (_mouseHookThreadId == localTid)
                        _mouseHookThreadId = 0;
                    GC.KeepAlive(pinnedProc);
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
            _mouseHookPreStageInstalled = false;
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
                        if (Native.IsAntigravityProcessFast(fgPid))
                        {
                            _agyPid = fgPid;
                            if (Native.GetWindow(root, Native.GW_OWNER) == IntPtr.Zero)
                                _hwnd = root;
                            isAgy = true;
                        }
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
                if (msg == Native.WM_LBUTTONDOWN)
                {
                    // Pure volatile check (<0.3us, zero IPC): only active while Antigravity is closed/in-tray!
                    // Pre-stages clean desktop ULW_OPAQUE bitmap on mouse-down (~80-250ms BEFORE mouse-up launches BaseWindow)!
                    if (_desktopColdPreStageArmed && !_bypassMouseForGame && !_isCapturingHotkey && _marshalHwnd != IntPtr.Zero)
                    {
                        int nowTick = Environment.TickCount;
                        if (unchecked(nowTick - _lastPreStagePostTick) >= 90)
                        {
                            _lastPreStagePostTick = nowTick;
                            Native.PostMessage(_marshalHwnd, Native.WM_APP_PRESTAGE, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                    return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }
                if (msg == Native.WM_XBUTTONDOWN || msg == Native.WM_XBUTTONUP)
                {
                    int xbtn = (Marshal.ReadInt32(lParam, 8) >> 16) & 0xFFFF;
                    if (_hookedMouseButton != 0 && xbtn == _hookedMouseButton)
                    {
                        if (msg == Native.WM_XBUTTONDOWN)
                        {
                            // Pure volatile boolean / shared-heap style read (<1us): never blocks WH_MOUSE_LL!
                            if (_isCapturingHotkey || _desktopShieldActive)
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
            var handles = (_perfEvent != null)
                ? new WaitHandle[] { _toggleEvent, _exitEvent, _perfEvent }
                : new WaitHandle[] { _toggleEvent, _exitEvent };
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
                else if (idx == 2)
                {
                    Native.PerfTelemetry.DumpToTempFile();
                }
            }
        }

        private bool TryBeginInvoke(Action act)
        {
            try
            {
                if (!_disposed && _marshalCtrl != null && !_marshalCtrl.IsDisposed && _marshalCtrl.IsHandleCreated)
                {
                    _marshalCtrl.BeginInvoke(act);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private void SafeBeginInvoke(Action act)
        {
            TryBeginInvoke(act);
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
            long toggleStartTicks = Stopwatch.GetTimestamp();

            // Watchdog self-heal: ensure _isBusy / _desktopShieldActive can never permanently wedge if an OS call ever stalled
            if (_isBusy)
            {
                if (!_busyWatch.IsRunning || _busyWatch.ElapsedMilliseconds < 15000)
                    return;
                _isBusy = false;
            }
            if (_desktopShieldActive)
            {
                if (!_desktopShieldWatch.IsRunning || _desktopShieldWatch.ElapsedMilliseconds < 12000)
                    return;
                _desktopShieldActive = false;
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

            if (_lastToggleWatch.IsRunning && _lastToggleWatch.ElapsedMilliseconds < 45) return;
            _lastToggleWatch.Restart();

            // O(1) ~2ns fast-path: skip synchronous disk I/O & protobuf parsing whenever background FileSystemWatchers are clean!
            bool projChanged = (!_projectsWatchersComplete || _projectsDirty) && ReloadFilesIfChanged(force: false);
            if (_projectsDirty) _projectsDirty = false;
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
                    _desktopColdPreStageArmed = false;
                    _prePoppedCurtainActive = false;
                    _prePoppedCurtainGen = 0;
                    Interlocked.Increment(ref _preStageScheduleGen);
                    if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
                    SyncMouseHook();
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
                    int myColdCurtainGen = FreezeCurtainWithGen(monRect);

                    var knownPids = new HashSet<uint>();
                    foreach (var p in Process.GetProcessesByName("Antigravity"))
                    {
                        try { knownPids.Add((uint)p.Id); } catch { }
                    }

                    bool coldLight = Native.IsWindowsLightTheme();
                    object coldCloakSync = new object();
                    bool hookCloaked = false, hookAddedLayered = false;
                    int uncloakedOffscreenForPaint = 0;
                    _coldCatchDelegate = (hHook, evType, evHwnd, idObj, idChild, dwThread, dwTime) =>
                    {
                        if (idObj != Native.OBJID_WINDOW || idChild != 0 || evHwnd == IntPtr.Zero) return;
                        if (_coldCaughtHwnd != IntPtr.Zero && evHwnd == _coldCaughtHwnd)
                        {
                            bool shouldCloak = false;
                            lock (coldCloakSync)
                            {
                                if (uncloakedOffscreenForPaint == 0)
                                {
                                    shouldCloak = true;
                                    Native.TryInstantCloakAndParkOffscreen(evHwnd, cOffX, cOffY, cOffW, cOffH, ref hookCloaked, ref hookAddedLayered);
                                }
                            }
                            if (shouldCloak)
                            {
                                EnsureCurtainTopMost();
                            }
                            else
                            {
                                Native.RECT er;
                                int ppBLeft, ppBTop, ppBRight, ppBBot;
                                Native.GetInvisibleBorders(evHwnd, out ppBLeft, out ppBTop, out ppBRight, out ppBBot);
                                if (ppBLeft <= 0) ppBLeft = 12;
                                int ppX = (cOffX - 60) - ppBLeft - 2;
                                if (Native.IsZoomed(evHwnd) || (Native.GetWindowRect(evHwnd, out er) && er.Left < ppX - 30))
                                    Native.SetWindowPos(evHwnd, Native.HWND_NOTOPMOST, ppX, cOffY, cOffW, cOffH, Native.SWP_NOACTIVATE);
                                EnsureCurtainTopMost();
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
                            if (!Native.IsAntigravityProcessFast(pid)) return;
                            lock (knownPids) { knownPids.Add(pid); }
                        }
                        _coldCaughtHwnd = evHwnd;
                        lock (coldCloakSync)
                        {
                            if (uncloakedOffscreenForPaint == 0)
                                Native.TryInstantCloakAndParkOffscreen(evHwnd, cOffX, cOffY, cOffW, cOffH, ref hookCloaked, ref hookAddedLayered);
                        }
                        EnsureCurtainTopMost();
                    };

                    _hookColdCatch = Native.SetWinEventHook(
                        Native.EVENT_OBJECT_CREATE,
                        Native.EVENT_OBJECT_LOCATIONCHANGE,
                        IntPtr.Zero, _coldCatchDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);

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
                                    SafeBeginInvoke(() => HideCurtainIfGen(myColdCurtainGen, freeBuffer: true));
                                },
                                () =>
                                {
                                    lock (coldCloakSync)
                                    {
                                        bool hadHookLayered = hookAddedLayered;
                                        uncloakedOffscreenForPaint = 1;
                                        hookCloaked = false;
                                        hookAddedLayered = false;
                                        return hadHookLayered;
                                    }
                                },
                                out preCloaked, out preAddedLayered);
                        }
                        catch { }
                        finally
                        {
                            bool invoked = TryBeginInvoke(() =>
                            {
                                if (_hookColdCatch != IntPtr.Zero)
                                {
                                    Native.UnhookWinEvent(_hookColdCatch);
                                    _hookColdCatch = IntPtr.Zero;
                                }
                                _coldCaughtHwnd = IntPtr.Zero;
                                bool finalCloaked, finalAddedLayered;
                                lock (coldCloakSync)
                                {
                                    finalCloaked = preCloaked || hookCloaked;
                                    finalAddedLayered = preAddedLayered || hookAddedLayered;
                                }

                                if (_disposed || launched == IntPtr.Zero || !Native.IsWindow(launched))
                                {
                                    HideCurtainIfGen(myColdCurtainGen, freeBuffer: true);
                                    _lastToggleWatch.Restart();
                                    _isBusy = false;
                                    if (finalCloaked && launched != IntPtr.Zero && Native.IsWindow(launched))
                                        Native.SafeUncloakAndRestoreWindow(launched, stripLayered: finalAddedLayered, restoreDwmTransitions: true);
                                    SyncPreStageArmState(scheduleBaselineCapture: true);
                                    return;
                                }
                                _hwnd = launched;
                                SetMinimizedFromSidebarHwnd(IntPtr.Zero);
                                OpenSidebar(projChanged, isColdLaunch: true, overridePrevFg: launchPrevFg, preCloaked: finalCloaked, preAddedLayered: finalAddedLayered, toggleStartTicks: Stopwatch.GetTimestamp());
                            });
                            if (!invoked)
                            {
                                bool finalCloaked, finalAddedLayered;
                                lock (coldCloakSync)
                                {
                                    finalCloaked = preCloaked || hookCloaked;
                                    finalAddedLayered = preAddedLayered || hookAddedLayered;
                                }
                                IntPtr coldTarget = (launched != IntPtr.Zero) ? launched : _coldCaughtHwnd;
                                if (finalCloaked && coldTarget != IntPtr.Zero && Native.IsWindow(coldTarget))
                                    Native.SafeUncloakAndRestoreWindow(coldTarget, stripLayered: finalAddedLayered, restoreDwmTransitions: true);
                            }
                        }
                    });
                    return;
                }
                if (_minimizedFromSidebarHwnd != IntPtr.Zero && !Native.IsValidAntigravityWindow(_minimizedFromSidebarHwnd))
                    SetMinimizedFromSidebarHwnd(IntPtr.Zero);
            }

            bool visibleOnScreen = Native.IsWindowVisible(_hwnd) && !Native.IsIconic(_hwnd) && !Native.IsWindowParkedOffscreen(_hwnd);
            bool orphanedSidebar = !_sidebarOpen && visibleOnScreen && Native.IsCurrentlyDockedSidebar(_hwnd) && Native.IsWindowTopMost(_hwnd);

            if (_sidebarOpen || orphanedSidebar)
            {
                CloseSidebar(restorePrevFocus: true);
            }
            else
            {
                if (IsDesktopAntigravityForeground())
                    return;
                OpenSidebar(projChanged, isColdLaunch: false, overridePrevFg: IntPtr.Zero, preCloaked: false, preAddedLayered: false, toggleStartTicks: toggleStartTicks);
            }
        }

        private static void MoveSidebarPairStep(IntPtr hwnd, IntPtr barHwnd, int x, int targetY, int barOffX, int barWinY)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
            bool hasBar = (barHwnd != IntPtr.Zero && Native.IsWindow(barHwnd));
            IntPtr hdwp = Native.BeginDeferWindowPos(hasBar ? 2 : 1);
            if (hdwp != IntPtr.Zero)
            {
                hdwp = Native.DeferWindowPos(hdwp, hwnd, IntPtr.Zero, x, targetY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                if (hasBar && hdwp != IntPtr.Zero)
                    hdwp = Native.DeferWindowPos(hdwp, barHwnd, IntPtr.Zero, x + barOffX, barWinY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                if (hdwp != IntPtr.Zero)
                {
                    Native.EndDeferWindowPos(hdwp);
                    return;
                }
            }
            Native.SetWindowPos(hwnd, IntPtr.Zero, x, targetY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            if (hasBar)
                Native.SetWindowPos(barHwnd, IntPtr.Zero, x + barOffX, barWinY, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }

        private void OpenSidebar(bool projChanged, bool isColdLaunch, IntPtr overridePrevFg, bool preCloaked, bool preAddedLayered, long toggleStartTicks)
        {
            long tStart = (toggleStartTicks > 0) ? toggleStartTicks : Stopwatch.GetTimestamp();
            int myAnimGen = Interlocked.Increment(ref _slideAnimGen);
            _slideAnimRunning = false;
            StopFocusLostVerifyTimer();

            _isBusy = true;
            _desktopColdPreStageArmed = false;
            _prePoppedCurtainActive = false;
            _prePoppedCurtainGen = 0;
            Interlocked.Increment(ref _preStageScheduleGen);
            if (_prePopSafetyTimer != null) _prePopSafetyTimer.Stop();
            if (!isColdLaunch && _curtain != null && !_curtain.IsDisposed && (_curtain.HasPreStagedSnapshot || _curtain.IsNativeVisible))
                _curtain.InstantHideAndFreeBuffer();
            SyncMouseHook();
            _busyWatch.Restart();
            Interlocked.Exchange(ref _latchedForceResetMax, 0);
            _closeRequestedAfterSwitch = false;
            _isPinned = false;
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

            bool wasVisible = Native.IsWindowVisible(_hwnd);
            bool wasIconic = Native.IsIconic(_hwnd);
            bool wasZoomed = Native.IsZoomed(_hwnd);
            bool wasParkedOffscreen = !isColdLaunch && Native.IsWindowParkedOffscreen(_hwnd);
            bool isHotParkedReopen = wasParkedOffscreen && wasVisible && !wasIconic && !wasZoomed;
            bool fastReopen = (!isColdLaunch && (_minimizedFromSidebarHwnd == _hwnd) && wasIconic);

            _savedState.LastHwnd = _hwnd.ToInt64();
            _savedState.PrevFg = prevFg.ToInt64();
            // Never capture placement from a cold-launched or hot-parked offscreen window!
            if (!isColdLaunch && !wasParkedOffscreen)
            {
                Native.CaptureNormalPlacementIfNotSidebar(_hwnd, _savedState);
            }
            else if (!_savedState.HasPlacement || !Native.IsPlausibleDesktopNormalRect(_savedState.NormalRect, hMon))
            {
                _savedState.HasPlacement = true;
                _savedState.WasMaximized = true;
                _savedState.NormalRect = Native.BuildDefaultNormalRect(hMon);
            }

            if (_minimizedFromSidebarHwnd == _hwnd)
                SetMinimizedFromSidebarHwnd(IntPtr.Zero);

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

            Native.SetDwmTransitionsDisabled(_hwnd, true);
            bool addedLayered = preAddedLayered;
            bool cloaked = preCloaked;
            bool keepTransitionsDisabledForAsyncSlide = false;

            try
            {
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
                IntPtr zOrder = Native.TopMost ? Native.HWND_TOPMOST : Native.HWND_TOP;

                int animMs = Native.AnimateMs;
                int actualW = reqW;
                int actualH = reqH;
                int visibleW = desiredVisW;
                int visTop = targetY + _bT;

                if (isHotParkedReopen)
                {
                    // ULTRA-FAST HOT-PARKED REOPEN (~0.6ms commit, <1.3ms focus-ready!):
                    // Zero WS_EX_LAYERED teardown, Zero ShowWindow/Unminimize, Zero WM_SIZE reflow, Zero SettleMs sleep!
                    Interlocked.Increment(ref Native.PerfTelemetry.HotParkedOpenCount);
                    Native.SetRoundedCorners(_hwnd);
                    if (Native.ShowTopBar)
                        Native.SetWindowBorderColor(_hwnd, Native.GetUnifiedBorderColor(light));

                    Native.RECT curFull;
                    if (Native.GetWindowRect(_hwnd, out curFull))
                    {
                        int curW = curFull.Right - curFull.Left;
                        int curH = curFull.Bottom - curFull.Top;
                        if (Math.Abs(curW - reqW) > 2 || Math.Abs(curH - reqH) > 2)
                        {
                            Native.SetWindowPos(_hwnd, zOrder, startX, targetY, reqW, reqH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                            Native.GetWindowRect(_hwnd, out curFull);
                        }
                        actualW = curFull.Right - curFull.Left;
                        actualH = curFull.Bottom - curFull.Top;
                    }
                    visibleW = actualW - _bL - _bR;
                    targetX = _mi.rcWork.Right - _margin - actualW + _bR;
                    visTop = targetY + _bT;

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
                        _bar.SyncActiveState(initRoute, initTitle, redrawIfChanged: animMs > 0);
                        if (animMs > 0)
                            _bar.ShowAt(startX + _bL, visTop, visibleW, zOrder);
                    }
                }
                else
                {
                    // Only add temporary WS_EX_LAYERED when shrinking a live on-screen desktop window (never on coldLaunch or offscreen restore!)
                    bool needResizeCloak = !cloaked && !isColdLaunch && wasVisible && !wasIconic;
                    if (needResizeCloak)
                    {
                        int origEx = Native.GetWindowLong(_hwnd, Native.GWL_EXSTYLE);
                        addedLayered = (origEx & Native.WS_EX_LAYERED) == 0;
                        if (addedLayered)
                            Native.SetWindowLong(_hwnd, Native.GWL_EXSTYLE, origEx | Native.WS_EX_LAYERED);
                        Native.SetLayeredWindowAttributes(_hwnd, 0, 0, Native.LWA_ALPHA);
                        cloaked = true;
                    }

                    // Set rcNormalPosition directly to OFF-SCREEN startX (eliminates on-screen flash without WS_EX_LAYERED on iconic/tray restore!)
                    if (!wasVisible || wasIconic || wasZoomed)
                    {
                        var wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT)) };
                        if (Native.GetWindowPlacement(_hwnd, ref wp))
                        {
                            wp.flags = 0;
                            wp.showCmd = wasIconic ? Native.SW_SHOWMINIMIZED : Native.SW_SHOWNORMAL;
                            wp.rcNormalPosition = new Native.RECT
                            {
                                Left = startX,
                                Top = targetY,
                                Right = startX + reqW,
                                Bottom = targetY + reqH
                            };
                            Native.SetWindowPlacement(_hwnd, ref wp);
                        }
                        Native.ShowWindow(_hwnd, Native.SW_SHOWNORMAL);
                    }

                    Native.SetRoundedCorners(_hwnd);
                    if (Native.ShowTopBar)
                        Native.SetWindowBorderColor(_hwnd, Native.GetUnifiedBorderColor(light));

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
                    actualW = actualFull.Right - actualFull.Left;
                    actualH = actualFull.Bottom - actualFull.Top;
                    visibleW = actualW - _bL - _bR;
                    targetX = _mi.rcWork.Right - _margin - actualW + _bR;
                    visTop = targetY + _bT;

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

                    int targetSettle = isColdLaunch ? 0 : (fastReopen ? 10 : (wasZoomed ? Math.Min(Native.SettleMs, 85) : 0));
                    int remainSettle = targetSettle - (int)settleSw.ElapsedMilliseconds;
                    if (remainSettle > 0) Thread.Sleep(remainSettle);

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
                }

                // Lift cold-launch curtain right before Frame 0 enters screen!
                if (isColdLaunch && _curtain != null && !_curtain.IsDisposed)
                {
                    _curtain.InstantHideAndFreeBuffer();
                }

                if (!Native.IsWindow(_hwnd))
                {
                    if (_bar != null && !_bar.IsDisposed) _bar.Hide();
                    return;
                }

                // --- FRAME 0: Immediate First-VSync Visual Entry + Instant Keyboard/Mouse Focus (<1.3ms TTI!) ---
                int frame0X = targetX;
                if (animMs > 0)
                {
                    double f0 = Math.Min(1.0, 8.0 / animMs);
                    double omt = 1.0 - f0;
                    double e0 = 1.0 - (omt * omt * omt);
                    frame0X = (int)Math.Round(startX + (targetX - startX) * e0);
                }

                int barWinY = (_bar != null) ? (visTop - _bar.NetAbovePx - _bar.PadTop) : 0;
                int barOffX = (_bar != null) ? (_bL - _bar.PadLeft) : 0;

                Native.SetWindowPos(_hwnd, zOrder, frame0X, targetY, actualW, actualH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                if (isHotParkedReopen && animMs <= 0)
                {
                    if (_bar != null && !_bar.IsDisposed)
                        _bar.ShowAt(targetX + _bL, visTop, visibleW, zOrder);
                }
                else
                {
                    IntPtr preShownBarHwnd = (_bar != null && !_bar.IsDisposed && _bar.IsHandleCreated) ? _bar.Handle : IntPtr.Zero;
                    if (preShownBarHwnd != IntPtr.Zero)
                        Native.SetWindowPos(preShownBarHwnd, zOrder, frame0X + barOffX, barWinY, 0, 0, Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                }
                IntPtr barHwnd = (_bar != null && !_bar.IsDisposed && _bar.IsHandleCreated) ? _bar.Handle : IntPtr.Zero;

                Interlocked.Exchange(ref Native.PerfTelemetry.LastOpenCommitTicks, Stopwatch.GetTimestamp() - tStart);
                Interlocked.Increment(ref Native.PerfTelemetry.OpenCount);

                _dockTargetX = targetX;
                _dockTargetY = targetY;
                _dockActualW = actualW;
                _dockActualH = actualH;
                _openedViaColdLaunch = isColdLaunch;
                _warmDesktopHwnds.Add(_hwnd);
                _sidebarOpen = true;
                _bypassMouseForGame = false;
                _bypassMouseForDesktopAgy = false;
                UpdateMouseThunkArmFlag();

                bool needAsyncGlide = (animMs > 0 && frame0X != targetX);
                _slideAnimRunning = needAsyncGlide;
                keepTransitionsDisabledForAsyncSlide = needAsyncGlide;

                // Release _isBusy and focus Antigravity ON FRAME 0 so typing, Ctrl+V, and top-bar pill clicks work at t < 1.3ms!
                _isBusy = false;
                Native.ForceFocus(_hwnd);
                EnsureBarAboveAntigravity();
                Interlocked.Exchange(ref Native.PerfTelemetry.LastOpenFocusReadyTicks, Stopwatch.GetTimestamp() - tStart);

                _hasAcquiredFocusSinceOpen = IsFocusInsideSidebarFamily(Native.GetForegroundWindow());
                _openWatch.Restart();
                InstallHooks();
                _watchTimer.Start();

                UiaProjectSwitcher.WarmUpAccessibilityAsync(_hwnd);
                RefreshActiveRouteAsync(_hwnd);
                Native.SaveStateAsync(_savedState);

                if (needAsyncGlide)
                {
                    IntPtr glideHwnd = _hwnd;
                    int sX = startX, tX = targetX, tY = targetY, aW = actualW, aH = actualH;
                    var glideThread = new Thread(() =>
                    {
                        try
                        {
                            var sw = Stopwatch.StartNew();
                            while (!_disposed && Volatile.Read(ref _slideAnimGen) == myAnimGen && _sidebarOpen)
                            {
                                Native.DwmFlush(); // Exact 165Hz (6.03ms) hardware VSync pacing, ZERO UI-thread stall!
                                if (_disposed || Volatile.Read(ref _slideAnimGen) != myAnimGen || !_sidebarOpen)
                                    return;
                                double t = Math.Min(1.0, (sw.Elapsed.TotalMilliseconds + 8.0) / animMs);
                                double omt = 1.0 - t;
                                double eased = 1.0 - (omt * omt * omt);
                                int x = (int)Math.Round(sX + (tX - sX) * eased);
                                MoveSidebarPairStep(glideHwnd, barHwnd, x, tY, barOffX, barWinY);
                                if (t >= 1.0) break;
                            }
                        }
                        catch { }
                        finally
                        {
                            if (Volatile.Read(ref _slideAnimGen) == myAnimGen)
                            {
                                _slideAnimRunning = false;
                                SafeBeginInvoke(() =>
                                {
                                    if (_disposed || Volatile.Read(ref _slideAnimGen) != myAnimGen || !_sidebarOpen || _hwnd != glideHwnd || !Native.IsWindow(glideHwnd))
                                        return;
                                    Native.SetWindowPos(glideHwnd, zOrder, tX, tY, aW, aH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                                    Native.SetDwmTransitionsDisabled(glideHwnd, false);
                                    if (_bar != null && !_bar.IsDisposed && _bar.Visible)
                                    {
                                        Native.RECT finalVis = Native.GetVisibleRect(glideHwnd);
                                        int finalVisW = finalVis.Right - finalVis.Left;
                                        if (Math.Abs(finalVisW - _bar.VisualWidth) > 1)
                                            _bar.SyncToAntigravity(finalVis.Left, finalVis.Top, finalVisW, zOrder, forceRender: false);
                                        else
                                            _bar.FastMoveTo(finalVis.Left, finalVis.Top, zOrder);
                                        EnsureBarAboveAntigravity();
                                    }
                                });
                            }
                        }
                    }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
                    glideThread.Start();
                }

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
                                EnsureBarAboveAntigravity();
                                if (IsFocusInsideSidebarFamily(Native.GetForegroundWindow()))
                                    _hasAcquiredFocusSinceOpen = true;
                                RefreshActiveRouteAsync(coldHwnd);
                            }
                        });
                    });
                }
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
                if (!keepTransitionsDisabledForAsyncSlide && Native.IsWindow(_hwnd))
                    Native.SetDwmTransitionsDisabled(_hwnd, false);
                _lastToggleWatch.Restart();
                _isBusy = false;
            }
        }

        private void CloseSidebar(bool restorePrevFocus)
        {
            if (_isBusy) return;
            int myAnimGen = Interlocked.Increment(ref _slideAnimGen);
            _slideAnimRunning = false;
            StopFocusLostVerifyTimer();
            CloseModalPopups();

            _closeRequestedAfterSwitch = false;
            _sidebarOpen = false;
            _watchTimer.Stop();
            UnhookEvents();
            if (_curtain != null && !_curtain.IsDisposed) _curtain.InstantHideAndFreeBuffer();

            IntPtr closingHwnd = _hwnd;
            bool isLiveWin = Native.IsWindow(closingHwnd) && Native.IsWindowVisible(closingHwnd) && !Native.IsIconic(closingHwnd);

            // FRAME-0 FOCUS HANDOFF: return focus to user's previous app IMMEDIATELY (<0.8ms) without waiting for slide-out!
            if (restorePrevFocus && _savedState != null)
            {
                IntPtr prevFg = new IntPtr(_savedState.PrevFg);
                if (prevFg != IntPtr.Zero && prevFg != closingHwnd && Native.IsWindow(prevFg) && Native.IsWindowVisible(prevFg) && !Native.IsIconic(prevFg))
                    Native.ForceFocus(prevFg);
            }
            // Guarantee hot-parked window never retains foreground focus (so clicking Taskbar icon 100% fires EVENT_SYSTEM_FOREGROUND!)
            if (isLiveWin && Native.GetForegroundWindow() == closingHwnd)
            {
                IntPtr shellH = Native.GetShellWindow();
                if (shellH != IntPtr.Zero)
                    Native.ForceFocus(shellH);
            }

            if (!isLiveWin)
            {
                if (_bar != null && !_bar.IsDisposed) _bar.Hide();
                if (Native.IsWindow(closingHwnd)) Native.SetWindowBorderColor(closingHwnd, null);
                _lastToggleWatch.Restart();
                EnterStandbyOrExit();
                return;
            }

            IntPtr curMon = Native.MonitorFromWindow(closingHwnd, Native.MONITOR_DEFAULTTONEAREST);
            var curMi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (Native.GetMonitorInfo(curMon, ref curMi)) _mi = curMi;

            Native.RECT r;
            Native.GetWindowRect(closingHwnd, out r);
            int curX = r.Left;
            int curY = r.Top;

            int barCurX = 0, barCurY = 0;
            bool hasBar = (_bar != null && !_bar.IsDisposed && _bar.IsHandleCreated && _bar.Visible);
            IntPtr barHwnd = hasBar ? _bar.Handle : IntPtr.Zero;
            if (hasBar)
            {
                Native.RECT br;
                Native.GetWindowRect(barHwnd, out br);
                barCurX = br.Left;
                barCurY = br.Top;
            }

            _warmDesktopHwnds.Remove(closingHwnd);
            SetMinimizedFromSidebarHwnd(closingHwnd);
            ScheduleHealElectronWindowState(forceResetMax: true, delay1Ms: 65, delay2Ms: 360, delay3Ms: 920);
            Native.SetDwmTransitionsDisabled(closingHwnd, true);

            if (!Native.ResidentMode)
            {
                if (hasBar) _bar.Hide();
                Native.SetWindowBorderColor(closingHwnd, null);
                Native.SetWindowPos(closingHwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                Native.ShowWindow(closingHwnd, Native.SW_MINIMIZE);
                Native.RestoreSavedPlacementWhileMinimized(closingHwnd, _savedState);
                Native.SetDwmTransitionsDisabled(closingHwnd, false);
                _lastToggleWatch.Restart();
                EnterStandbyOrExit();
                return;
            }

            if (Native.AnimateMs <= 0)
            {
                if (hasBar) _bar.Hide();
                Native.SetWindowBorderColor(closingHwnd, null);
                // HOT-PARK at (32000, 32000) without SW_MINIMIZE: keeps DirectComposition surface & narrow React layout warm at 0% GPU/CPU!
                Native.SetWindowPos(closingHwnd, Native.HWND_NOTOPMOST, 32000, 32000, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                Native.SetDwmTransitionsDisabled(closingHwnd, false);
                _lastToggleWatch.Restart();
                EnterStandbyOrExit();
                return;
            }

            int endX = _mi.rcWork.Right + 28;
            int deltaX = endX - curX;
            int barOffX = barCurX - curX;
            int hideMs = Math.Max(55, (int)(Native.AnimateMs * 0.82));
            _slideAnimRunning = true;
            _lastToggleWatch.Restart();

            var hideThread = new Thread(() =>
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    while (!_disposed && Volatile.Read(ref _slideAnimGen) == myAnimGen && !_sidebarOpen)
                    {
                        Native.DwmFlush();
                        if (_disposed || Volatile.Read(ref _slideAnimGen) != myAnimGen || _sidebarOpen)
                            return;
                        double t = Math.Min(1.0, (sw.Elapsed.TotalMilliseconds + 6.0) / hideMs);
                        double eased = t * t;
                        int x = curX + (int)Math.Round(deltaX * eased);
                        MoveSidebarPairStep(closingHwnd, barHwnd, x, curY, barOffX, barCurY);
                        if (t >= 1.0) break;
                    }
                }
                catch { }
                finally
                {
                    if (Volatile.Read(ref _slideAnimGen) == myAnimGen)
                    {
                        _slideAnimRunning = false;
                        SafeBeginInvoke(() =>
                        {
                            if (_disposed || Volatile.Read(ref _slideAnimGen) != myAnimGen || _sidebarOpen)
                                return;
                            if (_bar != null && !_bar.IsDisposed) _bar.Hide();
                            if (Native.IsWindow(closingHwnd))
                            {
                                Native.SetWindowBorderColor(closingHwnd, null);
                                // HOT-PARK offscreen at (32000, 32000) without SW_MINIMIZE: next toggle opens in <1.3ms!
                                Native.SetWindowPos(closingHwnd, Native.HWND_NOTOPMOST, 32000, 32000, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                                Native.SetDwmTransitionsDisabled(closingHwnd, false);
                            }
                            EnterStandbyOrExit();
                        });
                    }
                }
            }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            hideThread.Start();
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
            Native.FreeProbeScratchBuffer();
            // Do NOT call forced GC.Collect() or SetProcessWorkingSetSize(-1,-1) here:
            // keeping hot JIT/DIB/COM pages resident avoids soft page-fault stalls & WH_MOUSE_LL GC pauses!
            SyncPreStageArmState(scheduleBaselineCapture: true);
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
                if (!_isBusy && !_slideAnimRunning && !_isSwitchingProject && hwnd == _hwnd && idObject == Native.OBJID_WINDOW && idChild == 0)
                {
                    Native.RECT vis = Native.GetVisibleRect(_hwnd);
                    if (Native.IsZoomed(_hwnd) || !IsDockedFast(vis))
                    {
                        if (_openedViaColdLaunch && _openWatch.ElapsedMilliseconds < 600 &&
                            (Native.GetAsyncKeyState(0x01) & 0x8000) == 0 && !IsCursorNearSidebar())
                        {
                            if (Native.IsZoomed(_hwnd))
                                Native.ShowWindow(_hwnd, Native.SW_SHOWNORMAL);
                            IntPtr zOrd = Native.TopMost ? Native.HWND_TOPMOST : Native.HWND_TOP;
                            Native.SetWindowPos(_hwnd, zOrd, _dockTargetX, _dockTargetY, _dockActualW, _dockActualH, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
                        }
                        else if (!Native.IsIconic(_hwnd) && Native.IsWindowVisible(_hwnd))
                        {
                            // User clicked [□] Maximize or dragged out of sidebar -> detach topbar in <1ms instead of waiting 80ms for OnWatchTick!
                            LeaveSidebarWithoutSlide(restorePlacementIfMinimized: false);
                        }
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
                        bool inPostSwitchGrace = _postSwitchGraceWatch.IsRunning && _postSwitchGraceWatch.ElapsedMilliseconds < 320;
                        if (inPostSwitchGrace && _cachedRoute != null && _cachedRoute.Hwnd == _hwnd)
                        {
                            _cachedRoute.WindowTitle = curTitle;
                            _bar.SyncActiveState(_cachedRoute, curTitle, redrawIfChanged: true);
                        }
                        else
                        {
                            _bar.SyncActiveState(null, curTitle, redrawIfChanged: true);
                        }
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
            if (_curtain != null && !_curtain.IsDisposed && _curtain.IsNativeVisible)
            {
                if (Native.GetWindow(_hwnd, Native.GW_HWNDPREV) != _curtain.Handle)
                    Native.SetWindowPos(_curtain.Handle, zOrder, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            if (_bar == null || _bar.IsDisposed || !_bar.IsHandleCreated || !_bar.Visible) return;
            IntPtr anchorBelowBar = (_curtain != null && !_curtain.IsDisposed && _curtain.IsNativeVisible) ? _curtain.Handle : _hwnd;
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
            long clickStartTicks = Stopwatch.GetTimestamp();

            // O(1) ~2ns snapshot check when background FileSystemWatchers are active!
            bool listChanged = (!_projectsWatchersComplete || _projectsDirty) && ReloadFilesIfChanged(force: false);
            if (_projectsDirty) _projectsDirty = false;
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
            StopFocusLostVerifyTimer();
            Interlocked.Exchange(ref _pendingSwitchEntry, null);

            bool isLight = (_bar != null) ? _bar.IsLight : Native.IsWindowsLightTheme();
            IntPtr targetHwnd = _hwnd;
            ProjectEntry firstTarget = entry;
            int curtainFrozenFlag = 0;
            int switchCurtainGen = 0;

            // On-demand ULW_OPAQUE curtain: ONLY raised if Tier-0/Tier-1 direct React-Router SPA link navigation needs Tier-2 modal fallback!
            Action ensureCurtainFrozen = () =>
            {
                if (Interlocked.CompareExchange(ref curtainFrozenFlag, 1, 0) != 0)
                    return;
                if (_disposed || !_sidebarOpen || !Native.IsWindow(targetHwnd))
                    return;
                var frozenGate = new ManualResetEventSlim(false);
                int frozenGateState = 0;
                SafeBeginInvoke(() =>
                {
                    if (Interlocked.CompareExchange(ref frozenGateState, 1, 0) != 0)
                        return;
                    try
                    {
                        if (!_disposed && _sidebarOpen && Native.IsWindow(targetHwnd))
                        {
                            Native.RECT vis = Native.GetVisibleRect(targetHwnd);
                            int overlapSub = (_bar != null) ? Math.Max(0, _bar.OverlapPx - 2) : 0;
                            int cy = vis.Top + overlapSub;
                            int cw = vis.Right - vis.Left;
                            int ch = Math.Max(40, vis.Bottom - cy);
                            switchCurtainGen = FreezeCurtainWithGen(new Rectangle(vis.Left, cy, cw, ch));
                            EnsureBarAboveAntigravity();
                        }
                    }
                    catch { }
                    finally
                    {
                        frozenGate.Set();
                    }
                });
                if (!frozenGate.Wait(250))
                {
                    if (Interlocked.CompareExchange(ref frozenGateState, 2, 0) != 0)
                        frozenGate.Wait(150);
                }
            };

            ThreadPool.QueueUserWorkItem(_ =>
            {
                ActiveRouteInfo finalRoute = null;
                try
                {
                    ProjectEntry current = firstTarget;
                    long curStartTicks = clickStartTicks;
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
                                ensureCurtainFrozen,
                                curStartTicks);
                        }
                        finally
                        {
                            _expectingTitleChange = false;
                        }
                        current = Interlocked.Exchange(ref _pendingSwitchEntry, null);
                        curStartTicks = Stopwatch.GetTimestamp();
                    }
                }
                finally
                {
                    _expectingTitleChange = false;
                    SafeBeginInvoke(() =>
                    {
                        try
                        {
                            if (Volatile.Read(ref curtainFrozenFlag) != 0)
                                HideCurtainIfGen(switchCurtainGen, freeBuffer: false);
                            if (finalRoute != null)
                            {
                                _postSwitchGraceWatch.Restart();
                                _lastObservedWinTitle = finalRoute.WindowTitle ?? string.Empty;
                                RecordAndSyncActiveRoute(finalRoute, redrawBar: true);
                            }
                            else if (_bar != null && !_bar.IsDisposed && _bar.Visible && Native.IsWindow(_hwnd))
                            {
                                _bar.SyncActiveState(_cachedRoute, Native.GetTitle(_hwnd), redrawIfChanged: true);
                            }
                            if (_sidebarOpen && Native.IsWindow(_hwnd) && (!_isPinned || IsCursorNearSidebar()))
                                Native.ForceFocus(_hwnd);
                            EnsureBarAboveAntigravity();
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
            StopFocusLostVerifyTimer();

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
            UpdateMouseThunkArmFlag();
        }

        private void OnSettingsCaptureChanged(bool capturing)
        {
            _isCapturingHotkey = capturing;
            UpdateMouseThunkArmFlag();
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
            StopFocusLostVerifyTimer();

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
                StopFocusLostVerifyTimer();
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
                        StopFocusLostVerifyTimer();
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
            StopFocusLostVerifyTimer();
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
            StopFocusLostVerifyTimer();
            if (_bar != null) _bar.SetPinned(_isPinned);
        }

        private bool IsDockedFast(Native.RECT vis)
        {
            int workW = _mi.rcWork.Right - _mi.rcWork.Left;
            int winW = vis.Right - vis.Left;
            int rightGap = Math.Abs(_mi.rcWork.Right - vis.Right);
            int maxSidebarW = Math.Max(_dockActualW + (int)Math.Round(20 * _scale), Native.ComputeMaxSidebarOuterWidthPx(workW, _scale));
            return (winW > 0) && (winW <= maxSidebarW) && (rightGap <= (int)(55 * _scale));
        }

        private void LeaveSidebarWithoutSlide(bool restorePlacementIfMinimized)
        {
            Interlocked.Increment(ref _slideAnimGen);
            _slideAnimRunning = false;
            StopFocusLostVerifyTimer();
            CloseModalPopups();
            _sidebarOpen = false;
            _watchTimer.Stop();
            UnhookEvents();
            Interlocked.Increment(ref _curtainOwnerGen);
            if (_curtain != null && !_curtain.IsDisposed) _curtain.InstantHideAndFreeBuffer();
            if (_bar != null && !_bar.IsDisposed) _bar.Hide();

            bool isWin = Native.IsWindow(_hwnd);
            bool stillVis = isWin && Native.IsWindowVisible(_hwnd);
            if (isWin && (restorePlacementIfMinimized || !stillVis))
            {
                Native.SetWindowBorderColor(_hwnd, null);
                Native.SetWindowPos(_hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                _warmDesktopHwnds.Remove(_hwnd);
                if (restorePlacementIfMinimized || Native.IsIconic(_hwnd))
                    Native.RestoreSavedPlacementWhileMinimized(_hwnd, _savedState);
                else if (!stillVis)
                    Native.SetDwmTransitionsDisabled(_hwnd, true);
                SetMinimizedFromSidebarHwnd(_hwnd);
                ScheduleHealElectronWindowState(forceResetMax: true, delay1Ms: 80, delay2Ms: 420, delay3Ms: 1050);
            }
            else if (stillVis)
            {
                SetMinimizedFromSidebarHwnd(IntPtr.Zero);
                Native.SetWindowBorderColor(_hwnd, null);
                Native.SetWindowPos(_hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                if (Native.IsZoomed(_hwnd))
                {
                    if (_savedState != null)
                    {
                        _savedState.HasPlacement = true;
                        _savedState.WasMaximized = true;
                        Native.SaveStateAsync(_savedState);
                    }
                    IntPtr maxHwnd = _hwnd;
                    RescueDesktopWindowIfNeeded(maxHwnd);
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        Thread.Sleep(160);
                        SafeBeginInvoke(() => RescueDesktopWindowIfNeeded(maxHwnd));
                    });
                    ScheduleHealElectronWindowState(forceResetMax: true, delay1Ms: 120, delay2Ms: 520, delay3Ms: 1150);
                }
                else
                {
                    if (_savedState != null)
                    {
                        Native.CaptureNormalPlacementIfNotSidebar(_hwnd, _savedState);
                        Native.SaveStateAsync(_savedState);
                    }
                    ScheduleHealElectronWindowState(forceResetMax: false, delay1Ms: 120, delay2Ms: 520, delay3Ms: 1150);
                }
            }
            else
            {
                SetMinimizedFromSidebarHwnd(IntPtr.Zero);
                ScheduleHealElectronWindowState(forceResetMax: true, delay1Ms: 120, delay2Ms: 520, delay3Ms: 1150);
            }
            EnterStandbyOrExit();
        }

        private void OnWatchTick(object sender, EventArgs e)
        {
            if (!_sidebarOpen || _isBusy || _slideAnimRunning || _isSwitchingProject || _disposed) return;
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

                if ((!_projectsWatchersComplete || _projectsDirty) && ReloadFilesIfChanged(force: false))
                {
                    _projectsDirty = false;
                    _bar.UpdateProjects(_projects);
                }
                string curWinTitle = Native.GetTitle(_hwnd);
                if (_cachedRoute == null || _cachedRoute.Hwnd != _hwnd ||
                    !string.Equals(curWinTitle, _lastObservedWinTitle, StringComparison.Ordinal))
                {
                    _lastObservedWinTitle = curWinTitle;
                    RefreshActiveRouteAsync(_hwnd);
                }
                _bar.SyncActiveState(_cachedRoute, curWinTitle, redrawIfChanged: true);
            }

            if (Native.HideOnFocusLost && !_isPinned && !_isModalUiOpen && _openWatch.ElapsedMilliseconds > 300)
            {
                IntPtr curFg = Native.GetForegroundWindow();
                if (IsFocusInsideSidebarFamily(curFg))
                {
                    _hasAcquiredFocusSinceOpen = true;
                }
                else if (_hasAcquiredFocusSinceOpen || (_openWatch.ElapsedMilliseconds > 900 && (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 && !IsCursorNearSidebar()))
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
            if (fgPid != 0 && (fgPid == _agyPid || fgPid == _selfPid))
            {
                // Another top-level unowned Antigravity main window (fg != _hwnd && GW_OWNER == 0) is a separate Desktop window -> NOT inside sidebar!
                if (Native.IsMainAppWindowStyle(fg))
                    return false;

                // Owned dialogs (#32770) OR Chromium in-app dropdown/context-menu popups (Chrome_WidgetWin_*)
                // are inside the sidebar as long as the popup/cursor isn't down in the bottom-right system tray!
                if (c.Equals("#32770", StringComparison.OrdinalIgnoreCase))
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
            Interlocked.Increment(ref _slideAnimGen);
            _slideAnimRunning = false;
            IntPtr cloakedH = _activeShieldCloakedHwnd;
            _activeShieldCloakedHwnd = IntPtr.Zero;
            if (cloakedH != IntPtr.Zero && Native.IsWindow(cloakedH))
                Native.SafeUncloakAndRestoreWindow(cloakedH, stripLayered: _activeShieldAddedLayered, restoreDwmTransitions: true);
            IntPtr shieldH = _desktopShieldHwnd;
            _desktopShieldHwnd = IntPtr.Zero;
            if (shieldH != IntPtr.Zero && shieldH != cloakedH && Native.IsWindow(shieldH))
            {
                Native.SetWindowBorderColor(shieldH, null);
                Native.SetDwmTransitionsDisabled(shieldH, false);
            }
            if (_hwnd != IntPtr.Zero && _hwnd != cloakedH && _hwnd != shieldH && Native.IsWindow(_hwnd))
                Native.SetDwmTransitionsDisabled(_hwnd, false);

            // Self-clean any hot-parked offscreen window into a normal minimized taskbar window if daemon is exiting!
            if (_minimizedFromSidebarHwnd != IntPtr.Zero && Native.IsWindow(_minimizedFromSidebarHwnd))
            {
                Native.SetDwmTransitionsDisabled(_minimizedFromSidebarHwnd, false);
                if (!Native.IsIconic(_minimizedFromSidebarHwnd) && Native.IsWindowParkedOffscreen(_minimizedFromSidebarHwnd))
                {
                    Native.SetWindowBorderColor(_minimizedFromSidebarHwnd, null);
                    Native.SetWindowPos(_minimizedFromSidebarHwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                    Native.ShowWindow(_minimizedFromSidebarHwnd, Native.SW_MINIMIZE);
                    Native.RestoreSavedPlacementWhileMinimized(_minimizedFromSidebarHwnd, _savedState);
                }
            }

            IntPtr coldH = _coldCaughtHwnd;
            _coldCaughtHwnd = IntPtr.Zero;
            if (coldH != IntPtr.Zero && Native.IsWindow(coldH))
                Native.SafeUncloakAndRestoreWindow(coldH, stripLayered: true, restoreDwmTransitions: true);
            Native.FreeProbeScratchBuffer();
            if (_savedState != null)
                Native.SaveState(_savedState);
            if (!_sidebarOpen && !_isBusy)
                Native.HealElectronWindowStateFile(_savedState, forceResetIfUnmaximizedFromSidebar: _minimizedFromSidebarHwnd != IntPtr.Zero);
            if (_configWatcher != null) { try { _configWatcher.EnableRaisingEvents = false; _configWatcher.Dispose(); } catch { } _configWatcher = null; }
            if (_projectsFileWatcher != null) { try { _projectsFileWatcher.EnableRaisingEvents = false; _projectsFileWatcher.Dispose(); } catch { } _projectsFileWatcher = null; }
            if (_protoFileWatcher != null) { try { _protoFileWatcher.EnableRaisingEvents = false; _protoFileWatcher.Dispose(); } catch { } _protoFileWatcher = null; }
            if (_projectsJsonDirWatcher != null) { try { _projectsJsonDirWatcher.EnableRaisingEvents = false; _projectsJsonDirWatcher.Dispose(); } catch { } _projectsJsonDirWatcher = null; }
            if (_hookColdCatch != IntPtr.Zero) { Native.UnhookWinEvent(_hookColdCatch); _hookColdCatch = IntPtr.Zero; }
            UnhookEvents();
            UnhookDesktopGuard();
            UninstallMouseHook();
            FreeMouseNativeThunk();
            UnregisterCurrentHotkey();
            _exitEvent.Set();
            if (_focusLostVerifyTimer != null) { _focusLostVerifyTimer.Stop(); _focusLostVerifyTimer.Dispose(); _focusLostVerifyTimer = null; }
            if (_prePopSafetyTimer != null) { _prePopSafetyTimer.Stop(); _prePopSafetyTimer.Dispose(); _prePopSafetyTimer = null; }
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
