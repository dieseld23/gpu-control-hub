# Tests Hub.psm1 against the stand-ins (test\stand-ins.js as a program: the hub's and an app's own-order helper's, on random
# ports, with the made-up apps, kinds and systems of test\made-up.js; never 8070 or 8072) and dead ports. Every test sets both
# addresses, CONTROL_HUB_URL (the hub) and CONTROL_HUB_STATUS_URL (the helper).
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot '..\Hub.psm1') -Force
$nodeExe = & (Get-Module Hub) { Get-HubNode }   # the Node that runs keep.js runs the stand-ins too
function Assert-Equal($got, $want, $what) { if ("$got" -ne "$want") { throw "$what : expected '$want' but got '$got'" } }
function Assert-Match($got, $pattern, $what) { if ("$got" -notmatch $pattern) { throw "$what : '$got' does not match '$pattern'" } }
function Get-Props($o) { ($o.PSObject.Properties | ForEach-Object { $_.Name }) -join ',' }
function Set-Hubs([string]$Url) { $env:CONTROL_HUB_URL = $Url; $env:CONTROL_HUB_STATUS_URL = $Url }
function Set-Env([string]$Name, $Value) { if ($null -eq $Value) { Remove-Item -LiteralPath "Env:$Name" -ErrorAction SilentlyContinue } else { Set-Item -LiteralPath "Env:$Name" -Value $Value } }
function Wait-Until([scriptblock]$Cond, [double]$Sec = 4) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $Sec) { if (& $Cond) { return $true }; Start-Sleep -Milliseconds 50 }
    return [bool](& $Cond)
}
# a stand-in's own routes (/_test/..., the hub's /state), straight, not through the module
function Invoke-StandIn([string]$Base, [string]$Method, [string]$Path, $Body) {
    $a2 = @{ Uri = $Base + $Path; Method = $Method; TimeoutSec = 5 }
    if ($null -ne $Body) { $a2.Body = (ConvertTo-Json $Body -Compress -Depth 5); $a2.ContentType = 'application/json' }
    $a2.UseBasicParsing = $true
    $text = (Invoke-WebRequest @a2).Content
    $kind = if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { @{ DateKind = 'String' } } else { @{} }   # dates stay text (PowerShell 7)
    $res = if ($text) { $text | ConvertFrom-Json @kind } else { $null }
    $res   # (5.1 writes a JSON array as one object: emitting the variable unrolls it)
}
function Invoke-Fake2([string]$Method, [string]$Path, $Body) { Invoke-StandIn $script:hubUrl $Method $Path $Body }           # the hub's: test\fake-hub.js
function Invoke-FakeHelper([string]$Method, [string]$Path, $Body) { Invoke-StandIn $script:helper $Method $Path $Body }   # the helper's: test\fake-helper.js
# What the helper's stand-in was sent on this path: the bodies, in order (-Id: only those about this turn)
function Get-Sent([string]$Path, [string]$Id) {
    @(Invoke-FakeHelper GET '/_test/seen') | Where-Object { $_.path -eq $Path -and (-not $Id -or $_.body.id -eq $Id) } | ForEach-Object { $_.body }
}
# Whole bodies: every field with its value, sorted by name, so one too many, one missing or a changed one is a difference
function Format-Body($Body) {
    $o = if ($Body -is [hashtable]) { [pscustomobject]$Body } else { $Body }
    ($o.PSObject.Properties | Sort-Object Name | ForEach-Object { "$($_.Name)=$(ConvertTo-Json $_.Value -Compress)" }) -join ' '
}
function Assert-Bodies($Got, $Want, $What) {
    $g = (@($Got) | ForEach-Object { Format-Body $_ }) -join "`n"; $w = (@($Want) | ForEach-Object { Format-Body $_ }) -join "`n"
    if ($g -cne $w) { throw "$What : expected`n$w`nbut got`n$g" }
}
# The app key is for the hub only: no request to the helper, a keeper's neither, may ever have carried it
function Assert-NoKeySent([string]$What) {
    $seen = @(Invoke-FakeHelper GET '/_test/seen')
    if (-not $seen.Count) { throw "$What : the helper was asked nothing, so this checks nothing" }
    $told = @($seen | Where-Object { $null -ne $_.key } | ForEach-Object { "$($_.method) $($_.path)" })
    if ($told.Count) { throw "$What : the app key was sent to the own-order helper: $($told -join ', ')" }
    if (@(Invoke-Fake2 GET '/_test/keys') -notcontains $madeUpKey) { throw "$What : the hub never got the app key, so this checks nothing" }
}
function Start-NodeHelper([string]$Script) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $nodeExe
    $psi.Arguments = '"' + (Join-Path $PSScriptRoot $Script) + '"'
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true
    [System.Diagnostics.Process]::Start($psi)
}
# the keeper's own file, or $null before the hidden keeper has started (it is started without waiting)
function Read-Mine([string]$Id) { try { [System.IO.File]::ReadAllText((Join-Path $keepDir ($Id + '.hub.json'))) | ConvertFrom-Json } catch { $null } }
# Waits for the next check-in of this turn. A keeper that finds its keep file gone says done as well, and the hub answers ok only
# to the first done: a release whose ok is checked starts right after a check-in, so its own done is the first (the next look is 0.3 s away)
function Wait-Checkin([string]$HubId) {
    $count = { @(Invoke-Fake2 GET '/_test/checkins' | Where-Object { $_.id -eq $HubId }).Count }
    $before = & $count
    if (-not (Wait-Until { (& $count) -gt $before })) { throw "the keeper checks $HubId in" }
}

# Every setting the clients read is taken away for the run and put back after it
$oldEnv = @{}
foreach ($n in @('URL', 'STATUS_URL', 'KEEP_DIR', 'KEEP_CHECKIN_MS', 'NODE_EXE', 'SETTINGS_FILE', 'KEY', 'KEY_FILE' | ForEach-Object { 'CONTROL_HUB_' + $_ })) {
    $oldEnv[$n] = [Environment]::GetEnvironmentVariable($n); Set-Env $n $null
}
$madeUpKey = 'made-up-key'
$setDir = $null
$proc = $null
$keepDir = Join-Path ([System.IO.Path]::GetTempPath()) ('hub-keep-ps-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $keepDir | Out-Null
$env:CONTROL_HUB_KEEP_DIR = $keepDir
$env:CONTROL_HUB_KEEP_CHECKIN_MS = '300'   # the keepers this test starts check in every 0.3 s, not 5 s
try {
    # ---- 12-13: no app table; old names come from the first registered kind ----
    # each setting is read from CONTROL_HUB_<NAME>, by Get-HubEnv and by the function the module asks for it (none for NODE_EXE:
    # Start-HubKeeper reads it itself). No connection is opened here: no address is set yet
    $read = { param($n) Get-HubEnv $n }
    $readers = @{ URL = 'Get-HubBase'; STATUS_URL = 'Get-StatusBase'; KEEP_DIR = 'Get-KeepDir'; KEEP_CHECKIN_MS = 'Get-KeepCheckinMs'; SETTINGS_FILE = 'Get-HubSettingsPath'; NODE_EXE = '' }
    foreach ($n in $readers.Keys) {
        $new = 'CONTROL_HUB_' + $n; $was = [Environment]::GetEnvironmentVariable($new)
        try {
            Set-Env $new $null
            Assert-Equal (& (Get-Module Hub) $read $n) '' "$n : unset"
            Set-Env $new '1234'   # (a number, as KEEP_CHECKIN_MS takes no other)
            Assert-Equal (& (Get-Module Hub) $read $n) '1234' "$n : set"
            if ($readers[$n]) { Assert-Equal (& (Get-Module Hub) $readers[$n]) '1234' "$n : set ($($readers[$n]))" }
            if ($n -eq 'URL') { Assert-Equal (& (Get-Module Hub) 'Get-StatusBase') 'http://127.0.0.1:1' 'URL : only the hub''s address set, so the helper''s is a dead one' }
        } finally { Set-Env $new $was }
    }
    & (Get-Module Hub) { Set-HubAppsCache @(@{ name = 'Zulu'; kinds = @(@{ kind = 'zulu-x' }, @{ kind = 'zulu-y'; background = $true }) }) }
    Assert-Equal (& (Get-Module Hub) { Get-OldApp 'Zulu' }) 'zulu-x' 'oldApp is the first kind'
    Assert-Equal (& (Get-Module Hub) { Get-OldApp 'zulu' }) 'zulu-x' 'oldApp: any case'
    Assert-Equal (& (Get-Module Hub) { Get-OldApp 'Unknown App' }) 'unknown app' 'oldApp: unregistered -> lower case'
    Assert-Equal (& (Get-Module Hub) { Get-HubAppName 'zulu-y' }) 'Zulu' 'a kind gives its app'
    Assert-Equal (& (Get-Module Hub) { Test-KnownLevel 'ZULU-Y' }) $false 'kinds are case-sensitive'
    & (Get-Module Hub) { Set-HubAppsCache @() }   # hub down while the cache is empty (next block) says hub down

    # ---- 12-23: the helpers name no app and read through no old-path link: their few shared places are named in places.json
    #      beside the code (hub-env.js place; one data file for JS, Python and PowerShell) ----
    $placesFile = Join-Path $PSScriptRoot '..\places.json'   # this PC's own settings file: it may be missing
    $places = if (Test-Path -LiteralPath $placesFile) { Get-Content -LiteralPath $placesFile -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
    $pEnv = @{}; foreach ($n in @('CONTROL_HUB_SETTINGS_FILE', 'CONTROL_HUB_KEEP_DIR')) { $pEnv[$n] = [Environment]::GetEnvironmentVariable($n); Set-Env $n $null }
    try {
        $here = Split-Path -Parent $PSScriptRoot
        # what this PC's places.json names; a PC that names none has a place inside the hub's folder
        $placeOf = { param($k, $own) if ("$($places.$k)".Trim()) { $places.$k.Trim() } elseif ($own) { Join-Path $here $own } else { '' } }
        $from = { param($pl, $k, $old) Get-HubPlaceFrom $pl $k $old }
        Assert-Equal (& (Get-Module Hub) $from ([pscustomobject]@{ keepDir = ' X:\k ' }) 'keepDir' 'data\keep') 'X:\k' 'place: the one places.json names'
        foreach ($pl in ([pscustomobject]@{}), $null, ([pscustomobject]@{ keepDir = '' }), ([pscustomobject]@{ keepDir = 7 }), ([pscustomobject]@{ other = 'x' })) {
            Assert-Equal (& (Get-Module Hub) $from $pl 'keepDir' 'data\keep') (Join-Path $here 'data\keep') 'place: a missing key is a place inside this folder'
            Assert-Equal (& (Get-Module Hub) $from $pl 'node' '') '' 'place: no place of its own given is nothing, not a guess'
        }
        Assert-Equal (& (Get-Module Hub) $from ([pscustomobject]@{ node = ' X:\n.exe ' }) 'node' '') 'X:\n.exe' 'place: without a place of its own, the one places.json names'
        Assert-Equal (& (Get-Module Hub) { Get-KeepDir }) (& $placeOf 'keepDir' 'data\keep') 'no env: the keep folder places.json names, else data\keep here'
        Assert-Equal (& (Get-Module Hub) { Get-HubSettingsPath }) (& $placeOf 'settingsFile' 'data\api-limit.json') 'no env: the settings file places.json names, else the one in data here'
        $js = & $nodeExe -e "const e=require(process.argv[1]);process.stdout.write(e.place('keepDir','data','keep')+'|'+e.place('settingsFile','data','api-limit.json'))" (Join-Path $PSScriptRoot '..\hub-env.js')
        Assert-Equal ((& (Get-Module Hub) { Get-KeepDir }) + '|' + (& (Get-Module Hub) { Get-HubSettingsPath })) $js 'the same places as the JS helpers (keep.js reads the keep folder)'
        # the Node program that runs keep.js: the setting, else the one places.json names, else the one on the PATH
        $nodeWas = $env:CONTROL_HUB_NODE_EXE; $placeWas = & (Get-Module Hub) { ${function:Get-HubPlace} }
        try {
            $env:CONTROL_HUB_NODE_EXE = 'X:\set\node.exe'
            Assert-Equal (& (Get-Module Hub) { Set-Item function:script:Get-HubPlace { param($Key, $Own) Get-HubPlaceFrom ([pscustomobject]@{ node = 'X:\named\node.exe' }) $Key $Own }; Get-HubNode }) 'X:\set\node.exe' 'node: the setting first'
            $env:CONTROL_HUB_NODE_EXE = $null
            Assert-Equal (& (Get-Module Hub) { Get-HubNode }) 'X:\named\node.exe' 'node: the one places.json names'
            Assert-Equal (& (Get-Module Hub) { Set-Item function:script:Get-HubPlace { param($Key, $Own) Get-HubPlaceFrom ([pscustomobject]@{}) $Key $Own }; Get-HubNode }) 'node.exe' 'node: none named, the one on the PATH'
        } finally { $env:CONTROL_HUB_NODE_EXE = $nodeWas; & (Get-Module Hub) { param($f) Set-Item function:script:Get-HubPlace $f } $placeWas }
    } finally {
        foreach ($n in $pEnv.Keys) { Set-Env $n $pEnv[$n] }
    }

    # ---- a keep file that somebody replaces in the moment of the read (refused: read again), and one that is not there ----
    $kf = Join-Path ([System.IO.Path]::GetTempPath()) "hub-keep-read-$([guid]::NewGuid().ToString('N')).json"
    [System.IO.File]::WriteAllText($kf, '{"hubId":"n2"}')
    try {
        $held = [System.IO.File]::Open($kf, 'Open', 'ReadWrite', 'None')   # nobody else may read it, until the module's first pause lets go
        $got = & (Get-Module Hub) {
            param($path, $file)
            function Start-Sleep { $script:keepPauses++; $file.Dispose() }
            $script:keepPauses = 0; $r = Read-KeepJson $path
            $gone = Read-KeepJson ($path + '.gone'); $noFolder = Read-KeepJson (Join-Path $path 'x.json')
            "$($r.hubId) after $script:keepPauses pause, gone: [$gone] [$noFolder] after $script:keepPauses"
        } $kf $held
        Assert-Equal $got 'n2 after 1 pause, gone: [] [] after 1' 'a keep file refused once is read again; one that is not there is not waited for'
    } finally { $held.Dispose(); [System.IO.File]::Delete($kf) }

    # ---- hub down: exactly these answers ----
    $l = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
    $l.Start(); $dead = $l.LocalEndpoint.Port; $l.Stop()
    Set-Hubs "http://127.0.0.1:$dead"
    $c = Request-HubClaim -Machine '192-0-2-10' -By suite -What x -Level alpha-night
    Assert-Equal (Get-Props $c) 'granted,reason' 'claim down: fields'
    Assert-Equal $c.granted $false 'claim down: granted'
    Assert-Equal $c.reason 'hub down' 'claim down: reason'
    $c = Request-HubClaim -Machine '192-0-2-10' -By 'Bravo desk' -What x -Level bravo-render
    Assert-Equal "$($c.granted) $($c.reason)" 'False hub down' 'a plain kind''s claim down'
    $r = Update-HubClaim -Id abc
    Assert-Equal (Get-Props $r) 'ok,stop' 'renew down: fields'
    Assert-Equal $r.ok $false 'renew down: ok'
    if ($null -ne $r.stop) { throw 'renew down: stop should be null' }
    $d = Remove-HubClaim -Id abc
    Assert-Equal "$($d.ok) $($d.reason)" 'False hub down' 'release down'
    if ($null -ne (Get-HubHelperState)) { throw 'state down should be null' }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    if ($null -ne (Get-HubHelperStateQuick)) { throw 'quick state down should be null' }
    if ($sw.Elapsed.TotalSeconds -gt 0.8) { throw "quick state down took $($sw.Elapsed.TotalSeconds) s" }
    $sw.Restart()
    if ($null -ne (Get-HubHelperStateQuick)) { throw 'quick state down (second call) should be null' }
    if ($sw.Elapsed.TotalMilliseconds -gt 100) { throw "quick state after a failed probe should not probe again ($($sw.Elapsed.TotalMilliseconds) ms)" }
    $rm = Remove-HubWant -Id abc
    Assert-Equal "$($rm.ok) $($rm.reason)" 'False hub down' 'unwant down'

    # ---- reservations, stop and spend with the hub down ----
    foreach ($pair in @(@('reserve down', (Set-HubPin -Machine '192-0-2-10' -App bravo-render -By 'hub app')),
                        @('unreserve down', (Remove-HubPin -Machine '192-0-2-10' -App bravo-render)))) {
        Assert-Equal "$($pair[1].ok) $($pair[1].reason)" 'False hub down' $pair[0]
    }
    $dryDown = Set-HubPin -Machine '192-0-2-10' -App bravo-render -By 'hub app' -DryRun
    Assert-Equal "$($dryDown.ok) $(@($dryDown.wouldStop).Count)" 'True 0' 'a dry run asks nothing: a reservation stops nobody'
    $sw.Restart()
    if ($null -ne (Get-HubSpend)) { throw 'Get-HubSpend down should be null' }
    if ($sw.Elapsed.TotalSeconds -gt 0.8) { throw "Get-HubSpend down took $($sw.Elapsed.TotalSeconds) s" }
    # Request-HubStop is refused with the window text (no call: a stop is the user's, in the Control hub window)
    $sw.Restart()
    $st = Request-HubStop -Machine pc -Target 'Alpha chat model' -By 'hub app'
    Assert-Equal "$($st.ok) | $($st.reason)" 'False | Stop is in the GPU control hub window' 'Request-HubStop is refused with the window text'
    Assert-Equal (Remove-HubStop -Id abc).ok $true 'Remove-HubStop: nothing to end'
    if ($sw.Elapsed.TotalMilliseconds -gt 100) { throw "stop calls connect to nothing ($($sw.Elapsed.TotalMilliseconds) ms)" }

    # ---- the paid API day limit with the hub down (task AP1): the hub's own file, read only; without it none and 0 ----
    $setDir = Join-Path ([System.IO.Path]::GetTempPath()) ('hub-settings-ps-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $setDir | Out-Null
    $env:CONTROL_HUB_SETTINGS_FILE = Join-Path $setDir 'hub-settings.json'
    $gs = Get-HubSetting
    Assert-Equal (Get-Props $gs) 'ok,apiDayMaxUsd,source' 'settings down: fields'
    Assert-Equal "$($gs.ok) $($gs.apiDayMaxUsd) $($gs.source)" 'False 0 none' 'settings down, no file: none and 0'
    Set-Content -LiteralPath $env:CONTROL_HUB_SETTINGS_FILE -Value '{"apiDayMaxUsd": 6.5, "at": "x", "by": "y"}' -Encoding UTF8   # with a BOM
    $gs = Get-HubSetting
    Assert-Equal "$($gs.ok) $($gs.apiDayMaxUsd) $($gs.source)" 'True 6.5 file' 'settings down: the file'
    Assert-Equal ($gs.apiDayMaxUsd -is [double]) $true 'settings: a double'
    Set-Content -LiteralPath $env:CONTROL_HUB_SETTINGS_FILE -Value '{"apiDayMaxUsd": 8}' -Encoding UTF8
    Assert-Equal "$((Get-HubSetting).apiDayMaxUsd -is [double]) $((Get-HubSetting).apiDayMaxUsd)" 'True 8' 'settings: a whole number is a double too'
    foreach ($bad in @('{"apiDayMaxUsd": ', '{"apiDayMaxUsd": 101}', '{"apiDayMaxUsd": -1}', '{"apiDayMaxUsd": "8"}', '{"apiDayMaxUsd": true}', '{}')) {
        Set-Content -LiteralPath $env:CONTROL_HUB_SETTINGS_FILE -Value $bad -Encoding UTF8
        $gs = Get-HubSetting
        Assert-Equal "$($gs.ok) $($gs.apiDayMaxUsd) $($gs.source)" 'False 0 none' "settings down, a bad file ($bad)"
    }
    # L4 item 8 (AP1 re-review N1): forms the hub calls damaged are none here too; a value is cut to cents like the hub's
    $n1 = [ordered]@{
        'a wrong-case key' = [System.Text.Encoding]::UTF8.GetBytes('{"ApiDayMaxUsd": 50}')
        'an all-caps key'  = [System.Text.Encoding]::UTF8.GetBytes('{"APIDAYMAXUSD": 50}')
        'single quotes'    = [System.Text.Encoding]::UTF8.GetBytes("{'apiDayMaxUsd': 50}")
        'an unquoted key'  = [System.Text.Encoding]::UTF8.GetBytes('{apiDayMaxUsd: 50}')
        'UTF-16 with a BOM' = [byte[]](@(0xFF, 0xFE) + [System.Text.Encoding]::Unicode.GetBytes('{"apiDayMaxUsd": 50}'))
        'single quotes elsewhere' = [System.Text.Encoding]::UTF8.GetBytes("{`"apiDayMaxUsd`": 50, 'by': 'x'}")
        'a trailing comma' = [System.Text.Encoding]::UTF8.GetBytes('{"apiDayMaxUsd": 50,}')
        'a leading zero'   = [System.Text.Encoding]::UTF8.GetBytes('{"apiDayMaxUsd": 050}')   # fix round 1 m1
        'a trailing dot'   = [System.Text.Encoding]::UTF8.GetBytes('{"apiDayMaxUsd": 5.}')
        'a negative leading zero' = [System.Text.Encoding]::UTF8.GetBytes('{"apiDayMaxUsd": -05}')
    }
    foreach ($k in $n1.Keys) {
        [System.IO.File]::WriteAllBytes($env:CONTROL_HUB_SETTINGS_FILE, $n1[$k])
        $gs = Get-HubSetting
        Assert-Equal "$($gs.ok) $($gs.apiDayMaxUsd) $($gs.source)" 'False 0 none' "settings down, a file the hub calls damaged ($k)"
    }
    [System.IO.File]::WriteAllText($env:CONTROL_HUB_SETTINGS_FILE, '{"apiDayMaxUsd": 12.345}')
    Assert-Equal "$((Get-HubSetting).apiDayMaxUsd)" '12.34' 'settings down: cut to cents like the hub'
    [System.IO.File]::WriteAllText($env:CONTROL_HUB_SETTINGS_FILE, "{`n  `"apiDayMaxUsd`": 19.99,`n  `"at`": `"2026-12-10T10:00:00.000Z`",`n  `"by`": `"hub page`"`n}")
    Assert-Equal "$((Get-HubSetting).apiDayMaxUsd)" '19.99' 'settings down: the file as the hub writes it'
    # numbers inside the strings don't count, and a zero before the dot or an exponent's zero is fine (the hub reads these)
    [System.IO.File]::WriteAllText($env:CONTROL_HUB_SETTINGS_FILE, '{"apiDayMaxUsd": 0.5, "at": "2026-12-10T08:00:05.000Z", "by": "page 05 v5. \"x 07\""}')
    Assert-Equal "$((Get-HubSetting).apiDayMaxUsd)" '0.5' 'settings down: 0.5 with digits in its strings'
    [System.IO.File]::WriteAllText($env:CONTROL_HUB_SETTINGS_FILE, '{"apiDayMaxUsd": 1e01}')
    Assert-Equal "$((Get-HubSetting).apiDayMaxUsd)" '10' 'settings down: an exponent with a zero'
    $ss = Set-HubSetting -ApiDayMaxUsd 5 -By ps
    Assert-Equal "$($ss.ok) $($ss.reason)" 'False hub down' 'set settings down'
    Set-Content -LiteralPath $env:CONTROL_HUB_SETTINGS_FILE -Value '{"apiDayMaxUsd": 6.5}' -Encoding UTF8
    # ---- a hung hub (accepts the connection, never answers): each window call gives up fast, then answers from memory ----
    # (350 ms for a read that gives up after 300: a busy PC can take the rest, so the better of two tries counts. Each has a hung
    # hub of its own: the module answers from memory for one it has asked)
    $hungs = @(); $ms = [double]::MaxValue
    try {
        while ($hungs.Count -lt 2 -and $ms -gt 350) {
            $hung = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
            $hung.Start(); $hungs += $hung
            Set-Hubs "http://127.0.0.1:$($hung.LocalEndpoint.Port)"
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            if ($null -ne (Get-HubHelperStateQuick)) { throw 'quick state of a hung hub should be null' }
            $ms = [Math]::Min($ms, $sw.Elapsed.TotalMilliseconds)
        }
        if ($ms -gt 350) { throw "quick state of a hung hub took $ms ms, the better of two tries" }
        $sw.Restart()
        if ($null -ne (Get-HubHelperStateQuick)) { throw 'quick state of a hung hub (again) should be null' }
        if ($sw.Elapsed.TotalMilliseconds -gt 50) { throw "no second connect within 10 s ($($sw.Elapsed.TotalMilliseconds) ms)" }
        $sw.Restart()
        $gs = Get-HubSetting
        Assert-Equal "$($gs.source) $($gs.apiDayMaxUsd)" 'file 6.5' 'settings just after a timeout: the file'
        if ($sw.Elapsed.TotalMilliseconds -gt 50) { throw "settings just after a timeout should not connect ($($sw.Elapsed.TotalMilliseconds) ms)" }
        # a hung hub not known down yet: one 300 ms read, then the file, and it is remembered as down
        $hung3 = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
        $hung3.Start()
        try {
            Set-Hubs "http://127.0.0.1:$($hung3.LocalEndpoint.Port)"
            $sw.Restart()
            $gs = Get-HubSetting
            Assert-Equal "$($gs.source) $($gs.apiDayMaxUsd)" 'file 6.5' 'settings of a hung hub: the file'
            if ($sw.Elapsed.TotalMilliseconds -gt 450) { throw "settings of a hung hub took $($sw.Elapsed.TotalMilliseconds) ms" }
            $sw.Restart()
            [void](Get-HubSetting)
            if ($sw.Elapsed.TotalMilliseconds -gt 50) { throw "settings of a hung hub (again) should not connect ($($sw.Elapsed.TotalMilliseconds) ms)" }
        } finally { $hung3.Stop() }
    } finally { foreach ($hung in $hungs) { $hung.Stop() } }
    Set-Hubs "http://127.0.0.1:$dead"

    # ---- L16: releasing claims on a hung hub costs one wait, not one per claim (Remove-HubClaim only) ----
    $hungR = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
    $hungR.Start()
    try {
        Set-Hubs "http://127.0.0.1:$($hungR.LocalEndpoint.Port)"
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $r1 = Remove-HubClaim -Id one
        $t1 = $sw.Elapsed.TotalMilliseconds
        Assert-Equal "$($r1.ok) $($r1.reason)" 'False hub down' 'first release on a hung hub'
        if ($t1 -lt 800 -or $t1 -gt 1500) { throw "the first release should wait its 1 s ($t1 ms)" }
        $sw.Restart()
        $r2 = Remove-HubClaim -Id two
        $r3 = Remove-HubClaim -Id three
        Assert-Equal "$($r2.ok) $($r2.reason)" 'False hub not answering' 'second release after a hang'
        Assert-Equal "$($r3.ok) $($r3.reason)" 'False hub not answering' 'third release after a hang'
        Assert-Equal (Get-Props $r2) 'ok,reason' 'hang release: fields'
        if ($sw.Elapsed.TotalMilliseconds -gt 100) { throw "releases just after a hang should not connect ($($sw.Elapsed.TotalMilliseconds) ms)" }
        # no other call is changed by it: a claim on the same hung hub still waits its own 1 s
        $sw.Restart()
        $cl = Request-HubClaim -Machine '192-0-2-10' -By suite -What x -Level alpha-night
        Assert-Equal "$($cl.granted) $($cl.reason)" 'False hub down' 'a claim after a release hang'
        if ($sw.Elapsed.TotalMilliseconds -lt 800) { throw "a claim is not shortened by the release memory ($($sw.Elapsed.TotalMilliseconds) ms)" }
        # after 10 s it asks again (the memory is aged here instead of waiting)
        & (Get-Module Hub) { $script:ClaimHangAt = [datetime]::UtcNow.AddSeconds(-11) }
        $sw.Restart()
        $r4 = Remove-HubClaim -Id four
        if ($sw.Elapsed.TotalMilliseconds -lt 800) { throw "after 10 s a release asks the hub again ($($sw.Elapsed.TotalMilliseconds) ms)" }
        Assert-Equal "$($r4.ok) $($r4.reason)" 'False hub down' 'a release 10 s after the hang'
        # another hub address is not known to hang
        Set-Hubs "http://127.0.0.1:$dead"
        $r5 = Remove-HubClaim -Id five
        Assert-Equal "$($r5.ok) $($r5.reason)" 'False hub down' 'a refused connection right after a hang elsewhere (another address: asked)'
        # nothing listening (a refused connect takes about 1 s here and looks like a timeout): the first release answers 'hub down',
        # the next ones within 10 s at once 'hub not answering': 3 releases in all take about 1 s
        $l2 = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
        $l2.Start(); $dead2 = $l2.LocalEndpoint.Port; $l2.Stop()
        Set-Hubs "http://127.0.0.1:$dead2"
        $sw.Restart()
        $d1 = Remove-HubClaim -Id six; $d2 = Remove-HubClaim -Id seven; $d3 = Remove-HubClaim -Id eight
        $tD = $sw.Elapsed.TotalMilliseconds
        Assert-Equal "$($d1.reason) | $($d2.reason) | $($d3.reason)" 'hub down | hub not answering | hub not answering' 'releases with nothing listening'
        if ($tD -gt 1600) { throw "3 releases with nothing listening took $tD ms (one wait only)" }
    } finally { $hungR.Stop() }
    Set-Hubs "http://127.0.0.1:$dead"

    # ---- a hub that is slow for one call: a timed-out call must not make the quick state think it is down (I1) ----
    $slow = Start-NodeHelper 'slow-want-hub.js'
    try {
        Set-Hubs ('http://127.0.0.1:' + $slow.StandardOutput.ReadLine().Split(' ')[1])
        $w = Remove-HubWant -Id slowwaiter
        Assert-Equal "$($w.ok) $($w.reason)" 'False hub down' 'the end of a waiter that timed out'
        $q = Get-HubHelperStateQuick -MaxAgeSec 0   # not -Fresh: -Fresh would skip the memory this checks
        if ($null -eq $q) { throw 'quick state after a timed-out call should still read the helper' }
        # L16 fix 1: a hub slow to answer a release (0.6 s, inside the 1 s) is asked, not skipped, and an answer clears the memory
        & (Get-Module Hub) { $script:ClaimHangBase = (Get-HubBase); $script:ClaimHangAt = [datetime]::UtcNow.AddSeconds(-11) }
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $sr = Remove-HubClaim -Id slowone
        if (-not $sr.ok) { throw "a release the hub answers after 0.6 s should work: $($sr.reason)" }
        if ($sw.Elapsed.TotalMilliseconds -lt 500) { throw "the slow hub did not delay ($($sw.Elapsed.TotalMilliseconds) ms)" }
        if ($null -ne (& (Get-Module Hub) { $script:ClaimHangBase })) { throw 'an answer should clear the hang memory' }
    } finally { $slow.StandardInput.Close(); if (-not $slow.WaitForExit(5000)) { $slow.Kill() } }
    Set-Hubs "http://127.0.0.1:$dead"

    # ---- 12-16: Get-HubAddress is a quick call. An app's window asks it on its timer tick: the hub closed costs one 300 ms
    # port probe, then it answers $null from the 10 s down-memory; a hung hub one 1 s read, then the same ----
    & (Get-Module Hub) { $script:DownAt.Clear() }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $a1 = Get-HubAddress -Target 'atlas'
    $t1 = $sw.Elapsed.TotalMilliseconds
    $sw.Restart()
    $a2 = Get-HubAddress -Target 'atlas'; $a3 = Get-HubAddress -Target 'bolt' -From 'atlas'
    $t2 = $sw.Elapsed.TotalMilliseconds
    Assert-Equal "$($null -eq $a1) $($null -eq $a2) $($null -eq $a3)" 'True True True' 'address with the hub closed: null'
    if ($t1 -gt 700) { throw "the first address ask with the hub closed took $t1 ms (one 300 ms probe)" }
    if ($t2 -gt 100) { throw "address asks within 10 s of a closed hub should not connect ($t2 ms)" }
    # after 10 s it asks the hub again (the memory is aged here instead of waiting): the probe fails and renews it
    & (Get-Module Hub) { $script:DownAt[(Get-HubBase)] = [datetime]::UtcNow.AddSeconds(-11) }
    [void](Get-HubAddress -Target 'atlas')
    $d = & (Get-Module Hub) { $script:DownAt[(Get-HubBase)] }
    if ($null -eq $d -or ([datetime]::UtcNow - $d).TotalSeconds -gt 3) { throw '10 s after, an address ask should try the hub again' }
    $hungA = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
    $hungA.Start()
    try {
        Set-Hubs "http://127.0.0.1:$($hungA.LocalEndpoint.Port)"
        $sw.Restart(); $h1 = Get-HubAddress -Target 'atlas'; $th1 = $sw.Elapsed.TotalMilliseconds
        $sw.Restart(); $h2 = Get-HubAddress -Target 'atlas'; $th2 = $sw.Elapsed.TotalMilliseconds
        Assert-Equal "$($null -eq $h1) $($null -eq $h2)" 'True True' 'address from a hung hub: null'
        if ($th1 -gt 1500) { throw "the first address ask of a hung hub took $th1 ms (one 1 s read)" }
        if ($th2 -gt 100) { throw "an address ask just after a hung one should not connect ($th2 ms)" }
    } finally { $hungA.Stop() }
    Set-Hubs "http://127.0.0.1:$dead"

    # ---- the stand-ins: the hub's and the own-order helper's. From here on every write to the hub carries a made-up app key ----
    $proc = Start-NodeHelper 'stand-ins.js'
    $line = $proc.StandardOutput.ReadLine()
    Assert-Match $line '^PORT \d+ HUB \d+$' 'stand-ins started'
    $parts = $line.Split(' ')
    $script:helper = 'http://127.0.0.1:' + $parts[1]
    $env:CONTROL_HUB_STATUS_URL = $script:helper
    $script:hubUrl = 'http://127.0.0.1:' + $parts[3]
    $env:CONTROL_HUB_URL = $script:hubUrl
    $env:CONTROL_HUB_KEY = $madeUpKey

    # ---- 12-15 links: which address to use for a system comes from the hub ----
    [void](Invoke-Fake2 POST '/_test/address' @{ atlas = @{ address = '198.51.100.2'; via = 'Cable' } })
    $ad = Get-HubAddress -Target 'atlas'
    Assert-Equal "$($ad.address) $($ad.via)" '198.51.100.2 Cable' 'address of atlas'
    Assert-Equal @(Invoke-Fake2 GET '/_test/address-queries')[-1] 'target=atlas&from=pc' 'address query'
    [void](Get-HubAddress -Target 'atlas' -From 'bolt')
    Assert-Equal @(Invoke-Fake2 GET '/_test/address-queries')[-1] 'target=atlas&from=bolt' 'address query from a system'
    Assert-Equal ($null -eq (Get-HubAddress -Target 'nope')) $true 'unknown system: null'

    # ---- 12-20 the hub's waiting line: -WaitSec waits in it (POST /wait) instead of asking again ----
    $h2 = $script:hubUrl
    $hold = Invoke-Fake2 POST '/ask' @{ app = 'Bravo'; machine = '192-0-2-20'; detail = 'holder' }
    $hid = $hold.id
    $rel = Start-ThreadJob { Start-Sleep 2; Invoke-RestMethod -Method Post -Uri "$using:h2/done" -ContentType 'application/json' -Body (@{ id = $using:hid } | ConvertTo-Json) }
    $t0 = Get-Date
    $w = Request-HubClaim -Machine '192-0-2-20' -By 'line test' -What 'queued render' -Level charlie-clip -WaitSec 30
    $took = ((Get-Date) - $t0).TotalSeconds
    Assert-Equal $w.granted $true 'waited in the line, then granted'
    if ($took -lt 1.5) { throw "granted before the holder left ($took s)" }
    $mine = @(@(Invoke-Fake2 GET '/_test/asks') | Where-Object { $_.detail -match 'queued render' })
    Assert-Equal $mine.Count 1 'asked once, then waited (no re-asks)'
    Assert-Equal $mine[0].wait $true 'the ask said wait'
    Remove-HubClaim -Id $w.id | Out-Null
    Receive-Job $rel -Wait -AutoRemoveJob | Out-Null
    $hold2 = Invoke-Fake2 POST '/ask' @{ app = 'Bravo'; machine = '192-0-2-20'; detail = 'holder 2' }
    $g = Request-HubClaim -Machine '192-0-2-20' -By 'line test 2' -What 'gives up' -Level charlie-clip -WaitSec 2
    Assert-Equal $g.granted $false 'gave up waiting'
    Assert-Equal (@(Invoke-Fake2 GET '/_test/waiters') | Where-Object { $_ }).Count 0 'left the line on giving up'
    [void](Invoke-Fake2 POST '/done' @{ id = $hold2.id })

    # ---- 12-13: apps register themselves; a claim's kind comes from the hub's registrations ----
    $reg = Register-HubApp -App 'Zulu' -About 'tests' -Kinds @(@{ kind = 'zulu-bg'; background = $true }) -Machines @('pc')
    Assert-Equal $reg.ok $true 'register: ok'
    Assert-Equal $reg.rank 5 'register: a new app joins at the bottom'
    $z = @((Invoke-Fake2 GET '/state').apps | Where-Object { $_.name -eq 'Zulu' })[0]
    Assert-Equal "$($z.about) | $($z.kinds[0].kind) | $($z.rank)" 'tests | zulu-bg | 5' 'register: the hub keeps it'
    Assert-Equal (Register-HubApp -App '' -About '' -Kinds @() -Machines @()).ok $false 'register: a bad one is refused'
    # 12-14: the services an app keeps running (shown as its programs on the cards)
    [void](Register-HubApp -App 'Zulu' -About 'tests' -Kinds @(@{ kind = 'zulu-bg'; background = $true }) -Machines @('192-0-2-10') -Services @(@{ machine = '192-0-2-10'; unit = 'zulu-render.service' }))
    $zs = @(@((Invoke-Fake2 GET '/state').apps | Where-Object { $_.name -eq 'Zulu' })[0].services)
    Assert-Equal "$($zs.Count) | $($zs[0].machine) | $($zs[0].unit)" '1 | 192-0-2-10 | zulu-render.service' 'register: its services go to the hub'
    [void](Register-HubApp -App 'Zulu' -About 'tests' -Kinds @(@{ kind = 'zulu-bg'; background = $true }) -Machines @('pc'))
    Assert-Equal @(@((Invoke-Fake2 GET '/state').apps | Where-Object { $_.name -eq 'Zulu' })[0].services).Count 0 'register: none given, none kept'
    # 12-14: writes send the app key: CONTROL_HUB_KEY, else the file in CONTROL_HUB_KEY_FILE, else none to a hub at another address
    $kf = [IO.Path]::GetTempFileName()
    try {
        $env:CONTROL_HUB_KEY = 'k-env'; [void](Register-HubApp -App 'Zulu' -About 'tests' -Kinds @(@{ kind = 'zulu-bg'; background = $true }) -Machines @('pc'))
        Remove-Item Env:CONTROL_HUB_KEY; Set-Content -LiteralPath $kf -Value 'k-file'; $env:CONTROL_HUB_KEY_FILE = $kf
        [void](Register-HubApp -App 'Zulu' -About 'tests' -Kinds @(@{ kind = 'zulu-bg'; background = $true }) -Machines @('pc'))
        Remove-Item Env:CONTROL_HUB_KEY_FILE; [void](Register-HubApp -App 'Zulu' -About 'tests' -Kinds @(@{ kind = 'zulu-bg'; background = $true }) -Machines @('pc'))
        $keys = @(Invoke-Fake2 GET '/_test/keys')
        Assert-Equal (($keys[-3..-1] | ForEach-Object { if ($null -eq $_) { '-' } else { $_ } }) -join ',') 'k-env,k-file,-' 'writes send the app key (env, then key file, then none to a hub elsewhere)'
    } finally {
        Set-Env CONTROL_HUB_KEY_FILE $null; $env:CONTROL_HUB_KEY = $madeUpKey; Remove-Item -LiteralPath $kf -ErrorAction SilentlyContinue
    }
    $gets = (Invoke-Fake2 GET '/_test/apps-gets').n; $asks = @(Invoke-Fake2 GET '/_test/asks').Count
    $u = Request-HubClaim -Machine pc -By x -What y -Level 'no-such-kind'
    Assert-Equal "$($u.granted) | $($u.reason) | $($u.permanent)" 'False | no app has registered "no-such-kind" | True' 'unknown kind refused permanently'
    Assert-Equal (Invoke-Fake2 GET '/_test/apps-gets').n ($gets + 1) 'unknown kind: one fresh look at /apps'
    Assert-Equal @(Invoke-Fake2 GET '/_test/asks').Count $asks 'unknown kind: never asks'
    # 12-23: the hub's 401 (no app key, or a wrong one) is a refusal for good that says so, as in the JS and Python helpers
    [void](Invoke-Fake2 POST '/_test/require-key' @{ key = 'right-key' })
    $env:CONTROL_HUB_KEY = 'wrong-key'
    try {
        $nk = Request-HubClaim -Machine pc -By x -What y -Level 'zulu-bg' -NoWait
        Assert-Equal "$($nk.granted) | $($nk.permanent)" 'False | True' 'a 401 from the hub is a refusal for good'
        Assert-Match $nk.reason '^the app key is missing or wrong: the hub refused this ask' 'a 401 says that the app key is missing or wrong'
    } finally {
        $env:CONTROL_HUB_KEY = $madeUpKey
        [void](Invoke-Fake2 POST '/_test/require-key' @{ key = $null })
    }
    $bg = Request-HubClaim -Machine pc -By x -What 'night job' -Level 'zulu-bg' -LeaseSec 30 -NoWait
    Assert-Equal $bg.granted $true 'background kind granted'
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($a.app) | $($a.onlyIfFree) | $($a.detail)" 'Zulu | True | zulu-bg: night job' 'background kind asks only if free'
    [void](Remove-HubClaim -Id $bg.id)

    # Final review 12-13 (Important 3): a cache older than 60 s is looked at again before a claim
    [void](Register-HubApp -App 'Papa' -About 'tests' -Kinds @(@{ kind = 'ps-mover'; background = $true }) -Machines @('pc'))
    [void](Invoke-Fake2 POST '/register' @{ app = 'Papa'; about = 'tests'; kinds = @(@{ kind = 'papa-other' }); machines = @() })
    [void](Invoke-Fake2 POST '/register' @{ app = 'Quebec'; about = 'tests'; kinds = @(@{ kind = 'ps-mover' }); machines = @() })
    & (Get-Module Hub) { $script:AppsLoadedAt = [datetime]::UtcNow.AddSeconds(-61) }
    $gets = (Invoke-Fake2 GET '/_test/apps-gets').n
    $mv = Request-HubClaim -Machine pc -By x -What two -Level 'ps-mover' -LeaseSec 30 -NoWait
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($mv.granted) | $($a.app) | $($a.onlyIfFree) | $((Invoke-Fake2 GET '/_test/apps-gets').n)" "True | Quebec | False | $($gets + 1)" 'aged cache: a moved kind asks as its new app'
    [void](Remove-HubClaim -Id $mv.id)
    [void](Register-HubApp -App 'Romeo' -About 'tests' -Kinds @(@{ kind = 'ps-keep'; background = $true }) -Machines @('pc'))
    [void](Invoke-Fake2 POST '/_test/apps-down' @{ down = $true })
    try {
        & (Get-Module Hub) { $script:AppsLoadedAt = [datetime]::UtcNow.AddSeconds(-61) }
        $kp = Request-HubClaim -Machine pc -By x -What one -Level 'ps-keep' -LeaseSec 30 -NoWait
        $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
        Assert-Equal "$($kp.granted) | $($a.app) | $($a.onlyIfFree)" 'True | Romeo | True' 'aged cache + /apps down: claims with the old cache'
        [void](Remove-HubClaim -Id $kp.id)
    } finally { [void](Invoke-Fake2 POST '/_test/apps-down' @{ down = $false }) }

    # claim -> renew -> release (a background kind with its app's own order: first the own-order helper, then the hub only if free)
    $u = Request-HubClaim -Machine '192-0-2-10' -By suite -What 'cpu build' -Level alpha-night -LeaseSec 60 -Uses cpu -RamGb 20
    $ua = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($ua.uses) $($ua.ramGb) $($null -eq $ua.vramGb)" 'cpu 20 True' 'Request-HubClaim sends uses and memory'
    [void](Remove-HubClaim -Id $u.id)
    $lb = Request-HubClaim -Machine '192-0-2-10' -By suite -What 'labelled' -Level alpha-night -LeaseSec 60 -Label 'lab session'
    Assert-Equal "$(@(Invoke-Fake2 GET '/_test/asks')[-1].by)" 'lab session' 'Request-HubClaim -Label goes to the hub as by'
    [void](Remove-HubClaim -Id $lb.id)
    $c = Request-HubClaim -Machine '192-0-2-10' -By suite -What 'round trip' -Level alpha-night -LeaseSec 60
    Assert-Equal $c.granted $true 'claim granted'
    if (-not $c.id) { throw 'claim should carry an id' }
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($a.app) | $($a.onlyIfFree) | $($a.detail) | $($a.machine)" 'Alpha | True | alpha-night: round trip | 192-0-2-10' 'Request-HubClaim background asks only if free'
    if (-not (Wait-Until { @(Invoke-Fake2 GET '/_test/checkins' | Where-Object { $_.id -eq $c.id }).Count -ge 2 })) { throw 'the keeper checks the grant in' }
    $r = Update-HubClaim -Id $c.id -Progress 'step 1'
    Assert-Equal $r.ok $true 'renew ok'
    if ($null -ne $r.stop) { throw 'renew: stop should be null' }
    if (-not $r.until) { throw 'renew: until' }
    if (-not (Wait-Until { (Get-HubHelperState).machines.'192-0-2-10'.holder.progress -eq 'step 1' })) { throw 'progress saved' }
    $sent = @(Invoke-Fake2 GET '/_test/checkins' | Where-Object { $_.progress })
    Assert-Equal "$($sent[-1].progress)" 'step 1' 'progress goes to the hub too (its machine card)'
    [void](Update-HubClaim -Id $c.id -Progress ('z' * 120))
    $sent = @(Invoke-Fake2 GET '/_test/checkins' | Where-Object { $_.progress })   # (the keeper checks in as well, without one)
    Assert-Equal "$($sent[-1].progress)" ('z' * 80) 'cut to hubs 80 characters'
    $o = Request-HubClaim -Machine '192-0-2-10' -By other -What x -Level alpha-night
    Assert-Equal $o.granted $false 'second claim refused'
    Assert-Match $o.reason 'held by suite' 'refusal reason'
    # Remove-HubClaim ends the keeper
    if (-not (Wait-Until { Read-Mine $c.id })) { throw 'the keeper writes its own file' }
    $keeperPid = (Read-Mine $c.id).pid
    if (-not (Get-Process -Id $keeperPid -ErrorAction SilentlyContinue)) { throw 'the keeper runs while the claim is held' }
    Wait-Checkin $c.id
    Assert-Equal (Remove-HubClaim -Id $c.id).ok $true 'release ok'
    Assert-Equal (Test-Path -LiteralPath (Join-Path $keepDir ($c.id + '.json'))) $false 'the keep file is gone'
    if (-not (Wait-Until { -not (Get-Process -Id $keeperPid -ErrorAction SilentlyContinue) } 3)) { throw 'Remove-HubClaim ends the keeper' }
    Assert-Equal @(Invoke-Fake2 GET '/_test/grants' | Where-Object { $_.id -eq $c.id }).Count 0 'the grant is done at the hub'
    if ($null -ne (Get-HubHelperState).machines.'192-0-2-10'.holder) { throw 'released claim should be gone at once' }
    $r = Update-HubClaim -Id $c.id
    Assert-Equal "$($r.ok) $($r.lost)" 'False True' 'renew after release is lost'

    # 12-23: a check-in the hub refuses for the app key (401) is stop now with the plain reason, never "hub down". (The answer
    # comes from the call itself or from the keeper's own refused check-in, whichever was first: stop and why are the same.)
    Set-Env CONTROL_HUB_KEY $null   # none at all, here and in the keeper
    $kc = Request-HubClaim -Machine '192-0-2-10' -By 'ps-key' -What 'x' -Level bravo-aid -LeaseSec 30 -NoWait
    Assert-Equal $kc.granted $true 'a claim before the key is demanded'
    [void](Invoke-Fake2 POST '/_test/require-key' @{ key = 'the-real-key' })
    try {
        $kr = Update-HubClaim -Id $kc.id -Progress 'step 2'
        Assert-Equal $kr.stop 'now' 'a 401 on a check-in is stop now'
        Assert-Match $kr.why '^the app key is missing or wrong: the hub refused this check-in' 'and it says why'
    } finally {
        [void](Invoke-Fake2 POST '/_test/require-key' @{ key = $null })
        [void](Remove-HubClaim -Id $kc.id)
        $env:CONTROL_HUB_KEY = $madeUpKey
    }

    # the lease end of a kind with its own order reaches its helper (12-13): the holder's until is the claim's (not a rolling
    # 10 min), and a renew moves it
    foreach ($lv in @('alpha-night', 'alpha-own')) {
        $lc = Request-HubClaim -Machine '192-0-2-10' -By suite -What lease -Level $lv -LeaseSec 2400
        Assert-Equal $lc.granted $true "lease claim ($lv)"
        if (-not (Wait-Until { "$((Get-HubHelperState).machines.'192-0-2-10'.holder.until)" -eq "$($lc.until)" })) { throw "$lv : the holder's until is the claim's: $((Get-HubHelperState).machines.'192-0-2-10'.holder.until) vs $($lc.until)" }
        Assert-Equal "$((Get-HubHelperState).machines.'192-0-2-10'.holder.leaseSec)" '2400' "$lv : the holder's leaseSec"
        Start-Sleep -Milliseconds 20
        $lr = Update-HubClaim -Id $lc.id
        if ("$($lr.until)" -eq "$($lc.until)") { throw "$lv : a renew moves until" }
        if (-not (Wait-Until { "$((Get-HubHelperState).machines.'192-0-2-10'.holder.until)" -eq "$($lr.until)" })) { throw "$lv : a renew moves the holder's until" }
        [void](Remove-HubClaim -Id $lc.id)
    }
    # the keeper's own re-ask after the hub forgot the grant (no renew) keeps the lease end on the new grant
    $kc = Request-HubClaim -Machine '192-0-2-10' -By suite -What lease -Level alpha-own -LeaseSec 2400
    [void](Invoke-Fake2 POST '/_test/forget' @{ id = $kc.id })
    if (-not (Wait-Until { $m = Read-Mine $kc.id; $m -and $m.hubId -and [string]$m.hubId -ne $kc.id } 8)) { throw 'the keeper asked again' }
    $kn = [string](Read-Mine $kc.id).hubId
    if (-not (Wait-Until { $h = (Get-HubHelperState).machines.'192-0-2-10'.holder; $h -and $h.id -eq $kn -and "$($h.until)" -eq "$($kc.until)" })) { throw "the new grant keeps the lease end: $((Get-HubHelperState).machines.'192-0-2-10'.holder | ConvertTo-Json -Compress) vs $($kc.until)" }
    [void](Remove-HubClaim -Id $kc.id)

    # ---- 12-23: what the own-order helper is sent, each body whole and in order. The keeper says done as well when its keep
    # file is gone, so a released own-order claim is noted done twice; each keeper is waited out, so nothing comes later ----
    function Wait-Keeper($Claim) {   # it has read the keep file and checked in once -> its process id
        if (-not (Wait-Until { (Read-Mine $Claim.id) -and @(Invoke-Fake2 GET '/_test/checkins' | Where-Object { $_.id -eq $Claim.id }).Count })) { throw 'the keeper checks in' }
        (Read-Mine $Claim.id).pid
    }
    function Wait-KeeperGone($KeeperPid) { if (-not (Wait-Until { -not (Get-Process -Id $KeeperPid -ErrorAction SilentlyContinue) })) { throw 'the keeper ends' } }
    function Get-StateReads { @(Invoke-FakeHelper GET '/_test/seen' | Where-Object { $_.path -eq '/state' }).Count }
    # an own-order claim: the ask, the grant with its ticket, the lease, the progress and the lease of a renew, done
    $n1 = Request-HubClaim -Machine '192-0-2-20' -By trainer -What 'job 7' -Level alpha-train -LeaseSec 60 -QuietOk
    Assert-Equal $n1.granted $true 'notes: granted'
    Assert-Bodies @(Get-Sent '/precheck' | Where-Object { $_.what -eq 'job 7' }) @{ machine = '192-0-2-20'; by = 'trainer'; what = 'job 7'; level = 'alpha-train'; leaseSec = 60; quietOk = $true } 'notes: the ask at the helper'
    $h = (Get-HubHelperState).machines.'192-0-2-20'.holder
    Assert-Equal "$($h.id) $($h.by) | $($h.what) | $($h.level)" "$($n1.id) trainer | job 7 | 20" 'notes: the ticket named the holder (the hub''s detail names no asker)'
    $np = Wait-Keeper $n1
    $reads = Get-StateReads
    $nr = Update-HubClaim -Id $n1.id -Progress 'step 1'
    Assert-Equal "$($nr.ok) $((Get-StateReads) - $reads)" 'True 1' 'notes: a renew of an own-order kind reads the advice once'
    [void](Remove-HubClaim -Id $n1.id)
    Wait-KeeperGone $np
    $sent = @(Get-Sent '/note' $n1.id)
    $tk = [string]$sent[0].ticket
    Assert-Match $tk '^tk[0-9a-f]{16}$' 'notes: the ticket is the helper''s'
    Assert-Bodies $sent @(@{ id = $n1.id; ticket = $tk; quietOk = $true }, @{ id = $n1.id; until = $n1.until; leaseSec = 60 }, @{ id = $n1.id; progress = 'step 1' },
        @{ id = $n1.id; until = $nr.until; leaseSec = 60 }, @{ id = $n1.id; done = $true }, @{ id = $n1.id; done = $true }) 'notes: an own-order claim'

    # a helper that gives no ticket is told who it is. The hub forgets the turn: the keeper's new one replaces it, whole and with the
    # lease end as it was, and the renew's progress and lease go to the new turn (the keeper's note and the progress may cross: sorted)
    [void](Invoke-FakeHelper POST '/_test/precheck' @{ by = 'trainer'; answers = @(@{ status = 200; body = @{ ok = $true } }) })
    $n2 = Request-HubClaim -Machine '192-0-2-20' -By trainer -What 'job 8' -Level alpha-train -LeaseSec 60 -QuietOk
    Assert-Equal $n2.granted $true 'notes, no ticket: granted'
    $np = Wait-Keeper $n2
    [void](Invoke-Fake2 POST '/_test/forget' @{ id = $n2.id })
    $nr = Update-HubClaim -Id $n2.id -Progress 'step 2'
    Assert-Equal $nr.ok $true 'notes: renewed after the hub forgot'
    $nid = [string](Read-Mine $n2.id).hubId
    if (-not $nid -or $nid -eq $n2.id) { throw 'notes: the keeper has a new turn' }
    if (-not (Wait-Until { @(Get-Sent '/note' $nid).Count -ge 3 })) { throw "notes: the new turn's three notes, got $(@(Get-Sent '/note' $nid).Count)" }
    # (the progress also went to the old turn, unless the keeper had asked again before the renew looked)
    Assert-Bodies @(Get-Sent '/note' $n2.id | Where-Object { $null -eq $_.progress }) @(@{ id = $n2.id; by = 'trainer'; what = 'job 8'; level = 'alpha-train'; quietOk = $true },
        @{ id = $n2.id; until = $n2.until; leaseSec = 60 }) 'notes: a claim without a ticket'
    Assert-Bodies @(Get-Sent '/note' $nid | Sort-Object { Format-Body $_ }) @(@(@{ id = $nid; by = 'trainer'; what = 'job 8'; level = 'alpha-train'; quietOk = $true; replaces = $n2.id; until = $n2.until; leaseSec = 60 },
        @{ id = $nid; progress = 'step 2' }, @{ id = $nid; until = $nr.until; leaseSec = 60 }) | Sort-Object { Format-Body $_ }) 'notes: the turn the keeper asked again for'
    [void](Remove-HubClaim -Id $n2.id)
    Wait-KeeperGone $np
    Assert-Bodies @(Get-Sent '/note' $nid | Select-Object -Skip 3) @(@{ id = $nid; done = $true }, @{ id = $nid; done = $true }) 'notes: done names the new turn'

    # the hub refuses: the ticket is given back, so the next asker is refused by the hub too, not by the first one's ticket
    $hb = Invoke-Fake2 POST '/ask' @{ app = 'Bravo'; machine = '192-0-2-10'; detail = 'bravo-render: holder' }
    foreach ($who in 'first', 'second') {
        $nf = Request-HubClaim -Machine '192-0-2-10' -By $who -What 'job 9' -Level alpha-night -NoQueue
        Assert-Equal "$($nf.granted) | $($nf.reason)" 'False | busy - Bravo has it' "notes: the hub refuses the $who"
    }
    [void](Invoke-Fake2 POST '/done' @{ id = $hb.id })
    Assert-Bodies @(Get-Sent '/precheck' | Where-Object { $_.what -eq 'job 9' }) @('first', 'second' | ForEach-Object { @{ machine = '192-0-2-10'; by = $_; what = 'job 9'; level = 'alpha-night'; leaseSec = 180; quietOk = $false; queue = $false } }) 'notes: an ask without -QuietOk, with -NoQueue'
    $dropped = @(Get-Sent '/note' | Where-Object { -not $_.id })
    $tks = @($dropped | ForEach-Object { [string]$_.ticket })
    if ($tks.Count -ne 2 -or $tks[0] -eq $tks[1] -or @($tks | Where-Object { $_ -notmatch '^tk[0-9a-f]{16}$' }).Count) { throw "notes: two tickets given back, got '$($tks -join ', ')'" }
    Assert-Bodies $dropped @($tks | ForEach-Object { @{ ticket = $_; drop = $true } }) 'notes: a dropped ticket'

    # a plain kind: nothing goes to the helper (12-31) - and a renew reads no advice
    $n3 = Request-HubClaim -Machine '192-0-2-10' -By 'Bravo desk' -What 'job 10' -Level bravo-render -LeaseSec 60
    Assert-Equal $n3.granted $true 'notes, a plain kind: granted'
    $np = Wait-Keeper $n3
    $reads = Get-StateReads
    $nr = Update-HubClaim -Id $n3.id -Progress 'step 3'
    Assert-Equal "$($nr.ok) $((Get-StateReads) - $reads)" 'True 0' 'notes: a renew of a plain kind reads no advice'
    [void](Remove-HubClaim -Id $n3.id)
    Wait-KeeperGone $np
    Assert-Equal @(Get-Sent '/note' $n3.id).Count 0 'notes: a plain kind sends none'
    Assert-Equal @(Get-Sent '/precheck' | Where-Object { $_.what -eq 'job 10' }).Count 0 'notes: a plain kind asks the helper nothing'
    Assert-NoKeySent 'notes'

    # another app's claim: no own-order helper, the hub as itself, not only if free; its stop through the hub
    $cc = Request-HubClaim -Machine pc -By 'Bravo desk' -What chat -Level bravo-render -LeaseSec 60
    Assert-Equal $cc.granted $true 'another app''s claim'
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($a.app) | $($a.onlyIfFree) | $($a.detail)" 'Bravo | False | bravo-render: chat' 'another app''s claim asks as that app'
    [void](Invoke-Fake2 POST '/_test/stop' @{ id = $cc.id })
    $r = Update-HubClaim -Id $cc.id
    Assert-Equal "$($r.ok) $($r.stop) | $($r.why)" 'True now | stopped from the window' 'a stop from the Control hub carries the hub''s why (12-13)'
    Assert-Equal (Get-Props $r) 'ok,stop,until,why' 'a stop: fields'
    if (-not (Wait-Until { (Read-Mine $cc.id).stop -eq $true })) { throw 'the keeper saw the stop' }
    [void](Invoke-Fake2 POST '/_test/forget' @{ id = $cc.id })   # the hub dropped the stopped grant: the stop is still reported
    Assert-Equal "$((Update-HubClaim -Id $cc.id).stop)" 'now' 'a seen stop stays'
    Assert-Equal "$((Update-HubClaim -Id $cc.id).why)" 'stopped from the window' 'a stop the keeper saw keeps the hub''s why'
    Assert-Equal "$((Read-Mine $cc.id).stopWhy)" 'stopped from the window' 'the keeper writes the why'
    [void](Remove-HubClaim -Id $cc.id)

    # a stop recipe (design B: "stop recipe only if the caller passes one"): sent with the ask, and with a re-ask
    $rc = Request-HubClaim -Machine '192-0-2-10' -By 'Bravo desk' -What chat -Level bravo-render -LeaseSec 60 -Stop @{ units = @('bravo-render.service') }
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($rc.granted) | $(@($a.stop.pids).Count) | $(@($a.stop.units) -join ',')" 'True | 0 | bravo-render.service' 'Request-HubClaim -Stop sends the recipe'
    if (-not (Wait-Until { (Read-Mine $rc.id).hubId })) { throw 'the keeper started' }
    [void](Invoke-Fake2 POST '/_test/forget' @{ id = $rc.id })
    if (-not (Wait-Until { (Read-Mine $rc.id).hubId -and (Read-Mine $rc.id).hubId -ne $rc.id })) { throw 'the keeper asked again' }
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$(@($a.stop.units) -join ',')" 'bravo-render.service' 'a re-ask after the hub forgot carries the recipe'
    [void](Remove-HubClaim -Id $rc.id)
    $nr = Request-HubClaim -Machine '192-0-2-10' -By 'Bravo desk' -What chat -Level bravo-render -LeaseSec 60
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($null -eq $a.stop)" 'True' 'no -Stop: no recipe sent (opt-in)'
    [void](Remove-HubClaim -Id $nr.id)

    # -NoWait (12-13: the window's UI thread must not sleep while the hub stops the old holder): returns at once with
    # waitSec, the keeper checks in meanwhile; without it the call waits as before
    [void](Invoke-Fake2 POST '/_test/wait' @{ sec = 3 })
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $nw = Request-HubClaim -Machine '192-0-2-20' -By 'Alpha: a voice' -What 'a voice' -Level alpha-own -LeaseSec 60 -NoWait
    $sw.Stop()
    Assert-Equal "$($nw.granted) | $($nw.waitSec) | $($sw.Elapsed.TotalSeconds -lt 2)" 'True | 3 | True' 'Request-HubClaim -NoWait returns at once with waitSec'
    if (-not (Wait-Until { "$((Get-HubHelperState).machines.'192-0-2-20'.holder.until)" -eq "$($nw.until)" })) { throw "-NoWait: the holder's until is the claim's (lease + wait): $((Get-HubHelperState).machines.'192-0-2-20'.holder.until) vs $($nw.until)" }
    [void](Remove-HubClaim -Id $nw.id)
    [void](Invoke-Fake2 POST '/_test/wait' @{ sec = 2 })
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $w = Request-HubClaim -Machine '192-0-2-20' -By 'Alpha: a voice' -What 'a voice' -Level alpha-own -LeaseSec 60
    $sw.Stop()
    Assert-Equal "$($w.granted) | $($sw.Elapsed.TotalSeconds -ge 1.9)" 'True | True' 'without -NoWait the claim still waits'
    [void](Remove-HubClaim -Id $w.id)

    # -OnlyIfFree: an ask of the top app that never takes a machine over
    $of = Request-HubClaim -Machine '192-0-2-20' -By 'Alpha window' -What chat -Level alpha-own -LeaseSec 60 -OnlyIfFree
    $a = @(Invoke-Fake2 GET '/_test/asks')[-1]
    Assert-Equal "$($of.granted) | $($a.onlyIfFree) | $($a.app)" 'True | True | Alpha' 'Request-HubClaim -OnlyIfFree asks only if free'
    [void](Remove-HubClaim -Id $of.id)

    # the hub forgot a grant (it restarted): the keeper asks again and Update-HubClaim follows the new id
    $rc = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What again -Level bravo-render -LeaseSec 60
    if (-not (Wait-Until { Read-Mine $rc.id })) { throw 'its keeper runs' }
    [void](Invoke-Fake2 POST '/_test/forget' @{ id = $rc.id })
    $r = Update-HubClaim -Id $rc.id
    Assert-Equal "$($r.ok) $($null -eq $r.stop)" 'True True' 'renew after the hub forgot: asked again, kept'
    $newId = (Read-Mine $rc.id).hubId
    if ($newId -eq $rc.id -or -not @(Invoke-Fake2 GET '/_test/grants' | Where-Object { $_.id -eq $newId }).Count) { throw "a new grant: $newId" }
    Wait-Checkin $newId
    Assert-Equal (Remove-HubClaim -Id $rc.id).ok $true 'release by the first id'
    Assert-Equal @(Invoke-Fake2 GET '/_test/grants' | Where-Object { $_.id -eq $newId }).Count 0 'the new grant is done'

    # -QuietOk passes through (R6), and the helper's advice reaches the holder
    Assert-Equal (Request-HubClaim -Machine '192-0-2-20' -By trainer -What v7 -Level alpha-train).granted $false 'quiet gap holds'
    $t = Request-HubClaim -Machine '192-0-2-20' -By trainer -What v7 -Level alpha-train -QuietOk
    Assert-Equal $t.granted $true 'QuietOk skips the quiet gap'
    Assert-Equal "[$((Update-HubClaim -Id $t.id).stop)]" '[]' 'nobody wants the system: no stop'
    [void](Invoke-FakeHelper POST '/_test/advice' @{ id = $t.id; stop = 'at-next-save'; why = 'wanted by batch (job)' })
    $rw = Update-HubClaim -Id $t.id
    if (-not ($rw.ok -and $rw.stop -is [string])) { throw "renew should say stop, got $($rw | ConvertTo-Json -Compress)" }
    Assert-Equal "$($rw.stop) | $($rw.why)" 'at-next-save | wanted by batch (job)' 'the helper''s advice, with its why'
    [void](Remove-HubClaim -Id $t.id)

    # -NoQueue: a refused try leaves no waiter; without it the asker waits
    $h = Request-HubClaim -Machine pc -By holder -What x -Level alpha-night
    Assert-Equal $h.granted $true 'pc holder'
    Assert-Equal (Request-HubClaim -Machine pc -By once -What x -Level alpha-night -NoQueue).granted $false 'NoQueue refused'
    Assert-Equal @((Get-HubHelperState).machines.pc.waiting).Count 0 'NoQueue leaves no waiter'
    $wq = Request-HubClaim -Machine pc -By waits -What x -Level alpha-night
    Assert-Equal @((Get-HubHelperState).machines.pc.waiting).Count 1 'a plain refused claim waits'
    if (-not $wq.waiterId) { throw "a queued refusal should carry waiterId, got $($wq | ConvertTo-Json -Compress)" }
    Assert-Equal (Remove-HubWant -Id $wq.waiterId).ok $true 'unwant of the waiter ok'
    Assert-Equal @((Get-HubHelperState).machines.pc.waiting).Count 0 'the waiter is gone at once'
    $nq = Request-HubClaim -Machine pc -By once -What x -Level alpha-night -NoQueue
    Assert-Equal (@($nq.PSObject.Properties.Name) -contains 'waiterId') $false 'a -NoQueue refusal names no waiter'
    Assert-Equal (@($nq.PSObject.Properties.Name) -contains 'first') $false 'held by someone: nobody is named first'
    [void](Remove-HubClaim -Id $h.id)

    # L4 item 7: a "waiting first" refusal names who is first as data (first.by, first.level); item 1: kind and lastAt
    # (what a program of the helper's own app does: it asks the helper that a holder hands the system over)
    $wf = Invoke-FakeHelper POST '/want' @{ machine = 'pc'; by = 'Bravo desk'; what = 'chat'; level = 'bravo-render'; ttlSec = 60 }
    [void](Invoke-FakeHelper POST '/_test/precheck' @{ by = 'later'; answers = @(@{ refuse = 'waiting first: Bravo desk (chat)'; first = @{ by = 'Bravo desk'; level = 90 } }) })
    $lf = Request-HubClaim -Machine pc -By later -What x -Level alpha-night
    Assert-Equal $lf.granted $false 'waiting first refused'
    Assert-Match $lf.reason '^waiting first: Bravo desk' 'waiting first: the words stay'
    Assert-Equal "$($lf.first.by) $($lf.first.level)" 'Bravo desk 90' 'first: by and level'
    $ws = @((Get-HubHelperState).machines.pc.waiting)
    Assert-Equal (($ws | ForEach-Object { "$($_.by)=$($_.kind)" }) -join ',') 'Bravo desk=want,later=waiter' 'waiting kind'
    if (@($ws | Where-Object { -not $_.lastAt }).Count) { throw "every waiting entry should carry lastAt: $($ws | ConvertTo-Json -Compress)" }
    [void](Remove-HubWant -Id $lf.waiterId); [void](Remove-HubWant -Id $wf.id)

    # Get-HubHelperStateQuick: a young answer is reused, -Fresh asks again
    $q = Get-HubHelperStateQuick -Fresh
    if ($null -eq $q) { throw 'quick state should answer' }
    $q1 = Get-HubHelperStateQuick
    Assert-Equal (Get-HubHelperStateQuick).startedAt $q1.startedAt 'quick state again'
    $c3 = Request-HubClaim -Machine '192-0-2-10' -By quicktest -What x -Level alpha-night
    Assert-Equal (Get-HubHelperStateQuick).machines.'192-0-2-10'.holder $null 'a young answer is reused (the new claim is not in it yet)'
    if (-not (Wait-Until { (Get-HubHelperStateQuick -Fresh).machines.'192-0-2-10'.holder.by -eq 'quicktest' })) { throw '-Fresh asks again' }
    [void](Remove-HubClaim -Id $c3.id)
    # a hub that went down: null, then null without probing; -Fresh probes again and finds it back
    $savedS = $env:CONTROL_HUB_STATUS_URL
    $env:CONTROL_HUB_STATUS_URL = "http://127.0.0.1:$dead"
    if ($null -ne (Get-HubHelperStateQuick -Fresh)) { throw 'quick state of a closed port should be null' }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    if ($null -ne (Get-HubHelperStateQuick)) { throw 'quick state of a closed port (again) should be null' }
    if ($sw.Elapsed.TotalMilliseconds -gt 100) { throw 'no second probe within 10 s' }
    $env:CONTROL_HUB_STATUS_URL = $savedS

    # ---- reservations (Set-HubPin), spend ----
    $sp = Get-HubSpend
    Assert-Equal "$($sp.day) $($sp.apiDayMaxUsd) $($sp.spentUsd)" '2026-12-13 8 0' 'Get-HubSpend: the hub''s /api in the old /spend shape'
    $nc = Request-HubClaim -Machine '192-0-2-10' -By suite -What 'a job' -Level alpha-night -LeaseSec 60
    $dry = Set-HubPin -Machine '192-0-2-10' -App bravo-render -By 'hub app' -DryRun
    Assert-Equal "$($dry.ok) $(@($dry.wouldStop).Count) $($null -eq $dry.pin)" 'True 0 True' 'a dry run: a reservation stops nobody'
    Assert-Equal $null (Invoke-Fake2 GET '/state').machines.'192-0-2-10'.reservation 'a dry run reserves nothing'
    $busy = Set-HubPin -Machine '192-0-2-10' -App bravo-render -By 'hub app'
    Assert-Equal "$($busy.ok) | $($busy.reason)" 'False | busy - Alpha has it' 'an app reserves only a machine no other app holds (the user reserves any, in the window)'
    Assert-Equal "$((Update-HubClaim -Id $nc.id).stop)" '' 'a refused reservation stops nobody'
    [void](Remove-HubClaim -Id $nc.id)
    $pin = Set-HubPin -Machine '192-0-2-10' -App bravo-render -By 'hub app'
    Assert-Equal "$($pin.ok) $($pin.pin.machine) $($pin.pin.app) $($pin.pin.hubApp)" 'True 192-0-2-10 bravo-render Bravo' 'Set-HubPin reserves on the hub'
    Assert-Match $pin.pin.text '^reserved for Bravo until \d\d:\d\d$' 'reservation text'
    $res = (Invoke-Fake2 GET '/state').machines.'192-0-2-10'.reservation
    $mins = ([datetimeoffset]::Parse($res.until) - [datetimeoffset]::UtcNow).TotalMinutes
    Assert-Equal "$($res.app) $($mins -gt 478 -and $mins -le 480)" 'Bravo True' 'reserved for 480 minutes'
    $rf = Request-HubClaim -Machine '192-0-2-10' -By suite2 -What x -Level alpha-night
    Assert-Equal "$($rf.granted) $($rf.pin.hubApp)" 'False Bravo' 'a claim on a reserved machine: the reservation in the refusal'
    $cl = Request-HubClaim -Machine '192-0-2-10' -By 'Bravo desk' -What chat -Level bravo-render
    Assert-Equal $cl.granted $true 'the reserved app is given the machine'
    [void](Remove-HubClaim -Id $cl.id)
    Assert-Equal (Remove-HubPin -Machine '192-0-2-10' -App bravo-render).ok $true 'unreserve ok'
    Assert-Equal $null (Invoke-Fake2 GET '/state').machines.'192-0-2-10'.reservation 'unreserve clears it'
    Assert-Equal (Remove-HubPin -Machine '192-0-2-10' -App bravo-render).ok $true 'unreserve twice is still ok'
    # Final review 12-13 (Important 5): an empty cache (a fresh PowerShell process) looks at /apps once before a reservation
    & (Get-Module Hub) { Set-HubAppsCache @(); $script:AppsLoadedAt = $null }
    $ep = Set-HubPin -Machine '192-0-2-10' -App bravo-render -By 'hub app'
    Assert-Equal "$($ep.ok) $($ep.pin.hubApp) $($ep.pin.app) $((Invoke-Fake2 GET '/state').machines.'192-0-2-10'.reservation.app)" 'True Bravo bravo-render Bravo' 'empty cache: a kind name reserves for the kind''s app'
    & (Get-Module Hub) { Set-HubAppsCache @(); $script:AppsLoadedAt = $null }
    Assert-Equal (Remove-HubPin -Machine '192-0-2-10' -App bravo-render).ok $true 'empty cache: unreserve by kind'
    Assert-Equal $null (Invoke-Fake2 GET '/state').machines.'192-0-2-10'.reservation 'empty cache: unreserve cancels the real app''s reservation'
    Assert-Match (Set-HubPin -Machine moon -App alpha-own -By 'hub app').reason 'machine' 'reserve: bad machine is a refusal'
    Assert-Match (Set-HubPin -Machine '192-0-2-10' -App ('x' * 41) -By 'hub app').reason 'app' 'reserve: bad app is a refusal'

    # a bad request is a refusal, not a throw
    Assert-Match (Request-HubClaim -Machine moon -By suite -What x -Level alpha-night).reason 'unknown machine' 'bad machine'
    Assert-Equal "$((Request-HubClaim -Machine '192-0-2-10' -By suite -What x -Level nope).reason)" 'no app has registered "nope"' 'an unknown level is refused'

    # H1: a hub that can't read its limit file says why; Get-HubSetting carries it as `problem`, and only then
    [void](Invoke-Fake2 POST '/_test/problem' @{ text = 'the limit file is damaged'; limitUsd = 0 })
    $gp = Get-HubSetting
    Assert-Equal "$($gp.ok) $($gp.apiDayMaxUsd) $($gp.source) | $($gp.problem)" 'True 0 hub | the limit file is damaged' 'settings problem: the hub answers 0'
    [void](Invoke-Fake2 POST '/_test/problem' @{ text = $null; limitUsd = 8 })
    Assert-Equal (Get-Props (Get-HubSetting)) 'ok,apiDayMaxUsd,source' 'settings: no problem key when there is none'

    # the paid API day limit through the hub (the stand-in starts with 8). The settings file the client would fall back to holds 6.5:
    # the hub's answer wins while it answers.
    $gs = Get-HubSetting
    Assert-Equal "$($gs.ok) $($gs.apiDayMaxUsd) $($gs.source)" 'True 8 hub' 'settings from the hub'
    Assert-Equal ($gs.apiDayMaxUsd -is [double]) $true 'settings from the hub: a double'
    $ss = Set-HubSetting -ApiDayMaxUsd 12.345 -By 'ps test'
    Assert-Equal "$($ss.ok) $($ss.apiDayMaxUsd) $($ss.by)" 'True 12.34 ps test' 'settings set (cut down to cents: a money cap rounds down)'
    if (-not $ss.at) { throw 'settings answer should carry at' }
    Assert-Equal "$((Get-HubSetting).apiDayMaxUsd)" '12.34' 'settings read back'
    $bad = Set-HubSetting -ApiDayMaxUsd 101 -By 'ps test'
    Assert-Equal $bad.ok $false 'a limit over 100 is refused'
    Assert-Match $bad.reason 'limit' 'refusal reason names the limit'
    Assert-Equal "$((Get-HubSetting).apiDayMaxUsd)" '12.34' 'a refused limit changes nothing'

    # -TimeoutMs (12-13): a window thread asks with a short limit; a hung hub is 'hub down' within it, not 5 s
    $hungA = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
    $hungA.Start()
    $savedH = $env:CONTROL_HUB_URL
    try {
        [void](Update-HubApps)   # a fresh cache: no /apps look at the hung hub
        $env:CONTROL_HUB_URL = "http://127.0.0.1:$($hungA.LocalEndpoint.Port)"
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $hc = Request-HubClaim -Machine pc -By 'Bravo desk' -What chat -Level bravo-render -TimeoutMs 400
        Assert-Equal "$($hc.granted) $($hc.reason)" 'False hub down' '-TimeoutMs: a hung hub'
        if ($sw.Elapsed.TotalMilliseconds -gt 1500) { throw "-TimeoutMs 400 took $($sw.Elapsed.TotalMilliseconds) ms" }
    } finally { $env:CONTROL_HUB_URL = $savedH; $hungA.Stop() }

    # 12-22 (review D8): only a kind with its own order reads the stop advice (GET /state) after its check-in. An own-order helper
    # that never answers costs each call to it 1 s: a plain kind's renewal pays that once (its lease note), not twice.
    $hungS = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
    $hungS.Start()
    $savedS = $env:CONTROL_HUB_STATUS_URL
    try {
        [void](Update-HubApps)
        $env:CONTROL_HUB_STATUS_URL = "http://127.0.0.1:$($hungS.LocalEndpoint.Port)"
        $dc = Request-HubClaim -Machine pc -By 'Bravo desk' -What 'no advice' -Level bravo-render -LeaseSec 60
        Assert-Equal $dc.granted $true 'a plain kind''s claim while the own-order helper hangs'
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $dr = Update-HubClaim -Id $dc.id
        $ms = $sw.Elapsed.TotalMilliseconds
        Assert-Equal "$($dr.ok) [$($dr.stop)]" 'True []' 'a plain kind''s renewal while the own-order helper hangs'
        if ($ms -gt 1700) { throw "a plain kind's renewal took $ms ms with a hung own-order helper: it read /state there (two calls, not one)" }
        [void](Remove-HubClaim -Id $dc.id)
    } finally { $env:CONTROL_HUB_STATUS_URL = $savedS; $hungS.Stop() }

    # ---- 12-22: the hub's live take-over wait. /ask still says waitSec (its estimate) and now liveWait: /wait with the granted
    # id answers the moment the old holder is really gone ----
    function Set-LiveWait($On, $Answers = @(), $NotYetSec = 0, $EstimateSec = 0) {
        [void](Invoke-Fake2 POST '/_test/live-wait' @{ on = [bool]$On; answers = @($Answers); notYetSec = $NotYetSec })
        if ($EstimateSec -gt 0) { [void](Invoke-Fake2 POST '/_test/wait' @{ sec = $EstimateSec }) }
    }
    function Get-FakeWaits { @(Invoke-Fake2 GET '/_test/waits') }
    # after $Ms, from another process: 'stop' = the hub stops the turn on 192-0-2-20; anything else = done for that id
    function Start-FakeLater([int]$Ms, [string]$What) {
        $js = "setTimeout(async()=>{const u=process.argv[1];const post=(p,b)=>fetch(u+p,{method:'POST',headers:{'content-type':'application/json'},body:JSON.stringify(b)});" +
            "if(process.argv[3]==='stop'){const g=await(await fetch(u+'/_test/grants')).json();await post('/_test/stop',{id:g.find(x=>x.machine==='192-0-2-20').id});}" +
            "else await post('/done',{id:process.argv[3]});},Number(process.argv[2]))"
        Start-Process -FilePath $nodeExe -ArgumentList @('-e', ('"' + $js + '"'), $script:hubUrl, $Ms, $What) -WindowStyle Hidden
    }
    $oldExtra = & (Get-Module Hub) { $script:LiveWaitExtraSec }; $oldMax = & (Get-Module Hub) { $script:MaxWaitSec }
    try {
        # the work starts when /wait says so, well before the estimate; "not yet" at once is asked again after 1 s
        Set-LiveWait $true @(@{ waitSec = 6 }, @{ waitSec = 4; delayMs = 1200 }, @{ waitSec = 0; delayMs = 300 }) 0 8
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'take-over' -Level bravo-render -LeaseSec 60
        $ms = $sw.Elapsed.TotalMilliseconds
        Assert-Equal $lw.granted $true 'liveWait: granted'
        if ($ms -gt 6000) { throw "liveWait: the work started after $ms ms, not sooner than the 8 s estimate" }
        $ws = Get-FakeWaits
        Assert-Equal "$($ws.Count) $(@($ws | Where-Object { $_.id -eq $lw.id }).Count)" '3 3' 'liveWait: asked /wait until it said 0'
        if (($ws[1].at - $ws[0].at) -lt 950) { throw "liveWait: a 'not yet' answered at once is asked again after 1 s ($($ws[1].at - $ws[0].at) ms)" }
        [void](Remove-HubClaim -Id $lw.id)

        # no liveWait in the answer (the hub of today): sleeps waitSec as before and never calls /wait
        Set-LiveWait $false @(@{ waitSec = 0 }) 0 2
        $sw.Restart()
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'take-over' -Level bravo-render -LeaseSec 60
        Assert-Equal "$($lw.granted) $($sw.Elapsed.TotalSeconds -ge 1.9) $((Get-FakeWaits).Count)" 'True True 0' 'no liveWait: the estimate is slept, no /wait'
        [void](Remove-HubClaim -Id $lw.id)

        # a /wait that gets no answer is tried again after 1 s; a why with waitSec 0 (the old stop failed) still starts
        Set-LiveWait $true @(@{ drop = $true }, @{ waitSec = 0; why = "Bravo's programs didn't stop" }) 0 8
        $sw.Restart()
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'take-over' -Level bravo-render -LeaseSec 60
        $ms = $sw.Elapsed.TotalMilliseconds; $ws = Get-FakeWaits
        Assert-Equal "$($lw.granted) $($ws.Count)" 'True 2' 'liveWait: a failed /wait is tried again'
        if ($ms -gt 5000 -or ($ws[1].at - $ws[0].at) -lt 950) { throw "liveWait: a failed /wait: $ms ms in all, $($ws[1].at - $ws[0].at) ms between the tries" }
        [void](Remove-HubClaim -Id $lw.id)

        # the hub forgot the turn (askAgain): the wait ends (the keeper asks again, as for any forgotten turn)
        Set-LiveWait $true @(@{ askAgain = $true }) 0 8
        $sw.Restart()
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'take-over' -Level bravo-render -LeaseSec 60
        if (-not $lw.granted -or $sw.Elapsed.TotalMilliseconds -gt 3000) { throw "liveWait: a forgotten turn should end the wait ($($sw.Elapsed.TotalMilliseconds) ms)" }
        [void](Remove-HubClaim -Id $lw.id)

        # "not yet" for ever: the estimate plus the extra time, then the work starts as with an older hub; the keeper checks in meanwhile
        & (Get-Module Hub) { $script:LiveWaitExtraSec = 1.5 }
        Set-LiveWait $true @() 20 1
        $sw.Restart()
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'take-over' -Level bravo-render -LeaseSec 60
        $ms = $sw.Elapsed.TotalMilliseconds
        Assert-Equal $lw.granted $true 'liveWait: granted after giving up'
        if ($ms -lt 2400 -or $ms -gt 6000) { throw "liveWait: gave up after $ms ms (1 s + 1.5 s, in steps of 1 s)" }
        $ci = @(@(Invoke-Fake2 GET '/_test/checkins') | Where-Object { $_.id -eq $lw.id }).Count
        if ($ci -lt 3) { throw "liveWait: the keeper checked in only $ci times during the wait" }
        Assert-Equal "$oldExtra" '60' 'outside tests the extra time is 60 s'
        [void](Remove-HubClaim -Id $lw.id)

        # a stop the keeper hears during the wait ends it; the claim's next renew says stop
        & (Get-Module Hub) { $script:LiveWaitExtraSec = 60 }
        Set-LiveWait $true @() 20 8
        Start-FakeLater 1200 'stop'
        $sw.Restart()
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'take-over' -Level bravo-render -LeaseSec 60
        $ms = $sw.Elapsed.TotalMilliseconds
        if (-not $lw.granted -or $ms -gt 5500) { throw "liveWait: a stop during the wait should end it ($ms ms, granted $($lw.granted))" }
        Assert-Equal "$((Update-HubClaim -Id $lw.id).stop)" 'now' 'liveWait: the renew after a stop during the wait'
        [void](Remove-HubClaim -Id $lw.id)

        # while it waits for the start the keeper never ends the turn, however short the lease (its margin: 1 s here, 60 s live)
        & (Get-Module Hub) { $script:LiveWaitExtraSec = 3; $script:MaxWaitSec = 1 }
        Set-LiveWait $true @() 20 1
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'take-over' -Level bravo-render -LeaseSec 1
        Assert-Equal $lw.granted $true 'liveWait, short lease: granted'
        Assert-Equal @(Invoke-Fake2 GET '/_test/grants' | Where-Object { $_.id -eq $lw.id }).Count 1 'liveWait, short lease: the hub still has the turn (the keeper did not say done during the wait)'
        [void](Remove-HubClaim -Id $lw.id)
        & (Get-Module Hub) { param($e, $m) $script:LiveWaitExtraSec = $e; $script:MaxWaitSec = $m } 60 $oldMax

        # -WaitSec: a turn that starts from the hub's line with a wait is waited for the same way
        $top = Invoke-Fake2 POST '/ask' @{ app = 'Alpha'; machine = '192-0-2-20'; detail = 'alpha-own: holds it' }   # the stand-in's top app
        Set-LiveWait $true @(@{ waitSec = 5 }, @{ waitSec = 0 }) 0 8
        Start-FakeLater 800 $top.id
        $sw.Restart()
        $lw = Request-HubClaim -Machine '192-0-2-20' -By 'Bravo desk' -What 'in line' -Level bravo-render -LeaseSec 60 -WaitSec 20
        $ms = $sw.Elapsed.TotalMilliseconds
        if (-not $lw.granted -or $ms -gt 7000) { throw "liveWait from the line: $ms ms (granted $($lw.granted)), not the 8 s estimate after the turn started" }
        if (@(Get-FakeWaits | Where-Object { $_.id -eq $lw.id }).Count -lt 3) { throw 'liveWait from the line: /wait for the turn, then for the start' }
        [void](Remove-HubClaim -Id $lw.id)
    } finally {
        & (Get-Module Hub) { param($e, $m) if ($null -ne $e) { $script:LiveWaitExtraSec = $e }; $script:MaxWaitSec = $m } $oldExtra $oldMax
        [void](Invoke-Fake2 POST '/_test/live-wait' @{ on = $false })
    }

    Assert-NoKeySent 'the whole run'

    'Hub.tests.ps1: all passed'
} finally {
    # end every keeper this test started (deleting its keep file ends it within 0.3 s), then the stand-ins
    Get-ChildItem -LiteralPath $keepDir -Filter '*.json' -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*.hub.json' } | Remove-Item -Force -ErrorAction SilentlyContinue
    [void](Wait-Until { @(Get-ChildItem -LiteralPath $keepDir -ErrorAction SilentlyContinue).Count -eq 0 } 5)
    foreach ($n in $oldEnv.Keys) { Set-Env $n $oldEnv[$n] }
    if ($setDir) { Remove-Item -LiteralPath $setDir -Recurse -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $keepDir -Recurse -Force -ErrorAction SilentlyContinue
    if ($proc) {
        $proc.StandardInput.Close()
        if (-not $proc.WaitForExit(10000)) { $proc.Kill() }
    }
}
