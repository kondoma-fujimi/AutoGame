<#
.SYNOPSIS
  「地図作成（手動）」の操作中、ゲーム画面を 1 秒ごとに撮り、画面のログも保存する。ゲームには何も送らない。
.DESCRIPTION
  WatchMapTest.ps1 -Out 保存先フォルダ                  操作が 1 つ終わるまで記録する（全地点テストなど）
  WatchMapTest.ps1 -Out 保存先フォルダ -UntilStopFile   保存先に stop というファイルができるまで記録する（MapMove.ps1 repeat 用）
  終了コード: 0 終わった / 2 アプリが終了 / 3 90 秒たっても始まらない / 4 ログが進まない / 5 時間切れ
#>
param([Parameter(Mandatory=$true)][string]$Out,[int]$AppId=0,[switch]$UntilStopFile,[int]$MaxMinutes=120,[int]$StallMinutes=6)
if(-not $AppId){ $apps=@(Get-Process AutoGameApprication -ErrorAction SilentlyContinue); if($apps.Count -ne 1){throw "起動中のアプリが $($apps.Count) 個です。-AppId で選んでください。"}; $AppId=$apps[0].Id }
[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding $false
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
Add-Type 'using System;using System.Runtime.InteropServices;public static class W{[StructLayout(LayoutKind.Sequential)]public struct R{public int L,T,Rt,B;}[DllImport("user32.dll")]public static extern bool SetProcessDPIAware();[DllImport("user32.dll")]public static extern bool GetWindowRect(IntPtr h,out R r);[DllImport("user32.dll")]public static extern bool PrintWindow(IntPtr h,IntPtr d,uint f);}'
[void][W]::SetProcessDPIAware()
$A=[System.Windows.Automation.AutomationElement]
[void](New-Item -ItemType Directory -Force "$Out\frames")
function P($prop,$v){New-Object System.Windows.Automation.PropertyCondition($prop,$v)}
$game=$A::RootElement.FindAll('Children',(P $A::ProcessIdProperty $AppId))|?{$_.Current.Name -like 'AutoGame - Game Screen'}|select -First 1
$map=$game.FindAll('Descendants',(P $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::Window)))|?{$_.Current.Name -like '地図作成*'}|select -First 1
if(-not $map){throw '「地図作成（手動）」の画面が開いていません。'}
$log=$map.FindFirst('Descendants',(P $A::AutomationIdProperty 'LogTextBox'))
$stop=$map.FindFirst('Descendants',(P $A::AutomationIdProperty 'StopButton'))
$vp=$log.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
$h=[IntPtr]$game.Current.NativeWindowHandle
$codec=[System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders()|?{$_.MimeType -eq 'image/jpeg'}
$q=New-Object System.Drawing.Imaging.EncoderParameters 1
$q.Param[0]=New-Object System.Drawing.Imaging.EncoderParameter ([System.Drawing.Imaging.Encoder]::Quality),75L
$len=$vp.Current.Value.Length; $started=$false; $t0=Get-Date; $lastLog=Get-Date
$utf=New-Object System.Text.UTF8Encoding $false
"ready"
while($true){
 $now=Get-Date; $n=$now.ToString('HHmmss_fff')
 try{
  $v=$vp.Current.Value
  if($v.Length -gt $len){[IO.File]::AppendAllText("$Out\log.txt",$v.Substring($len),$utf);$len=$v.Length;$lastLog=$now}
  $run=$stop.Current.IsEnabled
  $r=New-Object W+R;[void][W]::GetWindowRect($h,[ref]$r)
  $b=New-Object System.Drawing.Bitmap ($r.Rt-$r.L),($r.B-$r.T);$g=[System.Drawing.Graphics]::FromImage($b);$d=$g.GetHdc();[void][W]::PrintWindow($h,$d,2);$g.ReleaseHdc($d);$g.Dispose()
  $b.Save("$Out\frames\$n.jpg",$codec,$q);$b.Dispose()
 }catch{"ERR $n $($_.Exception.Message)"; if(-not(Get-Process -Id $AppId -EA 0)){"アプリが終了しました";exit 2}}
 if($run){$started=$true}
 elseif($started -and (-not $UntilStopFile -or (Test-Path "$Out\stop"))){Start-Sleep 2;$v=$vp.Current.Value;if($v.Length -gt $len){[IO.File]::AppendAllText("$Out\log.txt",$v.Substring($len),$utf)};"終わりました $n";exit 0}
 elseif(-not $started -and ($now-$t0).TotalSeconds -gt 90){"テストが始まりませんでした";exit 3}
 if($started -and ($now-$lastLog).TotalMinutes -gt $StallMinutes){"$StallMinutes 分間ログが進んでいません $n";exit 4}
 if(($now-$t0).TotalMinutes -gt $MaxMinutes){"時間切れ";exit 5}
 $w=1000-((Get-Date)-$now).TotalMilliseconds; if($w -gt 0){Start-Sleep -Milliseconds $w}
}
