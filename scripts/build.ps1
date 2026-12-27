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
$WpfDir      = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$RunRegPath  = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class GuiResProbe {
    [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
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

# 2. Zero-warning optimized compilation
Write-Host "[2/3] Compiling AntigravitySidebar.cs (/optimize+ /warn:4 /warnaserror+)..."
$compileOut = & $CscPath /nologo /target:winexe /optimize+ /warn:4 /warnaserror+ `
    /r:"$WpfDir\UIAutomationClient.dll" `
    /r:"$WpfDir\UIAutomationTypes.dll" `
    /r:"$WpfDir\WindowsBase.dll" `
    /out:$ExePath $CsPath 2>&1

if ($LASTEXITCODE -ne 0) {
    $compileOut | ForEach-Object { Write-Error $_ }
    throw "Compilation failed with exit code $LASTEXITCODE"
}
$fi = Get-Item $ExePath
Write-Host ("      Built {0} ({1:N1} KB, 0 warnings)" -f $fi.FullName, ($fi.Length / 1KB)) -ForegroundColor Green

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
