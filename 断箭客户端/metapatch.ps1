# metapatch.ps1 - client REST redirect (port of metapatch.py, no Python needed).
# Usage: powershell -File metapatch.ps1 status|apply|restore [-Game <path>]
param(
  [Parameter(Position=0)][string]$Cmd = 'status',
  [string]$Game = 'D:\Steam\steamapps\common\broken_arrow'
)
$ErrorActionPreference = 'Stop'
$meta = Join-Path $Game 'BrokenArrow_Data\il2cpp_data\Metadata\global-metadata.dat'
$shaOrig = '13B16D66497597BAB9047228122CAA6295C92496300295BFA77D4A3E78EE8C9E'
$apiSlots = @(1042714, 14709349, 14709416)   # 32B
$gateSlots = @(1043643, 14709449)           # 31B
$urlApi  = [Text.Encoding]::ASCII.GetBytes('https://api.brokenarrowgame.tech')
$urlGate = [Text.Encoding]::ASCII.GetBytes('https://gate.brokenarrowgame.ru')
$patchApi  = [Text.Encoding]::ASCII.GetBytes('http://127.0.0.1:5000/ba-gxxxxxx')  # 32
$patchGate = [Text.Encoding]::ASCII.GetBytes('http://127.0.0.1:5000/ba-gxxxxx')  # 31
$delta = Join-Path $PSScriptRoot 'metapatch.delta.json'
# known PATCHED sha (same game build + same patch bytes => same across machines); no delta needed
$shaPatched = '61546FCA5B7B7E1BBD117CC80C25A5B1C0B139C62F03B293A02AB2EBD9948BA9'

function Sha($b){ (Get-FileHash -InputStream ([IO.MemoryStream]::new($b)) -Algorithm SHA256).Hash }
function Read-B { [IO.File]::ReadAllBytes($meta) }
function Slots($b){
  $r = @()
  foreach($o in $apiSlots){ $r += ,@($o,32,$b[$o..($o+31)]) }
  foreach($o in $gateSlots){ $r += ,@($o,31,$b[$o..($o+30)]) }
  return $r
}
function Same($a,$b){ if($a.Length -ne $b.Length){return $false}; for($i=0;$i -lt $a.Length;$i++){ if($a[$i] -ne $b[$i]){return $false} }; return $true }

$b = Read-B
$h = Sha $b
if ($Cmd -eq 'status') {
  $kind = if ($h -eq $shaOrig) {'ORIGINAL'} else {'PATCHED/UNKNOWN'}
  Write-Output ("state={0} sha={1}" -f $kind,$h)
  foreach($s in Slots $b){ Write-Output ("  slot {0} ({1}B): {2}" -f $s[0],$s[1],[Text.Encoding]::ASCII.GetString($s[2]).TrimEnd([char]0)) }
  exit 0
}
if ($Cmd -eq 'apply') {
  if ($h -ne $shaOrig) {
    if ($h -eq $shaPatched) { Write-Output 'already PATCHED - ok'; exit 0 }
    if (Test-Path $delta) { $d0 = Get-Content $delta -Raw | ConvertFrom-Json; if ($h -eq $d0.sha_patched) { Write-Output 'already PATCHED - ok'; exit 0 } }
    Write-Output "REFUSE: not ORIGINAL sha=$h"; exit 2
  }
  foreach($s in Slots $b){ $exp = if($s[1] -eq 32){$urlApi}else{$urlGate}; if(-not (Same $s[2] $exp)){ Write-Output "REFUSE slot $($s[0]) mismatch"; exit 2 } }
  $buf = $b.Clone()
  $d = @{ sha_original=$h; slots=@() }
  foreach($s in Slots $b){
    $new = if($s[1] -eq 32){$patchApi}else{$patchGate}
    $d.slots += ,@{ off=$s[0]; width=$s[1]; old=([BitConverter]::ToString($s[2]) -replace '-','') }
    [Array]::Copy($new,0,$buf,$s[0],$s[1])
  }
  $d.sha_patched = Sha $buf
  [IO.File]::WriteAllBytes($meta,$buf)
  $d | ConvertTo-Json -Depth 5 | Set-Content $delta -Encoding UTF8
  if ((Sha (Read-B)) -ne $d.sha_patched) { Write-Output 'FAIL write verify'; exit 3 }
  Write-Output "APPLIED ok delta=$delta"
  exit 0
}
if ($Cmd -eq 'restore') {
  if ($h -eq $shaOrig) { Write-Output 'already ORIGINAL'; exit 0 }
  $buf = $b.Clone()
  if (Test-Path $delta) {
    $d = Get-Content $delta -Raw | ConvertFrom-Json
    if ($h -ne $d.sha_patched) { Write-Output "REFUSE sha=$h != patched"; exit 2 }
    foreach($s in $d.slots){ $old = [byte[]]::new($s.width); for($i=0;$i -lt $s.width;$i++){ $old[$i]=[Convert]::ToByte($s.old.Substring($i*2,2),16) }; [Array]::Copy($old,0,$buf,$s.off,$s.width) }
  } elseif ($h -eq $shaPatched) {
    # no-delta fallback: write official URLs back into the slots
    foreach($o in $apiSlots){ [Array]::Copy($urlApi,0,$buf,$o,32) }
    foreach($o in $gateSlots){ [Array]::Copy($urlGate,0,$buf,$o,31) }
  } else { Write-Output "REFUSE sha=$h unknown"; exit 2 }
  [IO.File]::WriteAllBytes($meta,$buf)
  if ((Sha (Read-B)) -ne $shaOrig) { Write-Output 'FAIL restore verify'; exit 3 }
  Write-Output 'RESTORED ok sha==ORIGINAL'
  exit 0
}
Write-Output 'usage: status|apply|restore [-Game path]'
exit 1