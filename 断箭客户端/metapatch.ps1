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
# 反向 Δ 的落点见下面的 Get-DeltaPath()：**每个游戏一份**的共享文件，不再绑在脚本旁边
# （2026-12-05：从前写在 $PSScriptRoot ⇒ "服务端包里打补丁、客户端包里点还原"永远找不到 Δ）。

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

function Get-DeltaPath([string]$game) {
  # 每个游戏一份：%LOCALAPPDATA%\BA_Mod_Maker\delta\<游戏根路径的小写 sha 前16>.json
  # 为什么不在脚本旁边：这个工具分**服务端包**和**客户端包**两份发出去，两份都会打/还原同一个
  # 游戏的 metadata —— Δ 若绑在各自文件夹里，"一边打、另一边还原"就找不到，还原直接 REFUSE。
  $dir = Join-Path $env:LOCALAPPDATA 'BA_Mod_Maker\delta'
  try { New-Item -ItemType Directory -Path $dir -Force | Out-Null } catch { return (Join-Path $PSScriptRoot 'metapatch.delta.json') }
  $key = (Sha-Bytes ([Text.Encoding]::UTF8.GetBytes($game.ToLowerInvariant()))).Substring(0, 16)
  return (Join-Path $dir ($key + '.json'))
}
$legacyDelta = Join-Path $PSScriptRoot 'metapatch.delta.json'
$delta = Get-DeltaPath $Game
# ❗ 旧位置那份**只给 restore 读**（兼容老包打过的补丁）；apply 一律写共享落点 ——
#    若 apply 也退到旧位置，打进 zip 的那份 Δ 会一直盖着共享落点，两个包还是各写各的。
if ($Cmd -eq 'restore' -and -not (Test-Path $delta) -and (Test-Path $legacyDelta)) { $delta = $legacyDelta }

# --------------------------------------------------------------------------- #
# 官方端点表 + 按长度重建（**不依赖任何本机记录**的还原路）
#
# 补丁是**等长替换**：`https://api.brokenarrowgame.tech`（32B）换成 `http://127.0.0.1:5000/ba-gxxxxxx`
# （也 32B）。所以槽的**长度**就等于原来那个官方 URL 的长度。
# 下面这 8 个串是**实测**（1.3.0.1 的 global-metadata.dat：17 处目标、8 个不同串，长度互不相同，
# 复算 `_work/probe_portable_restore.py`：按长度重建后 sha 与官方 `ABF3C381…` 逐字节相同）。
# ⇒ 换机器 / 清过 LocalAppData / 游戏更新过之后，只要槽还是我们那个 `/ba-g` 标记，就能照长度写回去。
# ⛔ 长度不在表里、或同一长度对应两个不同官方串 ⇒ 一律拒绝（不猜）。
# ⚠️ 同一长度换了**另一个**官方串（例：官方把 `.ru` 换成等长的 `.eu`）这种更新，长度表**看不出来** ——
#    那时只能靠 Steam 验证；本表按游戏版本更新（每次发版重测这张表）。
$officialUrls = @(
  'https://api.brokenarrowgame.ru',                    # 30
  'https://api.brokenarrowgame.store',                 # 33
  'https://api.brokenarrowgame.tech',                  # 32
  'https://gate-china.brokenarrowgame.store',          # 40
  'https://gate-pte.brokenarrowgame.ru',               # 35
  'https://gate-rc.brokenarrowgame.ru',                # 34
  'https://gate-thailand.brokenarrowgame.store',       # 43
  'https://gate.brokenarrowgame.ru'                    # 31
)
$officialByLength = @{}
foreach ($u in $officialUrls) {
  $len = $u.Length
  if ($officialByLength.ContainsKey($len)) { $officialByLength[$len] = '' }   # 同长两个 ⇒ 留空 = 不可判
  else { $officialByLength[$len] = $u }
}
# 本机补齐后的地址形态：`http://127.0.0.1:5000/ba-g` + 若干 x（长度 = 原官方 URL 长度）。
# ❗ 必须带 `/ba-g` 才算我们的：官方文件里本来就有 **4 处**裸 `http://127.0.0.1:5000`（实测，游戏自己的
#    本地后端默认值），那 4 处一个字节都不许动 —— 还原完之后文件里本机地址必须**正好剩这 4 处**。
$localMarker = 'http://127\.0\.0\.1:5000/ba-gx*'
$officialBareHostCount = 4
$script:reconstructNote = ''

function Restore-ByTable([byte[]]$bytes) {
  $script:reconstructNote = ''
  $s = [Text.Encoding]::ASCII.GetString($bytes)
  $ms = [regex]::Matches($s, $localMarker)
  if ($ms.Count -eq 0) { $script:reconstructNote = '没有本机标记可重建'; return $null }
  $buf = [byte[]]$bytes.Clone()
  foreach ($m in $ms) {
    $len = $m.Length
    if (-not $officialByLength.ContainsKey($len) -or -not $officialByLength[$len]) {
      $script:reconstructNote = ('长度 ' + $len + ' 没有唯一对应（本机 URL 太长/太短，或官方改了域名家族）')
      return $null
    }
    $nb = [Text.Encoding]::ASCII.GetBytes($officialByLength[$len])
    if ($nb.Length -ne $len) { $script:reconstructNote = ('长度 ' + $len + ' 表内串长不符'); return $null }
    [Array]::Copy($nb, 0, $buf, $m.Index, $nb.Length)
  }
  # 重建完再数一遍：文件里的本机地址必须**正好剩官方自带的那 4 处裸地址**。
  # 多了就说明还有一处"认不出来的本机地址"（例：字节被改坏、补丁只写了一半）——
  # 那时**拒绝写盘**，否则会把"少还原一处"的文件当成功写下去
  # （`_work\test_metapatch_portable_restore.ps1` 场景 2 抓到的就是这个洞）。
  $rest = [Text.Encoding]::ASCII.GetString($buf)
  $hostsLeft = [regex]::Matches($rest, 'http://127\.0\.0\.1:5000').Count
  if ($hostsLeft -ne $officialBareHostCount) {
    $script:reconstructNote = ('还原后还剩 ' + $hostsLeft + ' 处本机地址（官方件是 ' + $officialBareHostCount + ' 处）—— 有一处不是 /ba-g 标记，认不出原样')
    return $null
  }
  $script:reconstructNote = ('重建 ' + $ms.Count + ' 处')
  return , $buf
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
    # 目标条数单独一行：**游戏更新后先看这个数**（实测 1.3.0.1 是 17 处）。
    # 数掉了说明官方改了域名家族 —— 这一版只认 api*/gate* 两族（见文件头），
    # 掉了几个就等于有几个端点这次没被指到本机（不是"还原失败"，是"覆盖变少"）。
    Write-Output ("  targets: " + $ms.Count)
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
    # 至少要塞得下 `http://127.0.0.1:5000/ba-g`（26B）：短于这个宽度就只能写一个**没有标记**的
    # 本机地址，那种槽"看起来不像打过补丁"，既没法被 Get-State 认出来，也没法按长度表重建
    # （2026-12-06 定：宁可当场拒绝，也不要写一个以后还原不掉的槽）。今天 17 处都是 30~43B。
    if ($m.Length -lt ($localBase.Length + 5)) { Write-Output ("REFUSE: {0} 只有 {1}B，放不下带标记的本机 URL（至少 {2}B）" -f $m.Value, $m.Length, ($localBase.Length + 5)); exit 2 }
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
  # ① 先按**内容**判状态：文件已经是官方件 ⇒ 根本不需要 Δ，直接算成功（exit 0）。
  #    2026-12-05 用户报「还原不了官方」的一条真因就在这里：先跑过 Steam「验证完整性」之后，
  #    文件已经是官方件，而这一步从前**先**要求 Δ ⇒ REFUSE，用户看到的就是"还原失败"。
  if (-not (Test-Path $meta)) { Write-Output ("REFUSE: 找不到 " + $meta); exit 2 }
  $b = Read-B $meta
  $state = Get-State ([Text.Encoding]::ASCII.GetString($b))
  if ($state -eq 'ORIGINAL') { Write-Output 'already ORIGINAL - nothing to do'; exit 0 }
  $hint = 'Steam -> Broken Arrow -> Properties -> Installed Files -> Verify integrity'

  # ② 有可用 Δ 就先走 Δ（**最精确**：当时那份文件逐字节回来，连"未来版本新增的 URL"都覆盖）
  $deltaNote = 'no delta'
  if (Test-Path $delta) {
    $d = $null
    try { $d = Get-Content $delta -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $d = $null }
    if ($null -eq $d -or $d.format -ne 2) {
      $deltaNote = ('delta unusable (format=' + $d.format + ')')
    } else {
      $allMatch = $true
      foreach ($f in $d.files) {
        $p = Join-Path $Game $f.path
        if (-not (Test-Path $p)) { Write-Output ("REFUSE: 找不到 " + $p); exit 2 }
        $h = Sha-Bytes (Read-B $p)
        if ($h -eq $f.sha_before) { continue }
        if ($h -ne $f.sha_after) { $allMatch = $false; $deltaNote = ('delta stale (' + $h.Substring(0,8) + ' != ' + $f.sha_after.Substring(0,8) + ')') }
      }
      if ($allMatch) {
        $changed = 0
        foreach ($f in $d.files) {
          $p = Join-Path $Game $f.path
          $fb = Read-B $p
          if ((Sha-Bytes $fb) -eq $f.sha_before) { continue }
          $buf = [byte[]]$fb.Clone()
          foreach ($s1 in $f.patches) {
            $old = [byte[]]::new([int]($s1.old.Length / 2))
            for ($i = 0; $i -lt $old.Length; $i++) { $old[$i] = [Convert]::ToByte($s1.old.Substring($i*2,2),16) }
            [Array]::Copy($old, 0, $buf, [int]$s1.off, $old.Length)
          }
          if ((Sha-Bytes $buf) -ne $f.sha_before) { Write-Output ("FAIL: {0} 还原后 sha 不符（拒绝写盘）" -f $p); exit 3 }
          [IO.File]::WriteAllBytes($p, $buf)
          $changed++
        }
        Write-Output ("RESTORED ok (delta); {0} 文件已恢复为官方原件" -f $changed)
        exit 0
      }
    }
  }

  # ③ **没有可用 Δ 也要能还原**（用户 2026-12-06：「换了机器就还原不了，不可接受，因为软件是要分发出去的」）。
  #    依据是补丁本身的性质：**等长替换** ⇒ 每个槽的**长度**就是它原来那个官方 URL 的长度；
  #    本版官方文件里 8 个官方 URL 的长度互不相同（实测）⇒ 长度能唯一映射回原文。
  #    所以只靠脚本里那张官方端点表 + 本机标记 `/ba-g`，就能逐字节重建 —— **不依赖任何本机记录**。
  #    ⛔ 长度在表里找不到 / 同长有两个官方串 ⇒ 拒绝（绝不猜着写）。
  $rebuilt = Restore-ByTable $b
  if ($null -ne $rebuilt) {
    $chkS = [Text.Encoding]::ASCII.GetString($rebuilt)
    if ([regex]::Matches($chkS, $localMarker).Count -ne 0) { Write-Output 'FAIL: 重建后还有本机标记（拒绝写盘）'; exit 3 }
    if ((Get-State $chkS) -ne 'ORIGINAL') { Write-Output 'FAIL: 重建后仍不是官方状态（拒绝写盘）'; exit 3 }
    [IO.File]::WriteAllBytes($meta, $rebuilt)
    $h2 = Sha-Bytes (Read-B $meta)
    if ($h2 -ne (Sha-Bytes $rebuilt)) { Write-Output 'FAIL: 写后 sha 不符'; exit 3 }
    Write-Output ("RESTORED ok (rebuilt by length table; " + $script:reconstructNote + "); sha=" + $h2)
    Write-Output ("  注意：这次没用任何本机记录（Δ 状态：" + $deltaNote + "）—— 换机器/清过缓存照样能还原")
    exit 0
  }

  Write-Output ("REFUSE: 这个文件现在是 {0}，Δ 不可用（{1}），长度表也对不上（{2}）—— 用 {3} 还原" -f $state, $deltaNote, $script:reconstructNote, $hint)
  exit 2
}

Write-Output 'usage: status|apply|restore [-Game <path>]'
exit 1
