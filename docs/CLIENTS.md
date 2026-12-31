# The clients in the hub's folder

For apps and scripts on the PC the hub runs on. They load a client from the hub's folder by its path, ask for a system,
keep their turn and give it back. This guide writes that folder as `C:\hub`: use the path it has on your PC. An app
that wants a client of its own copies one from [clients/](../clients/) instead.

**The hub's job.** The hub decides which app may use which system's graphics card right now, so that apps do not
crash each other with out-of-memory errors. Apps register themselves, ask before they use a system, check in while
they work and say when they are done. The owner ranks the apps: a higher app takes a system over, a lower one waits
in a line. The hub knows no app by name, and neither do the clients or this guide. Which apps, systems and ranks
exist is in the hub's settings and in its answers: `GET /apps`, `GET /systems`, `GET /state`.

**The names in this guide are made up.** The apps are Alpha, Bravo and Charlie. Their job kinds are `alpha-chat`,
`alpha-batch` (a background kind), `alpha-own` (a kind of Alpha's own order) and `bravo-render`. Systems are named
by example addresses: `192-0-2-10`, `192-0-2-20` and `198-51-100-30`. They are written with dashes because the hub
takes only small letters, digits and dashes in a system's key (20 at most, no dash first). On a real hub a system is
named by the key the owner gave it in the hub's Settings, and `pc` is always this PC. The clients call a system
`machine`.

## The files

| File | Holds |
|---|---|
| `client.js` | the JavaScript client: register, claim, renew, release, the waiting line, the day limit for paid APIs |
| `hub-apps.js` | the hub's app registrations as a cache: which app a job kind belongs to |
| `hub-env.js`, `places.json` | the environment names; the four places the clients share with other programs (see "Places and settings") |
| `seat.js` | wait for, hold and hand back a system: a class and a command line |
| `keep.js` | the check-in keeper for PowerShell callers |
| `state-cache.js` | a shared snapshot of an own-order helper's `/state`, for anything that reads it on a timer |
| `hub_client.py`, `Hub.psm1` | the Python and PowerShell clients |
| `test\` | the tests and what they talk to instead of a real hub: the stand-ins of the hub (`fake-hub.js`) and of an own-order helper (`fake-helper.js`), their starter (`stand-ins.js`) and the list of what such a helper must answer (`helper-contract.js`). See "Tests" |

## How an app uses the hub correctly

The whole way of working is the hub's own guide, [APPS.md](APPS.md). The running hub serves it at
`GET http://127.0.0.1:8070/guide`. Every field is in [API.md](API.md). Read them before you build an app on the hub. This section tells the same life of a turn through this folder's clients. It does not repeat the hub's rules.

### The life of a turn

1. **Register once**, each time the app starts: its name, what it does, its job kinds and the systems it uses.

   ```js
   const hub = require('C:/hub/client.js');
   await hub.register({ app: 'Alpha', about: 'chat, and batch jobs in quiet hours',
       machines: ['pc', '192-0-2-10'],
       kinds: [{ kind: 'alpha-chat' }, { kind: 'alpha-batch', background: true }] });
   ```

   A job kind is a short name the app's parts ask with (the clients call it `level`). It has at most 20 characters,
   in small letters (the hub keeps it so, and the clients compare it exactly), and belongs to one app. **A
   registration replaces the app's last one**: always send all its kinds, also when several scripts of the app
   register. The same one again changes nothing. A new app joins the bottom of the ranking. Where it stands is the
   owner's choice.

2. **Ask for a system** before any work that uses its graphics card, or much of its processor or memory.

   ```js
   const c = await hub.claim({ machine: '192-0-2-10', level: 'alpha-chat', by: 'window', what: 'chat model',
       stop: { units: ['alpha-model.service'] } });
   if (!c.granted) { /* c.reason says why, c.holder says who has it */ }
   ```

   `stop` is the stop recipe: your own programs (`pids`) and systemd user units (`units`) that the hub may end when
   the turn must end and you do not stop them yourself.

3. **Busy? Wait in the line.** Never ask again in a loop. `seat.js` waits for you (see "For scripts"). With the JS
   client, ask with `wait: true`. A busy system then answers `{waiting: true, hubWaitId, place}`:

   ```js
   const ask = { machine: '192-0-2-10', level: 'alpha-chat', by: 'window', what: 'chat model', wait: true };
   let c = await hub.claim(ask);
   while (c.waiting) {
       const w = await hub.waitTurn(c.hubWaitId);      // the hub holds this open for up to 25 s
       if (w.granted) { c = w; break; }                // your turn
       await new Promise(r => setTimeout(r, 1000));    // always a pause: a hub that is down answers at once
       if (w.askAgain) c = await hub.claim(ask);       // the hub no longer knows this ask
   }
   if (!c.granted) { /* c.reason says why: tell the user */ }
   ```

   To give up, call `leaveLine(c.hubWaitId)`. The line is ordered by rank, then by who asked first.

4. **Call `renew` about every 10 s while you work.** A keeper in the client checks the turn in with the hub every
   5 s, so the hub knows that you are there. But the keeper cannot call you: only the answer of `renew` tells you
   about a stop, and the hub ends your programs 20 s after it took the system. `renew` also moves the lease end
   (`leaseSec`, default 180 s; a turn that is not renewed ends there) and carries your progress. If your work cannot
   call it that often, use a `Seat` (see "For scripts"): it renews by itself and calls you on a stop.

5. **Stop when told.** `renew` answers `stop: 'now'` when an app ranked higher, or the owner, needs the system.
   Save what you can, end your programs within about 10 s, then release. The hub ends the programs in your stop
   recipe itself 20 s after it took the system. `stop: 'at-next-save'` comes only from an app's own-order helper:
   finish the current step, save, then release. `permanent: true` beside a stop or a refusal means that asking
   again will not help until someone has fixed the reason given (`why` or `reason`). Do not retry: tell the user.

6. **Release when done.** Always, also when the job failed (`finally`). Stop your own programs first.

### The rules around it

- **A series of jobs.** Keep one turn for a run of jobs on the same system and renew with the next step's
  progress. Do not release and claim again between them: you would go to the back of the line.
- **"Only if free" (background kinds).** A kind registered with `background: true` always asks "only if free". It
  gets the system only when no other app has it, and any other app may then take it over, whatever its rank. Use
  it for work that must never be in another app's way.
- **The hub does not answer.** A claim then says `{granted: false, reason: 'hub down'}`, a renewal
  `{ok: false, stop: null}`. Keep what you hold until its `until`, then stop. Take nothing new. A hub that is down
  is never a reason to work without it.
- **Never start a GPU program outside a turn.** Every program that uses a managed graphics card runs inside a turn
  and is named in that turn's stop recipe. No GPU service starts at boot: a service starts when the app that holds
  the system starts it. A program outside any turn shows on the system's card as "not asked", and a leftover one
  blocks other apps.
- **A refusal is an answer.** Wait in the line or tell the user. Never work around it.
- **Only through the hub.** Do not read another app's files to decide what to do. Never stop, kill or restart
  another app's programs: the hub does that, by the owner's rules.
- **The owner's controls are the owner's.** Ranks, reservations, PC Game mode, Stop and Let go change only when
  the owner asks for exactly that.
- **Ask for the address** right before you connect to a system: `addressOf('192-0-2-10')`. The best route changes
  when a cable or a network goes down or comes back.
- **Paid APIs** go through the hub's day limit: `holdSpend` before a paid run, the hub's `POST /api/spend` after
  it. `getSettings()` gives the limit. Make no paid call without a known limit.

## The clients

All three clients do the same thing in the same order. They never throw.

- **Time limits.** Every call gives up after 1 s. The hub's `/ask`, and a check-in that carries a stop recipe, get
  5 s. `/wait` gets 30 s (the hub holds it open for up to 25 s).
- **Nothing answers.** A claim says `{granted: false, reason: 'hub down'}`, a renewal `{ok: false, stop: null}`.
  Keep what you hold until its `until` and take nothing new.
- **The app key.** The clients send the hub its app key with every call (header `X-Hub-Key`). They take it from
  `CONTROL_HUB_KEY`, else from the file named in `CONTROL_HUB_KEY_FILE`, else, only while `CONTROL_HUB_URL` is not
  set, from `app-key.txt` in `CONTROL_HUB_DATA`, `%LOCALAPPDATA%\ControlHub` or `C:\hub\data`. The key is
  read at every call. It is never sent to an own-order helper.

### What a claim does

1. `level` is a job kind an app registered with the hub. The clients keep the hub's registrations (`GET /apps`) in
   a cache and look again when it is over 60 s old or the kind is unknown. A kind no app registered is refused for
   good: `permanent: true`, reason `no app has registered "<kind>"`.
2. A kind registered with `ownOrder` is first asked at the app's own-order helper (see that section).
3. Then the hub is asked (`POST /ask`): the app the kind belongs to, the detail `<kind>: <what or by>` cut to 80
   characters, "only if free" for a background kind, and the stop recipe `{pids, units}` if one was given. JS and
   Python also send who asks: `by`, without a leading app name, cut to 40 characters. PowerShell sends `-Label`.
4. A 401 from the hub (no app key, or a wrong one) is a refusal for good: `permanent: true`, and the reason says
   that the app key is missing or wrong. In JS and Python a 400 (a bad ask) is `permanent: true` too.
5. When the hub must first stop a lower app's work, the claim returns only once your work may start. The keeper
   checks in meanwhile. The hub's `/wait` says when; the client stops waiting 60 s after the hub's estimate (the
   estimate itself is counted as 60 s at most). PowerShell's `-NoWait` returns at once with `waitSec` instead.
6. A grant is kept by a keeper. It checks in with the hub every 5 s until the release or the lease end
   (`leaseSec`, default 180, counted from the last renewal), then says done. When the hub forgot the grant (it
   restarted), the keeper asks again and the caller keeps its id. It never asks again after a stop.

### What a renewal and a release do

- **A renewal** checks in, moves the lease end and answers `{ok, stop, why?, until}`. `stop` is `'now'` when the
  hub stops the work. Once the hub said stop, every later renewal says `'now'` too. For an `ownOrder` kind `stop`
  can also be the advice of the app's own-order helper: `'now'` or `'at-next-save'` (finish the current step, save,
  release).
- **A check-in the hub refuses for the app key (401)** is `{ok: false, stop: 'now', permanent: true, why}`. The
  reason says that the app key is missing or wrong. Nobody is checking the turn in then, so the hub will take it
  away. The keeper remembers such a refusal like any stop.
- **The hub forgot the turn and asking again failed:** `{ok: false, stop: null, lost: true}`. The turn is gone.
- **A release** says done to the hub. JS and Python send it again up to 3 times, 1 s apart, when nothing answers.
  In PowerShell `Remove-HubClaim` tries once and its keeper does the retries. The keeper stops either way.

### JavaScript: `require('C:/hub/client.js')`

- `register({app, about, kinds, machines, services})` -> `{ok: true, rank}` or `{ok: false, reason}`.
  `kinds`: `[{kind, background, ownOrder}]`. `machines`: the keys of the systems it uses. `services`:
  `[{machine, unit}]`, systemd user units the app keeps running there. Safe to call at every start.
- `claim({machine, by, what, level, leaseSec, quietOk, own, queue, stop, uses, vramGb, ramGb, wait, anyOf})`
  - Granted: `{granted: true, id, until, machine}`. `until` is the lease end.
  - Refused: `{granted: false, reason, holder?, pin?, permanent?}`. `holder` is who has the system. `pin` is a
    reservation for another app: `{machine, app, hubApp, until, text}`. A refusal from an own-order helper can
    also carry `waiterId`, `first` and `stop`.
  - `wait: true` (not for `ownOrder` kinds): a busy system answers
    `{granted: false, waiting: true, hubWaitId, place, reason}` and the ask stands in the hub's waiting line.
  - `anyOf: ['192-0-2-10', '192-0-2-20']` in place of `machine`: whichever is free first. The answer's `machine`
    says which. The hub takes no single `stop` for several systems ([API.md](API.md)): give the recipe after the
    grant, with `renew`.
  - `stop: {pids, units}`: the stop recipe. None is sent unless you give one.
  - `uses: 'gpu' | 'cpu' | 'all'`, `vramGb`, `ramGb`: only a part of the system, with the memory it needs at most. State
    `ramGb` for every job that needs a lot, also without `uses`: the turn is given only when that much RAM is free
    ([API.md](API.md#using-only-the-gpu-or-the-cpu)). Such a refusal has a `reason`, but no `holder`.
  - `level` left out: the ask goes out under the name in `by`. An app that registered no kinds asks this way.
  - `quietOk`, `queue` and `own` matter only for `ownOrder` kinds. They go to the app's own-order helper. `own: {...}`
    holds fields that only this helper knows: they are sent on as they are, never in place of the claim's own words.
- `waitTurn(hubWaitId)` holds for up to 25 s. It answers `{granted: true, id, until, machine}` once the turn
  starts, `{granted: false, waiting: true, place, reason}` while it waits (call it again),
  `{granted: false, askAgain: true, reason}` when the hub forgot the ask (claim again), or `hub down`.
- `leaveLine(hubWaitId)` leaves the line. It answers `true` when the hub knew the id.
- `renew(id, progress, stopRecipe, report)` -> see "What a renewal and a release do". `progress` is a short text;
  the hub gets its first 80 characters. `stopRecipe` `{pids, units}` replaces the recipe from now on. `report` is
  `{etaSec, next}`: seconds until the job is done, and the jobs that run next (`[{detail, sec}]`). A recipe or a
  report the hub refuses is left out and named in `recipeRefused` or `reportRefused`. The turn goes on.
- `release(id)` -> `{ok: true}` or `{ok: false, reason}`.
- `addressOf(target, from)` -> `{address, via}`: the address to use for a system now, from this PC (`from` left
  out) or from another system. `null` when the hub gives none or does not answer.
- The day limit for paid APIs, all asked of the hub:
  - `getSettings()` -> `{ok, apiDayMaxUsd, source, problem?}`. `source` is `hub` (the hub's `GET /api` answered),
    `file` (no usable answer: the hub's settings file that `places.json` names, read only; a number from 0 to 100,
    cut to whole cents) or `none` with 0 and `ok: false`. **No paid call without a known limit.**
  - `holdSpend({usd, by, what, ttlSec})` sets money aside for a paid run (`ttlSec` 60 s to 2 h, default 1 h) ->
    `{ok: true, id, usd, until}`, or `{ok: false, reason, spentUsd?, heldUsd?, apiDayMaxUsd?}` when the day's
    limit would be passed, or `{ok: false, noHub: true, reason}` when the hub does not answer.
  - `unholdSpend(id)` ends a hold -> `{ok: true}`, `{ok: false, reason}` or `{ok: false, noHub: true, reason}`.
  - `spend()` -> `{day, spentUsd, apiDayMaxUsd, heldUsd, leftUsd, holds, problem?}`, or `null`.
  - `setSettings({apiDayMaxUsd, by})` changes the limit -> `{ok: true, apiDayMaxUsd, at, by}` or
    `{ok: false, reason}`. Only screens the owner drives call this.
  - No call records spending: an app sends the hub's `POST /api/spend` itself.
  - `spendFile()` -> the spending record's file, for an app that writes in it itself ([API.md](API.md#the-spending-record)).
    Ask at every use and never keep the answer: the file may move while the app runs. It throws when `places.json` can't be
    read, because a wrong place would look like nothing spent yet: make no paid call then.
- The keeper's check-ins run on Node's event loop. Never block the loop for minutes (a long `execFileSync`): after
  90 s without a check-in the hub ends the turn.

### Python: `sys.path.insert(0, r'C:\hub'); import hub_client`

Standard library only. The keeper is a thread, so blocking work is fine.

- `register(app, about, kinds, machines, services=None)`.
- `claim(machine, by, what, level, lease_sec=180, quiet_ok=False, own=None, queue=True, stop=None,
  uses=None, vram_gb=None, ram_gb=None)` -> `{'granted': True, 'id', 'until'}` or a refusal as in JS.
- `renew(claim_id, progress=None, stop_recipe=None)` -> `{'ok', 'stop', 'why'?, 'until'?, 'lost'?,
  'recipeRefused'?, 'permanent'?}`.
- `release(claim_id)`, `address_of(target, frm='pc')`, `get_settings()`, `Seat` (see "For scripts").
- It has no waiting line (`wait`, `anyOf`), no progress report (`etaSec`, `next`) and no spend calls.

### PowerShell: `Import-Module C:\hub\Hub.psm1`

- `Request-HubClaim -Machine -By -Level [-What] [-LeaseSec 180] [-Stop @{pids; units}] [-WaitSec n] [-NoWait]
  [-OnlyIfFree] [-Uses gpu|cpu|all] [-VramGb] [-RamGb] [-Label] [-TimeoutMs] [-QuietOk] [-NoQueue]` ->
  `granted, id, until, waitSec`, or a refusal as in JS.
  - `-WaitSec n` (not for `ownOrder` kinds): a busy system puts the ask in the hub's waiting line, and the call
    waits there for up to n seconds. Giving up leaves the line.
  - `-NoWait`: when the hub must first stop a lower app's work, return at once with `waitSec`. Start the work
    after that many seconds. For a window that must not sleep.
  - `-OnlyIfFree`: never take the system over from another app. Background kinds always ask so.
  - `-Label` (1 to 40 characters): who runs it. The hub shows it after the job.
  - `-TimeoutMs` (200 to 5000, default 5000): how long the ask may take.
  - `-QuietOk` and `-NoQueue` matter only for `ownOrder` kinds.
- `Update-HubClaim -Id [-Progress]` -> `ok, stop, until, why?, lost?, permanent?`. When the hub forgot the grant,
  it waits up to 6.5 s for the keeper to ask again and follows the new id.
- `Remove-HubClaim -Id` -> `ok, reason?`. A release that got no answer is remembered for 10 s: the next releases
  in that time answer `hub not answering` at once, without a call. Their keepers still say done.
- **The keeper.** A PowerShell caller does not stay running, so each grant starts `keep.js` hidden. It checks in
  with the hub every 5 s until the lease end in `<keep folder>\<id>.json` (`Update-HubClaim` moves it,
  `Remove-HubClaim` deletes it), then says done. Its own `<id>.hub.json` says which id the hub has now and whether
  the hub said stop.
- `Register-HubApp -App [-About] [-Kinds @(@{kind; background; ownOrder})] [-Machines] [-Services]`,
  `Update-HubApps` (one fresh look at the hub's registrations), `Get-HubAddress -Target <system> [-From pc]`.
- The day limit: `Get-HubSetting`, `Get-HubSpend`, `Set-HubSetting -ApiDayMaxUsd -By`.
- `Set-HubPin -Machine -App -By [-Minutes 480]` reserves a system for an app at the hub, and
  `Remove-HubPin -Machine -App` ends that reservation. Reservations are the owner's control: use these only when
  the owner asks. `Request-HubStop` and `Remove-HubStop` make no call: the first answers
  `Stop is in the GPU control hub window`.
- **The quick calls** (`Get-HubAddress`, `Get-HubSetting`, `Get-HubSpend`, and `Get-HubHelperStateQuick` at
  an own-order helper) are for a window's timer tick. They probe the port first (300 ms). For
  10 s after an address failed to answer they say "down" at once, so a tick never stalls. `Get-HubSetting` then
  reads the settings file.

## For scripts: wait, hold, hand back (`seat.js`)

**Command line:** any command under a turn. The kind must be registered first, else the seat exits 2 (`no app has
registered "bravo-render"`). A script of an app that is registered uses that app's kinds. A new tool registers itself
once, as an app of its own:

```
node -e "require('C:/hub/client.js').register({app:'Bravo',about:'renders',machines:['192-0-2-10'],kinds:[{kind:'bravo-render'}]}).then(console.log)"
```

It prints `{ ok: true, rank: 4 }`. Then:

```
node C:\hub\seat.js --machine 192-0-2-10 --level bravo-render --what "render tests"
    [--lease 180] [--max-wait-min 600] [--by "name"] [--unit <service>]... [--uses gpu|cpu|all] [--vram-gb n]
    [--ram-gb n] [--stop-grace-sec 300] [--quiet-ok] -- <command> [args...]
```

- It waits as `take` does (below), then runs the command with stdin and stderr inherited and stdout echoed line by
  line. `--machine 192-0-2-10,192-0-2-20` takes whichever is free first.
- `--by` defaults to `<command name> (seat.js pid <n>)`. **A `--by` you pass must be unique per run**: an own-order
  helper counts the same `by` as the same asker. `--quiet-ok` matters only for `ownOrder` kinds.
- The command gets env `HUB_CLAIM_ID`, `HUB_MACHINE` (the system it was given) and `HUB_STOP_FILE` (a path in the
  temp folder). On `at-next-save` the seat writes that file (content: the reason): finish the current job and stop.
  A command that ignores it for `--stop-grace-sec` is killed. On `now` the seat kills the command's whole process
  tree.
- stdout lines the seat reads (and still echoes): `HUB-PROGRESS: <text>` becomes the progress. `HUB-ETA: <seconds>`
  (0 clears) and `HUB-NEXT: <JSON array of {"detail", "sec"}>` (`[]` clears) go to the hub with the next renewal.
  `HUB-UNITS: <names>` names systemd units the command started.
- `--unit <service>` (repeatable, not on `pc`): a systemd user service the command starts on that system. It goes
  into the turn's stop recipe, so the hub counts it as this turn's and may stop it. On `pc` the recipe is the
  command's pid.
- **ssh commands.** When the command is `ssh [options] <host> <remote command>`, the seat runs the remote command
  in its own session and process group (`setsid -w`) and reads the group id from a marker line on stderr (not
  passed on). On a system other than `pc` the group id goes into the stop recipe. The seat adds
  `ServerAliveInterval=15` and `ServerAliveCountMax=3` unless the options set them. To end the command it runs
  `ssh <same options> <host> kill -TERM -<pgid>` (and stops the turn's units), waits up to 10 s, then
  `kill -KILL`, then kills the local tree. Each remote kill has `BatchMode=yes`, `ConnectTimeout=10` and a 15 s
  limit. Before the marker is seen, or with no remote command, only the local tree is killed.
- **Exit codes:** the command's own; `3` gave up waiting; `75` stopped by the hub (`now`, or the stop grace ran
  out); `130` Ctrl+C; `2` bad command line or a refusal for good; `127` the command could not be started (not
  found, or a script handed over without its shell). The turn is handed back in every case. A command that itself
  exits 3 or 75 looks the same as the seat's own codes.
- `.ps1`, `.cmd` and `.bat` cannot be the command itself: Node does not start them without a shell. The seat hands
  the turn back and exits 127 (`seat: cannot run <file>: ... Wrap a script: ...`). Wrap them:
  `-- pwsh -NoProfile -File <script>.ps1 args` or `-- cmd /c <script>.cmd args`.

**JS** (in an ES module: `createRequire(import.meta.url)`):

```js
const { Seat } = require('C:/hub/seat.js');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const seat = new Seat({ machine: 'pc', by: 'my script', what: 'render tests', level: 'bravo-render' });
if (await seat.take({ maxWaitMs: 3600e3 })) {
    try {
        const job = spawn('render-tool', ['scene 7'], { stdio: 'inherit' });
        seat.setStopRecipe({ pids: [job.pid] });    // what the hub may end; on another system { units: ['bravo-render.service'] }
        seat.onStop(() => job.kill());              // a stop came: end it yourself, within about 10 s
        await once(job, 'close');                   // another job? first: if (await seat.mayStartJob()) stop here
    } finally { await seat.release(); }
}
```

- `take({maxWaitMs, pollMs, signal})` -> `true` (held) or `false` (gave up). `maxWaitMs: 0` is one try. `pollMs` is
  30 s at most.
- `seat.progress(text)`, `seat.eta(sec)`, `seat.next(list)`, `seat.setStopRecipe({pids, units})`.
- `seat.stop` (`null`, `'at-next-save'` or `'now'`), `seat.stopWhy`, `seat.onStop(fn)` (called on `'now'`).
- `await seat.mayStartJob()` renews now: `''` means go on, any other text is the reason to stop.
- `await seat.release()`. `Seat.resume({id, until, ...})` holds a turn that another process of the same tool took.
- Options: `leaseSec`, `quietOk`, `own`, `anyOf`, `uses`, `vramGb`, `ramGb`, `log`, `startHub`. There is no
  `stop` option in JS: call `setStopRecipe` once the program runs.

**Python:**

```python
import sys; sys.path.insert(0, r'C:\hub'); import hub_client
with hub_client.Seat('192-0-2-10', 'my script', 'render tests', 'bravo-render', max_wait=3600,
                     stop={'units': ['bravo-render.service']}) as seat:    # what the hub may end
    seat.on_stop(lambda stop, why: end_my_service())    # a stop came: end it yourself, within about 10 s
    ...   # seat.progress('step 2'); seat.may_start_job() -> '' or the reason; seat.stop; seat.stop_why
```

The `with` raises `TimeoutError` when the seat gave up. Also `take(max_wait, poll)`, `on_stop(fn)`,
`set_stop_recipe({'pids', 'units'})`, `release()`, and `stop=` in the constructor (a recipe sent with every ask).

What a seat does for you:

- **Waiting.** A JS seat waits in the hub's waiting line and logs its place. A take that gives up (its max wait,
  its signal) leaves the line at once. A Python seat, and a JS seat for an `ownOrder` kind or after a refusal the
  hub does not queue, wait by asking again: after 30 s, or after `pollMs` / `poll` if that is shorter. After
  `hub down` a JS seat tries again after 1, 2, 4 ... s. `take` returns `false` at once when the refusal is for
  good; the reason is in `seat.refusal`.
- **Renewing.** Every third of the lease, kept between 5 and 10 s. An early sign of a stop (see "An app's
  own-order helper") brings the next renewal forward. The renewal's answer decides.
- **Nothing answers.** The seat keeps going until the turn's `until`, then `stop = 'now'` (`stopWhy`: "hub down
  past the claim's until"). A lost turn is `'now'` too (`claim lost`). An `onStop` registered after the stop came
  is called at once.

Limits: in Node the renewals run on the event loop, so never block it for minutes (a long `execFileSync`). Use the
command line, or Python (it renews from a thread). A seat process that is killed hard cannot end its command: the
command keeps running, and nobody checks its turn in any more.

## An app's own-order helper

The hub orders apps by rank. It does not order the parts of one app. An app whose parts have an order among
themselves (its live work before its own background jobs, say) may run a small helper of its own for that, on
this PC. The clients know one helper address: `CONTROL_HUB_STATUS_URL`, default `http://127.0.0.1:8072`.

A kind takes part only when its app registered it with `ownOrder: true` (`{ kind: 'alpha-own', ownOrder: true }`). For
such a kind the clients do this:

- **Before the ask.** They ask the helper first: `POST /precheck {machine, by, what, level, leaseSec, quietOk,
  queue?, ...own}`. The answer `200 {ok: true, ticket}` means: go on and ask the hub. Any other answer is the
  refusal the caller gets: its `reason`, and `holder`, `waiterId`, `first`, `pin` and `stop` when the helper sends
  them. In JS and Python a 400 adds `permanent: true`. No answer is `hub down`, and the hub is not asked.
  PowerShell has no `own`.
- **After the grant.** They tell the helper which grant the ticket became: `POST /note {id, ticket, quietOk}`.
  Without a ticket the note carries the asker's `by`, `what`, `level`, flags and `own` fields. When the hub refused after a
  passed precheck, they give the ticket back: `POST /note {ticket, drop: true}`.
- **Stop advice.** After a good check-in, `renew` reads the helper's `GET /state` and returns
  `advice[<grant id>]` as `stop` (`'now'` or `'at-next-save'`) and `why`. A stop from the hub itself comes first
  and is always `'now'`.
- **After a hub restart.** The keeper asks the hub again and tells the helper which grant the new one replaces
  (`replaces: <old id>`).
- **Release.** They tell the helper that the grant is done: `POST /note {id, done: true}`.
- **Waiting.** These kinds never stand in the hub's waiting line (`wait` is left out): their line is the helper's.
  A refused precheck leaves a waiter at the helper unless the claim said `queue: false` (`-NoQueue`). The refusal
  names it (`waiterId`), and `unwant(waiterId)` ends it. A seat does that itself when it gives up.

**A kind registered without `ownOrder` never reaches the helper.** Its app deals with the hub alone: no note, no look, and
a hub that is down never makes its seat start the helper. Its seat looks twice a second (Python: once) whether the hub said
stop at the claim's own check-ins (every 5 s), and renews at once.

More about own-order kinds:

- The clients send the helper the turn's lease end after the grant and after every renewal
  (`POST /note {id, until, leaseSec}`), and the progress text (`{id, progress}`).
- A turn this process has no keeper for (another process claimed it) is renewed and released like an `ownOrder`
  one, because its kind is not known here.
- **A seat of such a kind watches the helper's `/state`** while it holds: JS twice a second through the shared `state-cache.js`
  (so at most one `GET /state` per 2 s per process), Python at most every 2 s. A stop of its turn or a reservation
  of its system for another app shown there, stop advice for its grant, or (JS) an asker listed there at level 90
  or more and above its own level makes it renew at once, at most once per 5 s. The renewal's answer still
  decides: the look only brings it forward. A JS seat that waits by asking again asks at once when `/state` shows
  the system without the holder the refusal named.
- **The level table.** Level numbers come with the helper's `GET /state` answer: `pinApps`, a list of
  `{app: <kind>, name, level}`. The clients read no file of the helper for it. A seat whose kind has no number there
  never renews early for an asker in the list, and it hears no stop meant for its whole kind: only the stop advice for
  its own grant. A reservation is the seat's own when its `kinds` list the seat's kind, or when the kind is registered
  to the reserved app (`hubApp`). The exact rules are in `seat.js`, above `levelNumber`.
- **Starting it** is the app's own business: the clients know no place for it and start nothing. An app may give its seats a
  way: `new Seat({ ..., startHub: fn })`, in Python `start_hub=fn`. A waiting seat of an own-order kind that hears
  `hub down` calls it only when nothing listens at the helper's address (the connection is refused: a slow or busy helper
  never gets a second copy), and at most once a minute per process. Without it the seat waits until the helper answers.
  `seat.js` has `_hubStartAllowed()` for such a function: `false` under `node --test` and for a test's address. A seat never
  starts the hub.
- The app key is never sent to the helper.

**What such a helper must answer.** `test\helper-contract.js` is the full list, as test cases: every status code, field
and reason the clients rely on. The stand-in in `test\` passes it in every run of the tests, and a helper's own tests
can run it too (the head of the file shows how). In short, the helper listens on this PC only, takes JSON, and answers:

- `GET /health`: `{ok: true}`.
- `POST /precheck`: `200 {ok: true, ticket}`, or `200 {ok: false, reason, holder, ...}` when the ask must wait. A bad
  ask gets `400 {error}`. The ticket keeps every other asker off that system for 15 s, or until it is dropped.
- `POST /note`: `{ok: true}`, also for a turn it does not know. `DELETE /want/<id>`: `204`.
- `GET /state`: at least `machines` (each with `holder`, `waiting`, `implicit` and `pin`), `advice`, `pins`, `stops`
  and `pinApps`.

**Two calls for such a helper.** None of them throws. When the helper does not answer they say `hub down` or `null`.

| | JavaScript | Python | PowerShell |
|---|---|---|---|
| ends the waiter a refused claim named | `unwant(waiterId)` | `unwant(waiter_id)` | `Remove-HubWant -Id` |
| the helper's own `/state` | `helperState()` | `helper_state()` | `Get-HubHelperState`, `Get-HubHelperStateQuick` |

Everything else a helper offers its own app (other routes, switches, lists) is that app's own business: the app's programs
ask it themselves, and the hub's clients have no call for it.

**The state cache.** `helperState()` reads the helper's `/state`, not the hub's. Anything that reads it on a timer uses
`require('C:/hub/state-cache.js').shared` and never calls `helperState()` on every tick of a loop:

- `shared.now()` is synchronous. It gives the last answer if that is under 15 s old, else `null`. It starts a
  refresh when the answer is over 2 s old.
- `await shared.get()` gives an answer under 2 s old at once. Else it asks and waits at most 300 ms, then gives
  the last answer if that is under 15 s old, else `null`.
- One request runs at a time. `null` means the helper is down, slow or not asked yet.

In PowerShell, `Get-HubHelperStateQuick [-MaxAgeSec 2] [-Fresh]` gives an answer under `-MaxAgeSec` old again without a
call. `-Fresh` skips that and the 10 s "down" memory.

The hub's own state is `GET http://127.0.0.1:8070/state`. No client call wraps it.

## Places and settings

**`places.json`** beside the code says where a PC keeps the few things the clients share with other programs.
It is that PC's settings file, not part of the repository. It names no app's folder: what an app needs of its own, the app brings itself. `places.example.json` shows its
keys:

| Key | Names | Read by |
|---|---|---|
| `settingsFile` | the hub's settings file. The clients read the day limit from it when the hub gives no usable answer. They never write it: the hub is its only writer. | JS, Python, PowerShell |
| `spendRecord` | the spending record of all paid API use ([API.md](API.md#the-spending-record)), which `spendFile()` answers with. | JS |
| `keepDir` | the keep folder: the keep files of PowerShell callers and `keep.js` | `keep.js`, PowerShell |
| `node` | the Node program PowerShell starts `keep.js` with | PowerShell |

- The file is read at every ask, so a program that runs follows a place that moved.
- A key that is missing, or a file that cannot be read: `settingsFile`, `spendRecord` and `keepDir` are then
  `data\api-limit.json`, `data\api-spend.json` and `data\keep` in the hub's folder, and `node` is the one on the PATH.
  Only `spendFile()` tells the two apart: it throws when the file is there but can't be read.
- **When one of these moves, change `places.json`.** For the settings file and the spending record also change the hub's
  `hub-config.json` (`apiLimitFile`, `apiLedgerFile`): both must name the same files. All four left out is simplest:
  both files are then in the hub's data folder.
- To check that all of them exist (each line starts with `true` or `false`):

  ```
  node -e "const p=require('C:/hub/places.json');for(const k in p)console.log(require('fs').existsSync(p[k]),k,p[k])"
  ```

**Environment** (`hub-env.js`; the same names in Python and PowerShell):

| Name | Means | Default |
|---|---|---|
| `CONTROL_HUB_URL` | the hub's address | `http://127.0.0.1:8070` |
| `CONTROL_HUB_STATUS_URL` | the address of an app's own-order helper | `http://127.0.0.1:8072` |
| `CONTROL_HUB_KEY`, `CONTROL_HUB_KEY_FILE`, `CONTROL_HUB_DATA` | the app key, a file that holds it, the hub's data folder | see "The app key" |
| `CONTROL_HUB_SETTINGS_FILE` | the file for the hub-down read of the day limit (tests) | `places.json` `settingsFile` |
| `CONTROL_HUB_SPEND_FILE` | the file `spendFile()` answers with (tests) | `places.json` `spendRecord` |
| `CONTROL_HUB_KEEP_DIR` | the keep folder | `places.json` `keepDir` |
| `CONTROL_HUB_KEEP_CHECKIN_MS`, `CONTROL_HUB_KEEP_DONE_RETRY_MS` | the keeper's check-in gap and its pause between two tries of a done (tests) | 5000, 1000 |
| `CONTROL_HUB_NODE_EXE` | the Node program PowerShell starts `keep.js` with | `places.json` `node`, else `node.exe` on the PATH |

**Test safety.** A test that forgot its stand-in must never take a system on the real hub.

- Under `node --test` (`NODE_TEST_CONTEXT`) with no address set, the JS clients use a dead address
  (`http://127.0.0.1:1`) for the hub and for the helper. A `Seat` starts nothing, the app key comes only from
  `CONTROL_HUB_KEY` or `CONTROL_HUB_KEY_FILE`, and the hub-down settings read uses a file that does not exist.
  `spendFile()` answers with a file no program can make.
- Python and PowerShell have another guard: with `CONTROL_HUB_URL` set to another address and no
  `CONTROL_HUB_STATUS_URL`, the helper's address is a dead one.

## Tests

Run them from Git Bash, in this folder (one test needs its `sh`):

```
cd /c/hub
node --test --test-timeout=60000 --test-reporter=tap test/*.test.js
python -m unittest discover -s test -p "test_*.py"
pwsh -NoProfile -File test/Hub.tests.ps1
```

- **Name the test files, as above.** A bare `node --test` never ends: `fake-hub.js`, `stand-ins.js` and
  `slow-want-hub.js` in `test\` are servers.
- **The tests need no hub, no helper and no app's folder.** They talk to the stand-ins in `test\`, on random ports. No
  test may reach the real addresses (ports 8070 and 8072).
- **The names** in the tests are the made-up ones of `test\made-up.js`: apps, job kinds, ranks and systems.

**Try your own script on the stand-ins.** The starter also runs as a program. It prints the two ports and ends when
its input closes (Ctrl+C in a terminal):

```
$ node C:/hub/test/stand-ins.js
PORT 50123 HUB 50122
```

Set `CONTROL_HUB_URL` to the port after `HUB` (`http://127.0.0.1:50122`) and `CONTROL_HUB_STATUS_URL` to the one
after `PORT` (`http://127.0.0.1:50123`), then start your script. Its claims go to the stand-ins and touch no real
system. They know the made-up apps and systems. Your own app registers itself there first, as it does at the real hub.

- For a PowerShell script also set `CONTROL_HUB_KEEP_DIR` to an empty folder of your own. Its claims write their keep
  files there, not into this PC's real keep folder.
- For a script that reads the day limit also set `CONTROL_HUB_SETTINGS_FILE` to a file of your own.
- **Try a stop**, the case most scripts get wrong: `POST /_test/stop {"id": "<the grant's id>"}` at the hub's port
  (`GET /_test/grants` shows the ids). Your script must end its work and release within 20 s.

A test in JavaScript starts them with `useStandIns(t)`. The heads of `stand-ins.js`, `fake-hub.js` and
`fake-helper.js` list every way to script an answer and to read what was sent.

**No real names.** `test\names.test.js` looks at every file git tracks here, at every new one it does not ignore, and at
their names. It fails for a private word, for any address that is no example address (with dots or with dashes; loopback
is fine), and for a system's key written as an address with dots. It also fails for a git repository inside this folder,
because git lists nothing in it: ignore it, or move it out.

The private words are in no tracked file. They are a list, one regex per line, `#` for a comment: the file that
`HUB_PRIVATE_WORDS` names (it must exist), else `.private-words.txt` in the hub's folder (git ignores it). The check says which one it read. Without a list that one check is skipped and says where it looked. When an ordinary word
fails, make the pattern in the list narrower: do not add an exception to the test. The few exceptions are in the test,
each with its reason.
