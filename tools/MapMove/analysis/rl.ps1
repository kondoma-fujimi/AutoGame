[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding $false
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$A=[System.Windows.Automation.AutomationElement]
function P($p,$v){New-Object System.Windows.Automation.PropertyCondition($p,$v)}
$g=$A::RootElement.FindAll('Children',(P $A::ProcessIdProperty 19420))|?{$_.Current.Name -like 'AutoGame - Game Screen'}|select -First 1
$l=$g.FindFirst('Descendants',(P $A::AutomationIdProperty 'LogListBox'))
$s=$l.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
function Rows{ Start-Sleep -Milliseconds 60; @($l.FindAll('Children',(P $A::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem)))|%{$_.Current.Name}) }
function Go($p){$s.SetScrollPercent(-1,$p)}
$seen=New-Object System.Collections.Generic.HashSet[string]
foreach($pair in @(@('23:19:09','23:19:24'),@('23:18:55','23:19:03'))){
 $lo=0.0;$hi=100.0
 for($i=0;$i -lt 18;$i++){$m=($lo+$hi)/2;Go $m;$r=Rows;if($r[0].Substring(11,8) -lt $pair[0]){$lo=$m}else{$hi=$m}}
 Go $lo
 for($k=0;$k -lt 25;$k++){$r=Rows;foreach($x in $r){if($x.Substring(11,8) -ge $pair[0] -and $x.Substring(11,8) -le $pair[1] -and $seen.Add($x)){$x}};if($r[-1].Substring(11,8) -gt $pair[1]){break};$s.ScrollVertical([System.Windows.Automation.ScrollAmount]::LargeIncrement)}
}
Go 100
