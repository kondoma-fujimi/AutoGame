<#
.SYNOPSIS
  左右のスティックを、向きと長さ（ミリ秒）を決めて倒す。ボタンも押せる。
.DESCRIPTION
  MoveStick.ps1 -Steps "CR500" -Force                 右スティックを右へ 500ms（画面の向きを変える）
  MoveStick.ps1 -Steps "U2000,wait500,LU800" -Force   左スティックを上へ 2 秒、0.5 秒待って、左上へ 0.8 秒
  MoveStick.ps1 -Steps "A100" -Force                  A ボタンを 100ms
  アプリが 2 つ起動しているときは -AppId でプロセス番号を選ぶ
  左スティック: U D L R LU RU LD RD ／ 右スティック: CU CD CL CR ／ ボタン: A B X Y LB（L ボタン）RB（R ボタン）PLUS（+ ボタン） ZR LS（左スティックの押し込み） ／ 待つ: wait
  + でつなぐと同時に押す。MoveStick.ps1 -Steps "U+B120,U330,U+B120,U430,U+LS120,U3000" -Force
#>
param([Parameter(Mandatory=$true)][string]$Steps,[string]$Record,[string]$Shot,[switch]$Force,[int]$AppId=0)
$ErrorActionPreference='Stop'
if(-not $Force){ throw 'Switch へ操作を送ります。実行してよければ -Force を付けてください。' }
# キーは SwitchController.BuildManualReport の割り当て
$keys=@{ U=@(0x57); D=@(0x53); L=@(0x41); R=@(0x44); LU=@(0x41,0x57); RU=@(0x44,0x57); LD=@(0x41,0x53); RD=@(0x44,0x53)
  CU=@(0xC0); CD=@(0xBA); CL=@(0xBB); CR=@(0xDD); A=@(0x48); B=@(0x4A); X=@(0x4B); Y=@(0x4C); LB=@(0x59); RB=@(0x55); PLUS=@(0x54); ZR=@(0x4F); LS=@(0x51); WAIT=@() }
$plan=@(foreach($s in $Steps -split ','){
  if($s.Trim() -notmatch '^([A-Za-z]+(?:\+[A-Za-z]+)*)(\d+)$'){ throw "「$s」は分かりません" }
  $name=$Matches[1]; $ms=[int]$Matches[2]; $parts=@($name -split '\+')
  if(@($parts|?{-not $keys.ContainsKey($_)}).Count){ throw "「$s」は分かりません" }
  if($ms -gt 10000){ throw '1 回は 10000ms までです' }
  @{Name=$name.ToUpper();Ms=$ms;Keys=@($parts|%{$keys[$_]}|select -Unique)}
})
$text=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\AutoGameDebug.ps1'))
$body=$text.Substring(0,$text.IndexOf('#MAIN')); $body=$body.Substring($body.IndexOf("`$ErrorActionPreference = 'Stop'"))
$ProcessId=$AppId
. ([scriptblock]::Create($body))
$app=Get-AppProcess; if(-not $app){ throw 'アプリが起動していません' }
if(@(Get-Dialogs $app.Id).Count){ throw 'アプリにダイアログが出ています' }
$game=Open-Screen $app.Id 'game'; $logWindow=Open-Screen $app.Id 'log'
$before=@(Get-LogLines $logWindow)
[void][AutoGameDebugNative]::SetForegroundWindow([IntPtr]$game.Current.NativeWindowHandle)
if(-not (Wait-For { [AutoGameDebugNative]::ForegroundProcess() -eq $app.Id } 1)){ try{$game.SetFocus()}catch{} }
if(-not (Wait-For { [AutoGameDebugNative]::ForegroundProcess() -eq $app.Id } 2)){ throw 'アプリを前面にできなかったので、送っていません' }
$done=@()
foreach($p in $plan){
  if([AutoGameDebugNative]::ForegroundProcess() -ne $app.Id){ throw 'アプリが前面から外れたので、送るのをやめました' }
  $start=Get-Date; $sw=[Diagnostics.Stopwatch]::StartNew()
  try{
    foreach($k in $p.Keys){ [AutoGameDebugNative]::keybd_event([byte]$k,0,0,[UIntPtr]::Zero) }
    while($sw.ElapsedMilliseconds -lt $p.Ms){
      if($p.Keys.Count -and [AutoGameDebugNative]::ForegroundProcess() -ne $app.Id){ throw 'アプリが前面から外れたので、途中で離しました' }
      [Threading.Thread]::Sleep(1)
    }
  } finally { foreach($k in $p.Keys){ [AutoGameDebugNative]::keybd_event([byte]$k,0,2,[UIntPtr]::Zero) } }
  $done+="$($start.ToString('HH:mm:ss')) $($p.Name) $($p.Ms)ms"
}
Start-Sleep -Milliseconds 700
$signals=@(Get-AddedLines $before (Get-LogLines $logWindow) | ?{ $_ -match 'コントローラー信号' })
$signals
if(@($plan|?{$_.Keys.Count}).Count -and -not $signals.Count){ throw '信号がログに出ていません。接続を確かめてください' }
if($Record){ [IO.File]::AppendAllText($Record,(($done|%{"- $_`r`n"}) -join ''),(New-Object System.Text.UTF8Encoding $false)) }
if($Shot){ Save-Shot $game $Shot; $Shot }
