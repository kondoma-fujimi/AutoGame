<#
.SYNOPSIS
  AutoGameApprication をマウスなし（コマンドだけ）で操作・デバッグする。

.DESCRIPTION
  起動中のアプリの画面部品を Windows の UI オートメーションで直接押す。アプリは終了させない。
  ゲーム機へ送る・保存する・消すなどの操作は -Force を付けたときだけ実行する。

.EXAMPLE
  .\AutoGameDebug.ps1 status                                  起動中か、どの画面が開いているか
  .\AutoGameDebug.ps1 open all                                全部の画面を開く（起動していなければ起動する）
  .\AutoGameDebug.ps1 open map                                地図作成の画面だけ開く
  .\AutoGameDebug.ps1 controls map                            画面の部品（ボタン・入力欄）の一覧
  .\AutoGameDebug.ps1 click vision -Control RunOnceButton     ボタンを押す（名前か ID）
  .\AutoGameDebug.ps1 set map -Control StepMillisecondsTextBox -Value 60 -Force
  .\AutoGameDebug.ps1 log map                                 画面のログを読む
  .\AutoGameDebug.ps1 shot all                                画面の画像を保存する
  .\AutoGameDebug.ps1 test all                                安全な機能を順に実行し、結果を md にまとめる
  .\AutoGameDebug.ps1 test all -Video                         キャプチャボードにもつないで、映像が要る機能も試す
  .\AutoGameDebug.ps1 press -Button B -Force                  Switch のボタンを 1 回押す（「Pad」で接続中だけ）
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('status', 'start', 'open', 'controls', 'click', 'set', 'log', 'shot', 'test', 'press')]
    [string]$Action = 'status',
    [Parameter(Position = 1)]
    [string]$Screen = 'all',
    [string]$Control,
    [string]$Value,
    # press で送る Switch のボタン（例 B）
    [ValidateSet('A', 'B', 'X', 'Y')]
    [string]$Button,
    # 同じ名前の部品が複数あるときの番号（1 から）
    [int]$Index = 0,
    # ゲーム機への送信・保存・削除など、確認が要る操作を許可する
    [switch]$Force,
    # test で、映像が要る機能も試す（つないでいなければ一時的につなぎ、終わったら切る）
    [switch]$Video,
    # 起動するときに開くプロジェクト名（省略時は最後に開いたもの）
    [string]$Project,
    [int]$ProcessId = 0,
    [string]$ExePath,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
if (-not ('AutoGameDebugNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class AutoGameDebugNative {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    public static uint ForegroundProcess() { uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid; }
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr h, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, System.Text.StringBuilder l, uint flags, uint ms, out IntPtr result);
    // MessageBox の本文（部品番号 0xFFFF）
    public static string MessageText(IntPtr dialog) {
        IntPtr item = GetDlgItem(dialog, 0xFFFF), result;
        var text = new System.Text.StringBuilder(2048);
        if (item != IntPtr.Zero) SendMessageTimeout(item, 0x000D, (IntPtr)text.Capacity, text, 2, 2000, out result);
        return text.ToString();
    }
}
'@
}
[void][AutoGameDebugNative]::SetProcessDPIAware()

$AE = [System.Windows.Automation.AutomationElement]
$CT = [System.Windows.Automation.ControlType]
$All = [System.Windows.Automation.Condition]::TrueCondition
$ProcessName = 'AutoGameApprication'

# 画面の一覧。Menu は開くためのメニュー、Button はゲーム操作画面のボタン。
$Screens = [ordered]@{
    game     = @{ Title = 'AutoGame - Game Screen'; Label = 'ゲーム画面' }
    control  = @{ Title = 'ゲーム操作*'; Label = 'ゲーム操作' }
    log      = @{ Title = 'ログ出力'; Label = 'ログ出力'; Menu = 'Debug', 'ログ出力...' }
    auto     = @{ Title = 'AutoGame'; Label = 'Auto（自動孵化の設定）'; Button = 'Auto' }
    nav      = @{ Title = '移動（目的地・ルート）'; Label = '移動（目的地・ルート）'; Menu = '移動', '目的地・ルート*' }
    vision   = @{ Title = 'AI解析デバッグ*'; Label = 'AI解析デバッグ'; Menu = 'Debug', 'AI解析デバッグ...' }
    map      = @{ Title = '地図作成（手動）*'; Label = '地図作成（手動）'; Menu = 'Debug', '地図作成*' }
    hatch    = @{ Title = '孵化ステップ実行*'; Label = '孵化ステップ実行'; Menu = 'Debug', '孵化ステップ実行...' }
    recorder = @{ Title = '画面と操作の記録*'; Label = '画面と操作の記録'; Menu = 'Debug', '画面と操作の記録*' }
}

function Wait-For([scriptblock]$Condition, [double]$Seconds = 10) {
    $until = (Get-Date).AddSeconds($Seconds)
    do {
        $result = & $Condition
        if ($result) { return $result }
        Start-Sleep -Milliseconds 200
    } while ((Get-Date) -lt $until)
    return $null
}

function Get-AppProcess {
    if ($ProcessId) { return Get-Process -Id $ProcessId -ErrorAction SilentlyContinue }
    $found = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
    if ($found.Count -gt 1) {
        throw "アプリが $($found.Count) 個起動しています。-ProcessId で選んでください: $($found.Id -join ', ')"
    }
    return $found | Select-Object -First 1
}

function Get-AppWindows([int]$AppId) {
    $byProcess = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $AppId)
    $isWindow = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Window)
    foreach ($top in $AE::RootElement.FindAll('Children', $byProcess)) {
        if ($top.Current.ControlType -eq $CT::Window) { $top }
        foreach ($child in $top.FindAll('Descendants', $isWindow)) { $child }
    }
}

function Find-Window([int]$AppId, [string]$Title) {
    Get-AppWindows $AppId | Where-Object { $_.Current.Name -like $Title -and $_.Current.ClassName -ne '#32770' } | Select-Object -First 1
}

# 確認・エラーのダイアログ（MessageBox やファイル選択）
function Get-Dialogs([int]$AppId) {
    Get-AppWindows $AppId | Where-Object { $_.Current.ClassName -eq '#32770' }
}

function Get-DialogText($Dialog) {
    $text = [AutoGameDebugNative]::MessageText([IntPtr]$Dialog.Current.NativeWindowHandle)
    return "[$($Dialog.Current.Name)] $($text -replace '\s+', ' ')"
}

# 画面の部品。別の画面（子ウィンドウ）の中は含めない。部品ごとの問い合わせは遅いので、まとめて取る。
function Get-Controls($Window) {
    $request = New-Object System.Windows.Automation.CacheRequest
    foreach ($property in $AE::NameProperty, $AE::AutomationIdProperty, $AE::ControlTypeProperty) { $request.Add($property) }
    $request.TreeScope = [System.Windows.Automation.TreeScope]'Element, Descendants'
    $root = $Window.GetUpdatedCache($request)
    $queue = New-Object System.Collections.Queue
    foreach ($child in $root.CachedChildren) { $queue.Enqueue($child) }
    while ($queue.Count) {
        $element = $queue.Dequeue()
        $type = $element.Cached.ControlType
        if ($type -eq $CT::Window) { continue }
        $element
        if ($type -in $CT::ComboBox, $CT::DataItem, $CT::ListItem) { continue }
        foreach ($child in $element.CachedChildren) { $queue.Enqueue($child) }
    }
}

function Get-Pattern($Element, $Pattern) {
    $value = $null
    if ($Element.TryGetCurrentPattern($Pattern, [ref]$value)) { return $value }
    return $null
}

function Get-ControlState($Element) {
    if ($p = Get-Pattern $Element ([System.Windows.Automation.TogglePattern]::Pattern)) { return "$($p.Current.ToggleState)" }
    if ($p = Get-Pattern $Element ([System.Windows.Automation.ValuePattern]::Pattern)) { return $p.Current.Value }
    if ($Element.Current.ControlType -eq $CT::ComboBox) {
        $p = Get-Pattern $Element ([System.Windows.Automation.SelectionPattern]::Pattern)
        if ($p) { return (@($p.Current.GetSelection()) | ForEach-Object { $_.Current.Name }) -join ', ' }
    }
    if ($p = Get-Pattern $Element ([System.Windows.Automation.SelectionItemPattern]::Pattern)) { return "選択=$($p.Current.IsSelected)" }
    return ''
}

function Find-Control($Window, [string]$Name, [int]$Number = 0) {
    $usable = $CT::Button, $CT::CheckBox, $CT::RadioButton, $CT::Edit, $CT::ComboBox, $CT::TabItem, $CT::ListItem, $CT::DataItem, $CT::List, $CT::DataGrid
    $found = @(Get-Controls $Window | Where-Object {
        $_.Cached.ControlType -in $usable -and ($_.Cached.AutomationId -eq $Name -or $_.Cached.Name -eq $Name -or $_.Cached.Name -like $Name)
    })
    if ($found.Count -eq 0) { throw "部品「$Name」が見つかりません。controls で名前を確かめてください。" }
    if ($found.Count -gt 1 -and $Number -lt 1) { throw "部品「$Name」が $($found.Count) 個あります。-Index 1～$($found.Count) で選んでください。" }
    return $found[[Math]::Max(0, $Number - 1)]
}

function Invoke-Element($Element) {
    if (-not $Element.Current.IsEnabled) { throw "「$($Element.Current.Name)」は今は押せない状態です。" }
    if ($p = Get-Pattern $Element ([System.Windows.Automation.InvokePattern]::Pattern)) { $p.Invoke(); return }
    if ($p = Get-Pattern $Element ([System.Windows.Automation.TogglePattern]::Pattern)) { $p.Toggle(); return }
    if ($p = Get-Pattern $Element ([System.Windows.Automation.SelectionItemPattern]::Pattern)) { $p.Select(); return }
    throw "「$($Element.Current.Name)」は押せる部品ではありません。"
}

function Invoke-Menu($Window, [string]$Top, [string]$Item) {
    $isItem = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::MenuItem)
    $parent = $Window.FindAll('Descendants', $isItem) | Where-Object { $_.Current.Name -eq $Top } | Select-Object -First 1
    if (-not $parent) { throw "メニュー「$Top」がありません（Debug メニューは Debug ビルドだけにあります）。" }
    $expand = Get-Pattern $parent ([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $child = Wait-For { $parent.FindAll('Descendants', $isItem) | Where-Object { $_.Current.Name -like $Item } | Select-Object -First 1 } 5
    if (-not $child) { $expand.Collapse(); throw "メニュー「$Top」→「$Item」がありません。" }
    (Get-Pattern $child ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
}

function Get-DefaultExe {
    if ($ExePath) { return $ExePath }
    $bin = Join-Path $PSScriptRoot '..\AutoGame\XAML\AutoGameApprication\bin\Debug'
    $exe = Get-ChildItem $bin -Recurse -Filter "$ProcessName.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $exe) { throw 'AutoGameApprication.exe が見つかりません。先にビルドするか -ExePath で指定してください。' }
    return $exe.FullName
}

# 起動していなければ起動し、プロジェクトを開いてゲーム操作画面まで進める。
function Start-App {
    $app = Get-AppProcess
    # 番号を指定された時は、そのアプリだけを見る。もう閉じていても、別のアプリを起動しない（くり返し呼ぶと、いくつも開いてしまう）。
    if (-not $app -and $ProcessId) { throw "プロセス番号 $ProcessId のアプリは起動していません。" }
    if (-not $app) {
        $exe = Get-DefaultExe
        Write-Host "起動します: $exe"
        $app = Start-Process $exe -WorkingDirectory (Split-Path $exe) -PassThru
    }
    $id = $app.Id
    if (Find-Window $id $Screens.control.Title) { return $id }

    $window = Wait-For { (Find-Window $id 'AutoGame Menu'), (Find-Window $id 'AutoGame - プロジェクト選択') | Where-Object { $_ } | Select-Object -First 1 } 30
    if (-not $window) { throw 'アプリの最初の画面が出ませんでした。' }
    if ($window.Current.Name -eq 'AutoGame Menu') {
        Invoke-Element (Find-Control $window 'Game')
        $window = Wait-For { Find-Window $id 'AutoGame - プロジェクト選択' } 10
        if (-not $window) { throw 'プロジェクト選択の画面が出ませんでした。' }
    }

    $list = Find-Control $window 'ProjectListBox'
    $items = @($list.FindAll('Children', $All) | Where-Object { $_.Current.ControlType -eq $CT::ListItem })
    if ($Project) {
        $items = @($items | Where-Object { $row = $_; @($row.FindAll('Descendants', $All) | Where-Object { $_.Current.Name -eq $Project }).Count -gt 0 })
    }
    if ($items.Count -eq 0) { throw '開けるプロジェクトが一覧にありません。' }
    (Get-Pattern $items[0] ([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    Invoke-Element (Find-Control $window 'OpenButton')
    if (-not (Wait-For { Find-Window $id $Screens.control.Title } 20)) { throw 'プロジェクトを開けませんでした。' }
    return $id
}

function Open-Screen([int]$AppId, [string]$Key) {
    $info = $Screens[$Key]
    $window = Find-Window $AppId $info.Title
    if ($window) { return $window }
    $controlWindow = Find-Window $AppId $Screens.control.Title
    if (-not $controlWindow) { throw 'ゲーム操作画面が開いていません。先に start を実行してください。' }
    if ($info.Menu) { Invoke-Menu $controlWindow $info.Menu[0] $info.Menu[1] }
    elseif ($info.Button) { Invoke-Element (Find-Control $controlWindow $info.Button) }
    else { throw "「$($info.Label)」は開き直せない画面です。" }
    $window = Wait-For { Find-Window $AppId $info.Title } 15
    if (-not $window) { throw "「$($info.Label)」の画面が開きませんでした。" }
    return $window
}

function Save-Shot($Window, [string]$Path) {
    $handle = [IntPtr]$Window.Current.NativeWindowHandle
    $rect = New-Object AutoGameDebugNative+RECT
    [void][AutoGameDebugNative]::GetWindowRect($handle, [ref]$rect)
    $bitmap = New-Object System.Drawing.Bitmap ([Math]::Max(1, $rect.Right - $rect.Left)), ([Math]::Max(1, $rect.Bottom - $rect.Top))
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $dc = $graphics.GetHdc()
    $ok = [AutoGameDebugNative]::PrintWindow($handle, $dc, 2)
    $graphics.ReleaseHdc($dc)
    $graphics.Dispose()
    $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
    if (-not $ok) { throw '画面の画像を撮れませんでした。' }
}

function Get-LogLines($Window, $Controls = $null) {
    if ($null -eq $Controls) { $Controls = @(Get-Controls $Window) }
    foreach ($element in $Controls) {
        if ($element.Cached.AutomationId -notmatch 'Log') { continue }
        if ($element.Cached.ControlType -eq $CT::Edit) { (Get-ControlState $element) -split "`r?`n" | Where-Object { $_ } }
        elseif ($element.Cached.ControlType -eq $CT::List) {
            $element.CachedChildren | Where-Object { $_.Cached.ControlType -eq $CT::ListItem } | ForEach-Object { $_.Cached.Name }
        }
    }
}

function Resolve-Keys([string]$Name) {
    if ($Name -eq 'all') { return @($Screens.Keys) }
    if (-not $Screens.Contains($Name)) { throw "画面「$Name」はありません。使える名前: $($Screens.Keys -join ', ')" }
    return @($Name)
}

function Get-OutputDirectory {
    $directory = if ($OutputDirectory) { $OutputDirectory } else {
        Join-Path ([Environment]::GetFolderPath('MyDocuments')) "AutoGame\Debug\$(Get-Date -Format yyyyMMdd_HHmmss)"
    }
    [void](New-Item -ItemType Directory -Force $directory)
    return $directory
}

# test で実行する機能。ゲーム機へ送る・プロジェクトに保存する・消すものは入れない。
# Expect は、押した後に出るはずのログ・表示・ダイアログ・画面名（正規表現）。
$Tests = @(
    @{ Screen = 'control'; Name = 'COMポートの再取得'; Control = '再取得'; Index = 1; Expect = 'COMポート候補を再取得|COMポートが見つかりません' }
    @{ Screen = 'control'; Name = '映像デバイスの再取得'; Control = '再取得'; Index = 2; Expect = '映像デバイス候補を再取得|映像デバイスが見つかりません' }
    @{ Screen = 'control'; Name = 'キャプチャボードに接続'; Control = 'Capture board'; Expect = 'に接続しました'; Video = $true; Connect = $true }
    @{ Screen = 'control'; Name = 'ScreenShot（映像を1枚保存）'; Control = 'ScreenShot'; Expect = '保存しました'; Video = $true }
    @{ Screen = 'auto'; Name = 'ポケモンを画像から選ぶ画面を開く'; Control = '画像'; Index = 1; Expect = '画像からポケモンを選ぶ' }
    @{ Screen = 'auto'; Name = 'ボックス名の編集を開く'; Control = '編集'; Index = 1; Expect = 'ボックス名の編集' }
    @{ Screen = 'nav'; Name = '地図画像から選ぶ画面を開く'; Control = '地図画像から選ぶ…'; Expect = '地図画像から目的地を選ぶ'; Wait = 30 }
    @{ Screen = 'vision'; Name = 'テンプレートを再読み込み'; Control = 'ReloadButton'; Expect = 'テンプレートを読み込み直しました' }
    @{ Screen = 'vision'; Name = '1回だけ解析'; Control = 'RunOnceButton'; Expect = '判定|画面|Unknown'; Video = $true; Wait = 30 }
    @{ Screen = 'map'; Name = '地点一覧を X 座標順に並べる'; Combo = 'SortComboBox'; Item = 'X 座標*'; Restore = $true }
    @{ Screen = 'hatch'; Name = '「状態遷移」タブに切り替え'; Control = '状態遷移*'; Expect = '選択=True' }
    @{ Screen = 'hatch'; Name = '「工程ごとの実行」タブに切り替え'; Control = '工程ごとの実行'; Expect = '選択=True' }
    @{ Screen = 'hatch'; Name = 'ボックス名の編集を開く'; Control = 'ボックス名を編集…'; Expect = 'ボックス名の編集' }
    @{ Screen = 'hatch'; Name = '今の画面を判定する（ボタンは押さない）'; Control = '判定する*'; Expect = '.'; Video = $true; Wait = 30 }
)

# -Force なしで click できる部品。上の test で使うものと同じ（それ以外は送信・保存・削除などの可能性がある）。
function Test-SafeControl([string]$Key, $Element) {
    if ($Element.Current.ControlType -eq $CT::TabItem) { return $true }
    foreach ($test in $Tests | Where-Object { $_.Screen -eq $Key -and $_.Control }) {
        if ($Element.Current.AutomationId -eq $test.Control -or $Element.Current.Name -like $test.Control) { return $true }
    }
    return $false
}

function Select-ComboItem($Combo, [string]$Item) {
    $expand = Get-Pattern $Combo ([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    try {
        $found = Wait-For { $Combo.FindAll('Descendants', $All) | Where-Object { $_.Current.ControlType -eq $CT::ListItem -and $_.Current.Name -like $Item } | Select-Object -First 1 } 5
        if (-not $found) { throw "選択肢「$Item」がありません。" }
        (Get-Pattern $found ([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    }
    finally { $expand.Collapse() }
}

# 画面に出ている文字（押す前と後を比べて、変わった所を結果として出す）
function Get-Snapshot([int]$AppId, $Window) {
    $controls = @(Get-Controls $Window)
    $lines = @(Get-LogLines $Window $controls)
    $lines += $controls | Where-Object { $_.Cached.ControlType -eq $CT::Text } | ForEach-Object { $_.Cached.Name }
    $logWindow = Find-Window $AppId $Screens.log.Title
    if ($logWindow) { $lines += Get-LogLines $logWindow }
    return @($lines | Where-Object { $_ })
}

function Get-WindowIds([int]$AppId) { @(Get-AppWindows $AppId | ForEach-Object { $_.Current.NativeWindowHandle }) }

function Get-NewWindows([int]$AppId, $Before) {
    @(Get-AppWindows $AppId | Where-Object { $_.Current.NativeWindowHandle -and $_.Current.Name -and $_.Current.NativeWindowHandle -notin $Before })
}

# 自分が押して開いたダイアログ・画面だけを閉じる。はい/いいえは「いいえ」側で閉じる。
function Close-NewWindow($Window) {
    foreach ($name in 'いいえ(N)', 'いいえ', 'キャンセル', '閉じる', 'OK') {
        $button = $Window.FindAll('Descendants', $All) | Where-Object { $_.Current.ControlType -eq $CT::Button -and $_.Current.Name -eq $name -and $_.Current.AutomationId -ne 'Close' } | Select-Object -First 1
        if ($button) { Invoke-Element $button; return }
    }
    (Get-Pattern $Window ([System.Windows.Automation.WindowPattern]::Pattern)).Close()
}

function Get-AddedLines($Before, $After) {
    $rest = New-Object System.Collections.ArrayList (, @($Before))
    foreach ($line in $After) { if ($rest.Contains($line)) { $rest.Remove($line) } else { $line } }
}

# 1 つ押して、変わった所（ログ・表示・開いた画面）を返す
function Invoke-AndObserve([int]$AppId, $Window, [scriptblock]$Do, [string]$Expect, [double]$Seconds) {
    $before = Get-Snapshot $AppId $Window
    $windows = Get-WindowIds $AppId
    # 一覧の中の同じ文は 1 つに見えるので、前と同じログが出る機能は、押した後に出たのかを見分けられない。
    $state = @{ Added = @(); New = @(); Matched = $false; Repeated = [bool]($Expect -and ($before -match $Expect)) }
    if ($state.Repeated) { $Seconds = [Math]::Min($Seconds, 5) }
    & $Do
    [void](Wait-For {
        $state.New = @(Get-NewWindows $AppId $windows)
        $state.Added = @(Get-AddedLines $before (Get-Snapshot $AppId $Window))
        $state.Added += @($state.New | ForEach-Object { if ($_.Current.ClassName -eq '#32770') { Get-DialogText $_ } else { "画面: $($_.Current.Name)" } })
        $state.Matched = [bool]($Expect -and ($state.Added -match $Expect))
        $state.Matched
    } $Seconds)
    return $state
}

function Test-CaptureConnected([int]$AppId) {
    $last = Get-LogLines (Open-Screen $AppId 'log') | Where-Object { $_ -match 'キャプチャデバイス「.*」に接続しました|キャプチャボードの接続を終了しました' } | Select-Object -Last 1
    return [bool]($last -match 'に接続しました')
}

function Invoke-Test([int]$AppId, $Test, [string]$Directory, [int]$Number) {
    $row = [ordered]@{ 番号 = $Number; 画面 = $Screens[$Test.Screen].Label; 機能 = $Test.Name; 結果 = 'NG'; 出たもの = ''; 画像 = '' }
    try {
        if (@(Get-Dialogs $AppId).Count) { throw "ダイアログが開いたままなので試していません: $(Get-DialogText @(Get-Dialogs $AppId)[0])" }
        $window = Open-Screen $AppId $Test.Screen
        $seconds = if ($Test.Wait) { $Test.Wait } else { 10 }
        $file = '{0:00}_{1}.png' -f $Number, $Test.Screen
        if ($Test.Combo) {
            $combo = Find-Control $window $Test.Combo
            $old = Get-ControlState $combo
            Select-ComboItem $combo $Test.Item
            $new = Get-ControlState $combo
            Save-Shot $window (Join-Path $Directory $file)
            Select-ComboItem $combo $old
            $row.出たもの = "$old → $new（元に戻しました）"
            $row.結果 = if ($new -like $Test.Item) { 'OK' } else { 'NG' }
        }
        else {
            $element = Find-Control $window $Test.Control $Test.Index
            if ($element.Current.ControlType -eq $CT::TabItem) {
                Invoke-Element $element
                $row.出たもの = Get-ControlState $element
                $row.結果 = if ($row.出たもの -match $Test.Expect) { 'OK' } else { 'NG' }
                Start-Sleep -Milliseconds 300
                Save-Shot $window (Join-Path $Directory $file)
            }
            else {
                $seen = Invoke-AndObserve $AppId $window { Invoke-Element $element } $Test.Expect $seconds
                Start-Sleep -Milliseconds 300
                $target = if ($seen.New.Count) { $seen.New[0] } else { $window }
                try { Save-Shot $target (Join-Path $Directory $file) } catch { $file = '' }
                foreach ($opened in $seen.New) { Close-NewWindow $opened }
                $row.出たもの = ($seen.Added | Select-Object -Last 4) -join ' / '
                $row.結果 = if ($seen.Matched) { 'OK' } elseif ($seen.Repeated -and -not $seen.New.Count) { '要確認' } else { 'NG' }
                if ($row.結果 -eq '要確認') { $row.出たもの = "前と同じ文がすでに出ているので、今回の結果か見分けられません。$($row.出たもの)" }
            }
        }
        $row.画像 = $file
        if (-not (Get-Process -Id $AppId -ErrorAction SilentlyContinue)) { throw 'アプリが落ちました。' }
    }
    catch { $row.結果 = 'NG'; $row.出たもの = "$($_.Exception.Message) $($row.出たもの)" }
    return [pscustomobject]$row
}

#MAIN
if ($Action -eq 'status') {
    $app = Get-AppProcess
    if (-not $app) { 'アプリは起動していません。'; return }
    "起動中: PID $($app.Id)  $($app.StartTime)"
    foreach ($key in $Screens.Keys) {
        $window = Find-Window $app.Id $Screens[$key].Title
        '{0,-9} {1}  {2}' -f $key, $(if ($window) { '開いている' } else { '閉じている' }), $Screens[$key].Label
    }
    Get-Dialogs $app.Id | ForEach-Object { "ダイアログ: $(Get-DialogText $_)" }
    return
}

$appId = Start-App
switch ($Action) {
    'start' { "ゲーム操作画面まで開きました（PID $appId）。" }
    'open' {
        foreach ($key in Resolve-Keys $Screen) {
            try { [void](Open-Screen $appId $key); "OK  $key  $($Screens[$key].Label)" }
            catch { "NG  $key  $($Screens[$key].Label): $($_.Exception.Message)" }
        }
    }
    'controls' {
        foreach ($key in Resolve-Keys $Screen) {
            "== $key  $($Screens[$key].Label)"
            foreach ($c in Get-Controls (Open-Screen $appId $key)) {
                $type = $c.Current.ControlType.ProgrammaticName -replace '^ControlType\.', ''
                if ($type -notin 'Button', 'CheckBox', 'RadioButton', 'Edit', 'ComboBox', 'TabItem', 'List', 'DataGrid') { continue }
                $state = (Get-ControlState $c) -replace '\s+', ' '
                if ($state.Length -gt 60) { $state = $state.Substring(0, 60) + '…' }
                '  {0,-11} id={1} 名前={2} {3} {4}' -f $type, $c.Current.AutomationId, $c.Current.Name, $(if (-not $c.Current.IsEnabled) { '(押せない)' }), $state
            }
        }
    }
    'shot' {
        $directory = Get-OutputDirectory
        foreach ($key in Resolve-Keys $Screen) {
            $path = Join-Path $directory "$key.png"
            Save-Shot (Open-Screen $appId $key) $path
            $path
        }
    }
    'log' { foreach ($key in Resolve-Keys $Screen) { Get-LogLines (Open-Screen $appId $key) | ForEach-Object { "[$key] $_" } } }
    'click' {
        if (-not $Control) { throw '-Control に部品の名前か ID を指定してください（controls で一覧が出ます）。' }
        if ($Screen -eq 'all') { throw '画面を 1 つ指定してください。' }
        $key = @(Resolve-Keys $Screen)[0]
        $window = Open-Screen $appId $key
        $element = Find-Control $window $Control $Index
        if (-not $Force -and -not (Test-SafeControl $key $element)) {
            throw "「$($element.Current.Name)」はゲーム機への送信・保存・削除などの可能性があります。実行してよければ -Force を付けてください。"
        }
        $seen = Invoke-AndObserve $appId $window { Invoke-Element $element } '' 2
        "押しました: $($Screens[$key].Label) →「$($element.Current.Name)」"
        $seen.Added | ForEach-Object { "  $_" }
        if ($seen.New.Count) { '開いた画面・ダイアログはそのままにしてあります。' }
    }
    'press' {
        if (-not $Button) { throw '-Button に押すボタンを指定してください。' }
        if (-not $Force) { throw "Switch へ $Button ボタンを送ります。実行してよければ -Force を付けてください。" }
        if (@(Get-Dialogs $appId).Count) { throw "ダイアログが開いています: $(Get-DialogText @(Get-Dialogs $appId)[0])" }
        # アプリの Manual 操作のキー割り当て（SwitchController.BuildManualReport）と、そのとき送られる信号
        $map = @{ A = 'H', '0400'; B = 'J', '0200'; X = 'K', '0800'; Y = 'L', '0100' }[$Button]
        $game = Open-Screen $appId 'game'
        [void][AutoGameDebugNative]::SetForegroundWindow([IntPtr]$game.Current.NativeWindowHandle)
        if (-not (Wait-For { [AutoGameDebugNative]::ForegroundProcess() -eq $appId } 1)) { try { $game.SetFocus() } catch { } }
        # ほかのアプリへ文字を打ち込まないよう、前面になっていなければ送らない
        if (-not (Wait-For { [AutoGameDebugNative]::ForegroundProcess() -eq $appId } 2)) { throw 'アプリを前面にできなかったので、送っていません。' }
        $logWindow = Open-Screen $appId 'log'
        $before = @(Get-LogLines $logWindow)
        $key = [byte][char]$map[0]
        [AutoGameDebugNative]::keybd_event($key, 0, 0, [UIntPtr]::Zero)
        try { Start-Sleep -Milliseconds 100 } finally { [AutoGameDebugNative]::keybd_event($key, 0, 2, [UIntPtr]::Zero) }
        Start-Sleep -Milliseconds 700
        $signals = @(Get-AddedLines $before (Get-LogLines $logWindow) | Where-Object { $_ -match 'コントローラー信号' })
        $signals
        if (@($signals -match ": $($map[1])").Count) { "$Button を送りました。" } else { throw "$Button の信号がログに出ていません。「Pad」でコントローラーにつながっているか確かめてください。" }
    }
    'set' {
        if (-not $Control) { throw '-Control に部品の名前か ID を指定してください（controls で一覧が出ます）。' }
        if ($Screen -eq 'all') { throw '画面を 1 つ指定してください。' }
        if (-not $Force) { throw '入力した値は、アプリを閉じるときにプロジェクトへ保存されることがあります。変えてよければ -Force を付けてください。' }
        $key = @(Resolve-Keys $Screen)[0]
        $element = Find-Control (Open-Screen $appId $key) $Control $Index
        $old = Get-ControlState $element
        if ($element.Current.ControlType -eq $CT::ComboBox) { Select-ComboItem $element $Value }
        else {
            $p = Get-Pattern $element ([System.Windows.Automation.ValuePattern]::Pattern)
            if (-not $p -or $p.Current.IsReadOnly) { throw "「$Control」には入力できません。" }
            $p.SetValue($Value)
        }
        "変えました: 「$old」→「$(Get-ControlState $element)」"
    }
    'test' {
        $keys = @(Resolve-Keys $Screen)
        $directory = Get-OutputDirectory
        $connected = Test-CaptureConnected $appId
        $wasConnected = $connected
        $selected = @($Tests | Where-Object { ($_.Screen -in $keys -or ($Video -and $_.Connect)) -and ($Video -or -not $_.Video) })
        $rows = @()
        try {
            foreach ($test in $selected) {
                if ($test.Connect -and $connected) { continue }
                if ($test.Video -and -not $test.Connect -and -not $connected) {
                    $row = [pscustomobject][ordered]@{ 番号 = $rows.Count + 1; 画面 = $Screens[$test.Screen].Label; 機能 = $test.Name; 結果 = '未実行'; 出たもの = '映像につながっていません'; 画像 = '' }
                }
                else { $row = Invoke-Test $appId $test $directory ($rows.Count + 1) }
                if ($test.Connect) { $connected = $row.結果 -eq 'OK'; Start-Sleep -Seconds 2 }
                $rows += $row
                '{0,-4} {1} / {2}: {3}' -f $row.結果, $row.画面, $row.機能, $row.出たもの
            }
        }
        finally {
            if ($connected -and -not $wasConnected) {
                Invoke-Element (Find-Control (Open-Screen $appId 'control') 'Capture board')
                '映像の接続を元どおり切りました。'
            }
            $report = @('# 各画面の機能の確認', '', "- 実行: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')", "- 結果: OK $(@($rows | Where-Object 結果 -eq 'OK').Count) / $($rows.Count)", '- ゲーム機への送信、プロジェクトへの保存、削除をする機能は試していません。', '', '| # | 画面 | 機能 | 結果 | 出たもの | 画像 |', '|---:|---|---|---|---|---|')
            $report += $rows | ForEach-Object { "| $($_.番号) | $($_.画面) | $($_.機能) | $($_.結果) | $("$($_.出たもの)".Replace('|', '\|') -replace '\s+', ' ') | $($_.画像) |" }
            $path = Join-Path $directory 'report.md'
            [IO.File]::WriteAllLines($path, [string[]]$report, (New-Object System.Text.UTF8Encoding $true))
            "結果: $path"
        }
    }
}
