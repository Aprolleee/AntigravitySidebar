param(
    [switch]$NoRestart,
    [switch]$UpdateAutorun,
    [switch]$StatusOnly
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$CsPath      = Join-Path $ProjectRoot "AntigravitySidebar.cs"
$ExePath     = Join-Path $ProjectRoot "AntigravitySidebar.exe"
$CscPath     = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$LegacyExe   = Join-Path $env:USERPROFILE ".gemini\antigravity\scratch\AntigravitySidebar\AntigravitySidebar.exe"
$RunRegPath  = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class GuiResProbe {
    [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
}

public static class NativeForwarderBuilder {
    // Emits a deterministic 2048-byte zero-CRT x64 Windows GUI PE forwarder (<5ms spawn->signal vs ~24ms .NET CLR boot!):
    //   1. If command line contains '-exit', signals Local\AntigravitySidebarExitEvent_v6 and exits.
    //   2. Otherwise signals Local\AntigravitySidebarToggleEvent_v6 if warm daemon is running.
    //   3. If daemon is not running yet, launches TargetExe in TargetDir via CreateProcessW.
    public static byte[] BuildPeBytes(string toggleEv, string exitEv, string targetExe, string targetDir) {
        byte[] pe = new byte[2048];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(pe, 0x3C);

        int p = 0x80;
        pe[p] = (byte)'P'; pe[p + 1] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(pe, p + 4);
        BitConverter.GetBytes((ushort)1).CopyTo(pe, p + 6);
        BitConverter.GetBytes((ushort)0xF0).CopyTo(pe, p + 20);
        BitConverter.GetBytes((ushort)0x0022).CopyTo(pe, p + 22);

        int opt = p + 24;
        BitConverter.GetBytes((ushort)0x020B).CopyTo(pe, opt + 0);
        BitConverter.GetBytes((uint)0x600).CopyTo(pe, opt + 4);
        BitConverter.GetBytes((uint)0x1000).CopyTo(pe, opt + 16);
        BitConverter.GetBytes((uint)0x1000).CopyTo(pe, opt + 20);
        BitConverter.GetBytes((ulong)0x140000000UL).CopyTo(pe, opt + 24);
        BitConverter.GetBytes((uint)0x1000).CopyTo(pe, opt + 32);
        BitConverter.GetBytes((uint)0x200).CopyTo(pe, opt + 36);
        BitConverter.GetBytes((ushort)6).CopyTo(pe, opt + 40);
        BitConverter.GetBytes((ushort)6).CopyTo(pe, opt + 48);
        BitConverter.GetBytes((uint)0x2000).CopyTo(pe, opt + 56);
        BitConverter.GetBytes((uint)0x200).CopyTo(pe, opt + 60);
        BitConverter.GetBytes((ushort)2).CopyTo(pe, opt + 68);
        BitConverter.GetBytes((ushort)0x8140).CopyTo(pe, opt + 70);
        BitConverter.GetBytes((ulong)0x100000).CopyTo(pe, opt + 72);
        BitConverter.GetBytes((ulong)0x2000).CopyTo(pe, opt + 80);
        BitConverter.GetBytes((ulong)0x100000).CopyTo(pe, opt + 88);
        BitConverter.GetBytes((ulong)0x1000).CopyTo(pe, opt + 96);
        BitConverter.GetBytes((uint)16).CopyTo(pe, opt + 108);

        BitConverter.GetBytes((uint)0x1180).CopyTo(pe, opt + 120);
        BitConverter.GetBytes((uint)40).CopyTo(pe, opt + 124);
        BitConverter.GetBytes((uint)0x11E0).CopyTo(pe, opt + 208);
        BitConverter.GetBytes((uint)56).CopyTo(pe, opt + 212);

        int sec = opt + 0xF0;
        Encoding.ASCII.GetBytes(".text").CopyTo(pe, sec);
        BitConverter.GetBytes((uint)0x600).CopyTo(pe, sec + 8);
        BitConverter.GetBytes((uint)0x1000).CopyTo(pe, sec + 12);
        BitConverter.GetBytes((uint)0x600).CopyTo(pe, sec + 16);
        BitConverter.GetBytes((uint)0x200).CopyTo(pe, sec + 20);
        BitConverter.GetBytes((uint)0x60000020u).CopyTo(pe, sec + 36);

        BitConverter.GetBytes((uint)0x11A8).CopyTo(pe, 0x1180 - 0xE00 + 0);
        BitConverter.GetBytes((uint)0x1218).CopyTo(pe, 0x1180 - 0xE00 + 12);
        BitConverter.GetBytes((uint)0x11E0).CopyTo(pe, 0x1180 - 0xE00 + 16);

        ulong[] hns = new ulong[] { 0x1230, 0x1248, 0x1258, 0x1268, 0x1278, 0x1290, 0 };
        for (int i = 0; i < hns.Length; i++) {
            BitConverter.GetBytes(hns[i]).CopyTo(pe, 0x11A8 - 0xE00 + i * 8);
            BitConverter.GetBytes(hns[i]).CopyTo(pe, 0x11E0 - 0xE00 + i * 8);
        }
        Encoding.ASCII.GetBytes("KERNEL32.DLL\0").CopyTo(pe, 0x1218 - 0xE00);
        Encoding.ASCII.GetBytes("GetCommandLineW\0").CopyTo(pe, 0x1230 - 0xE00 + 2);
        Encoding.ASCII.GetBytes("OpenEventW\0").CopyTo(pe, 0x1248 - 0xE00 + 2);
        Encoding.ASCII.GetBytes("SetEvent\0").CopyTo(pe, 0x1258 - 0xE00 + 2);
        Encoding.ASCII.GetBytes("CloseHandle\0").CopyTo(pe, 0x1268 - 0xE00 + 2);
        Encoding.ASCII.GetBytes("CreateProcessW\0").CopyTo(pe, 0x1278 - 0xE00 + 2);
        Encoding.ASCII.GetBytes("ExitProcess\0").CopyTo(pe, 0x1290 - 0xE00 + 2);

        Encoding.Unicode.GetBytes(toggleEv + "\0").CopyTo(pe, 0x12B0 - 0xE00);
        Encoding.Unicode.GetBytes(exitEv + "\0").CopyTo(pe, 0x1320 - 0xE00);
        Encoding.Unicode.GetBytes(targetExe + "\0").CopyTo(pe, 0x1390 - 0xE00);
        Encoding.Unicode.GetBytes(targetDir + "\0").CopyTo(pe, 0x1490 - 0xE00);

        var c = new List<byte>();
        c.AddRange(new byte[] { 0x48, 0x81, 0xEC, 0xF8, 0x00, 0x00, 0x00 });
        c.AddRange(new byte[] { 0xFF, 0x15 }); c.AddRange(BitConverter.GetBytes(0x11E0 - (0x1000 + c.Count + 4)));
        c.AddRange(new byte[] { 0x48, 0x85, 0xC0, 0x74 }); int jNoCmd = c.Count; c.Add(0);
        int offScan = c.Count;
        c.AddRange(new byte[] { 0x0F, 0xB7, 0x08, 0x66, 0x85, 0xC9, 0x74 }); int jEndScan = c.Count; c.Add(0);
        c.AddRange(new byte[] { 0x48, 0x83, 0xC0, 0x02 });
        c.AddRange(new byte[] { 0x66, 0x83, 0xF9, 0x2D, 0x75, (byte)(offScan - (c.Count + 6)) });
        c.AddRange(new byte[] { 0x0F, 0xB7, 0x08, 0x83, 0xC9, 0x20, 0x83, 0xF9, 0x65, 0x75, (byte)(offScan - (c.Count + 11)) });
        c.AddRange(new byte[] { 0x0F, 0xB7, 0x48, 0x02, 0x83, 0xC9, 0x20, 0x83, 0xF9, 0x78, 0x75, (byte)(offScan - (c.Count + 12)) });
        c.AddRange(new byte[] { 0x0F, 0xB7, 0x48, 0x04, 0x83, 0xC9, 0x20, 0x83, 0xF9, 0x69, 0x75, (byte)(offScan - (c.Count + 12)) });
        c.AddRange(new byte[] { 0x0F, 0xB7, 0x48, 0x06, 0x83, 0xC9, 0x20, 0x83, 0xF9, 0x74, 0x75, (byte)(offScan - (c.Count + 12)) });

        c.AddRange(new byte[] { 0xB9, 0x02, 0x00, 0x00, 0x00, 0x31, 0xD2 });
        c.AddRange(new byte[] { 0x4C, 0x8D, 0x05 }); c.AddRange(BitConverter.GetBytes(0x1320 - (0x1000 + c.Count + 4)));
        c.AddRange(new byte[] { 0xFF, 0x15 }); c.AddRange(BitConverter.GetBytes(0x11E8 - (0x1000 + c.Count + 4)));
        c.Add(0xEB); int jSigExit1 = c.Count; c.Add(0);

        int offTryToggle = c.Count;
        c[jNoCmd] = (byte)(offTryToggle - (jNoCmd + 1));
        c[jEndScan] = (byte)(offTryToggle - (jEndScan + 1));
        c.AddRange(new byte[] { 0xB9, 0x02, 0x00, 0x00, 0x00, 0x31, 0xD2 });
        c.AddRange(new byte[] { 0x4C, 0x8D, 0x05 }); c.AddRange(BitConverter.GetBytes(0x12B0 - (0x1000 + c.Count + 4)));
        c.AddRange(new byte[] { 0xFF, 0x15 }); c.AddRange(BitConverter.GetBytes(0x11E8 - (0x1000 + c.Count + 4)));
        c.AddRange(new byte[] { 0x48, 0x85, 0xC0, 0x74 }); int jSpawn = c.Count; c.Add(0);

        int offSigExit = c.Count;
        c[jSigExit1] = (byte)(offSigExit - (jSigExit1 + 1));
        c.AddRange(new byte[] { 0x48, 0x85, 0xC0, 0x74 }); int jDone1 = c.Count; c.Add(0);
        c.AddRange(new byte[] { 0x48, 0x89, 0xC3, 0x48, 0x89, 0xC1 });
        c.AddRange(new byte[] { 0xFF, 0x15 }); c.AddRange(BitConverter.GetBytes(0x11F0 - (0x1000 + c.Count + 4)));
        c.AddRange(new byte[] { 0x48, 0x89, 0xD9 });
        c.AddRange(new byte[] { 0xFF, 0x15 }); c.AddRange(BitConverter.GetBytes(0x11F8 - (0x1000 + c.Count + 4)));
        c.Add(0xEB); int jDone2 = c.Count; c.Add(0);

        int offSpawn = c.Count;
        c[jSpawn] = (byte)(offSpawn - (jSpawn + 1));
        c.AddRange(new byte[] { 0x48, 0x8D, 0x7C, 0x24, 0x20, 0x31, 0xC0, 0xB9, 0x18, 0x00, 0x00, 0x00, 0xF3, 0x48, 0xAB });
        c.AddRange(new byte[] { 0xC7, 0x44, 0x24, 0x58, 0x68, 0x00, 0x00, 0x00 });
        c.AddRange(new byte[] { 0x48, 0x8D, 0x05 }); c.AddRange(BitConverter.GetBytes(0x1490 - (0x1000 + c.Count + 4)));
        c.AddRange(new byte[] { 0x48, 0x89, 0x44, 0x24, 0x38 });
        c.AddRange(new byte[] { 0x48, 0x8D, 0x44, 0x24, 0x58, 0x48, 0x89, 0x44, 0x24, 0x40 });
        c.AddRange(new byte[] { 0x48, 0x8D, 0x44, 0x24, 0xC0, 0x48, 0x89, 0x44, 0x24, 0x48 });
        c.AddRange(new byte[] { 0x48, 0x8D, 0x0D }); c.AddRange(BitConverter.GetBytes(0x1390 - (0x1000 + c.Count + 4)));
        c.AddRange(new byte[] { 0x31, 0xD2, 0x45, 0x31, 0xC0, 0x45, 0x31, 0xC9 });
        c.AddRange(new byte[] { 0xFF, 0x15 }); c.AddRange(BitConverter.GetBytes(0x1200 - (0x1000 + c.Count + 4)));

        int offDone = c.Count;
        c[jDone1] = (byte)(offDone - (jDone1 + 1));
        c[jDone2] = (byte)(offDone - (jDone2 + 1));
        c.AddRange(new byte[] { 0x31, 0xC9 });
        c.AddRange(new byte[] { 0xFF, 0x15 }); c.AddRange(BitConverter.GetBytes(0x1208 - (0x1000 + c.Count + 4)));

        c.CopyTo(pe, 0x200);
        return pe;
    }
}
"@ -ErrorAction SilentlyContinue

function Show-DaemonStatus {
    $procs = @(Get-Process AntigravitySidebar -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) {
        Write-Host "[STATUS] AntigravitySidebar is NOT running." -ForegroundColor Yellow
    } else {
        foreach ($p in $procs) {
            $gdi = [GuiResProbe]::GetGuiResources($p.Handle, 0)
            $usr = [GuiResProbe]::GetGuiResources($p.Handle, 1)
            $pPath = try { $p.MainModule.FileName } catch { "(unknown)" }
            Write-Host ("[STATUS] PID={0} WS={1:N2} MB GDI={2} USER={3} Path='{4}'" -f $p.Id, ($p.WorkingSet64 / 1MB), $gdi, $usr, $pPath) -ForegroundColor Cyan
        }
    }
    $autorun = (Get-ItemProperty $RunRegPath -Name "AntigravitySidebar" -ErrorAction SilentlyContinue).AntigravitySidebar
    Write-Host ("[AUTORUN] {0}" -f ($(if ($autorun) { $autorun } else { "(not set)" })))
}

if ($StatusOnly) {
    Show-DaemonStatus
    exit 0
}

if (-not (Test-Path $CscPath)) {
    throw "Compiler not found: $CscPath"
}

# 1. Gracefully stop running daemon so AntigravitySidebar.exe is unlocked
$existing = @(Get-Process AntigravitySidebar -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    Write-Host ("[1/3] Stopping running AntigravitySidebar (PID: {0})..." -f (($existing | Select-Object -ExpandProperty Id) -join ", "))
    if (Test-Path $ExePath) {
        & $ExePath --exit
        Start-Sleep -Milliseconds 320
    }
    Get-Process AntigravitySidebar -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 150
} else {
    Write-Host "[1/3] No running AntigravitySidebar process found."
}

# 2. Zero-warning optimized compilation (ZERO WPF / UIAutomationClient dependency!)
Write-Host "[2/3] Compiling AntigravitySidebar.cs (/optimize+ /warn:4 /warnaserror+, zero-WPF)..."
$compileOut = & $CscPath /nologo /target:winexe /optimize+ /warn:4 /warnaserror+ `
    /out:$ExePath $CsPath 2>&1

if ($LASTEXITCODE -ne 0) {
    $compileOut | ForEach-Object { Write-Error $_ }
    throw "Compilation failed with exit code $LASTEXITCODE"
}
$fi = Get-Item $ExePath
Write-Host ("      Built {0} ({1:N1} KB, 0 warnings)" -f $fi.FullName, ($fi.Length / 1KB)) -ForegroundColor Green

# Refresh 2 KB zero-CRT Pure Native x64 F11 forwarder stub for H-Super (<5ms spawn->signal vs ~24ms CLR boot!)
try {
    $legacyDir = Split-Path -Parent $LegacyExe
    if (-not (Test-Path $legacyDir)) { New-Item -ItemType Directory -Path $legacyDir -Force | Out-Null }
    $peBytes = [NativeForwarderBuilder]::BuildPeBytes(
        "Local\AntigravitySidebarToggleEvent_v6",
        "Local\AntigravitySidebarExitEvent_v6",
        $ExePath,
        $ProjectRoot)
    [IO.File]::WriteAllBytes($LegacyExe, $peBytes)
    Write-Host ("      Updated Native x64 F11 Forwarder {0} ({1} bytes)" -f $LegacyExe, $peBytes.Length) -ForegroundColor Green
} catch {
    Write-Warning ("Could not update F11 forwarder at {0}: {1}" -f $LegacyExe, $_.Exception.Message)
}

if ($UpdateAutorun) {
    $cmdValue = "`"$ExePath`" --standby"
    Set-ItemProperty -Path $RunRegPath -Name "AntigravitySidebar" -Value $cmdValue
    Write-Host ("      Updated HKCU Run -> {0}" -f $cmdValue) -ForegroundColor Green
}

# 3. Detached WMI standby daemon launch (survives outside AI tool / terminal Job Objects!)
if (-not $NoRestart) {
    Write-Host "[3/3] Launching detached standby daemon via WMI Win32_Process.Create..."
    $wmi = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine      = "`"$ExePath`" --standby"
        CurrentDirectory = $ProjectRoot
    }
    if ($wmi.ReturnValue -ne 0) {
        throw "WMI Win32_Process.Create failed with ReturnValue=$($wmi.ReturnValue)"
    }
    Start-Sleep -Milliseconds 400
}

Show-DaemonStatus
