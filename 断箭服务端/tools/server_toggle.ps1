# 断箭服务端一键开关：开窗=端口开，关窗=端口关。
# 原理：把 gate/lobby/room 三个进程挂进 Windows Job Object（JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE）。
#       本脚本进程一退出（按回车 / 直接点 X 关窗），Job 句柄关闭 ⇒ 三个子进程被系统强杀 ⇒ 端口关闭。
# 双击 启动服务端.bat 即可；或右键本文件「使用 PowerShell 运行」。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$bin  = Join-Path $root 'src\BaServer\bin\Debug\net10.0'
$gate = Join-Path $root 'src\BaGate\bin\Debug\net10.0'
$IP = ''
$in = Read-Host 'Enter THIS machine LAN/virtual IP (Enter=config/default)'
if ($in) { $IP = $in.Trim() }
$cfg = Join-Path $root 'config.txt'
if (-not $IP -and (Test-Path $cfg)) { $v = (Get-Content $cfg -Raw).Trim(); if ($v) { $IP = $v } }
if (-not $IP) { $IP = '192.168.0.105' }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class KillOnCloseJob {
    [DllImport("kernel32.dll")] static extern IntPtr CreateJobObject(IntPtr a, string n);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr h, int cls, IntPtr info, uint cb);
    [DllImport("kernel32.dll")] public static extern bool AssignProcessToJobObject(IntPtr h, IntPtr proc);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    public static IntPtr Create() {
        IntPtr h = CreateJobObject(IntPtr.Zero, null);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64) = 144 字节；BasicLimitInformation.LimitFlags 在偏移 16。
        int size = 144;
        IntPtr buf = Marshal.AllocHGlobal(size);
        for (int i = 0; i < size; i++) Marshal.WriteByte(buf, i, 0);
        Marshal.WriteInt32(buf, 16, 0x2000);   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        SetInformationJobObject(h, 9, buf, (uint)size);   // JobObjectExtendedLimitInformation
        Marshal.FreeHGlobal(buf);
        return h;
    }
}
'@

function Start-Server([string]$exe, [string]$arg, [string]$wd, [IntPtr]$job) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = $arg
    $psi.WorkingDirectory = $wd
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $p = [System.Diagnostics.Process]::Start($psi)
    if (-not [KillOnCloseJob]::AssignProcessToJobObject($job, $p.Handle)) {
        Write-Warning "AssignProcessToJobObject 失败（pid=$($p.Id)）：关窗可能不杀它，退出时兜底强杀。"
    }
    return $p
}

Write-Host "=== 断箭服务端一键开关 ===" -ForegroundColor Cyan
# 清掉可能残留的旧进程（重启/异常退出后）
Get-Process BaServer,BaGate -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

# 启动即把官方API改本地（用户要求）；还原用 还原官方.bat
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'publish\BA_Client\metapatch.ps1') apply

$job = [KillOnCloseJob]::Create()
$procs = @()
$procs += Start-Server (Join-Path $gate 'BaGate.exe')   "--port 5000 --official-auth --lobby-host=127.0.0.1" $gate $job
$procs += Start-Server (Join-Path $bin  'BaServer.exe') "--role=lobby --port=30298 --room-host=$IP" $bin  $job
$procs += Start-Server (Join-Path $bin  'BaServer.exe') "--role=room --port=30299 --room-host=$IP"  $bin  $job

# 等端口起来
$ok = $false
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Milliseconds 400
    $udp = @(Get-NetUDPEndpoint -LocalPort 30298,30299 -ErrorAction SilentlyContinue).Count
    $tcp = @(Get-NetTCPConnection -LocalPort 5000 -State Listen -ErrorAction SilentlyContinue).Count
    if ($udp -ge 2 -and $tcp -ge 1) { $ok = $true; break }
}
Write-Host ""
if ($ok) {
    Write-Host "端口已开：" -ForegroundColor Green
    Write-Host "  gate   TCP 5000   (REST)"
    Write-Host "  lobby  UDP 30298"
    Write-Host "  room   UDP 30299"
} else {
    Write-Host "端口未全开，请查 logs\ 下的日志。" -ForegroundColor Yellow
}
Write-Host ""
Write-Host "现在可以起游戏（Steam → Anti-Cheat Disabled）。" -ForegroundColor Cyan
Write-Host "关闭服务端：按回车，或直接点 X 关窗（子进程会被系统强杀，端口随之关闭）。" -ForegroundColor Cyan

try {
    Read-Host "按回车关闭服务端" | Out-Null
}
finally {
    foreach ($p in $procs) { try { if (-not $p.HasExited) { $p.Kill() } } catch {} }
    [KillOnCloseJob]::CloseHandle($job) | Out-Null
    Write-Host "服务端已关闭，端口已释放。" -ForegroundColor Green
    Start-Sleep -Milliseconds 600
}