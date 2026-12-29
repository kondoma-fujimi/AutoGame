<#
.SYNOPSIS
  「地図作成（手動）」の画面を使って、地図のカーソルを動かす・移動の成功率を測る。
.DESCRIPTION
  MapMove.ps1 list                                              地点の一覧を出す（ゲームには送らない）
  MapMove.ps1 move -Steps "go:ベイクタウン" -Force              1 か所へ移動する
  MapMove.ps1 move -Steps "R3,U2,r,snap,read" -Force            右 3・上 2・右へ長く 1・吸い付かせる（◎）・札を読む
  MapMove.ps1 repeat -Goal ベイクタウン -Starts "ポケモンリーグ,ナッペ山ジム"           名前が一覧にあるかだけ確かめる
  MapMove.ps1 repeat -Goal ベイクタウン -Starts "ポケモンリーグ,ナッペ山ジム" -Force    出発地ごとに移動して成功率を測る
  先にゲームで地図（そらをとぶ）を開いておく。カーソルを動かすだけで、決定は押さない。
#>
param(
    [Parameter(Position=0)][ValidateSet('list','move','repeat')][string]$Mode='list',
    [string]$Steps,
    [string]$Goal,
    [string]$Starts,
    # repeat の結果を入れるフォルダ（省略時は ドキュメント\AutoGame\Debug\repeat_日時）
    [string]$Out,
    [int]$ProcessId=0,
    # ゲーム機へ送ることを許可する
    [switch]$Force
)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding $false
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$A=[Type]'System.Windows.Automation.AutomationElement'; $CT=[Type]'System.Windows.Automation.ControlType'
$Invoke=([Type]'System.Windows.Automation.InvokePattern')::Pattern
$Select=([Type]'System.Windows.Automation.SelectionItemPattern')::Pattern
$ValueP=([Type]'System.Windows.Automation.ValuePattern')::Pattern
$ScrollP=([Type]'System.Windows.Automation.ScrollPattern')::Pattern
function P($p,$v){ New-Object System.Windows.Automation.PropertyCondition($p,$v) }

if(-not $ProcessId){
  $apps=@(Get-Process AutoGameApprication -ErrorAction SilentlyContinue)
  if($apps.Count -ne 1){ throw "起動中のアプリが $($apps.Count) 個です。1 個にするか -ProcessId で選んでください。" }
  $ProcessId=$apps[0].Id
}
$w=$null
foreach($t in $A::RootElement.FindAll('Children',(P $A::ProcessIdProperty $ProcessId))){
  if($t.Current.Name -like '地図作成*'){$w=$t}
  foreach($c in $t.FindAll('Descendants',(P $A::ControlTypeProperty $CT::Window))){ if($c.Current.Name -like '地図作成*'){$w=$c} }
}
if(-not $w){ throw '「地図作成（手動）」の画面が開いていません。AutoGameDebug.ps1 open map で開いてください。' }
function ById($id){ $w.FindFirst('Descendants',(P $A::AutomationIdProperty $id)) }
$stop=ById 'StopButton'; $grid=ById 'PlaceList'
$log=(ById 'LogTextBox').GetCurrentPattern($ValueP)
function Busy{ $stop.Current.IsEnabled }
function WaitIdle($sec){
  $until=(Get-Date).AddSeconds($sec); Start-Sleep -Milliseconds 150
  while(Busy){ if((Get-Date) -gt $until){ $stop.GetCurrentPattern($Invoke).Invoke(); throw '時間切れなので停止を押しました' }; Start-Sleep -Milliseconds 150 }
}
function Press($name,$sec){
  $b=$w.FindFirst('Descendants',(New-Object System.Windows.Automation.AndCondition((P $A::NameProperty $name),(P $A::ControlTypeProperty $CT::Button))))
  if(-not $b){ throw "ボタン「$name」がありません" }
  $b.GetCurrentPattern($Invoke).Invoke(); WaitIdle $sec
}
function Radio($id){ (ById $id).GetCurrentPattern($Select).Select() }
# 一覧は見えている行しか読めないので、少しずつ送りながら読む
function Scan([scriptblock]$OnRow){
  $scroll=$grid.GetCurrentPattern($ScrollP)
  for($p=0;$p -le 100;$p+=5){
    if($scroll.Current.VerticallyScrollable){ $scroll.SetScrollPercent(-1,$p) }; Start-Sleep -Milliseconds 80
    foreach($row in $grid.FindAll('Children',(P $A::ControlTypeProperty $CT::DataItem))){ if(& $OnRow $row){ return $row } }
  }
}
function Get-Places{
  $rows=[ordered]@{}
  [void](Scan { param($row) $rows[(@($row.FindAll('Descendants',(P $A::ControlTypeProperty $CT::Text))|%{$_.Current.Name}) -join ' | ')]=1; $false })
  @($rows.Keys)
}
function Go($want,$sec){
  $row=Scan { param($row) [bool]$row.FindFirst('Descendants',(P $A::NameProperty $want)) }
  if(-not $row){ throw "「$want」が一覧にありません" }
  $row.GetCurrentPattern($Select).Select()
  Press '▶ 選んだ地点へ移動（現在地から）' $sec
}
function Confirm-Send{
  if(-not $Force){ throw 'Switch へ操作を送ります。実行してよければ -Force を付けてください。' }
  if(Busy){ throw '前の操作が動いています' }
}

switch($Mode){
  'list' { $places=Get-Places; "地点 $($places.Count) か所"; $places }
  'move' {
    if(-not $Steps){ throw '-Steps に動かし方を指定してください' }
    Confirm-Send
    $before=$log.Current.Value.Length; $arrow=@{U='↑';D='↓';L='←';R='→'}
    foreach($s in $Steps -split ','){
      if($s -match '^go:(.+)$'){ Go $Matches[1] 90 }
      elseif($s -cmatch '^[udlr]$'){ Radio 'LongStepRadio'; try{ Press $arrow[$s.ToUpper()] 15 } finally { Radio 'NormalStepRadio' } }
      elseif($s -cmatch '^([UDLR])(\d+)$'){ $key=$arrow[$Matches[1]]; $n=[int]$Matches[2]; for($i=0;$i -lt $n;$i++){ Press $key 15 } }
      elseif($s -eq 'snap'){ Press '◎' 30 }
      elseif($s -eq 'read'){ Press '札を読む' 20 }
      else{ throw "「$s」は分かりません" }
    }
    $log.Current.Value.Substring($before)
    (ById 'PositionText').Current.Name
  }
  'repeat' {
    if(-not $Goal -or -not $Starts){ throw '-Goal と -Starts を指定してください' }
    $from=@($Starts -split ',')
    $all=Get-Places
    foreach($name in @($Goal)+$from){ if(-not @($all|?{ ($_ -split ' \| ') -contains $name }).Count){ throw "「$name」が一覧にありません" } }
    if(-not $Force){ "名前はすべて一覧にあります（$($from.Count) 回分）。実行するには -Force を付けてください。"; return }
    Confirm-Send
    if(-not $Out){ $Out=Join-Path ([Environment]::GetFolderPath('MyDocuments')) "AutoGame\Debug\repeat_$(Get-Date -Format yyyyMMdd_HHmmss)" }
    [void](New-Item -ItemType Directory -Force $Out)
    function Line($t){ $t; [IO.File]::AppendAllText("$Out\result.txt","$t`r`n",(New-Object System.Text.UTF8Encoding $false)) }
    function Try-Go($want){
      $b0=$log.Current.Value.Length; $t0=Get-Date
      Go $want 240; Start-Sleep -Milliseconds 300
      $t=$log.Current.Value.Substring($b0)
      $r=if($t -match '目的地に合いました|目的地に着きました'){'OK'}elseif($t -match '合わせられませんでした|止めました'){'NG'}else{'不明'}
      @{R=$r;S=[Math]::Round(((Get-Date)-$t0).TotalSeconds,1);T=$t0.ToString('HH:mm:ss')}
    }
    $n=0; $ok=0
    try{
      foreach($s in $from){ $n++; $a1=Try-Go $s; $a2=Try-Go $Goal; if($a2.R -eq 'OK'){$ok++}
        Line "$n 出発地 $s $($a1.R) $($a1.S)秒 → $Goal $($a2.R) $($a2.S)秒 開始 $($a2.T)" }
      Line "$Goal に着いた回数: $ok / $n"
    } finally { [void](New-Item -ItemType File -Force "$Out\stop") }   # WatchMapTest.ps1 -UntilStopFile を終わらせる合図
    "結果: $Out\result.txt"
  }
}
