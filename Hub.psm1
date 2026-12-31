# PowerShell client for the GPU control hub after the cut-over (12-13). Two addresses:
#  - the hub, the referee (the hub app, in this folder: /ask, /checkin, /done, /reserve, /api): env CONTROL_HUB_URL, default http://127.0.0.1:8070;
#  - an app's own-order helper, a small server of that app (its own order, the end of a waiter, its /state):
#    env CONTROL_HUB_STATUS_URL, default http://127.0.0.1:8072. With only CONTROL_HUB_URL set, to another address (a test), the helper's
#    address is a dead one: a test never reaches the real helper.
# Every call gives up after 1 s (/ask: 5 s; the window's per-tick reads: 300 ms) and never throws: a dead hub answers
# granted=false, reason 'hub down' (Update-HubClaim: ok=false, stop=null; Get-HubHelperState: $null), so the caller keeps what it
# holds and takes nothing new.
# A grant is kept by keep.js (node, started hidden by Request-HubClaim): it checks in with the hub every 5 s until the lease end in
# <keep dir>\<id>.json (env CONTROL_HUB_KEEP_DIR, default the folder places.json names), then sends /done. Update-HubClaim moves that lease
# end; Remove-HubClaim deletes the file (the keeper ends) and sends /done itself.

$script:LiveHub = 'http://127.0.0.1:8070'
$script:LiveStatus = 'http://127.0.0.1:8072'
$script:DeadBase = 'http://127.0.0.1:1'
$script:AskTimeoutMs = 5000
$script:MaxWaitSec = 60
$script:LiveWaitExtraSec = 60   # a live take-over wait goes on this long past the hub's estimate, then the work starts anyway
$script:DefaultLeaseSec = 180
$script:StopWhy = 'stopped from the GPU control hub'

$script:DetailMax = 80

# hub-env.js in PowerShell: CONTROL_HUB_<NAME>, '' when unset.
function Get-HubEnv([string]$Name) { "$([Environment]::GetEnvironmentVariable('CONTROL_HUB_' + $Name))" }

# hub-apps.js in PowerShell: the hub's registrations (GET /apps) kept as a cache; the helpers name no app. Kinds are matched
# case-sensitively, as in JS and Python.
$script:Kinds = New-Object 'System.Collections.Generic.Dictionary[string,object]' ([StringComparer]::Ordinal)   # kind -> app, background, ownOrder
$script:AppKinds = @{}   # app name (any case) -> @{ name; kinds = @(kinds in the order the app gave them) }
$script:AppsLoadedAt = $null   # [datetime] UTC of the last load ($null: never loaded)
function Set-HubAppsCache($List) {
    $kinds = New-Object 'System.Collections.Generic.Dictionary[string,object]' ([StringComparer]::Ordinal)
    $apps = @{}
    foreach ($a in @($List)) {
        if ($null -eq $a -or -not ($a.name -is [string])) { continue }
        $ks = @(@($a.kinds) | Where-Object { $null -ne $_ -and $_.kind -is [string] })
        $apps[$a.name] = @{ name = $a.name; kinds = @($ks | ForEach-Object { $_.kind }) }
        foreach ($k in $ks) { $kinds[$k.kind] = @{ app = $a.name; background = ($k.background -eq $true); ownOrder = ($k.ownOrder -eq $true) } }
    }
    $script:Kinds = $kinds; $script:AppKinds = $apps; $script:AppsLoadedAt = [datetime]::UtcNow
}
# A loaded cache older than 60 s: look at /apps again before a claim (keep this copy if the hub does not answer).
function Test-HubAppsStale { return [bool]($null -ne $script:AppsLoadedAt -and ([datetime]::UtcNow - $script:AppsLoadedAt).TotalSeconds -gt 60) }
<# One look at the hub's registrations (GET /apps) into the cache. -> $true when the hub answered. #>
function Update-HubApps {
    $r = Invoke-HubCall (Get-HubBase) GET '/apps' $null
    if (-not ($null -ne $r -and $r.status -eq 200 -and $r.body -and $null -ne $r.body.apps)) { return $false }
    Set-HubAppsCache @($r.body.apps)
    $true
}
function Test-KnownLevel([string]$Level) { return [bool]($Level -and $script:Kinds.ContainsKey($Level)) }
# a registered kind -> its app; a registered app name -> itself; any other name is taken as a hub app name as given
function Get-HubAppName([string]$App) {
    if (Test-KnownLevel $App) { return $script:Kinds[$App].app }
    if ($App -and $script:AppKinds.ContainsKey($App)) { return $script:AppKinds[$App].name }
    return $App.Trim()
}
# A name the cache doesn't know (an empty cache in a fresh process): one look at /apps first. -> $false when the hub didn't answer.
function Update-HubAppsFor([string]$App) {
    if ((Test-KnownLevel $App) -or ($App -and $script:AppKinds.ContainsKey($App))) { return $true }
    return [bool](Update-HubApps)
}
# hub app -> the old level name callers compare pins and stops against: its first kind (none: its name in lower case)
function Get-OldApp([string]$App) {
    if ($App -and $script:AppKinds.ContainsKey($App) -and @($script:AppKinds[$App].kinds).Count -gt 0) { return @($script:AppKinds[$App].kinds)[0] }
    "$App".ToLowerInvariant()
}
# the hub's detail: "<level>: <what or by>" cut to 80 characters
function Get-HubDetail([string]$Level, [string]$What, [string]$By) {
    $text = if ($What -and $What.Trim()) { $What.Trim() } else { "$By".Trim() }
    $d = "${Level}: $text"
    if ($d.Length -gt $script:DetailMax) { $d = $d.Substring(0, $script:DetailMax) }
    $d
}
# The keeper's lease end for the status helper (kinds with their own order; no other kind tells it anything): the helper's until is the claim's, not a rolling 10 min.
function Send-HubLeaseNote([string]$HubId, [string]$Until, [double]$LeaseSec) {
    [void](Invoke-HubCall (Get-StatusBase) POST '/note' ([ordered]@{ id = $HubId; until = $Until; leaseSec = $LeaseSec }))
}

function Get-IsoIn([double]$Ms) { [datetime]::UtcNow.AddMilliseconds($Ms).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", [System.Globalization.CultureInfo]::InvariantCulture) }

# The app key the hub wants with every write (12-14): CONTROL_HUB_KEY, else the file in CONTROL_HUB_KEY_FILE, else - only for the hub
# at its usual address - app-key.txt in CONTROL_HUB_DATA, %LOCALAPPDATA%\ControlHub or data\ beside this file. Read on every call.
function Get-HubKey {
    $k = (Get-HubEnv 'KEY').Trim()
    if ($k) { return $k }
    $kf = Get-HubEnv 'KEY_FILE'
    if ($kf) { $files = @($kf) }
    elseif (Get-HubEnv 'URL') { $files = @() }
    else {
        $files = @($env:CONTROL_HUB_DATA, $(if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'ControlHub' }), (Join-Path $PSScriptRoot 'data')) |
            Where-Object { $_ } | ForEach-Object { Join-Path $_ 'app-key.txt' }
    }
    foreach ($f in $files) {
        try { $t = ([IO.File]::ReadAllText($f)).Trim(); if ($t) { return $t } } catch { }
    }
    $null
}

function Get-HubBase {
    $u = Get-HubEnv 'URL'
    if (-not $u) { $u = $script:LiveHub }
    $u.TrimEnd('/')
}
function Get-StatusBase {
    $u = Get-HubEnv 'STATUS_URL'
    if (-not $u) {
        $h = Get-HubEnv 'URL'
        if ($h -and $h.TrimEnd('/') -ne $script:LiveHub) { return $script:DeadBase }
        $u = $script:LiveStatus
    }
    $u.TrimEnd('/')
}

# When an address last failed to answer (refused, timed out, nothing listening). Get-HubHelperStateQuick (an app
# window's UI thread), Get-HubSetting and Get-HubSpend answer at once from this for 10 s, so a dead or hung hub costs the
# window one short wait, not one per tick. Only the quick calls and Test-HubPort read or write it (-Remember): a slow claim
# or renew call (1 s) never makes the window think the hub is down. A good answer to one of them clears it.
$script:DownAt = @{}
function Set-HubDown([string]$Base) { $script:DownAt[$Base] = [datetime]::UtcNow }
function Clear-HubDown([string]$Base) { [void]$script:DownAt.Remove($Base) }
function Test-HubDownRecently([string]$Base) {
    $t = $script:DownAt[$Base]
    return ($null -ne $t -and ([datetime]::UtcNow - $t).TotalSeconds -lt 10)
}

# @{ status; body } or $null when the address is down or slow (gives up after $TimeoutMs, connect and answer together; PS 5.1's
# Invoke-RestMethod can't go below 1 s, so this is an HttpWebRequest). Every POST sends JSON (R16).
# PowerShell 7 turns ISO date text in JSON into DateTime objects; 5.1 keeps text. Keep text in both (12-20), so callers and
# the keeper see the hub's own "until" strings either way.
$script:JsonDates = if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { @{ DateKind = 'String' } } else { @{} }

function Invoke-HubCall([string]$Base, [string]$Method, [string]$Path, $Body, [int]$TimeoutMs = 1000, [switch]$Remember) {
    $resp = $null
    try {
        $req = [System.Net.HttpWebRequest]::Create($Base + $Path)
        $req.Method = $Method; $req.Timeout = $TimeoutMs; $req.ReadWriteTimeout = $TimeoutMs
        $req.Proxy = $null; $req.KeepAlive = $false
        if ($Base -eq (Get-HubBase)) { $key = Get-HubKey; if ($key) { $req.Headers.Add('X-Hub-Key', $key) } }   # to the hub only
        if ($null -ne $Body) {
            $bytes = [System.Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $Body -Compress -Depth 5))
            $req.ContentType = 'application/json'; $req.ContentLength = $bytes.Length
            $rs = $req.GetRequestStream(); $rs.Write($bytes, 0, $bytes.Length); $rs.Close()
        }
        try { $resp = $req.GetResponse(); $status = 200 }
        catch [System.Net.WebException] {
            $resp = $_.Exception.Response
            if ($null -eq $resp) { if ($Remember) { Set-HubDown $Base }; return $null }   # refused or timed out: down
            $status = [int]$resp.StatusCode
        }
        $sr = New-Object System.IO.StreamReader ($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
        try { $text = $sr.ReadToEnd() } finally { $sr.Close() }
        $parsed = $null
        if ($text) { try { $parsed = $text | ConvertFrom-Json @script:JsonDates } catch { } }
        if ($Remember) { Clear-HubDown $Base }
        return @{ status = $status; body = $parsed }
    } catch {
        if ($Remember) { Set-HubDown $Base }
        return $null
    } finally {
        if ($null -ne $resp) { try { $resp.Close() } catch { } }
    }
}

function New-HubDown { [pscustomobject]@{ granted = $false; reason = 'hub down' } }
# the hub's 401: the same words as client.js and hub_client.py (NO_KEY)
$script:NoKey = "the app key is missing or wrong: the hub refused this ask (CONTROL_HUB_KEY, CONTROL_HUB_KEY_FILE, or app-key.txt in the hub's data folder)"
# the same on a check-in of a turn already held (12-23): the hub will take the turn away, so the caller is told to stop now
$script:NoKeyCheckin = $script:NoKey.Replace('this ask', 'this check-in')

# A refusal from the status helper (an app's own order: the old hub's shapes).
function New-HubRefusal($r) {
    $reason = "hub answered $($r.status)"
    if ($r.body -and $r.body.reason) { $reason = $r.body.reason } elseif ($r.body -and $r.body.why) { $reason = $r.body.why } elseif ($r.body -and $r.body.error) { $reason = $r.body.error }
    $o = [ordered]@{ granted = $false; reason = $reason }
    if ($r.body -and ($r.body.PSObject.Properties.Name -contains 'holder')) { $o.holder = $r.body.holder }
    # A queued claim's refusal names the waiter the helper keeps for you: Remove-HubWant -Id <waiterId> ends it when you stop waiting.
    if ($r.body -and $r.body.waiterId) { $o.waiterId = [string]$r.body.waiterId }
    # A "waiting first" refusal names who goes first in line as data: first.by, first.level (a number).
    if ($r.body -and $r.body.first) { $o.first = $r.body.first }
    # A refusal because of a reservation (pin) or a stop carries that view (pin.text, stop.text for people).
    if ($r.body -and $r.body.pin) { $o.pin = $r.body.pin }
    if ($r.body -and $r.body.stop) { $o.stop = $r.body.stop }
    [pscustomobject]$o
}

# A refusal from the hub's /ask: why; busy -> holder (the app name); reservedBy -> pin {machine, app (old name), hubApp, until, text}.
function New-HubAskRefusal($r, [string]$Machine) {
    if ($r.status -ne 200 -or -not $r.body) { return (New-HubRefusal $r) }
    $b = $r.body
    $o = [ordered]@{ granted = $false; reason = $(if ($b.why) { [string]$b.why } else { 'refused' }) }
    if ($b.busy) { $o.holder = $b.busy }
    if ($b.reservedBy) { $o.pin = [pscustomobject]@{ machine = $Machine; app = (Get-OldApp $b.reservedBy); hubApp = [string]$b.reservedBy; until = $b.until; text = "$($b.why)" } }
    [pscustomobject]$o
}

# ---- the keep files and the keeper (keep.js) ----
# places.json beside this file says where this PC keeps the few files and folders the helpers share with other programs:
# data, one place for the JS, Python and PowerShell helpers (hub-env.js place; 12-23). A key that is missing, or no
# readable file: a place inside this folder. Read at every ask, so a running program follows a place that moved.
function Get-HubPlaceFrom($Places, [string]$Key, [string]$Own) {
    $p = if ($Places -and $Places.PSObject.Properties[$Key]) { $Places.PSObject.Properties[$Key].Value } else { $null }
    if ($p -is [string] -and $p.Trim()) { return $p.Trim() }
    if (-not $Own) { return '' }   # no place of its own given: nothing, not a guess (hub-env.js placeFrom)
    Join-Path $PSScriptRoot $Own
}
function Get-HubPlace([string]$Key, [string]$Own) {
    $places = $null
    try { $places = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'places.json') -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json } catch { }
    Get-HubPlaceFrom $places $Key $Own
}
function Get-KeepDir { $d = Get-HubEnv 'KEEP_DIR'; if ($d) { return $d.TrimEnd('\') }; Get-HubPlace 'keepDir' 'data\keep' }   # keep.js: the same place
function Get-KeepPath([string]$Id) { Join-Path (Get-KeepDir) ($Id + '.json') }   # the caller's: {until, leaseSec, hub, status, own, ask, note}
function Get-MinePath([string]$Id) { Join-Path (Get-KeepDir) ($Id + '.hub.json') }   # the keeper's: {pid, hubId, stop?, stopWhy?, lost?}
function Get-KeepCheckinMs { $v = 0; if ([int]::TryParse((Get-HubEnv 'KEEP_CHECKIN_MS'), [ref]$v) -and $v -gt 0) { return $v }; 5000 }
# keep.js replaces its file, and a read in that moment is refused: a few more tries, a moment apart. Taken for "no file", a turn the
# keeper had asked again would look lost. A file that is not there is answered at once.
function Read-KeepJson([string]$Path) {
    for ($i = 0; $i -lt 5; $i++) {
        if ($i) { Start-Sleep -Milliseconds 20 }
        try { return ([System.IO.File]::ReadAllText($Path) | ConvertFrom-Json @script:JsonDates) }
        catch [System.IO.FileNotFoundException], [System.IO.DirectoryNotFoundException] { return $null }
        catch { }
    }
    $null
}
function Write-KeepFile([string]$Id, $Keep) {
    try {
        $dir = Get-KeepDir
        if (-not (Test-Path -LiteralPath $dir)) { [void](New-Item -ItemType Directory -Path $dir -Force) }
        [System.IO.File]::WriteAllText((Get-KeepPath $Id), (ConvertTo-Json $Keep -Compress -Depth 6))   # UTF-8, no BOM
    } catch { }
}
# Starts keep.js hidden and on its own (WScript.Shell.Run, window style 0: no window, no handles shared with this process).
# No keeper (the start failed): the grant ends at the hub when nobody checks in; the caller's own Update-HubClaim calls check in too.
function Get-HubNode { $n = Get-HubEnv 'NODE_EXE'; if (-not $n) { $n = Get-HubPlace 'node' '' }; if ($n) { $n } else { 'node.exe' } }   # none named: the one on the PATH
function Start-HubKeeper([string]$Id, [double]$LeaseSec) {
    try {
        $node = Get-HubNode
        $cmd = '"' + $node + '" "' + (Join-Path $PSScriptRoot 'keep.js') + '" ' + $Id + ' ' + [int][Math]::Ceiling($LeaseSec) + ' "' + (Get-KeepDir) + '"'
        [void](New-Object -ComObject WScript.Shell).Run($cmd, 0, $false)
    } catch { }
}
function New-StopNow($Until, [string]$Why) {
    $o = [ordered]@{ ok = $true; stop = 'now' }
    if ($Until) { $o.until = $Until }
    # the hub's own words ("<App> took over", "stopped from the window"); the old fixed words only when it gave none
    $o.why = if ($Why -and $Why.Trim()) { $w = $Why.Trim(); $w.Substring(0, [Math]::Min(200, $w.Length)) } else { $script:StopWhy }
    [pscustomobject]$o
}

<# Claims a machine. -> granted, id?, until?, reason?, holder?, waiterId?, first?, pin?. -QuietOk skips the quiet gap (R6).
   -Level is a kind an app registered with the hub (an unknown one: one fresh look at /apps, then refused for good). A kind
   registered with ownOrder first passes its app's own order at the status helper (/precheck), then asks the hub as its app
   (background kinds only if free).
   When the hub must first stop the holder before you, this waits (at most 60 s) while the keeper checks in; -NoWait returns at
   once with waitSec (start your work after that many seconds - a window's UI thread must not sleep). -OnlyIfFree: never take
   the machine over from another app; background levels always ask so.
   -TimeoutMs: how long /ask may take (default 5000; 200-5000) - a window thread keeps it short (12-13). #>
function Request-HubClaim {
    param([Parameter(Mandatory)][string]$Machine, [Parameter(Mandatory)][string]$By, [string]$What,
          [Parameter(Mandatory)][string]$Level, [double]$LeaseSec = 180, [switch]$QuietOk, [switch]$NoQueue, [hashtable]$Stop,
          [switch]$NoWait, [switch]$OnlyIfFree, [int]$TimeoutMs = 0,
          [ValidateSet('gpu', 'cpu', 'all')][string]$Uses, [double]$VramGb, [double]$RamGb,
          [ValidateLength(1, 40)][string]$Label, [int]$WaitSec = 0)
    # -WaitSec n (12-20): a busy machine puts this ask in the hub's waiting line (rank, then who asked first) and it waits there
    # up to n seconds (POST /wait answers the moment the turn starts) instead of being refused; giving up leaves the line.
    # Not for kinds with their own order (the status helper keeps their line).
    # -Stop @{ pids = @(...); units = @('x.service') }: how the GPU control hub may end this work after a Stop (user units
    # on the other system, or pids on this PC); none unless given (design B: stop recipes are opt-in). A re-ask by the keeper carries it.
    # A level that isn't one is refused for good, as the old hub did: a typo must never take a machine as an unranked app.
    # A cache older than 60 s: one fresh look first (a kind may have moved to another app); the hub not answering keeps the old copy.
    $looked = if (Test-HubAppsStale) { Update-HubApps } else { $null }
    if (-not (Test-KnownLevel $Level)) {
        if ($null -eq $looked) { $looked = Update-HubApps }
        if (-not $looked) { return New-HubDown }
        if (-not (Test-KnownLevel $Level)) { return [pscustomobject]@{ granted = $false; reason = "no app has registered `"$Level`""; permanent = $true } }
    }
    $kind = $script:Kinds[$Level]
    $app = $kind.app
    $own = [bool]$kind.ownOrder
    $ticket = $null
    if ($own) {
        $pre = [ordered]@{ machine = $Machine; by = $By; what = $What; level = $Level; leaseSec = $LeaseSec; quietOk = [bool]$QuietOk }
        if ($NoQueue) { $pre.queue = $false }   # I try once: a refusal must not leave me as a waiter
        $p = Invoke-HubCall (Get-StatusBase) POST '/precheck' $pre
        if ($null -eq $p) { return New-HubDown }
        if (-not ($p.status -eq 200 -and $p.body -and $p.body.ok -eq $true)) { return New-HubRefusal $p }
        if ($p.body.ticket -is [string]) { $ticket = $p.body.ticket }
    }
    $ask = [ordered]@{ app = $app; detail = (Get-HubDetail $Level $What $By); machine = $Machine; onlyIfFree = ([bool]$OnlyIfFree -or [bool]$kind.background) }
    # only the GPU or only the CPU, with the VRAM / RAM it needs (docs/API.md): shares the machine with the other part
    if ($PSBoundParameters.ContainsKey('Uses')) { $ask.uses = $Uses }
    if ($PSBoundParameters.ContainsKey('VramGb')) { $ask.vramGb = $VramGb }
    if ($PSBoundParameters.ContainsKey('RamGb')) { $ask.ramGb = $RamGb }
    # -Label: who runs it (a session or tool), shown by the GPU control hub as "App (label)" (the hub's "by"; -By here is the holder's name)
    if ($Label) { $ask.by = $Label }
    if ($Stop) { $ask.stop = [ordered]@{ pids = @(@($Stop.pids) | Where-Object { $null -ne $_ } | ForEach-Object { [int]$_ }); units = @(@($Stop.units) | Where-Object { $_ } | ForEach-Object { [string]$_ }) } }
    $askMs = if ($TimeoutMs -gt 0) { [Math]::Min([Math]::Max($TimeoutMs, 200), $script:AskTimeoutMs) } else { $script:AskTimeoutMs }
    if ($WaitSec -gt 0 -and -not $own) { $ask.wait = $true }
    $deadline = (Get-Date).AddSeconds([Math]::Max($WaitSec, 0))
    $r = Invoke-HubCall (Get-HubBase) POST '/ask' $ask $askMs
    # liveWait (the hub after 12-22): waitSec is only its estimate and /wait says when the work may really start (Wait-HubStart)
    $live = ($null -ne $r -and $r.status -eq 200 -and $r.body -and $r.body.liveWait -eq $true)
    while ($null -ne $r -and $r.status -eq 200 -and $r.body -and $r.body.waiting -eq $true -and $r.body.id -is [string]) {
        $wid = [string]$r.body.id
        if ((Get-Date) -ge $deadline) { [void](Invoke-HubCall (Get-HubBase) POST '/done' ([ordered]@{ id = $wid })); break }   # gave up: leave the line
        $asked = Get-Date
        $w = Invoke-HubCall (Get-HubBase) POST '/wait' ([ordered]@{ id = $wid }) 30000   # holds up to 25 s
        if ($null -ne $w -and $w.status -eq 200 -and $w.body.ok -eq $true -and $w.body.waiting -eq $false) {
            $r = [pscustomobject]@{ status = 200; body = [pscustomobject]@{ ok = $true; id = $wid; waitSec = [double]$w.body.waitSec } }   # our turn, same id
            break
        }
        if ($null -ne $w -and $w.body.askAgain -eq $true) {   # the hub forgot it
            $r = Invoke-HubCall (Get-HubBase) POST '/ask' $ask $askMs
            $live = ($null -ne $r -and $r.status -eq 200 -and $r.body -and $r.body.liveWait -eq $true)
            continue
        }
        if (((Get-Date) - $asked).TotalMilliseconds -lt 1000) { Start-Sleep -Milliseconds 1000 }   # the hub restarting, or an answer at once: don't spin
    }
    $ok = ($null -ne $r -and $r.status -eq 200 -and $r.body -and $r.body.ok -eq $true -and $r.body.id -is [string])
    if (-not $ok) {
        if ($ticket) { [void](Invoke-HubCall (Get-StatusBase) POST '/note' ([ordered]@{ ticket = $ticket; drop = $true })) }   # free what the precheck held
        if ($null -eq $r) { return New-HubDown }
        # 401: the hub wants the app key with every write and this one had none or a wrong one. Asking again won't help until
        # someone sets it right, so it is a refusal for good that says so (12-23: as client.js and hub_client.py do).
        if ($r.status -eq 401) { return [pscustomobject]@{ granted = $false; permanent = $true; reason = $script:NoKey } }
        return (New-HubAskRefusal $r $Machine)
    }
    $id = [string]$r.body.id
    $lease = if ($LeaseSec -gt 0) { $LeaseSec } else { $script:DefaultLeaseSec }
    $keep = [ordered]@{ until = (Get-IsoIn (($lease + $script:MaxWaitSec) * 1000)); leaseSec = $lease; hub = (Get-HubBase); status = (Get-StatusBase)
        own = $own; ask = $ask }
    if ($own) { $keep.note = [ordered]@{ by = $By; what = $What; level = $Level; quietOk = [bool]$QuietOk } }
    Write-KeepFile $id $keep
    Start-HubKeeper $id $lease   # it checks in while the hub stops the holder before us
    if ($own) {
        $n = if ($ticket) { [ordered]@{ id = $id; ticket = $ticket; quietOk = [bool]$QuietOk } } else { [ordered]@{ id = $id; by = $By; what = $What; level = $Level; quietOk = [bool]$QuietOk } }
        [void](Invoke-HubCall (Get-StatusBase) POST '/note' $n)
    }
    $waitSec = [Math]::Min([Math]::Max([double]$r.body.waitSec, 0), $script:MaxWaitSec)
    if ($NoWait) {
        $keep.until = Get-IsoIn (($lease + $waitSec) * 1000)   # the wait is the caller's; the keeper covers it
        Write-KeepFile $id $keep
        if ($own) { Send-HubLeaseNote $id $keep.until $lease }
        return [pscustomobject]@{ granted = $true; id = $id; until = $keep.until; waitSec = $waitSec }
    }
    if ($waitSec -gt 0 -and $live) { Wait-HubStart $id $waitSec $keep $lease }
    elseif ($waitSec -gt 0) { Start-Sleep -Milliseconds ([int]($waitSec * 1000)) }   # an older hub: its estimate is all there is
    $keep.until = Get-IsoIn ($lease * 1000)
    Write-KeepFile $id $keep
    if ($own) { Send-HubLeaseNote $id $keep.until $lease }
    [pscustomobject]@{ granted = $true; id = $id; until = $keep.until; waitSec = 0 }
}

# A turn granted with a wait (the hub is stopping a lower app's work first) on a hub that answers liveWait (12-22): returns when
# the work may start. $WaitSec is only the hub's estimate; POST /wait with the id is held open (up to 25 s) and answers waitSec 0
# the moment the old holder is really gone (with a why: its stop failed, its programs may still be there), or the time left.
# "Not yet" is asked again - after 1 s when it came at once, so never in a tight loop; so is a /wait that got no answer. It
# ends when the hub forgot the turn (the keeper asks again), when the keeper heard a stop for this turn or lost it (its own
# file says so), and LiveWaitExtraSec after the estimate (then the work starts as with an older hub). The keeper (keep.js)
# checks in all along.
function Wait-HubStart([string]$Id, [double]$WaitSec, $Keep, [double]$Lease) {
    $giveUp = [datetime]::UtcNow.AddSeconds($WaitSec + $script:LiveWaitExtraSec)
    while ([datetime]::UtcNow -lt $giveUp) {
        $mine = Read-KeepJson (Get-MinePath $Id)
        if ($mine -and ($mine.stop -eq $true -or $mine.lost -eq $true)) { return }
        $asked = [datetime]::UtcNow
        # the lease has not begun: the keeper's own end stays the lease and its margin ahead, as at the grant
        $Keep.until = Get-IsoIn (($Lease + $script:MaxWaitSec) * 1000)
        Write-KeepFile $Id $Keep
        $hubId = if ($mine -and $mine.hubId) { [string]$mine.hubId } else { $Id }   # another id after the hub restarted and the keeper asked again
        $w = Invoke-HubCall (Get-HubBase) POST '/wait' ([ordered]@{ id = $hubId }) 30000
        $b = if ($null -ne $w -and $w.status -eq 200) { $w.body } else { $null }
        if ($null -eq $b) { Start-Sleep -Milliseconds 1000; continue }
        if ($b.askAgain -eq $true -or $b.ok -eq $false) { return }
        if ($b.waiting -ne $true -and -not ([double]$b.waitSec -gt 0)) { return }
        if (([datetime]::UtcNow - $asked).TotalMilliseconds -lt 1000) { Start-Sleep -Milliseconds 1000 }
    }
}

<# Renews a claim (checks in with the hub and moves the keeper's lease end). -> ok, stop (null or why to stop), until, why?, lost?.
   Hub down -> ok=false, stop=null: keep going. stop 'now' when the GPU control hub stops this work (it then stays 'now');
   'at-next-save'/'now' advice from the app's own order (a higher part wants the machine) comes from the status helper.
   When the hub forgot the grant (it restarted) the keeper asks again: this waits for it (up to 6.5 s) and follows the new id. #>
function Update-HubClaim {
    param([Parameter(Mandatory)][string]$Id, [string]$Progress)
    $k = Read-KeepJson (Get-KeepPath $Id)
    $mine = Read-KeepJson (Get-MinePath $Id)
    $hubId = if ($mine -and $mine.hubId) { [string]$mine.hubId } else { $Id }
    $hasProgress = $PSBoundParameters.ContainsKey('Progress')
    if ($k -and $k.own -and $hasProgress) { [void](Invoke-HubCall (Get-StatusBase) POST '/note' ([ordered]@{ id = $hubId; progress = $Progress })) }
    $untilNow = if ($k) { [string]$k.until } else { $null }
    if ($mine -and $mine.stop -eq $true) { return (New-StopNow $untilNow ([string]$mine.stopWhy)) }
    $body = [ordered]@{ id = $hubId }
    # the progress goes to the hub too (its machine card), cut to the 80 characters the hub takes
    if ($hasProgress) { $body.progress = if ($Progress.Length -gt 80) { $Progress.Substring(0, 80) } else { $Progress } }
    $r = Invoke-HubCall (Get-HubBase) POST '/checkin' $body
    if ($hasProgress -and $r -and $r.status -eq 400) { $r = Invoke-HubCall (Get-HubBase) POST '/checkin' ([ordered]@{ id = $hubId }) }   # refused: no hub down
    if ($null -ne $r -and $r.status -eq 401) {   # the app key is missing or wrong: stop now, for good (as client.js and hub_client.py)
        $no = [ordered]@{ ok = $false; stop = 'now' }; if ($untilNow) { $no.until = $untilNow }
        $no.why = $script:NoKeyCheckin; $no.permanent = $true
        return [pscustomobject]$no
    }
    if ($null -eq $r -or $r.status -ne 200 -or -not $r.body) { return [pscustomobject]@{ ok = $false; stop = $null } }
    if ($r.body.stop -eq $true) { return (New-StopNow $untilNow ([string]$r.body.why)) }
    if ($r.body.askAgain -eq $true -or $r.body.ok -ne $true) {
        $newId = $null
        if ($k -and $mine -and -not $mine.lost) {   # a keeper runs: its next look asks again
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            while ($sw.Elapsed.TotalMilliseconds -lt ((Get-KeepCheckinMs) + 1500)) {
                $m2 = Read-KeepJson (Get-MinePath $Id)
                if ($m2 -and ($m2.lost -or $m2.stop)) { break }
                if ($m2 -and $m2.hubId -and [string]$m2.hubId -ne $hubId) { $newId = [string]$m2.hubId; break }
                Start-Sleep -Milliseconds 100
            }
        }
        if (-not $newId) { return [pscustomobject]@{ ok = $false; stop = $null; lost = $true } }
        $hubId = $newId
        if ($k.own -and $hasProgress) { [void](Invoke-HubCall (Get-StatusBase) POST '/note' ([ordered]@{ id = $hubId; progress = $Progress })) }
    }
    if ($k) {
        $lease = [double]$k.leaseSec
        if (-not ($lease -gt 0)) { $lease = $script:DefaultLeaseSec }
        $k.until = Get-IsoIn ($lease * 1000)
        Write-KeepFile $Id $k
        if ($k.own) { Send-HubLeaseNote $hubId $k.until $lease }
        $untilNow = $k.until
    }
    $o = [ordered]@{ ok = $true; stop = $null; until = $untilNow }
    # 12-22 (review D8): the stop advice in the status helper's /state exists only for kinds with their own order; another
    # kind doesn't read it. No keep file (a claim another process made): the kind isn't known, so it is read as before.
    $s = if ($k -and -not $k.own) { $null } else { Invoke-HubCall (Get-StatusBase) GET '/state' $null }
    if ($null -ne $s -and $s.status -eq 200 -and $s.body -and $s.body.advice) {
        $a = $s.body.advice.PSObject.Properties[$hubId]
        if ($null -ne $a -and $a.Value) {
            if ($a.Value.stop) { $o.stop = [string]$a.Value.stop }
            if ($a.Value.why -is [string] -and $a.Value.why) { $o.why = $a.Value.why }
        }
    }
    [pscustomobject]$o
}

# When a Remove-HubClaim last got no answer (timed out or refused: on Windows a refused loopback connect is retried for about
# 1 s and then reports a timeout, so the two look the same) and for which address (L16). Only Remove-HubClaim reads or writes it.
$script:ClaimHangBase = $null; $script:ClaimHangAt = [datetime]::MinValue

<# Releases a claim: deletes its keep file (the keeper ends and sends /done too), sends /done to the hub and, for own-order kinds,
   tells the status helper so the app's other parts may have the machine at once. -> ok, reason?. A release that gets no answer takes its
   1 s and answers 'hub down'; that is remembered per hub address for 10 s, and the next releases in that time return at once,
   ok=$false, reason 'hub not answering', without a call (L16). A claim left unreleased this way is not lost: its keeper still
   sends /done, and a grant nobody checks in for ends at the hub. #>
function Remove-HubClaim {
    param([Parameter(Mandatory)][string]$Id)
    $kp = Get-KeepPath $Id; $mp = Get-MinePath $Id
    $k = Read-KeepJson $kp
    $mine = Read-KeepJson $mp
    $hubId = if ($mine -and $mine.hubId) { [string]$mine.hubId } else { $Id }
    Remove-Item -LiteralPath $kp -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $mp -Force -ErrorAction SilentlyContinue
    if ($script:ClaimHangBase -eq (Get-HubBase) -and (([datetime]::UtcNow - $script:ClaimHangAt).TotalSeconds -lt 10)) {
        return [pscustomobject]@{ ok = $false; reason = 'hub not answering' }
    }
    $r = Invoke-HubCall (Get-HubBase) POST '/done' ([ordered]@{ id = $hubId })
    if ($null -eq $r) {
        $script:ClaimHangBase = (Get-HubBase); $script:ClaimHangAt = [datetime]::UtcNow
        return [pscustomobject]@{ ok = $false; reason = 'hub down' }
    }
    $script:ClaimHangBase = $null; $script:ClaimHangAt = [datetime]::MinValue
    if ($null -eq $k -or $k.own) { [void](Invoke-HubCall (Get-StatusBase) POST '/note' ([ordered]@{ id = $hubId; done = $true })) }
    if ($r.status -eq 200 -and $r.body -and $r.body.ok -eq $true) { return [pscustomobject]@{ ok = $true } }
    if ($r.status -eq 200) { return [pscustomobject]@{ ok = $false; reason = 'the hub does not know this claim' } }
    [pscustomobject]@{ ok = $false; reason = "hub answered $($r.status)" }
}

<# Ends the waiter a refused claim named (its waiterId). -> ok, reason?. Never
   throws; asking again is safe. #>
function Remove-HubWant {
    param([Parameter(Mandatory)][string]$Id)
    $r = Invoke-HubCall (Get-StatusBase) DELETE ('/want/' + [uri]::EscapeDataString($Id)) $null
    if ($null -eq $r) { return [pscustomobject]@{ ok = $false; reason = 'hub down' } }
    if ($r.status -eq 200) { return [pscustomobject]@{ ok = $true } }
    [pscustomobject]@{ ok = $false; reason = "hub answered $($r.status)" }
}

# Which address to use for a system (links 12-15): from This PC ('pc', the default) or from another system (a cable between
# two systems). -> @{address; via}, or $null when the hub says no or is down (keep your own fallback, e.g. ssh <key>).
# A quick call (12-16: an app window asks it on its timer tick): a 300 ms port probe, then the read (1 s: a slow but working
# the hub is not taken for down); for 10 s after the hub failed to answer it returns $null at once. Never throws.
function Get-HubAddress {
    param([Parameter(Mandatory)][string]$Target, [string]$From = 'pc')
    try {
        $base = Get-HubBase
        if ((Test-HubDownRecently $base) -or -not (Test-HubPort $base)) { return $null }
        $r = Invoke-HubCall $base GET ('/address?target=' + [uri]::EscapeDataString($Target) + '&from=' + [uri]::EscapeDataString($From)) $null 1000 -Remember
        if ($null -eq $r -or $r.status -ne 200 -or -not $r.body -or -not $r.body.ok -or -not $r.body.address) { return $null }
        [pscustomobject]@{ address = $r.body.address; via = $r.body.via }
    } catch { $null }
}

<# -> the status helper's /state object (machines with holders, wants, waiting; holds; apps; pins = the hub's reservations), or
   $null when it is down. #>
function Get-HubHelperState {
    $r = Invoke-HubCall (Get-StatusBase) GET '/state' $null
    if ($null -ne $r -and $r.status -eq 200) { return $r.body }
    $null
}

# True when something accepts a TCP connection on the address's port within 300 ms. A quick no: Windows retries a refused
# loopback connect for about 1 s, which a window start shouldn't wait for.
function Test-HubPort([string]$Base) {
    $c = New-Object System.Net.Sockets.TcpClient
    try {
        $u = [uri]$Base
        $t = $c.ConnectAsync($u.Host, $u.Port)
        $ok = ($t.Wait(300) -and $c.Connected)
        if (-not $ok) { Set-HubDown $Base }
        return $ok
    } catch { Set-HubDown $Base; return $false } finally { $c.Close() }
}

# What Get-HubHelperStateQuick remembers: the last answer and when (per address).
$script:QuickBase = $null; $script:QuickBody = $null; $script:QuickAt = [datetime]::MinValue

<# -> the status helper's /state, or $null, for windows that ask on every timer tick (app windows). An answer
   younger than -MaxAgeSec is returned again without a call. When the port doesn't answer (300 ms) or the helper accepts but
   doesn't answer within 300 ms, it returns $null without trying again for 10 s, so a timer tick never stalls. -Fresh skips
   both: one probe and one read. Never throws. Treat $null as "unknown" (hub down). #>
function Get-HubHelperStateQuick {
    param([double]$MaxAgeSec = 2, [switch]$Fresh)
    try {
        $base = Get-StatusBase
        if ($script:QuickBase -ne $base) {   # another address (tests): forget everything
            $script:QuickBase = $base; $script:QuickBody = $null; $script:QuickAt = [datetime]::MinValue
        }
        $now = [datetime]::UtcNow
        if (-not $Fresh) {
            if ($null -ne $script:QuickBody -and ($now - $script:QuickAt).TotalSeconds -lt $MaxAgeSec) { return $script:QuickBody }
            if (Test-HubDownRecently $base) { return $null }
        }
        $body = $null
        if (Test-HubPort $base) {
            $r = Invoke-HubCall $base GET '/state' $null 300 -Remember
            if ($null -ne $r -and $r.status -eq 200) { $body = $r.body }
        }
        if ($null -eq $body) { $script:QuickBody = $null; Set-HubDown $base; return $null }
        $script:QuickBody = $body; $script:QuickAt = [datetime]::UtcNow
        return $body
    } catch { return $null }
}

# ---- reservations, stop, spend. Each call is one call (1 s), never throws, and answers ok=$false, reason 'hub down' when
# nothing answers; any other refusal carries the hub's own words (or 'hub answered <status>'). ----
function Get-HubFailReason($r) {
    $reason = "hub answered $($r.status)"
    if ($r.body -and $r.body.error) { $reason = [string]$r.body.error } elseif ($r.body -and $r.body.reason) { $reason = [string]$r.body.reason } elseif ($r.body -and $r.body.why) { $reason = [string]$r.body.why }
    $reason
}

<# Reserves a machine for one app on the hub for -Minutes (default 480, at most 480): while it lasts only that app is given the
   machine; it stops nobody by itself (the app takes the machine when it asks). -App: a registered kind or a hub app
   name. -DryRun changes nothing (a reservation would stop nobody: wouldStop is empty).
   -> ok, pin {machine, app (old name), hubApp, by, until, text}, wouldStop | ok=$false, reason. #>
function Set-HubPin {
    param([Parameter(Mandatory)][string]$Machine, [Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$By, [switch]$DryRun,
          [int]$Minutes = 480)
    try {
        if ($DryRun) { return [pscustomobject]@{ ok = $true; pin = $null; wouldStop = @() } }
        if (-not (Update-HubAppsFor $App)) { return [pscustomobject]@{ ok = $false; reason = 'hub down' } }
        $hubApp = Get-HubAppName $App
        $r = Invoke-HubCall (Get-HubBase) POST '/reserve' ([ordered]@{ app = $hubApp; machine = $Machine; minutes = $Minutes })
        if ($null -eq $r) { return [pscustomobject]@{ ok = $false; reason = 'hub down' } }
        if ($r.status -eq 200 -and $r.body -and $r.body.ok -eq $true) {
            $until = [string]$r.body.until
            $hm = ''
            try { $hm = ([datetimeoffset]::Parse($until, [System.Globalization.CultureInfo]::InvariantCulture)).ToLocalTime().ToString('HH:mm') } catch { }
            $pin = [pscustomobject]@{ machine = $Machine; app = (Get-OldApp $hubApp); hubApp = $hubApp; by = $By; until = $until; text = "reserved for $hubApp until $hm" }
            return [pscustomobject]@{ ok = $true; pin = $pin; wouldStop = @() }
        }
        [pscustomobject]@{ ok = $false; reason = (Get-HubFailReason $r) }
    } catch { [pscustomobject]@{ ok = $false; reason = 'hub down' } }
}

<# Ends -App's reservation of a machine on the hub (an app ends only its own; the user ends any in the GPU control hub window).
   Asking again is safe: ok when that app holds no reservation of it any more. -> ok | ok=$false, reason. #>
function Remove-HubPin {
    param([Parameter(Mandatory)][string]$Machine, [string]$App)
    try {
        if (-not $App) { return [pscustomobject]@{ ok = $false; reason = 'name the app whose reservation this is (-App)' } }
        if (-not (Update-HubAppsFor $App)) { return [pscustomobject]@{ ok = $false; reason = 'hub down' } }
        $r = Invoke-HubCall (Get-HubBase) DELETE ('/reserve/' + [uri]::EscapeDataString($Machine) + '?app=' + [uri]::EscapeDataString((Get-HubAppName $App))) $null
        if ($null -eq $r) { return [pscustomobject]@{ ok = $false; reason = 'hub down' } }
        if ($r.status -eq 200) { return [pscustomobject]@{ ok = $true } }
        [pscustomobject]@{ ok = $false; reason = (Get-HubFailReason $r) }
    } catch { [pscustomobject]@{ ok = $false; reason = 'hub down' } }
}

<# A stop is the user's own: the Stop button in the GPU control hub window. -> ok=$false, reason 'Stop is in the GPU control hub window'
   (no call). #>
function Request-HubStop {
    param([Parameter(Mandatory)][string]$Machine, [Parameter(Mandatory)][string]$Target, [Parameter(Mandatory)][string]$By)
    [pscustomobject]@{ ok = $false; reason = 'Stop is in the GPU control hub window' }
}

<# Nothing to end (stops live in the GPU control hub window). -> ok. #>
function Remove-HubStop {
    param([Parameter(Mandatory)][string]$Id)
    [pscustomobject]@{ ok = $true }
}

<# Today's paid API money from the hub's GET /api in the old /spend shape {day, spentUsd, apiDayMaxUsd, heldUsd, leftUsd, holds,
   problem?}, or $null. A quick call like Get-HubHelperStateQuick: a 300 ms port probe and a 300 ms read, and for 10 s after the hub
   failed to answer it returns $null without trying. Reads no file. #>
function Get-HubSpend {
    try {
        $base = Get-HubBase
        if (Test-HubDownRecently $base) { return $null }
        if (-not (Test-HubPort $base)) { return $null }
        $r = Invoke-HubCall $base GET '/api' $null 300 -Remember
        if ($null -ne $r -and $r.status -eq 200 -and $r.body) {
            $b = $r.body
            $o = [ordered]@{ day = $b.day; spentUsd = $b.spentUsd; apiDayMaxUsd = $b.limitUsd; heldUsd = $b.heldUsd; leftUsd = $b.leftUsd
                holds = $(if ($null -eq $b.holds) { @() } else { @($b.holds) }) }
            if ($b.problem) { $o.problem = $b.problem }
            return [pscustomobject]$o
        }
    } catch { }
    $null
}

# ---- the paid API day limit (task AP1) ----
# the hub's own settings file: the hub is its only writer. env CONTROL_HUB_SETTINGS_FILE points the hub-down read elsewhere (tests).
function Get-HubSettingsPath {
    if (Get-HubEnv 'SETTINGS_FILE') { return (Get-HubEnv 'SETTINGS_FILE') }
    Get-HubPlace 'settingsFile' 'data\api-limit.json'
}

# A limit as the hub keeps it (a number from 0 to 100) as a [double], else $null.
function ConvertTo-HubUsd($Value) {
    if ($null -eq $Value -or $Value -is [bool]) { return $null }
    if (-not ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal] -or $Value -is [single])) { return $null }
    $d = [double]$Value
    if ([double]::IsNaN($d) -or $d -lt 0 -or $d -gt 100) { return $null }
    return $d
}

# True when the text is standard JSON for .NET's strict JSON reader. ConvertFrom-Json (5.1) also takes single quotes and
# unquoted names, which the hub calls damaged; the strict reader takes a trailing comma or hex, which ConvertFrom-Json
# refuses: a file must pass both.
function Test-HubStrictJson([string]$Text) {
    try {
        Add-Type -AssemblyName System.Runtime.Serialization
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
        $r = [System.Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader($bytes, [System.Xml.XmlDictionaryReaderQuotas]::Max)
        try { while ($r.Read()) { } } finally { $r.Close() }
        return $true
    } catch { return $false }
}

# The limit from the hub's file, read as the hub reads it (L4 item 8, AP1 re-review N1), else $null: strict UTF-8 (a UTF-16
# file, or bytes that aren't UTF-8, is damaged; a UTF-8 BOM is fine), standard JSON, the exact name "apiDayMaxUsd" in double
# quotes matched case-sensitively (ConvertFrom-Json ignores case), and the value cut to whole cents like the hub's
# (a hand-written 12.345 is 12.34). Numbers as standard JSON writes them: both .NET readers also take a leading zero (050) and a
# trailing dot (5.), which the hub calls damaged (L4 fix round 1, review m1), so outside the strings (taken out first, escaped
# quotes and all) neither may appear; an exponent's zero (1e05) is fine.
function Read-HubSettingsFile {
    try {
        $bytes = [System.IO.File]::ReadAllBytes((Get-HubSettingsPath))
        $text = (New-Object System.Text.UTF8Encoding($false, $true)).GetString($bytes)   # throws on bytes that aren't UTF-8
        if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) }
        if (-not ($text -cmatch '"apiDayMaxUsd"\s*:') -or -not (Test-HubStrictJson $text)) { return $null }
        $bare = $text -replace '"(?:[^"\\]|\\.)*"', '""'
        if ($bare -match '(?<![\d.eE+-])-?0\d' -or $bare -match '\d\.(?!\d)') { return $null }
        if ($bare -match ',\s*[\]}]') { return $null }   # a trailing comma: PowerShell 7's ConvertFrom-Json takes it, the hub doesn't
        $o = $text | ConvertFrom-Json
        if ($null -eq $o) { return $null }
        $p = @($o.PSObject.Properties | Where-Object { $_.Name -ceq 'apiDayMaxUsd' })
        if ($p.Count -ne 1) { return $null }
        $v = ConvertTo-HubUsd $p[0].Value
        if ($null -eq $v) { return $null }
        return [double]([Math]::Floor($v * 100 + 1e-9) / 100)
    } catch { return $null }
}

<# The most all paid API use together may spend per budget day (23:00 to 23:00). -> ok, apiDayMaxUsd ([double]), source:
   'hub' (the hub answered GET /api); 'file' when it gives no usable answer (down or slow):
   the hub's settings file (places.json settingsFile), read only - allowed hub-down fallback on the safe side, the hub is its only writer; 'none' with
   apiDayMaxUsd 0 and ok $false when neither answers: make no paid call then. problem: why the limit is $0 while the hub can't read
   its file (only then). A quick call: a 300 ms port probe and a 300 ms read, and for 10 s after the hub failed to answer it goes
   straight to the file. Never throws. #>
function Get-HubSetting {
    try {
        $base = Get-HubBase
        if (-not (Test-HubDownRecently $base) -and (Test-HubPort $base)) {
            $r = Invoke-HubCall $base GET '/api' $null 300 -Remember
            if ($null -ne $r -and $r.status -eq 200 -and $r.body -and ($r.body.PSObject.Properties.Name -contains 'limitUsd')) {
                $v = ConvertTo-HubUsd $r.body.limitUsd
                if ($null -ne $v) {
                    $out = [ordered]@{ ok = $true; apiDayMaxUsd = $v; source = 'hub' }
                    $pr = $r.body.PSObject.Properties['problem']
                    if ($null -ne $pr -and $pr.Value -is [string] -and $pr.Value) { $out['problem'] = $pr.Value.Substring(0, [Math]::Min(200, $pr.Value.Length)) }
                    return [pscustomobject]$out
                }
            }
        }
    } catch { }
    $v = Read-HubSettingsFile
    if ($null -ne $v) { return [pscustomobject]@{ ok = $true; apiDayMaxUsd = $v; source = 'file' } }
    [pscustomobject]@{ ok = $false; apiDayMaxUsd = [double]0; source = 'none' }
}

<# Sets the paid API day limit on the hub (it writes its settings file, places.json settingsFile). Only screens the user drives call this.
   -ApiDayMaxUsd 0 to 100 (kept to the cent), -By who (1 to 40 characters). -> ok, apiDayMaxUsd, at, by | ok=$false, reason
   ('hub down' when nothing answers: nothing is written then). Never throws. #>
function Set-HubSetting {
    param([Parameter(Mandatory)][double]$ApiDayMaxUsd, [Parameter(Mandatory)][string]$By)
    $r = Invoke-HubCall (Get-HubBase) POST '/api/limit' ([ordered]@{ usd = $ApiDayMaxUsd; by = $By })
    if ($null -eq $r) { return [pscustomobject]@{ ok = $false; reason = 'hub down' } }
    if ($r.status -eq 200 -and $r.body -and $r.body.ok -eq $true) {
        return [pscustomobject]@{ ok = $true; apiDayMaxUsd = [double]([Math]::Floor($ApiDayMaxUsd * 100 + 1e-9) / 100); at = (Get-IsoIn 0); by = $By.Trim() }
    }
    [pscustomobject]@{ ok = $false; reason = (Get-HubFailReason $r) }
}

<# An app tells the hub who it is (POST /register). -Kinds @(@{ kind = 'x'; background = $false; ownOrder = $false }, ...);
   -Machines: the keys it uses. -> ok, rank; or ok=$false, reason. Safe at every start: the same registration changes nothing. #>
function Register-HubApp {
    # -Services: @(@{ machine; unit }) - systemd units the app keeps running (their programs show as its own on the cards, 12-14)
    param([Parameter(Mandatory)][AllowEmptyString()][string]$App, [string]$About = '', [hashtable[]]$Kinds = @(), [string[]]$Machines = @(), [hashtable[]]$Services = @())
    $body = [ordered]@{ app = $App; about = $About; kinds = @($Kinds | ForEach-Object { [ordered]@{ kind = [string]$_.kind; background = [bool]$_.background; ownOrder = [bool]$_.ownOrder } }); machines = @($Machines)
        services = @($Services | ForEach-Object { [ordered]@{ machine = [string]$_.machine; unit = [string]$_.unit } }) }
    $r = Invoke-HubCall (Get-HubBase) POST '/register' $body
    if ($null -eq $r) { return [pscustomobject]@{ ok = $false; reason = 'hub down' } }
    if ($r.status -eq 200 -and $r.body -and $r.body.ok -eq $true) { [void](Update-HubApps); return [pscustomobject]@{ ok = $true; rank = $r.body.rank } }
    $why = if ($r.body -and $r.body.why) { [string]$r.body.why } else { "hub answered $($r.status)" }
    [pscustomobject]@{ ok = $false; reason = $why }
}

Export-ModuleMember -Function Get-HubHelperState, Get-HubHelperStateQuick, Register-HubApp, Update-HubApps, Get-HubAddress, Request-HubClaim, Update-HubClaim, Remove-HubClaim, Remove-HubWant, Get-HubSetting, Set-HubSetting, Set-HubPin, Remove-HubPin, Request-HubStop, Remove-HubStop, Get-HubSpend
