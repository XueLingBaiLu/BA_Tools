# pktmon_game_filters.ps1 — 只抓游戏包（UDP＋官方 IP 段过滤）
# 用法（须提权）: powershell -File pktmon_game_filters.ps1 -Mode test|arm|stop|go [-Etl <path>]
#   test = 装过滤器(含临时LAN)→起捕→发LAN探针(正控)→停捕
#   arm  = 装13个游戏过滤器→起捕
#   stop = 停捕
#   go   = test 正控→etl2pcap→filter_check 判绿→才 arm 正式抓包（一次 UAC 全完成）
# IP 段来源：11-27/28/29 三天官方日志 ServerIp/ConnectionIp/proxy 实测汇总（13 个 /16）。
# 端口每局动态（p:/pp:）且 pktmon -p 不支持范围 ⇒ 按 IP 段过滤。
# 防漏包判据：游戏在跑但捕获 0 包 ⇒ 读新日志 IP 补 filter（或回退全量）。
param(
  [ValidateSet('test','arm','stop','go')][string]$Mode = 'arm',
  [string]$Etl = 'D:\断箭模组制作\断箭服务端\captures\cap-game.etl',
  [string]$Log = 'D:\断箭模组制作\断箭服务端\captures\pktmon-filters.log'
)
$subs = @('38.244.0.0/16','92.63.0.0/16','38.180.0.0/16','74.50.0.0/16','5.129.0.0/16',
          '79.174.0.0/16','104.129.0.0/16','80.74.0.0/16','195.140.0.0/16','185.132.0.0/16',
          '37.9.0.0/16','155.212.0.0/16','147.45.0.0/16')
$py = 'D:\断箭模组制作\断箭数据库编辑器\.venv\Scripts\python.exe'
$cap = 'D:\断箭模组制作\断箭服务端\captures'
"=== $Mode $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') ===" | Out-File $Log -Encoding utf8
if ($Mode -eq 'stop') { pktmon stop 2>&1 | Out-File $Log -Append -Encoding utf8; exit 0 }

function Install-Filters([bool]$withLan) {
  pktmon filter remove 2>&1 | Out-File $Log -Append -Encoding utf8
  $i = 0
  foreach ($s in $subs) { $i++; pktmon filter add "game$i" -t UDP -i $s 2>&1 | Out-File $Log -Append -Encoding utf8 }
  if ($withLan) { pktmon filter add 'temp-lan' -t UDP -i '192.168.0.0/24' 2>&1 | Out-File $Log -Append -Encoding utf8 }
  pktmon filter list 2>&1 | Out-File $Log -Append -Encoding utf8
}

if ($Mode -eq 'arm') {
  Install-Filters $false
  pktmon start --capture --pkt-size 0 --comp nics -f $Etl --file-size 4096 2>&1 | Out-File $Log -Append -Encoding utf8
  'ARMED' | Out-File $Log -Append -Encoding utf8
  exit 0
}

# test / go：正控流程
$testEtl = "$cap\cap-filter-test.etl"
$testPcap = "$cap\cap-filter-test.pcap"
Install-Filters $true
pktmon start --capture --pkt-size 0 --comp nics -f $testEtl --file-size 512 2>&1 | Out-File $Log -Append -Encoding utf8
Start-Sleep -Seconds 2
$u = New-Object System.Net.Sockets.UdpClient
for ($k = 0; $k -lt 5; $k++) {
  $b = [Text.Encoding]::ASCII.GetBytes('FILTER-POSITIVE-CONTROL')
  $u.Send($b, $b.Length, '192.168.0.1', 31999) | Out-Null
  Start-Sleep -Milliseconds 300
}
$u.Close()
'probe sent x5' | Out-File $Log -Append -Encoding utf8
Start-Sleep -Seconds 6
pktmon stop 2>&1 | Out-File $Log -Append -Encoding utf8
if ($Mode -eq 'test') { exit 0 }

# go：判绿才 arm
pktmon etl2pcap $testEtl -o $testPcap 2>&1 | Out-File $Log -Append -Encoding utf8
& $py 'D:\断箭模组制作\_work_db\filter_check.py' $testPcap 2>&1 | Out-File $Log -Append -Encoding utf8
if ((Get-Content $Log -Raw -Encoding UTF8) -match 'CONTROL PASS') {
  Install-Filters $false
  pktmon start --capture --pkt-size 0 --comp nics -f $Etl --file-size 4096 2>&1 | Out-File $Log -Append -Encoding utf8
  'ARMED' | Out-File $Log -Append -Encoding utf8
} else {
  'NOT ARMED (control fail)' | Out-File $Log -Append -Encoding utf8
}