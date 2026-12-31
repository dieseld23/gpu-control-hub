# Tests for ControlHub.psm1 against the fake hub (clients/test/fake-hub.js; needs node on PATH or in $env:NODE).
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ControlHub.psm1') -Force
$node = if ($env:NODE) { $env:NODE } else { (Get-Command node -ErrorAction SilentlyContinue).Source }
if (-not $node) { 'node not found: skipped'; exit 0 }
function Assert-Equal($got, $want, [string]$what) { if ("$got" -ne "$want") { throw "$what : expected '$want' but got '$got'" } }

$psi = New-Object System.Diagnostics.ProcessStartInfo $node, ('"' + (Join-Path $PSScriptRoot '..\test\fake-hub.js') + '" test-key')
$psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
$fake = [System.Diagnostics.Process]::Start($psi)
$url = $fake.StandardOutput.ReadLine().Trim()
function Get-FakeLog { @(Invoke-RestMethod "$url/_test/log") }
function Get-FakeEntries { @(Invoke-RestMethod "$url/_test/log") | ForEach-Object { $_ } }   # one entry each (Windows PowerShell keeps a JSON array whole)
try {
    $hub = @{ Url = $url; Key = 'test-key'; App = 'Echo' }
    Assert-Equal (Register-ControlHubApp @hub -About 'tests' -Machines @('pc')).ok $true 'register'
    $t = Request-ControlHubTurn @hub -Machine 'pc' -Detail 'picture 1' -Pids @(42)
    Assert-Equal $t.id 'g-1' 'ask: granted'
    Assert-Equal (Send-ControlHubCheckIn @hub -Id $t.id).stop $false 'check in: carry on'
    Assert-Equal (Complete-ControlHubTurn @hub -Id $t.id).ok $true 'done'
    $log = Get-FakeLog
    Assert-Equal (($log | ForEach-Object { $_.path }) -join ',') '/register,/ask,/checkin,/done' 'the calls'
    Assert-Equal (($log | ForEach-Object { $_.key }) -join ',') 'test-key,test-key,test-key,test-key' 'every write sends the key'
    Assert-Equal "$($log[1].body.machine) $($log[1].body.stop.pids[0]) $($log[1].body.onlyIfFree)" 'pc 42 False' 'ask body'

    $r = Request-ControlHubTurn @hub -Machine 'pc' -Detail 'scene' -Progress 'frame 1/120' -EtaSec 1800 -Next @(@{ detail = 'render'; sec = 1200 })
    [void](Send-ControlHubCheckIn @hub -Id $r.id -Progress 'frame 2/120')
    [void](Send-ControlHubCheckIn @hub -Id $r.id)
    $log = Get-FakeLog
    $a = $log[-3].body; $c = $log[-2].body; $plain = $log[-1].body
    Assert-Equal "$($a.progress) $($a.etaSec) $($a.next[0].detail) $($a.next[0].sec)" 'frame 1/120 1800 render 1200' 'ask: report'
    Assert-Equal "$($c.progress) $($null -eq $c.etaSec) $($null -eq $c.next)" 'frame 2/120 True True' 'check in: only progress'
    Assert-Equal (($plain.PSObject.Properties.Name) -join ',') 'id' 'check in without a report: just the id'

    [void](Request-ControlHubTurn @hub -Machine 'lab1' -Detail 'build' -Uses cpu -RamGb 20)
    $ub = (Get-FakeLog)[-1].body
    Assert-Equal "$($ub.uses) $($ub.ramGb) $($null -eq $ub.vramGb)" 'cpu 20 True' 'ask: uses and memory'

    [void](Request-ControlHubTurn @hub -Machine 'lab1' -Detail 'smoke test' -By 'lab session')
    Assert-Equal "$((Get-FakeLog)[-1].body.by)" 'lab session' 'ask: by'

    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"ok":false,"busy":"Bravo","why":"busy - Bravo has it"}}')
    $said = $null
    try { [void](Request-ControlHubTurn @hub -Machine 'pc' -Detail 'x') } catch { $said = $_.Exception.Message }
    Assert-Equal $said 'busy - Bravo has it' 'busy: says why'

    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"_status":400,"ok":false,"why":"unknown machine"}}')
    $said = $null
    try { [void](Request-ControlHubTurn @hub -Machine 'nope' -Detail 'x') } catch { $said = $_.Exception.Message }
    Assert-Equal $said 'unknown machine' 'an error answer: says why'

    $said = $null
    try { [void](Register-ControlHubApp -Url $url -Key '' -App 'Echo') } catch { $said = $_.Exception.Message }
    if ($said -notmatch 'app key') { throw "no key: expected an app key error, got '$said'" }
    Assert-Equal (Get-ControlHubAddress -Url $url -Key 'test-key' -Target 'atlas') '192.0.2.26' 'address of atlas'
    $log = Invoke-RestMethod ($url + '/_test/log')
    Assert-Equal $log[-1].query 'target=atlas&from=pc' 'address query'
    [void](Request-ControlHubTurn @hub -Machines @('atlas', 'bolt') -Detail 'split')
    $log = Invoke-RestMethod ($url + '/_test/log')
    Assert-Equal (($log[-1].body.machines) -join ',') 'atlas,bolt' 'several machines ask'
    # the waiting line: -WaitSec joins it (wait = true), Wait until the turn starts, same id
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"ok":false,"waiting":true,"id":"g-9","place":1,"busy":"Bravo","why":"waiting - Bravo has it; first in line"}}')
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"wait":{"ok":true,"waiting":true,"place":1}}')
    $t = Request-ControlHubTurn -App Echo -AnyOf atlas, bolt -Detail x -WaitSec 10 -Url $url -Key test-key
    $log = @(Get-FakeEntries)
    Assert-Equal $t.id 'g-9' 'waiting line: same id'
    Assert-Equal ((@($log | Where-Object { $_.path -eq '/ask' }))[-1].body.wait) 'True' 'waiting line: wait sent'
    Assert-Equal (((@($log | Where-Object { $_.path -eq '/ask' }))[-1].body.anyOf) -join ',') 'atlas,bolt' 'waiting line: anyOf sent'
    Assert-Equal (@($log | Where-Object { $_.path -eq '/wait' })).Count 2 'waiting line: waited twice'
    # a take-over with a live wait: /wait until the hub says the work may start - not a sleep of waitSec
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"ok":true,"id":"g-7","waitSec":23,"checkInSec":30,"liveWait":true}}')
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"wait":{"ok":true,"waiting":false,"machine":"pc","waitSec":20}}')
    $waitsBefore = @(Get-FakeEntries | Where-Object { $_.path -eq '/wait' }).Count
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $t = Request-ControlHubTurn @hub -Machine 'pc' -Detail 'x'
    if ($sw.Elapsed.TotalSeconds -ge 8) { throw "live wait: started only after $([int]$sw.Elapsed.TotalSeconds) s" }
    Assert-Equal $t.id 'g-7' 'live wait: granted'
    Assert-Equal (@(Get-FakeEntries | Where-Object { $_.path -eq '/wait' }).Count - $waitsBefore) 2 'live wait: asked /wait until start'
    # an older hub (no liveWait): waits waitSec as before, no /wait
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"ok":true,"id":"g-5","waitSec":1,"checkInSec":30}}')
    $waitsBefore = @(Get-FakeEntries | Where-Object { $_.path -eq '/wait' }).Count
    $sw = [Diagnostics.Stopwatch]::StartNew()
    [void](Request-ControlHubTurn @hub -Machine 'pc' -Detail 'x')
    if ($sw.Elapsed.TotalSeconds -lt 0.95) { throw 'older hub: did not wait waitSec' }
    Assert-Equal (@(Get-FakeEntries | Where-Object { $_.path -eq '/wait' }).Count - $waitsBefore) 0 'older hub: no /wait'
    # itself stopped while it waits to start: /wait says stop -> throws the why, gives the turn back, no further waiting
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"ok":true,"id":"g-4","waitSec":23,"checkInSec":30,"liveWait":true}}')
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"wait":{"ok":true,"waiting":false,"machine":"pc","waitSec":0,"stop":true,"why":"Alpha took over"}}')
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $why = try { Request-ControlHubTurn @hub -Machine 'pc' -Detail 'x'; 'no throw' } catch { "$_" }
    Assert-Equal $why 'Alpha took over' 'stopped while waiting to start: says why'
    if ($sw.Elapsed.TotalSeconds -ge 5) { throw "stopped while waiting to start: took $([int]$sw.Elapsed.TotalSeconds) s" }
    Assert-Equal ((@(Get-FakeEntries | Where-Object { $_.path -eq '/done' }))[-1].body.id) 'g-4' 'stopped while waiting to start: gave the turn back'
    # giving up: done with the waiting id, then the why
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"ok":false,"waiting":true,"id":"g-8","place":1,"busy":"Bravo","why":"waiting - Bravo has it; first in line"}}')
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"wait":{"_repeat":true,"ok":true,"waiting":true,"place":1,"why":"waiting - Bravo has it"}}')
    $why = try { Request-ControlHubTurn -App Echo -Machine pc -Detail x -WaitSec 1 -Url $url -Key test-key; 'no throw' } catch { "$_" }
    Assert-Equal $why 'waiting - Bravo has it' 'waiting line: gave up'
    Assert-Equal ((@(Get-FakeEntries | Where-Object { $_.path -eq '/done' }))[-1].body.id) 'g-8' 'waiting line: left with done'
    # a stop while waiting to start (/wait keeps saying not yet): throws the why and gives the turn back
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"ask":{"ok":true,"id":"g-6","waitSec":23,"checkInSec":30,"liveWait":true}}')
    [void](Invoke-RestMethod "$url/_test/next" -Method Post -ContentType 'application/json' -Body '{"checkin":{"ok":false,"stop":true,"why":"Alpha took over"}}')
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $why = try { Request-ControlHubTurn @hub -Machine 'pc' -Detail 'x'; 'no throw' } catch { "$_" }
    Assert-Equal $why 'Alpha took over' 'stop while waiting to start: says why'
    if ($sw.Elapsed.TotalSeconds -ge 8) { throw "stop while waiting to start: took $([int]$sw.Elapsed.TotalSeconds) s" }
    Assert-Equal ((@(Get-FakeEntries | Where-Object { $_.path -eq '/done' }))[-1].body.id) 'g-6' 'stop while waiting to start: gave the turn back'
    'ControlHub.tests.ps1: all passed'
} finally {
    $fake.StandardInput.Close(); [void]$fake.WaitForExit(5000)
}
