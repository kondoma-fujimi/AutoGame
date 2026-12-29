<#
.SYNOPSIS
  Switch のスリープ防止。操作が 10 分なかったら、左スティックを右 50ms・左 50ms 動かす。
.DESCRIPTION
  KeepSwitchAwake.ps1 run      10 分ごとにずっと繰り返す（1 つだけ動く）
  KeepSwitchAwake.ps1 once     今すぐ 1 回だけ動かす
  KeepSwitchAwake.ps1 pause    止める（デバッグや操作の前に）。戻し忘れに備え、60 分で自動的に再開する
  KeepSwitchAwake.ps1 resume   再開する。10 分数え直す
  KeepSwitchAwake.ps1 stop     run を終わらせる
  KeepSwitchAwake.ps1 status   状態と最近の記録
  アプリの Manual 操作のキー（D=右、A=左）を使う。アプリの起動や接続はしない。
  ほかの窓が前にあってアプリを前面にできない時は、「移動」の画面でルート「スリープ防止」を再生して動かす。
  -AppId  アプリが 2 つ動いている時に、使う方の PID を指定する
#>
param([ValidateSet('run','once','pause','resume','stop','status')][string]$Mode='status',[double]$Minutes=10,[int]$AppId=0)
$ErrorActionPreference='Stop'
# 記録と、止める・再開の合図は ドキュメント\AutoGame\KeepAwake に置く
$dir=Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'AutoGame\KeepAwake'; [void](New-Item -ItemType Directory -Force $dir)
 $pauseFile="$dir\pause"; $stopFile="$dir\stop"; $resumeFile="$dir\resumed"; $record="$dir\log.txt"
$utf8=New-Object System.Text.UTF8Encoding $false
function Note($t){ $line="$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $t"; $line; [IO.File]::AppendAllText($record,"$line`r`n",$utf8) }
function Test-Paused { (Test-Path $pauseFile) -and ((Get-Date)-(Get-Item $pauseFile).LastWriteTime).TotalMinutes -lt 60 }
function Test-Running { $m=$null; if([Threading.Mutex]::TryOpenExisting('Local\AutoGameKeepSwitchAwake',[ref]$m)){ $m.Dispose(); $true } else { $false } }
switch($Mode){
  'pause'  { [IO.File]::WriteAllText($pauseFile,''); (Get-Item $pauseFile).LastWriteTime=Get-Date; Note '止めました'; return }
  'resume' { if(Test-Path $pauseFile){Remove-Item $pauseFile}; [IO.File]::WriteAllText($resumeFile,''); (Get-Item $resumeFile).LastWriteTime=Get-Date; Note '再開しました'; if(-not (Test-Running)){'注意: run が動いていません'}; return }
  'stop'   { if(Test-Running){[IO.File]::WriteAllText($stopFile,'')}else{'run は動いていません'}; return }
  'status' { "繰り返し: $(if(Test-Running){'動作中'}else{'動いていない'})$(if(Test-Paused){'（一時停止中）'})"; if(Test-Path $record){Get-Content $record -Tail 6 -Encoding UTF8}; return }
}
# アプリを操作する関数は AutoGameDebug.ps1 のもの（#MAIN より前）を使う
$text=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\AutoGameDebug.ps1'))
$body=$text.Substring(0,$text.IndexOf('#MAIN')); $body=$body.Substring($body.IndexOf("`$ErrorActionPreference = 'Stop'"))
$ProcessId=$AppId
. ([scriptblock]::Create($body))
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices;
public static class KeepAwakeNative {
  [StructLayout(LayoutKind.Sequential)] struct LII { public uint cbSize, dwTime; }
  [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LII i);
  public static double IdleSeconds(){ var i=new LII(); i.cbSize=8; GetLastInputInfo(ref i); return unchecked((uint)Environment.TickCount-i.dwTime)/1000.0; }
}
"@
function Get-Signals($id){ @(Get-LogLines (Open-Screen $id 'log') | ?{$_ -match 'コントローラー信号'}) }
function Get-LastSignalTime($id){
  $last=Get-Signals $id | select -Last 1
  if($last -and $last -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)'){ [datetime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',$null) } else { [datetime]::MinValue }
}
function Hold([byte]$key){
  if([AutoGameDebugNative]::ForegroundProcess() -ne $script:appId){ throw 'アプリが前面から外れたので、送るのをやめました' }
  $sw=[Diagnostics.Stopwatch]::StartNew()
  [AutoGameDebugNative]::keybd_event($key,0,0,[UIntPtr]::Zero)
  try { while($sw.ElapsedMilliseconds -lt 50){ [Threading.Thread]::Sleep(1) } } finally { [AutoGameDebugNative]::keybd_event($key,0,2,[UIntPtr]::Zero) }
}
$routeName='スリープ防止'
# 前面にしなくても送れる方法。「移動」の画面のルート（右 50ms・左 50ms）を再生する
function Invoke-RouteNudge($id){
  $A=[Windows.Automation.AutomationElement]; $nav=Open-Screen $id 'nav'
  $find={ param($n) $nav.FindFirst('Descendants',(New-Object Windows.Automation.PropertyCondition($A::AutomationIdProperty,$n))) }
  $list=& $find 'RouteList'
  # 一覧の見えていない行も含めて、上から順に探す
  $box=$list.GetCurrentPattern([Windows.Automation.ItemContainerPattern]::Pattern); $item=$null; $target=$null
  while($item=$box.FindItemByProperty($item,$null,$null)){
    $v=$null; if($item.TryGetCurrentPattern([Windows.Automation.VirtualizedItemPattern]::Pattern,[ref]$v)){ $v.Realize() }
    if($item.Current.Name.StartsWith("$routeName（")){ $target=$item; break } }
  if(-not $target){ throw "「移動」の画面にルート「$routeName」がありません" }
  $target.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
  $play=& $find 'PlayButton'; if(-not $play.Current.IsEnabled){ throw 'ほかの移動が実行中です' }
  $play.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep 2
}
function Invoke-Nudge {
  $app=Get-AppProcess; if(-not $app){ throw 'アプリが起動していません' }
  $script:appId=$app.Id
  if(@(Get-Dialogs $app.Id).Count){ throw "アプリにダイアログが出ています: $(Get-DialogText @(Get-Dialogs $app.Id)[0])" }
  $since=(Get-Date).AddSeconds(-1); $script:how='キー'
  try{
  # PC で文字を打っている最中なら、その文字がゲームに送られないよう手が止まるのを待つ
  if(-not (Wait-For { [KeepAwakeNative]::IdleSeconds() -ge 5 } 120)){ throw 'PC が操作中です' }
  $game=Open-Screen $app.Id 'game'; [void](Open-Screen $app.Id 'log')
  $previous=[AutoGameDebugNative]::GetForegroundWindow()
  $since=(Get-Date).AddSeconds(-1)
  try {
    [void][AutoGameDebugNative]::SetForegroundWindow([IntPtr]$game.Current.NativeWindowHandle)
    if(-not (Wait-For { [AutoGameDebugNative]::ForegroundProcess() -eq $app.Id } 1)){ try{$game.SetFocus()}catch{} }
    if(-not (Wait-For { [AutoGameDebugNative]::ForegroundProcess() -eq $app.Id } 2)){ throw 'アプリを前面にできませんでした' }
    Hold 0x44; Start-Sleep -Milliseconds 100; Hold 0x41; Start-Sleep -Milliseconds 100
  } finally { if($previous -ne [IntPtr]::Zero){ [void][AutoGameDebugNative]::SetForegroundWindow($previous) } }
  }catch{ $why=$_.Exception.Message; try{ $since=(Get-Date).AddSeconds(-1); Invoke-RouteNudge $app.Id; $script:how='ルート' }catch{ throw "$why／ルートでも動かせませんでした: $($_.Exception.Message)" } }
  Start-Sleep -Milliseconds 500
  $new=@(Get-Signals $app.Id | ?{ $_ -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)' -and [datetime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',$null) -ge $since.AddMilliseconds(-$since.Millisecond) })
  $right=@($new -match ': 000008FF80808000').Count; $left=@($new -match ': 0000080080808000').Count
  if(-not $right -or -not $left){ throw "信号がログに出ていません（右 $right、左 $left）。コントローラーの接続が切れているかもしれません" }
  if($Mode -eq 'once'){ $new }
}
if($Mode -eq 'once'){ Invoke-Nudge; Note "右・左に動かしました（1 回だけ、$how）"; return }
$created=$false; $mutex=New-Object Threading.Mutex $true,'Local\AutoGameKeepSwitchAwake',([ref]$created)
if(-not $created){ throw 'すでに動いています' }
if(Test-Path $stopFile){Remove-Item $stopFile}
Note "始めました（$Minutes 分ごと）"
$fails=0; $next=Get-Date   # 最後の操作から 10 分たっていなければ、下でその時刻まで待つ
while($true){
  if(Test-Path $stopFile){ Remove-Item $stopFile; Note '終わりました'; exit 0 }
  if(Test-Path $resumeFile){ $t=(Get-Item $resumeFile).LastWriteTime.AddMinutes($Minutes); Remove-Item $resumeFile; $next=$t }
  if(Test-Paused){ Start-Sleep 5; continue }
  if((Get-Date) -ge $next){
    try {
      # アプリからの操作（自動操作も）が 10 分以内にあれば、そこから 10 分後まで待つ
      $app=Get-AppProcess; $due=if($app){ (Get-LastSignalTime $app.Id).AddMinutes($Minutes) } else { Get-Date }
      if($due -gt (Get-Date).AddSeconds(15)){ $next=$due }
      else { Invoke-Nudge; $fails=0; $next=(Get-Date).AddMinutes($Minutes); Note "右・左に動かしました（$how）" }
    } catch {
      $fails++; Note "動かせませんでした（$fails 回目）: $($_.Exception.Message)"
      if($fails -ge 10){ Note '続けて 10 回できなかったので終わります'; exit 1 }
      $next=(Get-Date).AddMinutes(1)
    }
  }
  Start-Sleep 5
}
