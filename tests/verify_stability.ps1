param(
    [switch]$IncludeColdStart
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$ExePath     = Join-Path $ProjectRoot "AntigravitySidebar.exe"
$ConfigPath  = Join-Path $ProjectRoot "config.ini"
$ProjPath    = Join-Path $ProjectRoot "projects.txt"
$LegacyExe   = Join-Path $env:USERPROFILE ".gemini\antigravity\scratch\AntigravitySidebar\AntigravitySidebar.exe"

Add-Type -ReferencedAssemblies "System.Drawing","UIAutomationClient","UIAutomationTypes","WindowsBase" -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

public static class SidebarVerifier {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr d);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] public static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);

    public static void InitDpi() { try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch {} }
    public static bool IsMainStyle(IntPtr h) {
        if (h == IntPtr.Zero || !IsWindow(h)) return false;
        if (GetWindow(h, 4) != IntPtr.Zero) return false;
        if ((GetWindowLong(h, -20) & 0x00000080) != 0) return false;
        const int MASK = 0x00040000 | 0x00020000 | 0x00010000;
        return (GetWindowLong(h, -16) & MASK) == MASK;
    }
    public static string GetCls(IntPtr h) {
        var sb = new StringBuilder(96); GetClassName(h, sb, sb.Capacity); return sb.ToString();
    }
    public static string GetTitle(IntPtr h) {
        var sb = new StringBuilder(256); GetWindowText(h, sb, sb.Capacity); return sb.ToString();
    }
    public static RECT VisRect(IntPtr h) {
        RECT r;
        if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0) return r;
        GetWindowRect(h, out r);
        return r;
    }
    public static IntPtr FindMainAgy() {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("Antigravity")) { try { pids.Add((uint)p.Id); } catch {} }
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (!pids.Contains(pid)) return true;
            if (IsMainStyle(h) && GetCls(h) == "Chrome_WidgetWin_1" && GetTitle(h).Length > 0) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
    public static IntPtr FindTrayHost() {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("Antigravity")) { try { pids.Add((uint)p.Id); } catch {} }
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (!pids.Contains(pid)) return true;
            if (GetCls(h) == "Electron_NotifyIconHostWindow") { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@ -ErrorAction SilentlyContinue

[SidebarVerifier]::InitDpi()
$failed = 0
function Assert-Check([bool]$Cond, [string]$Label, [string]$Detail) {
    if ($Cond) {
        Write-Host ("[PASS] {0} :: {1}" -f $Label, $Detail) -ForegroundColor Green
    } else {
        Write-Host ("[FAIL] {0} :: {1}" -f $Label, $Detail) -ForegroundColor Red
        $script:failed++
    }
}

Write-Host "=== AntigravitySidebar Stability Verification ===" -ForegroundColor Cyan

# 1. Core Files & Daemon Health
Assert-Check (Test-Path $ExePath) "BinaryExists" $ExePath
Assert-Check (Test-Path $ConfigPath) "ConfigExists" $ConfigPath
Assert-Check (Test-Path $ProjPath) "ProjectsExists" $ProjPath

$daemons = @(Get-Process AntigravitySidebar -ErrorAction SilentlyContinue)
Assert-Check ($daemons.Count -eq 1) "SingleDaemonInstance" ("Count={0}" -f $daemons.Count)
if ($daemons.Count -ge 1) {
    $d = $daemons[0]
    $wsMb = $d.WorkingSet64 / 1MB
    $gdi  = [SidebarVerifier]::GetGuiResources($d.Handle, 0)
    $usr  = [SidebarVerifier]::GetGuiResources($d.Handle, 1)
    $modPath = try { $d.MainModule.FileName } catch { "" }
    Assert-Check ($modPath -ieq $ExePath) "DaemonRunsFromProjectDir" ("Actual='{0}'" -f $modPath)
    Assert-Check ($gdi -lt 90 -and $usr -lt 90) "HandleHealth" ("WS={0:N2}MB GDI={1} USER={2}" -f $wsMb, $gdi, $usr)
}

# 2. Autorun & H-Super F11 Junction Compatibility
$autorun = (Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "AntigravitySidebar" -ErrorAction SilentlyContinue).AntigravitySidebar
$expectedAutorun = "`"$ExePath`" --standby"
Assert-Check ($autorun -ieq $expectedAutorun) "RegistryAutorun" ("Value={0}" -f $autorun)

if (Test-Path $LegacyExe) {
    $lfi = Get-Item $LegacyExe
    Assert-Check ($lfi.Length -ge 2048 -and $lfi.Length -le 16384) "LegacyF11ForwarderStub" ("{0} ({1} bytes -> {2})" -f $LegacyExe, $lfi.Length, $ExePath)
} else {
    Assert-Check $false "LegacyF11ForwarderStub" "Missing $LegacyExe"
}

# 3. Tray Isolation & Desktop Foreground Bypass (safe non-destructive check)
$trayH = [SidebarVerifier]::FindTrayHost()
if ($trayH -ne [IntPtr]::Zero) {
    Assert-Check (-not [SidebarVerifier]::IsMainStyle($trayH)) "TrayHostExcludedFromMainStyle" ("TrayHwnd={0}" -f $trayH)
}

$mainH = [SidebarVerifier]::FindMainAgy()
if ($mainH -ne [IntPtr]::Zero) {
    $fg = [SidebarVerifier]::GetForegroundWindow()
    $ex = [SidebarVerifier]::GetWindowLong($mainH, -20)
    $hasLayered = ($ex -band 0x80000) -ne 0
    Assert-Check (-not $hasLayered) "NoLeakedLayeredExStyle" ("MainHwnd={0} ExStyle=0x{1:X8}" -f $mainH, $ex)

    if ($fg -eq $mainH -and [SidebarVerifier]::IsZoomed($mainH)) {
        & $ExePath
        Start-Sleep -Milliseconds 200
        Assert-Check ([SidebarVerifier]::IsZoomed($mainH)) "IgnoreWhenDesktopForeground" "Maximized desktop stayed maximized on toggle"
    }

    $wsJsonPath = Join-Path $env:APPDATA "Antigravity\window_state.json"
    if ((Test-Path $wsJsonPath) -and [SidebarVerifier]::IsZoomed($mainH)) {
        $wsBytes = [IO.File]::ReadAllBytes($wsJsonPath)
        $hasBom = ($wsBytes.Length -ge 3 -and $wsBytes[0] -eq 0xEF -and $wsBytes[1] -eq 0xBB -and $wsBytes[2] -eq 0xBF)
        $wsRaw = [Text.Encoding]::UTF8.GetString($wsBytes)
        $wMatch = [Text.RegularExpressions.Regex]::Match($wsRaw, '"width"\s*:\s*(\d+)')
        $wsWidth = if ($wMatch.Success) { [int]$wMatch.Groups[1].Value } else { 0 }
        Assert-Check ((-not $hasBom) -and ($wsWidth -ge 760) -and ($wsWidth -lt 1500)) "WindowStateJsonHealedFromSidebar" ("width={0} DIP HasBom={1}" -f $wsWidth, $hasBom)
    }
}

# 4. Optional Destructive Cold-Start Zero-Flash Check (run ONLY from external terminal when not actively chatting in Desktop Antigravity!)
if ($IncludeColdStart) {
    Write-Host "--- Running Cold-Start Left-Screen Zero-Flash Test ---" -ForegroundColor Yellow
    if ($mainH -ne [IntPtr]::Zero) {
        [void][SidebarVerifier]::PostMessage($mainH, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
        $wc = [Diagnostics.Stopwatch]::StartNew()
        while ($wc.ElapsedMilliseconds -lt 1500 -and [SidebarVerifier]::FindMainAgy() -ne [IntPtr]::Zero) { Start-Sleep -Milliseconds 20 }
        Start-Sleep -Milliseconds 650
    }

    $sdc = [SidebarVerifier]::GetDC([IntPtr]::Zero)
    $pts = @(@(100,350), @(500,700), @(1100,500), @(1750,450))
    $base = @()
    foreach ($pt in $pts) { $base += [SidebarVerifier]::GetPixel($sdc, $pt[0], $pt[1]) }

    $leaks = 0
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $ExePath
    while ($sw.ElapsedMilliseconds -lt 2300) {
        for ($i = 0; $i -lt $pts.Count; $i++) {
            if ([SidebarVerifier]::GetPixel($sdc, $pts[$i][0], $pts[$i][1]) -ne $base[$i]) { $leaks++; break }
        }
        Start-Sleep -Milliseconds 4
    }
    [void][SidebarVerifier]::ReleaseDC([IntPtr]::Zero, $sdc)
    $newH = [SidebarVerifier]::FindMainAgy()
    $vr = [SidebarVerifier]::VisRect($newH)
    Assert-Check ($leaks -eq 0) "ColdStartZeroLeftFlash" ("LeakedSamples={0}" -f $leaks)
    Assert-Check ($newH -ne [IntPtr]::Zero -and $vr.Left -ge 1800) "ColdStartDockedSidebar" ("Vis=({0},{1},{2},{3})" -f $vr.Left, $vr.Top, $vr.Right, $vr.Bottom)
}

if ($failed -gt 0) {
    Write-Host ("=== VERIFICATION FAILED ({0} check(s)) ===" -f $failed) -ForegroundColor Red
    exit 1
}
Write-Host "=== ALL VERIFICATION CHECKS PASSED ===" -ForegroundColor Green
