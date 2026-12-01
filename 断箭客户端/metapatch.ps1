# metapatch.ps1 - 搜索式 REST 指路（2026-12-01 重写：不再写死偏移/版本 sha）
#
# 旧版把 5 个槽位的字节偏移和整文件 sha 写死 ⇒ 游戏一更新（1.3.0 / EAC 包）就 REFUSE。
# 新版按**内容**找：在 global-metadata.dat 里正则找所有 api/gate 类官方网址
#   (api.* | gate*.brokenarrowgame.{tech,ru,store,com})，逐个按**原长度**换成
#   http://127.0.0.1:5000/ba-g…（等长；⛔ 零补齐：null 进 URI 会让 pinger 回退官方）。
# 闸：必须同时找到 api.* 与 gate*.*，否则拒写；长度 < 21B 拒写；半补丁/认不出拒写。
# 反向 Δ（metapatch.delta.json）记录每处 offset+原字节，restore 逐字节还原并核对 sha。
# GameAssembly.dll：当前实测 0 处 URL；若将来出现副本，本脚本拒写并报出来（不静默打一半）。
#
# 用法: powershell -File metapatch.ps1 status|apply|restore [-Game <path>]
param(
  [Parameter(Position=0)][string]$Cmd = 'status',
  [string]$Game = ''
)
$ErrorActionPreference = 'Stop'

# 2026-12-01 distribution: no hardcoded machine paths - auto-detect via Steam registry + libraryfolders.vdf when -Game absent.
function Find-Game {
  $roots = @()
  foreach ($hive in 'HKCU:\Software\Valve\Steam','HKLM:\SOFTWARE\Valve\Steam','HKLM:\SOFTWARE\WOW6432Node\Valve\Steam') {
    $p = (Get-ItemProperty $hive -ErrorAction SilentlyContinue).SteamPath
    if ($p) { $roots += $p.Replace('/','\') }
  }
  $libs = @()
  foreach ($r in $roots) {
    $libs += $r
    $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
      foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libs += $m.Groups[1].Value.Replace('\\','\') }
    }
  }
  foreach ($l in $libs) {
    $g = Join-Path $l 'steamapps\common\broken_arrow'
    if (Test-Path (Join-Path $g 'BrokenArrow.exe')) { return $g }
  }
  return $null
}
if (-not $Game) { $Game = Find-Game }
if (-not $Game -or -not (Test-Path (Join-Path $Game 'BrokenArrow.exe'))) {
  Write-Output 'GAME NOT FOUND: pass -Game <path> (Steam auto-detect failed)'; exit 4
}
$meta  = Join-Path $Game 'BrokenArrow_Data\il2cpp_data\Metadata\global-metadata.dat'
$dll   = Join-Path $Game 'GameAssembly.dll'
$delta = Join-Path $PSScriptRoot 'metapatch.delta.json'

# 官方后端入口：api / gate 家族，TLD 只认已知四个（避免把相邻字符串吞进来）。
$pattern   = 'https?://(?:api|gate(?:-[a-z0-9]+)?)\.brokenarrowgame\.(?:tech|ru|store|com)'
$localBase = 'http://127.0.0.1:5000'      # 21 B
$marker    = 'http://127.0.0.1:5000/ba-g' # 本工具指纹（游戏自带 local 串没有 /ba-g）

function Sha-Bytes([byte[]]$b) {
  $h = [Security.Cryptography.SHA256]::Create()
  try { return ([BitConverter]::ToString($h.ComputeHash($b)) -replace '-','').ToUpperInvariant() }
  finally { $h.Dispose() }
}
function Read-B([string]$p) { return ,([IO.File]::ReadAllBytes($p)) }
function Local-Url([int]$w) {
  if ($w -lt $localBase.Length) { throw "slot ${w}B < $($localBase.Length)B" }
  if ($w -eq $localBase.Length) { return $localBase }
  if ($w -ge $localBase.Length + 5) { return $localBase + '/ba-g' + ('x' * ($w - $localBase.Length - 5)) }
  return $localBase + '/' + ('x' * ($w - $localBase.Length - 1))
}
function Get-State([string]$s) {
  $t = [regex]::Matches($s, $pattern).Count
  $m = [regex]::Matches($s, [regex]::Escape($marker)).Count
  if ($t -gt 0 -and $m -gt 0) { return 'PARTIAL' }
  if ($t -gt 0) { return 'ORIGINAL' }
  if ($m -gt 0) { return 'PATCHED' }
  return 'UNKNOWN'
}
function Show-Hosts([string]$s) {
  $hosts = @{}
  foreach ($m in [regex]::Matches($s, 'https?://([A-Za-z0-9.-]*brokenarrowgame[A-Za-z0-9.-]*)')) {
    $k = $m.Groups[1].Value
    $hosts[$k] = 1 + $(if ($hosts.ContainsKey($k)) { $hosts[$k] } else { 0 })
  }
  if ($hosts.Count -eq 0) { Write-Output '  (文件中没有 brokenarrowgame 主机)' }
  foreach ($k in ($hosts.Keys | Sort-Object)) { Write-Output ("  host {0,-52} x{1}" -f $k, $hosts[$k]) }
}

# GameAssembly.dll 的 URL 副本检查：不把 156MB 全变成字符串，用 C# 做字节扫描。
if (-not ('BaScan' -as [type])) {
  Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
public static class BaScan {
  public static int[] Find(byte[] data, string needle) {
    byte[] pat = System.Text.Encoding.ASCII.GetBytes(needle);
    var hits = new List<int>();
    int n = data.Length, m = pat.Length;
    for (int i = 0; i + m <= n; i++) {
      if (data[i] != pat[0]) continue;
      int k = 1;
      while (k < m && data[i + k] == pat[k]) k++;
      if (k == m) hits.Add(i);
    }
    return hits.ToArray();
  }
}
'@
}
function Get-DllTargets([string]$path) {
  $out = @()
  if (-not (Test-Path $path)) { return $out }
  $b = Read-B $path
  foreach ($i in [BaScan]::Find($b, 'brokenarrowgame')) {
    $start = [Math]::Max(0, $i - 128)
    $end   = [Math]::Min($b.Length - 1, $i + 160)
    $s = [Text.Encoding]::ASCII.GetString($b, $start, $end - $start + 1)
    foreach ($m in [regex]::Matches($s, $pattern)) {
      $abs = $start + $m.Index
      if ($abs -le $i -and $i -lt $abs + $m.Length) { $out += [pscustomobject]@{ off = $abs; url = $m.Value } }
    }
  }
  return $out
}

$gameRunning = @(Get-Process -Name BrokenArrow -ErrorAction SilentlyContinue).Count -gt 0

if ($Cmd -eq 'status') {
  Write-Output ("game   : " + $Game)
  Write-Output ("delta  : " + $delta + $(if (Test-Path $delta) { ' (存在)' } else { ' (无)' }))
  if (Test-Path $meta) {
    $b = Read-B $meta
    $s = [Text.Encoding]::ASCII.GetString($b)
    $state = Get-State $s
    Write-Output ("file   : " + $meta)
    Write-Output ("  size : " + $b.Length)
    Write-Output ("  sha  : " + (Sha-Bytes $b))
    Write-Output ("  state: " + $state)
    $ms = [regex]::Matches($s, $pattern)
    foreach ($m in $ms) { Write-Output ("  target {0,-9} {1,-52} len={2}" -f $m.Index, $m.Value, $m.Length) }
    $mk = [regex]::Matches($s, [regex]::Escape($marker)).Count
    if ($mk -gt 0) { Write-Output ("  markers: " + $mk) }
    if ($state -eq 'UNKNOWN') { Show-Hosts $s }
  } else {
    Write-Output ("file   : " + $meta + " 不存在")
  }
  if (Test-Path $dll) {
    $db = Read-B $dll
    $dhits = [BaScan]::Find($db, 'brokenarrowgame')
    Write-Output ("file   : " + $dll)
    Write-Output ("  size : " + $db.Length)
    Write-Output ("  sha  : " + (Sha-Bytes $db))
    Write-Output ("  brokenarrowgame 命中: " + $dhits.Length)
    if ($dhits.Length -gt 0) {
      foreach ($t in (Get-DllTargets $dll)) { Write-Output ("  target {0,-9} {1}" -f $t.off, $t.url) }
    }
  } else {
    Write-Output ("file   : " + $dll + " 不存在")
  }
  exit 0
}

if ($gameRunning) { Write-Output 'REFUSE: BrokenArrow 正在运行 —— 先退游戏再改 metadata'; exit 2 }

if ($Cmd -eq 'apply') {
  if (-not (Test-Path $meta)) { Write-Output 'REFUSE: 找不到 global-metadata.dat'; exit 2 }
  $bytes = Read-B $meta
  $s = [Text.Encoding]::ASCII.GetString($bytes)
  $state = Get-State $s
  if ($state -eq 'PATCHED') { Write-Output 'already PATCHED - nothing to do'; exit 0 }
  if ($state -ne 'ORIGINAL') {
    Write-Output ("REFUSE: metadata state=$state（半补丁/认不出的文件，不写）")
    if ($state -eq 'UNKNOWN') { Show-Hosts $s }
    exit 2
  }
  $dllTargets = @(Get-DllTargets $dll)
  if ($dllTargets.Count -gt 0) {
    Write-Output ("REFUSE: GameAssembly.dll 里发现 {0} 处官方 URL（不自动改 DLL）" -f $dllTargets.Count)
    foreach ($t in $dllTargets[0..([Math]::Min(9, $dllTargets.Count - 1))]) { Write-Output ("  {0,-9} {1}" -f $t.off, $t.url) }
    exit 2
  }
  $ms = [regex]::Matches($s, $pattern)
  if ($ms.Count -eq 0) { Write-Output 'REFUSE: 找不到 api/gate 官方网址'; Show-Hosts $s; exit 2 }
  $hasApi = @($ms | Where-Object { $_.Value.StartsWith('https://api.') }).Count -gt 0
  $hasGate = @($ms | Where-Object { $_.Value.StartsWith('https://gate') }).Count -gt 0
  if (-not ($hasApi -and $hasGate)) { Write-Output 'REFUSE: 没有同时命中 api.* 与 gate*.*'; Show-Hosts $s; exit 2 }
  $patches = @()
  $buf = [byte[]]$bytes.Clone()
  foreach ($m in $ms) {
    if ($m.Length -lt $localBase.Length) { Write-Output ("REFUSE: {0} 只有 {1}B，放不下本机 URL" -f $m.Value, $m.Length); exit 2 }
    $new = Local-Url $m.Length
    $nb = [Text.Encoding]::ASCII.GetBytes($new)
    if ($nb.Length -ne $m.Length) { Write-Output ("FAIL: {0} -> {1}B 长度不等" -f $m.Value, $nb.Length); exit 3 }
    [Array]::Copy($nb, 0, $buf, $m.Index, $m.Length)
    [byte[]]$oldBytes = $bytes[$m.Index..($m.Index + $m.Length - 1)]
    $patches += [pscustomobject]@{ off = $m.Index; old = ([BitConverter]::ToString($oldBytes) -replace '-',''); new = ([BitConverter]::ToString($nb) -replace '-','') }
  }
  $newSha = Sha-Bytes $buf
  Write-Output ("would patch {0} 处  {1} -> {2}" -f $patches.Count, (Sha-Bytes $bytes).Substring(0,16), $newSha.Substring(0,16))
  $deltaObj = [pscustomobject]@{
    format = 2; game = $Game
    files = @([pscustomobject]@{ path = 'BrokenArrow_Data\il2cpp_data\Metadata\global-metadata.dat'; sha_before = (Sha-Bytes $bytes); sha_after = $newSha; patches = $patches })
  }
  $deltaObj | ConvertTo-Json -Depth 8 | Set-Content -Path $delta -Encoding UTF8
  [IO.File]::WriteAllBytes($meta, $buf)
  $chk = Read-B $meta
  if ((Sha-Bytes $chk) -ne $newSha) { Write-Output 'FAIL: 写后 sha 不符'; exit 3 }
  $chkS = [Text.Encoding]::ASCII.GetString($chk)
  if ([regex]::Matches($chkS, $pattern).Count -ne 0) { Write-Output 'FAIL: 写后仍有官方网址'; exit 3 }
  Write-Output ("APPLIED ok; 反向 Δ = " + $delta)
  exit 0
}

if ($Cmd -eq 'restore') {
  if (-not (Test-Path $delta)) { Write-Output ("REFUSE: 没有反向 Δ（" + $delta + "）"); exit 2 }
  $d = Get-Content $delta -Raw -Encoding UTF8 | ConvertFrom-Json
  if ($d.format -ne 2) { Write-Output ("REFUSE: Δ 格式 {0} 不是 2（旧版 Δ 只适用于旧游戏包）" -f $d.format); exit 2 }
  $changed = 0
  foreach ($f in $d.files) {
    $p = Join-Path $Game $f.path
    if (-not (Test-Path $p)) { Write-Output ("REFUSE: 找不到 " + $p); exit 2 }
    $b = Read-B $p
    $h = Sha-Bytes $b
    if ($h -eq $f.sha_before) { continue }
    if ($h -ne $f.sha_after) { Write-Output ("REFUSE: {0} sha={1} 与 Δ 记录的 patched={2} 不符" -f $p, $h.Substring(0,16), $f.sha_after.Substring(0,16)); exit 2 }
  }
  foreach ($f in $d.files) {
    $p = Join-Path $Game $f.path
    $b = Read-B $p
    if ((Sha-Bytes $b) -eq $f.sha_before) { continue }
    $buf = [byte[]]$b.Clone()
    foreach ($s1 in $f.patches) {
      $old = [byte[]]::new([int]($s1.old.Length / 2))
      for ($i = 0; $i -lt $old.Length; $i++) { $old[$i] = [Convert]::ToByte($s1.old.Substring($i*2,2),16) }
      [Array]::Copy($old, 0, $buf, [int]$s1.off, $old.Length)
    }
    if ((Sha-Bytes $buf) -ne $f.sha_before) { Write-Output ("FAIL: {0} 还原后 sha 不符（拒绝写盘）" -f $p); exit 3 }
    [IO.File]::WriteAllBytes($p, $buf)
    $changed++
  }
  if ($changed -eq 0) { Write-Output 'already ORIGINAL - nothing to do'; exit 0 }
  Write-Output ("RESTORED ok; {0} 文件已恢复为官方原件" -f $changed)
  exit 0
}

Write-Output 'usage: status|apply|restore [-Game <path>]'
exit 1
