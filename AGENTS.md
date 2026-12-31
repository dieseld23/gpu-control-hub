# AGENTS.md — for AI assistants

This file is for AI coding assistants and agents (Claude, Codex, Cursor, Copilot, local models…). It covers two jobs:

- **A. Your work uses a GPU on a machine the hub manages** — follow the rules below. This applies to scripts you write
  and run, too.
- **B. You are changing the hub's own code** — see the second half.

If `AGENTS.local.md` lies beside this file, read it too: it holds what is true only on that PC (paths, its owner's rules).

People should start with [README.md](README.md). The full API is in [docs/API.md](docs/API.md). **Apps start with
[docs/APPS.md](docs/APPS.md)** - the whole way of working, start to finish; the running hub serves it at `GET /guide`.

---

## A. Using the hub

The hub (`http://127.0.0.1:8070` by default) decides which app may use which machine's graphics card right now. Every
tool that puts work on a managed GPU goes through it, so apps don't crash each other with out-of-memory errors.

### Rules

1. **Ask before GPU work.** Loading a model, training, generating images, video or speech, benchmarks: get a turn
   first (`POST /ask`). Read-only looks don't need one (`nvidia-smi`, `GET /state`, reading logs).
2. **Check in every 10 s** (`POST /checkin`, or let a client do it; every answer says how often: `checkInSec`). After
   90 s with no check-in the hub ends your turn and may hand the machine on. Long blocking work needs the check-ins on a
   timer or thread of their own.
3. **When a check-in answers `stop: true`, stop.** Save what you can and end within about 10 s, then `POST /done`.
   A higher-ranked app or the user needs the machine: the hub ends your programs 20 s after it took the machine, and a
   `/done` before that hands it on at once. `askAgain: true` means the hub no longer knows your turn (it
   ended, or the hub restarted): ask again before going on.
4. **A refusal is an answer.** `{ "ok": false, "busy": "Bravo" }` means another app has it. Wait in the hub's line
   (rule 14) or tell the user. Never loop on `/ask`. Never work around a refusal.
5. **Say what may be stopped.** Put your own process ids and systemd user units in the ask's `stop` recipe, so the hub
   can end them if it must. Only your own.
6. **Always `POST /done`** when finished, also on errors (`finally`).
7. **Ask for the address** (`GET /address?target=<key>`) right before connecting to a Linux machine. The best route
   (cable, Ethernet, Wi-Fi) changes when a cable is plugged in or pulled.
8. **Leave the user's controls alone**: ranks, reservations, PC Game mode, Stop, Let go, the API day limit, systems
   and cable links change only when the user asks for exactly that.
9. **Never stop, kill or restart another app's programs yourself.** The hub does that, by the rules the user set.
10. **Paid AI APIs** (when the API page is on): `POST /api/hold` before a job, `POST /api/spend` with the hold's id
    after.
11. **Say how long, if you know.** Add `progress`, `etaSec` and `next` (jobs you will run next on that machine) to
    your ask and check-ins - only real numbers you have; the hub shows exactly what you send and never guesses
    ([docs/API.md](docs/API.md#reporting-progress)).
12. **Using only the GPU or only the CPU?** Say so: `uses` with `vramGb` / `ramGb` (the most you will use). Then a job on
    the other part can run next to yours when the memory fits ([docs/API.md](docs/API.md#using-only-the-gpu-or-the-cpu)).
    State real numbers; a job that goes over them can make the other one run out of memory. **Any job that needs a lot of
    RAM states `ramGb`**, also when it takes the whole machine: the hub gives the turn only when that much is free. Refused
    with "not enough free RAM"? Wait in the line or tell the user; never leave the number out to get past it.
13. **Say who you are.** Several sessions or tools may ask as one app (`app: "Echo"`): put your session's or tool's
    name in `by` on every ask ("lab session", "voice test") so the user can tell your test from other work on the cards.
14. **Wait in the line.** Ask with `"wait": true` (clients: `waitBusySec` / `wait_busy_sec` / `-WaitSec`); a busy machine
    puts you in its line, and `POST /wait` with your id answers the moment your turn starts. Keep one turn for a series of
    jobs instead of done-and-ask between them ([docs/APPS.md](docs/APPS.md#2-the-waiting-line)).

### The short way: a client

Copy one from [clients/](clients/). It registers, asks, checks in on a timer and says done:

```js
const { ControlHub } = require('./control-hub.js');        // clients/js/control-hub.js
const hub = new ControlHub({ app: 'Echo' });
await hub.register({ about: 'makes pictures', machines: ['pc'] });
await hub.withTurn('pc', 'picture 5', { pids: [process.pid] }, async signal => {
    // work; stop soon after signal.aborted is set (the hub wants the machine back)
});
```

```python
import os, control_hub                                     # clients/python/control_hub.py
hub = control_hub.ControlHub('Echo')
hub.register(about='makes pictures', machines=['pc'])
with hub.turn('pc', 'picture 5', pids=[os.getpid()]) as t:  # raises control_hub.HubSaidNo when refused
    while work_left and not t.stop.is_set():                # set when the hub wants the machine back
        step()
```

PowerShell: `Request-ControlHubTurn`, `Send-ControlHubCheckIn`, `Complete-ControlHubTurn`
(clients/powershell/ControlHub.psm1).

On the hub's own PC, scripts can load the clients of this folder by their path instead (`client.js`, `hub_client.py`,
`Hub.psm1`), and `seat.js` runs any command under a turn. They are described in [docs/CLIENTS.md](docs/CLIENTS.md).

### By hand (curl)

```
KEY=...   # the app key: app-key.txt in the hub's data folder (Settings -> Copy app key)
curl -s -X POST 127.0.0.1:8070/ask -H "X-Hub-Key: $KEY" -H "Content-Type: application/json" \
  -d '{"app":"Echo","detail":"picture 5","machine":"pc","stop":{"pids":[4242],"units":[]}}'
# -> {"ok":true,"id":"g-…","waitSec":0,"checkInSec":10,"liveWait":true}   waitSec > 0: the old holder is being stopped - POST /wait with the id answers when you may start
curl -s -X POST 127.0.0.1:8070/checkin -H "X-Hub-Key: $KEY" -H "Content-Type: application/json" -d '{"id":"g-…"}'   # every 10 s
# with what you know about the job (all optional): '{"id":"g-…","progress":"frame 40/120","etaSec":1200,"next":[{"detail":"render","sec":900}]}'
curl -s -X POST 127.0.0.1:8070/done    -H "X-Hub-Key: $KEY" -H "Content-Type: application/json" -d '{"id":"g-…"}'
curl -s 127.0.0.1:8070/state           # who has what, readings, programs on each card
```

Check the exact fields in [docs/API.md](docs/API.md) before writing a new client.

---

## B. Working on the hub's code

### Layout

| Path | What |
|---|---|
| `src/Hub.Core` | The rules, HTTP API, state, log, samplers, routes, ssh shortcut edits. No UI. |
| `src/Hub.App` | The WinUI 3 window, tray icon, machine cards, start-up (`App.xaml.cs`). |
| `tests/Hub.Core.Tests` | xUnit tests for everything in Hub.Core. |
| `clients/` | JavaScript, Python and PowerShell clients to copy into an app, each with tests against `clients/test/fake-hub.js`. |
| `client.js`, `seat.js`, `keep.js`, `hub-apps.js`, `hub-env.js`, `state-cache.js`, `hub_client.py`, `Hub.psm1` | The clients that scripts on the hub's PC load by their path. **Other programs load these files from here: keep their names, places and answers.** |
| `test/` | The tests of those clients and what they talk to: `fake-hub.js` (the hub), `fake-helper.js` (an own-order helper), `stand-ins.js` (their starter), `helper-contract.js` (what such a helper must answer). Other programs' tests load these too. |
| `docs/` | `APPS.md` (the guide for apps, served at `GET /guide`), `API.md` (every route), `CLIENTS.md` (the clients loaded by path), `SYSTEMS.md` (adding a Linux machine). |
| `tools/make-icon.ps1` | Draws `hub.ico` and the tray variants with the in-use / Game mode dot. |

### Commands

```
dotnet test Hub.slnx                     # all Hub.Core tests
dotnet build src/Hub.App                  # the window (fails with MSB3027 while a copy of it is running: close it)
node --test clients/js/
python -m unittest discover -s clients/python
powershell -File clients/powershell/ControlHub.tests.ps1
# the clients in this folder (from Git Bash; name the files: a bare "node --test" never ends):
node --test --test-timeout=60000 test/*.test.js
python -m unittest discover -s test -p "test_*.py"
pwsh -NoProfile -File test/Hub.tests.ps1
dotnet publish src/Hub.App -c Release -o out
```

### Rules for changes

- **Test first.** Every Hub.Core change comes with a test that failed before it. Run the whole suite, not just your test.
- **The hub names no app.** Apps register themselves. No real app, person or machine names in code, tests or docs: use
  made-up ones (apps Alpha, Bravo, Charlie, Delta, Echo; machines by example addresses with dashes, `192-0-2-10`; older C#
  tests say Atlas and Bolt). `PrivateWordsTests` and `test/names.test.js` check the repo against a local word list when
  one is present, and `names.test.js` also against addresses of a real network.
- **API changes** update `docs/API.md`, the clients in `clients/`, the ones in this folder and `test/fake-hub.js` in the same
  change.
- **Keep it safe:** the hub listens on 127.0.0.1 only and refuses other host names and browser pages; changes need the
  app key. Don't weaken these checks.
- **Rules live in Hub.Core, the window only shows them.** Text the user reads is built in Hub.Core where it can be
  tested (`WindowText`, `CardText`, `CardMeters`, `LogFold`).
- Line endings: LF (`.gitattributes`). Keep each file's existing style.

### Trying the window without touching a running hub

Start a second copy with its own port, data folder and ssh folder. Without `--ssh` it edits this PC's real
`~/.ssh/config` when a route changes:

```
src/Hub.App/bin/Debug/net10.0-windows10.0.19041.0/win-x64/Hub.App.exe --port 8079 --data <empty folder> --ssh <empty folder>
```

Register made-up apps against it (`POST localhost:8079/register`) to fill the Apps page. A copy started from a
non-interactive shell may start hidden in the tray; click its tray icon or show its window.

### WinUI gotchas met here

- A `TextBox` given `Text` before `AcceptsReturn = true` keeps only the first line: set `AcceptsReturn` first.
- Lists that can grow (the Log page) use an `ItemTemplate` with `x:Bind`, so only the rows on screen are built. Read
  files and fold lines on a worker thread, not the window's.
- Theme brushes come from `Application.Current.Resources[...]` on the window's thread.
