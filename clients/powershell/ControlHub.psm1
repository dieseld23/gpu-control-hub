# GPU control hub client for Windows PowerShell 5.1 and PowerShell 7. See docs/API.md.
#
#   Import-Module .\ControlHub.psm1
#   Register-ControlHubApp -App 'Echo' -About 'makes pictures' -Machines @('pc')
#   $t = Request-ControlHubTurn -App 'Echo' -Machine 'pc' -Detail 'picture 3' -Pids @($PID)
#   ...work, calling Send-ControlHubCheckIn -Id $t.id every $t.checkInSec seconds; stop when it answers stop...
#   Complete-ControlHubTurn -Id $t.id
#
# The address: -Url, else $env:CONTROL_HUB_URL, else http://127.0.0.1:8070. The app key: -Key, else $env:CONTROL_HUB_KEY,
# else the file $env:CONTROL_HUB_KEY_FILE, else app-key.txt in $env:CONTROL_HUB_DATA or %LOCALAPPDATA%\ControlHub.

function Get-ControlHubKey {
    if ($env:CONTROL_HUB_KEY) { return $env:CONTROL_HUB_KEY.Trim() }
    $files = @($env:CONTROL_HUB_KEY_FILE)
    if ($env:CONTROL_HUB_DATA) { $files += Join-Path $env:CONTROL_HUB_DATA 'app-key.txt' }
    if ($env:LOCALAPPDATA) { $files += Join-Path $env:LOCALAPPDATA 'ControlHub\app-key.txt' }
    foreach ($f in $files) {
        if ($f -and (Test-Path -LiteralPath $f)) { $k = ([IO.File]::ReadAllText($f)).Trim(); if ($k) { return $k } }
    }
    $null
}

function Invoke-ControlHub([string]$Method, [string]$Path, $Body, [string]$Url, $Key, [int]$TimeoutSec = 10) {
    if (-not $Url) { $Url = if ($env:CONTROL_HUB_URL) { $env:CONTROL_HUB_URL } else { 'http://127.0.0.1:8070' } }
    if ($null -eq $Key) { $Key = Get-ControlHubKey }
    $a = @{ Uri = $Url.TrimEnd('/') + $Path; Method = $Method; TimeoutSec = $TimeoutSec; Headers = @{} }
    if ($Key) { $a.Headers['X-Hub-Key'] = $Key }
    if ($null -ne $Body) { $a.Body = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $Body -Compress -Depth 5)); $a.ContentType = 'application/json' }
    try { Invoke-RestMethod @a }
    catch {
        $r = $_.Exception.Response
        if ($r -and [int]$r.StatusCode -eq 401) { throw 'the hub wants the app key (X-Hub-Key): set CONTROL_HUB_KEY or CONTROL_HUB_KEY_FILE' }
        $why = $null
        $text = if ($_.ErrorDetails -and $_.ErrorDetails.Message) { $_.ErrorDetails.Message } else { $null }
        if (-not $text -and $r -and $r.GetResponseStream) { try { $sr = New-Object IO.StreamReader ($r.GetResponseStream()); $text = $sr.ReadToEnd(); $sr.Close() } catch { } }
        if ($text) { try { $why = ($text | ConvertFrom-Json).why } catch { } }
        if ($why) { throw $why }   # the hub's own reason (a 400 answer), not the HTTP error
        throw
    }
}

function Register-ControlHubApp {
    param([Parameter(Mandatory)][string]$App, [string]$About = '', [string[]]$Machines = @(), [object[]]$Services = @(),
          [object[]]$Kinds = @(), [string]$Url, $Key)
    Invoke-ControlHub POST '/register' ([ordered]@{ app = $App; about = $About; kinds = @($Kinds); machines = @($Machines); services = @($Services) }) $Url $Key
}

# Asks for a machine. Granted: the answer (id, waitSec, checkInSec), returned when the work may start: with a wait (a
# lower-ranked app is being stopped) the hub says the moment the old holder is really gone - sooner or later than waitSec
# (an older hub: after waitSec). Refused: throws the hub's why.
# -Machines: several at once (all granted under one id, or none); -Stops: their stop recipes by key (@{ '192-0-2-10' = @{ units = @(...) } }).
function Request-ControlHubTurn {
    param([Parameter(Mandatory)][string]$App, [string]$Machine, [string[]]$Machines, [hashtable]$Stops, [string]$Detail = '', [int[]]$Pids = @(),
          [string[]]$Units = @(), [switch]$OnlyIfFree, [string]$Url, $Key,
          [string]$Progress, [int]$EtaSec, [object[]]$Next,
          [ValidateSet('gpu', 'cpu', 'all')][string]$Uses, [double]$VramGb, [double]$RamGb, [string]$By,
          [string[]]$AnyOf, [int]$WaitSec = 0)
    # -AnyOf: whichever of these machines is free first. -WaitSec: busy -> wait in the hub's line up to that long
    if ($AnyOf -and $AnyOf.Count -gt 0) {
        $body = [ordered]@{ app = $App; anyOf = @($AnyOf); detail = $Detail; stop = [ordered]@{ pids = @($Pids); units = @($Units) }; onlyIfFree = [bool]$OnlyIfFree }
        if ($Stops) { $body.stops = $Stops }
    } elseif ($Machines -and $Machines.Count -gt 0) {
        $body = [ordered]@{ app = $App; machines = @($Machines); detail = $Detail }
        if ($Stops) { $body.stops = $Stops }
        $body.onlyIfFree = [bool]$OnlyIfFree
    } elseif ($Machine) {
        $body = [ordered]@{ app = $App; machine = $Machine; detail = $Detail; stop = [ordered]@{ pids = @($Pids); units = @($Units) }; onlyIfFree = [bool]$OnlyIfFree }
    } else { throw 'give -Machine, -Machines or -AnyOf' }
    if ($WaitSec -gt 0) { $body.wait = $true }
    Add-ControlHubReport $body $PSBoundParameters
    # -Uses gpu|cpu with -VramGb / -RamGb: share the machine with a job on the other part (docs/API.md)
    if ($PSBoundParameters.ContainsKey('Uses')) { $body.uses = $Uses }
    if ($PSBoundParameters.ContainsKey('VramGb')) { $body.vramGb = $VramGb }
    if ($PSBoundParameters.ContainsKey('RamGb')) { $body.ramGb = $RamGb }
    if ($By) { $body.by = $By }   # who of the app runs it (a session or tool): "App (by)" on the cards
    $a = Invoke-ControlHub POST '/ask' $body $Url $Key
    $live = [bool]$a.liveWait   # this hub answers /wait when the work may really start
    $deadline = (Get-Date).AddSeconds($WaitSec)
    while ($a.waiting -and $a.id) {
        if ((Get-Date) -ge $deadline) {
            try { [void](Invoke-ControlHub POST '/done' ([ordered]@{ id = $a.id }) $Url $Key) } catch { }   # leave the line
            throw $(if ($a.why) { $a.why } else { 'still waiting for the machine' })
        }
        $w = try { Wait-ControlHubTurn -Id $a.id -Url $Url -Key $Key } catch { $null }
        if ($null -eq $w) { Start-Sleep -Seconds 1; continue }   # the hub restarting: try again
        if ($w.ok -and $w.waiting -eq $false) {
            $a = [pscustomobject]@{ ok = $true; id = $a.id; machine = $w.machine; waitSec = $w.waitSec; checkInSec = $w.checkInSec }
            break
        }
        if ($w.askAgain) { $a = Invoke-ControlHub POST '/ask' $body $Url $Key; $live = [bool]$a.liveWait; continue }
        if ($w.ok -and $w.waiting) { if ($w.why) { $a.why = $w.why } } else { Start-Sleep -Seconds 1 }
    }
    if (-not $a.ok -or -not $a.id) { throw $(if ($a.why) { $a.why } else { 'the hub said no' }) }
    if ($a.waitSec -gt 0) {
        if (-not $live) { Start-Sleep -Seconds $a.waitSec }
        else {
            $giveUp = (Get-Date).AddSeconds($a.waitSec + 60)   # a hub that keeps saying "not yet": start as an older client would
            while ((Get-Date) -lt $giveUp) {
                $asked = Get-Date
                $w = try { Wait-ControlHubTurn -Id $a.id -Url $Url -Key $Key } catch { $null }
                if ($null -ne $w -and $w.stop) {                                                # itself stopped meanwhile: said at once
                    try { [void](Invoke-ControlHub POST '/done' ([ordered]@{ id = $a.id }) $Url $Key) } catch { }
                    throw $(if ($w.why) { $w.why } else { 'the hub wants the machine back' })
                }
                if ($null -ne $w -and ($w.askAgain -or $w.ok -eq $false)) { break }             # the hub forgot the turn: the next check-in says so
                if ($null -ne $w -and -not $w.waiting -and -not ($w.waitSec -gt 0)) { break }   # start now
                # no timer in this module: check in between the waits, so the turn stays alive and a stop in this time is heard
                $c = try { Invoke-ControlHub POST '/checkin' ([ordered]@{ id = $a.id }) $Url $Key } catch { $null }
                if ($null -ne $c -and ($c.stop -or $c.askAgain)) {
                    try { [void](Invoke-ControlHub POST '/done' ([ordered]@{ id = $a.id }) $Url $Key) } catch { }
                    throw $(if ($c.why) { $c.why } else { 'the hub wants the machine back' })
                }
                if (((Get-Date) - $asked).TotalSeconds -lt 1) { Start-Sleep -Seconds 1 }        # answered "not yet" at once: no tight loop
            }
        }
    }
    $a
}

# Holds up to 25 s while the id waits in the hub's line, and while its turn has started but the app it took over from is
# still being stopped; answers waiting = $false (with machine, waitSec - 0: start now).
function Wait-ControlHubTurn {
    param([Parameter(Mandatory)][string]$Id, [string]$Url, $Key)
    Invoke-ControlHub POST '/wait' ([ordered]@{ id = $Id }) $Url $Key 35
}

# The address to reach a system at: from This PC (default) or from another system (a cable between two systems).
# Ask again before each connection - it changes when a cable goes down or comes back. Refused: throws the hub's why.
function Get-ControlHubAddress {
    param([Parameter(Mandatory)][string]$Target, [string]$From = 'pc', [string]$Url, $Key)
    $q = '/address?target=' + [uri]::EscapeDataString($Target) + '&from=' + [uri]::EscapeDataString($From)
    $a = Invoke-ControlHub GET $q $null $Url $Key
    if (-not $a.ok -or -not $a.address) { throw $(if ($a.why) { $a.why } else { "the hub has no address for $Target" }) }
    $a.address
}

# What you can say about the job, each optional (only the ones given are sent): -Progress text ('' clears), -EtaSec seconds
# until done (0 clears), -Next @(@{ detail = '...'; sec = 600 }) jobs you run next on this machine (@() clears).
function Add-ControlHubReport([System.Collections.IDictionary]$Body, $Bound) {
    if ($Bound.ContainsKey('Progress')) { $Body.progress = $Bound.Progress }
    if ($Bound.ContainsKey('EtaSec')) { $Body.etaSec = $Bound.EtaSec }
    if ($Bound.ContainsKey('Next')) { $Body.next = @($Bound.Next) }
}

function Send-ControlHubCheckIn {
    param([Parameter(Mandatory)][string]$Id, [string]$App, [string]$Url, $Key, [string]$Progress, [int]$EtaSec, [object[]]$Next)
    $body = [ordered]@{ id = $Id }
    Add-ControlHubReport $body $PSBoundParameters
    Invoke-ControlHub POST '/checkin' $body $Url $Key
}

function Complete-ControlHubTurn {
    param([Parameter(Mandatory)][string]$Id, [string]$App, [string]$Url, $Key)
    Invoke-ControlHub POST '/done' @{ id = $Id } $Url $Key
}

Export-ModuleMember -Function Register-ControlHubApp, Request-ControlHubTurn, Wait-ControlHubTurn, Get-ControlHubAddress, Send-ControlHubCheckIn, Complete-ControlHubTurn, Get-ControlHubKey
