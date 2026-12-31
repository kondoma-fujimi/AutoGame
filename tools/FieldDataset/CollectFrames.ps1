<#
.SYNOPSIS
  オージャの湖の「湖の小島」へ何度も飛び直し、ピクニックで周りのポケモンを入れ替えて、南の岸から水面を見回す。その間の画面は「画面と操作の記録」に貯まる。
.DESCRIPTION
  CollectFrames.ps1 -Rounds 5 -Force          岸の上から見下ろす
  CollectFrames.ps1 -Rounds 5 -Shore -Force   下の波打ちぎわから、低い目線で見る（始める時も波打ちぎわに立たせておく）
  先に「画面と操作の記録」を始め、主人公を小島に立たせ、メニューのカーソルを「ピクニック」にしておく（一度ピクニックを開けばよい）。1 回ごとに「区切るだけ」を押す。
  戦闘になった時は「にげる」を選んで続ける。アプリの「フィールドの色違い探し」で見張っていれば、候補が見えた時に次の操作を送らず止まる。それでもマップが開かない時は止まる。スリープ防止は先に pause にする。
#>
param([int]$Rounds=1,[switch]$Shore,[switch]$Force)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding $false
if(-not $Force){ throw 'Switch へ操作を送ります。実行してよければ -Force を付けてください。' }
Add-Type -AssemblyName System.Drawing
$tools=Split-Path $PSScriptRoot
$data=Join-Path $tools '..\AutoGame\XAML\AutoGameApprication\bin\Debug\net8.0-windows10.0.19041.0\dataset'
$session=Get-ChildItem $data -Directory | Sort-Object Name | Select-Object -Last 1
$frames=Join-Path $session.FullName 'frames'
# アプリの「フィールドの色違い探し」が候補を見つけると、画像が増える。その時は飛び直さず、その場で止まる
$found=Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'AutoGame\FieldSearch'
$began=Get-Date
function Assert-NoShiny{ $f=Get-ChildItem $found -Filter 'shiny_*.png' -ErrorAction SilentlyContinue | Where-Object LastWriteTime -gt $began | Select-Object -First 1; if($f){ throw "色違い候補が見えたので、操作を止めました: $($f.FullName)" } }
function Send($steps){ Assert-NoShiny; [void](& "$tools\MoveStick\MoveStick.ps1" -Steps $steps -Force) }
function Latest{ $all=[IO.Directory]::GetFiles($frames,'*.jpg'); [Array]::Sort($all); $all[$all.Length-2] }  # 最後の 1 枚は書きかけかもしれない
# マップの上の白い帯（1280×720 の画面で y=107）が見えているか
function Test-Map{
  $file=Latest
  if(((Get-Date)-(Get-Item $file).LastWriteTime).TotalSeconds -gt 3){ throw '記録が進んでいません。「画面と操作の記録」を始めてください' }
  $b=New-Object System.Drawing.Bitmap $file
  try{ foreach($x in 350,450,550,750,850,950){ $c=$b.GetPixel($x*$b.Width/1280,107*$b.Height/720); if([Math]::Min($c.R,[Math]::Min($c.G,$c.B)) -lt 200){ return $false } }; $true } finally { $b.Dispose() }
}
# 1280×720 で見た位置が、カーソルの黄色か
function Test-Yellow($x,$y){
  $b=New-Object System.Drawing.Bitmap (Latest)
  try{ $c=$b.GetPixel($x*$b.Width/1280,$y*$b.Height/720); $c.R -gt 180 -and $c.G -gt 140 -and $c.B -lt 140 } finally { $b.Dispose() }
}
function Test-White($x,$y){
  $b=New-Object System.Drawing.Bitmap (Latest)
  try{ $c=$b.GetPixel($x*$b.Width/1280,$y*$b.Height/720); [Math]::Min($c.R,[Math]::Min($c.G,$c.B)) -gt 200 } finally { $b.Dispose() }
}
# 戦闘のメニューで黄色のカーソルがある行（0 たたかう 〜 3 にげる）。メニューが無ければ -1
function Get-BattleRow{ for($r=0;$r -lt 4;$r++){ if(Test-Yellow 1240 (490,548,606,665)[$r]){ return $r } }; -1 }
# 戦闘から逃げてマップを開く。カーソルが「にげる」にある時だけ A を押す。
function Exit-Battle{
  for($n=0;$n -lt 12;$n++){
    $row=Get-BattleRow
    if($row -eq 3){ Send 'A100,wait4500,Y100,wait2500' }
    elseif($row -ge 0){ Send 'U100,wait900'; continue }
    else{ Send 'B100,wait1500'; if((Get-BattleRow) -ge 0){ continue }; Send 'Y100,wait2500' }
    if(Test-Map){ return $true }
  }
  $false
}
# 立つ所までの歩き方（着いた直後の画面は東向き。CR950 で南を向く）と、見回し方。回ごとに変える。
$walks='CR950,wait200,U5500','CR950,wait200,U4700','CR1100,wait200,U5000','CR850,wait200,U5200'
if($Shore){ $walks=@('CR950,wait200,U5500,CR450,wait200,U2000,wait300,U1500') }
$looks='wait2500,CR350,wait1800,CR350,wait1800,CR350,wait1800,CL1400,wait1800,CL350,wait1800','wait2500,CL300,wait1800,CL300,wait1800,CR900,wait1800,CR300,wait1800,CR300,wait1800'
if($Shore){ $looks='wait2500,CL350,wait1800,CL350,wait1800,CL350,wait1800,CR1250,wait1800,CR200,wait1800','wait2500,CR200,wait1800,CL450,wait1800,CL250,wait1800,CL250,wait1800,CL250,wait1800' }
$landed=$false   # 着いた所に立ったままか
for($i=0;$i -lt $Rounds;$i++){
  Send 'Y100,wait3000'
  if(-not (Test-Map)){ "$(Get-Date -Format HH:mm:ss) マップが開かないので、戦闘から逃げます"; if(-not (Exit-Battle)){ throw "$($i+1) 回目: マップが開いていないので止めました。ゲーム画面を見てください" } }
  # 波打ちぎわは小島のアイコンから少し外れているので、札が出るまで寄せる（短い入力は届かないことがある）。札が出ないまま A を押すと「目的地」の印が付く
  if($Shore -and -not $landed){
    $ok=$false
    for($n=0;$n -lt 4 -and -not $ok;$n++){
      if($n){ Send 'B100,wait1500,Y100,wait3000'; if(-not (Test-Map)){ throw "$($i+1) 回目: マップを開き直せないので止めました" } }
      Send 'RU60,wait900'; $ok=Test-White 552 267
    }
    if(-not $ok){ throw "$($i+1) 回目: カーソルが小島のアイコンに乗らないので、決定せずに止めました" }
  }
  $landed=$false
  Send 'A100,wait1000,A100,wait1300,A100,wait5500'
  if(Test-Map){ throw "$($i+1) 回目: 飛べなかったので止めました" }
  # 着いた所でピクニックを開いて閉じると、まわりのポケモンが入れ替わる（飛ぶだけでは残ることがある）
  Send 'X100,wait1400'
  if(Test-Yellow 1200 293){ Send 'A100,wait6500,Y100,wait1100,A100,wait3500' }
  else{
    Start-Sleep 6; Send 'B100,wait1500'   # 着いてすぐ戦闘になった時。X でボール選びが開くことがあるので、B で戻る
    if((Get-BattleRow) -ge 0){ "$(Get-Date -Format HH:mm:ss) $($i+1)/$Rounds 回目  着いた所で戦闘になったので、次の回へ進みます"; $landed=$true; continue }
    throw "$($i+1) 回目: メニューのカーソルが「ピクニック」に無いので止めました"
  }
  [void](& "$tools\AutoGameDebug.ps1" click recorder -Control SplitButton -Force)
  Send $walks[$i % $walks.Count]
  if((Get-BattleRow) -ge 0){ "$(Get-Date -Format HH:mm:ss) $($i+1)/$Rounds 回目  歩いている間に戦闘になったので、次の回へ進みます"; continue }
  Send $looks[$i % $looks.Count]
  "$(Get-Date -Format HH:mm:ss) $($i+1)/$Rounds 回目  $(Split-Path (Latest) -Leaf)"
}
