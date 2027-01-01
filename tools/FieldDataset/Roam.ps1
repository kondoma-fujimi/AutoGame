<#
.SYNOPSIS
  フィールドを歩いてポケモンにぶつかり、画面と操作を記録する。使い方と注意は README.md の 10。
.DESCRIPTION
  Roam.ps1 -Seconds 540 -Force
  Roam.ps1 -Checked -Force   もう戦闘が始まっている時。相手が普通の色だと目で確かめてから付ける
  Roam.ps1 -Ways S-E -Force   南へ 40 秒進んで 2 分探す（4 回戦ったら切り上げる）、東へ進んで探す、をくり返す（N NE E SE S SW W NW）
  Roam.ps1 -Known species.pt -Force   TrainSpecies.py の結果で、もう十分集まった種類を追わない
  Roam.ps1 -Area savanna -Visits visits.json -Force   まだ探していない所へ順に行って探し、回った所を visits.json に残す
  コライドンに乗って動く。歩く時は -OnFoot
  アプリが 2 つ起動しているときは -AppId でプロセス番号を選ぶ
#>
param([int]$Seconds=540,[int]$AppId=0,[string]$Python='D:\AutoGameAI\venv\Scripts\python.exe',[ValidatePattern('^([NSEW]{1,2}(-[NSEW]{1,2})*)?$')][string]$Ways='',[string]$Known='',[ValidateSet('','savanna','coastal','canyon','polar')][string]$Area='',[string]$Visits='',[switch]$OnFoot,[switch]$Checked,[switch]$Force)
$ErrorActionPreference='Stop'
if(-not $Force){ throw 'Switch へ操作を送り、ポケモンと戦闘します。実行してよければ -Force を付けてください。' }
$debug=Join-Path $PSScriptRoot '..\AutoGameDebug.ps1'
$apps=@(Get-Process AutoGameApprication -ErrorAction SilentlyContinue | Where-Object { -not $AppId -or $_.Id -eq $AppId })
if($apps.Count -ne 1){ throw 'アプリが 1 つに決まりません。起動しているか確かめ、2 つあれば -AppId で選んでください' }
$app=$apps[0].Id
& $debug open recorder -ProcessId $app | Out-Null
if(@(& $debug controls recorder -ProcessId $app) -match '記録停止'){ throw '記録がもう始まっています。止めてから実行してください' }
& $debug set recorder -Control FpsComboBox -Value '5枚/秒' -ProcessId $app -Force | Out-Null
& $debug set recorder -Control SizeComboBox -Value '1280×720' -ProcessId $app -Force | Out-Null
$halt=Join-Path $PSScriptRoot 'Roam.stop'; if(Test-Path $halt){ Remove-Item $halt }
& $debug click recorder -Control StartStopButton -ProcessId $app -Force | Select-Object -Last 1
try{
  Start-Sleep 2
  $ErrorActionPreference='Continue'
  & $Python (Join-Path $PSScriptRoot 'Roam.py') $Seconds $app (Join-Path (Split-Path $apps[0].Path) 'dataset') "ways=$Ways" "known=$Known" "area=$Area" "visits=$Visits" $(if(-not $OnFoot){'ride'}) $(if($Checked){'checked'}) 2>$null
} finally {
  & $debug click recorder -Control StartStopButton -ProcessId $app -Force | Select-Object -Last 1
  & $debug shot game -ProcessId $app | Select-Object -Last 1
}
