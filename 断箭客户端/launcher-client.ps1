param([string]$IP = '', [switch]$SkipPatch)
$ErrorActionPreference = 'Stop'
$HERE = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not (Test-Path (Join-Path $HERE 'BaGate.exe'))) { Write-Output 'launcher: BaGate.exe not found'; exit 4 }

$GAME = Join-Path $HERE '..'
if (-not (Test-Path (Join-Path $GAME 'BrokenArrow.exe'))) { $GAME = '' }
if (-not $SkipPatch) {
  if ($GAME) { & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $HERE 'metapatch.ps1') apply -Game $GAME }
  else { & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $HERE 'metapatch.ps1') apply }
  if ($LASTEXITCODE -ne 0) { Write-Output 'PATCH FAILED - see above.'; Read-Host 'Press Enter to exit'; exit 1 }
}

if (-not $IP) { $IP = Read-Host 'Enter HOST LAN/virtual IP (Enter=config/default)' }
if (-not $IP -and (Test-Path (Join-Path $HERE 'config.txt'))) { $IP = (Get-Content (Join-Path $HERE 'config.txt') -Raw).Trim() }
if (-not $IP) { $IP = '127.0.0.1' }

if (-not ('BaJob' -as [type])) {
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class BaJob {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string n);
  [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr h, int c, IntPtr p, uint l);
  [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr h, IntPtr p);
  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] struct BASIC { public long A, B; public uint Flags; public UIntPtr C, D; public uint E; public UIntPtr F; public uint G, H; }
  [StructLayout(LayoutKind.Sequential)] struct IO { public ulong A, B, C, D, E, F; }
  [StructLayout(LayoutKind.Sequential)] struct EXT { public BASIC Basic; public IO Io; public UIntPtr A, B, C, D; }
  public static IntPtr Create() {
    IntPtr j = CreateJobObject(IntPtr.Zero, null);
    EXT e = new EXT(); e.Basic.Flags = 0x2000;
    int sz = Marshal.SizeOf(e); IntPtr p = Marshal.AllocHGlobal(sz);
    Marshal.StructureToPtr(e, p, false);
    SetInformationJobObject(j, 9, p, (uint)sz);
    Marshal.FreeHGlobal(p);
    return j;
  }
  public static bool Assign(IntPtr j, System.Diagnostics.Process p) { return AssignProcessToJobObject(j, p.Handle); }
  public static void Close(IntPtr j) { CloseHandle(j); }
}
'@
}
$job = [BaJob]::Create()
$p = Start-Process -FilePath (Join-Path $HERE 'BaGate.exe') -ArgumentList "--port 5000 --official-auth --lobby-host $IP" -NoNewWindow -PassThru
[void][BaJob]::Assign($job, $p)
Write-Output ''
Write-Output 'BaGate runs in THIS ONE window. Close it (or Ctrl+C) to stop it.'
Write-Output 'Closing this window also closes port 5000 (job object kills BaGate).'

try {
  while ($true) {
    Start-Sleep -Seconds 2
    if ($p.HasExited) { break }
  }
} finally {
  [BaJob]::Close($job) | Out-Null
}
