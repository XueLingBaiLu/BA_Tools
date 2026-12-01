param([string]$IP = '', [switch]$SkipPatch)
$ErrorActionPreference = 'Stop'
$HERE = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not (Test-Path (Join-Path $HERE 'BaGate.exe'))) { Write-Output 'launcher: BaGate.exe not found'; exit 4 }

if (-not $SkipPatch) {
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $HERE 'metapatch.ps1') apply
}

if (-not $IP) { $IP = Read-Host 'Enter THIS machine LAN/virtual IP (Enter=config/default)' }
if (-not $IP -and (Test-Path (Join-Path $HERE 'config.txt'))) { $IP = (Get-Content (Join-Path $HERE 'config.txt') -Raw).Trim() }
if (-not $IP) { $IP = '127.0.0.1' }

# Windows Job 对象：KILL_ON_JOB_CLOSE ⇒ 本窗口/本进程无论怎么退出（X、Ctrl+C、任务管理器、崩溃），
# 三个子进程都会被系统一起杀掉，端口不会残留在后台。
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
$children = @()
function Start-Child([string]$exe, [string]$argline) {
  $p = Start-Process -FilePath $exe -ArgumentList $argline -NoNewWindow -PassThru
  [void][BaJob]::Assign($job, $p)
  $script:children += $p
  return $p
}

Write-Output "[1/2] start BaGate (same window) ..."
Start-Child (Join-Path $HERE 'BaGate.exe') '--port 5000 --official-auth --lobby-host=127.0.0.1' | Out-Null
Write-Output "[2/2] start BaServer lobby+room (same window) ..."
Start-Child (Join-Path $HERE 'BaServer.exe') "--role=lobby --port=30298 --room-host=$IP" | Out-Null
Start-Child (Join-Path $HERE 'BaServer.exe') "--role=room --port=30299 --room-host=$IP" | Out-Null
Write-Output ''
Write-Output 'All services run in THIS ONE window. Close it (or Ctrl+C) to stop everything.'
Write-Output 'Closing this window also closes ports 5000/30298/30299 (job object kills the children).'

try {
  while ($true) {
    Start-Sleep -Seconds 2
    $alive = @($children | Where-Object { -not $_.HasExited })
    if ($alive.Count -eq 0) { break }
  }
} finally {
  [BaJob]::Close($job) | Out-Null
}
