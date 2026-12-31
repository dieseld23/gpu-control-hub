# GPU control hub API

Base address: `http://127.0.0.1:8070` (the port is `hub-config.json` `port` or `--port`). JSON in, JSON out.

- Only programs on this PC can call it: the hub listens on 127.0.0.1 and answers `403` (empty) to requests that carry an
  `Origin` header (browser pages) or any host name but `127.0.0.1` / `localhost`.
- Every call except `GET` needs the app key in the `X-Hub-Key` header. The key is in `app-key.txt` in the data folder
  (Settings → Copy app key). Without it the answer is `401` (unless `requireAppKey` is `false`).
- Machines are named by their key: `pc` for this PC, and the key you gave each Linux system in Settings.
- App names are matched without regard to case. An app the hub hasn't seen yet joins the bottom of the ranking.

## Register: `POST /register`

Tell the hub who you are. Call it once at start (again any time: a registration replaces the last).

```json
{ "app": "Echo", "about": "makes pictures", "machines": ["pc", "192-0-2-10"],
  "kinds": [ { "kind": "echo-bg", "background": true } ],
  "services": [ { "machine": "192-0-2-10", "unit": "echo-server.service" } ] }
```

- `kinds` (optional): job kinds your helpers ask with; `background: true` jobs ask "only if free".
- `services` (optional): systemd user units your app keeps running on a machine, so the hub shows them as yours.

Answer: `{ "ok": true, "rank": 3 }` or `{ "ok": false, "why": "..." }`.

## Ask for a machine: `POST /ask`

```json
{ "app": "Echo", "machine": "pc", "detail": "picture 3 of 10",
  "stop": { "pids": [4242], "units": [] }, "onlyIfFree": false }
```

- `stop`: what the hub stops if your turn must end and you don't stop yourself — process ids on this PC, or systemd
  `--user` units on a Linux machine (at most 20 pids and 10 units). Protected programs (the hub itself, system
  processes) are refused.
- `onlyIfFree: true`: take the machine only if no other app has it; any other app may then take it over whatever its
  rank (you get the usual 20 s to stop).
- Optional, what you can say about the job (see [Reporting progress](#reporting-progress)): `progress`, `etaSec`, `next`.
- Optional, `by`: who of the app runs it, at most 40 characters - a session or tool name ("lab session", "nightly runner"). The card and
  the log show it after the job, "scene build (lab session)", and other apps' busy answers after the app, so tests and
  jobs are told apart. Each thing is said once: the app's name, its job kind and the machine in `by` or `detail` are left out
  where the card or the line says them already. `GET /state` keeps both texts as they were sent.
- Optional, which part of the machine you use (see [Using only the GPU or the CPU](#using-only-the-gpu-or-the-cpu)):
  `uses`, `vramGb`, `ramGb`.
- Optional, `wait: true`: when the machine is busy, join its waiting line instead of being refused (see
  [The waiting line](#the-waiting-line)).
- Optional, `anyOf: ["192-0-2-10", "192-0-2-20"]` instead of `machine`: whichever of these is free first (with `wait`: whichever frees
  first); each one's stop recipe in `stops` by key (`stop` is not used for several machines: pids belong to one). The
  answer's `machine` names the one granted. Not with `machines`.

Answers (fields that don't apply are `null`):

- Granted: `{ "ok": true, "id": "g-…", "waitSec": 0, "checkInSec": 10, "liveWait": true }` — check in every `checkInSec`
  seconds with this id, from now on. When `waitSec` is above 0, a lower-ranked app is being stopped for you and `waitSec`
  is the hub's estimate (the 20 s that app has to wrap up, plus the stop): `POST /wait` with the id answers the moment
  your work may start - sooner when the old holder says done early, later when its stop is slow (see
  [The waiting line](#the-waiting-line)). A hub whose answer has no `liveWait`: start after `waitSec` seconds.
- Busy: `{ "ok": false, "busy": "Bravo", "why": "busy - Bravo has it" }` — a higher-ranked (or equal) app has it.
  When Bravo reported its job, the answer also has `holderDoneBy` (when Bravo said it would be done), `holderNext` (how
  many jobs it queued) and `holderNextSec` (their total time, when it gave one for each), and `why` says it in words:
  `"busy - Bravo has it (done about 17:20 as it says; then 2 more queued, about 30 min)"`.
- Busy after a failed stop: `{ "ok": false, "busy": "Bravo", "why": "busy - Bravo's programs didn't stop (...); the hub tries again every minute" }` — whatever the ranks: the programs may still hold the graphics card. The machine is free again once the stop works or the user presses "Let go" on its card.
- Reserved: `{ "ok": false, "reservedBy": "Bravo", "until": "…", "why": "…" }`.
- Waiting (asked with `wait`): `{ "ok": false, "waiting": true, "id": "g-…", "place": 1, "why": "waiting - Bravo has it; first in line" }`.
- When others wait for the machine, a busy answer says so: `"busy - Bravo has it; 2 waiting"`; an app ranked below one
  that waits hears `"busy - Zulu is next"`, even when the machine would fit it now.

A higher-ranked app takes a machine over: the holder's check-ins start answering `stop`, and after a 20 s grace the
hub stops the holder's programs itself.

**Several machines at once** (say one model split across two machines): send `machines` instead of `machine`, and
each one's stop recipe in `stops` by key:

```json
{ "app": "Echo", "machines": ["192-0-2-10", "192-0-2-20"], "detail": "split model",
  "stops": { "192-0-2-10": { "pids": [], "units": ["split.service"] }, "192-0-2-20": { "pids": [], "units": ["split.service"] } } }
```

All are granted under one `id`, or none is and nothing changes (the refusal names the machine: `"192-0-2-20: busy - Bravo
has it"`). `waitSec` is the longest of the parts. Check in and say done with that one id. When any part must stop
(taken over, Game mode, your Stop), every part stops with it.

## Check in: `POST /checkin`

`{ "id": "g-…" }` (optionally with a new `stop` if your programs changed). Answer:
`{ "ok": true, "stop": false, "askAgain": false }`.

- `stop: true` — finish up now and call `/done`; the hub stops your programs after the grace period otherwise.
- `askAgain: true` (or `ok: false`) — the hub doesn't know this turn any more (it was ended or the hub restarted): ask again.
- A turn for several machines checks in with its group id: every part is renewed, and `stop` is true when any part is
  stopping. A group check-in keeps each part's stop recipe: a new `stop` sent with the group id is not taken (the answer's
  `why` says so) - check in a part's own id to change its programs.

A turn with no check-in for 90 s is ended.

## Reporting progress

Optional fields on `/ask` and `/checkin` (with a group id: every part). Send only what you know; a field you leave out
stays as it was. The machine card and `/state` show them, and an app refused as busy gets them in its answer.

```json
{ "id": "g-…", "progress": "frame 40/120", "etaSec": 1200,
  "next": [ { "detail": "render", "sec": 900 }, { "detail": "upscale" } ] }
```

- `progress`: short text, at most 80 characters. `""` clears it.
- `etaSec`: seconds until this job is done, from now (0 to 604800). The hub keeps the clock time. `0` clears it.
- `next`: up to 5 jobs you will run next on this machine, in order; `detail` 1 to 80 characters, `sec` only if you know
  it. `[]` clears it.
- Out of limits: 400.

The hub shows only what you report. It never estimates a time itself; a reported time that has passed shows as
"was due HH:mm". Reported jobs are information, not a reservation: ranks, reservations and take-overs are unchanged.
`/state` lists each turn with `progress`, `doneBy` and `next`.

## Using only the GPU or the CPU

A job that needs only the graphics card, or only the processor, can say so and share the machine with a job on the
other part:

```json
{ "app": "Echo", "machine": "192-0-2-10", "detail": "scene build", "uses": "cpu", "ramGb": 20 }
{ "app": "Zulu", "machine": "192-0-2-10", "detail": "voice", "uses": "gpu", "vramGb": 13, "ramGb": 6 }
```

- `uses`: `"gpu"`, `"cpu"` or `"all"` (left out: `"all"`, the whole machine, as before).
- `vramGb`, `ramGb`: the most the job will use, 0 to 1024. A `gpu` job must state both, a `cpu` job `ramGb`; without
  them the job takes the whole machine (the hub never guesses).
- Two jobs share a machine only on different parts and only when the stated memory fits by the hub's latest reading of
  that machine: RAM total - max(RAM in use now, the other jobs' stated RAM) - 2 GB, and for a GPU job VRAM the same way
  (0.5 GB kept free). No fresh reading (the machine can't be reached): no sharing.
- On a machine without turns, a stated `ramGb` must fit too: RAM total - RAM in use now - 2 GB. The user's own programs count;
  what your own programs hold already does not (those of your stop recipe with all they started, and those of your earlier
  turns). Else it is refused, `"busy - not enough free RAM on 192-0-2-10 (12 GB free, 20 GB asked; in use by browser (9.5
  GB))"`, with no app in `busy`. With `"wait": true` it waits in the line until there is enough, and holds back no other app
  meanwhile. State `ramGb` for a job that needs much: without it the hub can't know, and gives the turn.
- Doesn't fit: a lower-ranked ask is refused, `"busy - not enough free RAM on 192-0-2-10 (1 GB free, 8 GB asked; Echo has the
  CPU)"`; a higher-ranked one (or the app the machine is reserved for) takes over lower-ranked jobs on the other part until
  it fits, with the usual 20 s grace.
- On the same part, everything is as before: one holder, ranks, take-overs, only-if-free.
- `/state` lists each turn with `uses`, `sharesPart` (what the hub treats it as), `vramGb` and `ramGb`; the machine card
  shows "192-0-2-10 - GPU: Zulu · CPU: Echo".

## The waiting line

An ask with `"wait": true` that would be refused as busy, reserved by another app, held by a stop that failed, or short
of memory joins the machine's waiting line (PC Game mode and other refusals are not queued). The line is ordered by rank,
then by who asked first; an `anyOf` ask stands in each of its machines' lines. When a turn ends (done, missed
check-ins, a stop, Let go, a reservation running out, memory freed) the hub grants every waiter that now fits, in that
order, within a second - under the id the waiter got. A waiter is not given a machine part its own app still holds: one
app's waiting asks run one after another.

- `POST /wait` `{ "id": "g-…" }` holds the request open up to 25 s. Still waiting: `{ "ok": true, "waiting": true,
  "place": 1, "why": "…" }` (ask `/wait` again). Turn started: `{ "ok": true, "waiting": false, "machine": "192-0-2-10",
  "waitSec": 0, "checkInSec": 10 }` - from now on it is a turn: check in every `checkInSec` seconds. `waitSec` above 0: the
  turn has started but the app it took over from is still being stopped - `/wait` stays open for that too (also for a
  turn granted at once by `/ask`, or the group id of several machines) and answers `waitSec: 0` the moment the work may
  start, or the time left after 25 s (ask `/wait` again). A `why` with `waitSec: 0` says a stop failed: the old
  programs may still be on the card. `"stop": true` (with `why`): the turn was itself stopped while it waited to start
  (taken over, or the user's Stop) - said at once, never held; don't start, say done. Unknown id: `{ "ok": false, "askAgain": true }`.
- A check-in for a turn says which machine it is and when to start: `{ "ok": true, "machine": "192-0-2-10", "waitSec": 0, … }`
  (an app that checks in instead of calling `/wait` learns its turn this way).
- Each `/wait` counts as a check-in for the waiter. `POST /checkin` with a waiting id answers at once with
  `waiting: true` and `place`, and takes `progress`/`next`. 90 s with neither: the waiter drops out.
- `POST /done` with a waiting id leaves the line.
- At most 5 waiters per app (`"too many waiting (5) - leave the line with /done first"`). An all-at-once ask (`machines`)
  can't wait (400). The line is kept over a hub restart.
- `/state` lists each machine's line in order: `waiting: [{ id, app, by, detail, since, place, anyOf, progress, next }]`
  (`anyOf`: the other machines that waiter could take).

## Done: `POST /done`

`{ "id": "g-…" }` → `{ "ok": true }` (a waiting id: leaves the line).

## Reserve: `POST /reserve`, `DELETE /reserve/{machine}?app=Echo`

`{ "app": "Echo", "machine": "192-0-2-10", "minutes": 30 }` keeps a machine for your app: others are refused, and your app
takes it over whatever its rank. `minutes` is 1 to 480. Answer `{ "ok": true, "until": "…" }`.

## Read only

- `GET /guide` — the guide for apps ([APPS.md](APPS.md)) as text/markdown.
- `GET /state` — everything the window shows: machines (GPU, load, power, holder, programs), turns, apps, reservations.
  This PC's `reading` also has `cpuBusy` (`name`, `pct`: what keeps the processor at 80% or more, measured over at least 30 s;
  else empty) and `ramTop` (`name`, `gb`: the programs using the most memory). They need no turn; other machines have none.
- `GET /apps` — registered apps in rank order, with their kinds, machines and services.
- `GET /systems` — the Linux systems set up in Settings, each with `address` (the one to use from this PC now) and
  `via` (its label), its `networks` (label, address, and the last check: `up`, `ms`), and the `cableLinks` (two ends,
  each with its address, `backupOnly`, `up`, `ms`).

## Which address to use: `GET /address?target=192-0-2-10&from=pc`

`{ "ok": true, "address": "198.51.100.2", "via": "Cable" }`. `from` is `pc` (this PC, the default) or another
system's key. From this PC you get the route the hub is using (a cable first, then the network addresses in order);
between two systems, their cable while it's up, else the target's working network address. Ask again before each new
connection: the answer changes when a cable goes down or comes back. `ssh <key>` follows the same route by itself.

## Systems: `POST /systems`, `POST /systems/remove`

Add or change a system: `{ "key": "192-0-2-10", "name": "192.0.2.10", "user": "me", "isNew": true, "networks": [{ "label":
"Ethernet", "address": "192.0.2.10" }, { "label": "Wi-Fi", "address": "192.0.2.11" }] }` (1 to 4, best first; the
older `"address": "192.0.2.10"` alone still works; on a system with several network addresses it keeps the others - a
listed address moves to the front, any other replaces the first). Remove: `{ "key": "192-0-2-10" }`. Usually done in Settings instead.

## Cable links: `POST /cablelinks`, `POST /cablelinks/remove`

Add: `{ "label": "Cable", "a": "pc", "addressA": "198.51.100.1", "b": "192-0-2-10", "addressB": "198.51.100.2", "isNew": true,
"backupOnly": false }`; change: the same with its `id` and `"isNew": false`; remove: `{ "id": "…" }`. One link per pair
of machines; an end's address can't be one of its network addresses. Usually done in Settings instead.

## API budget

Always available; `apiPage: true` in `hub-config.json` also shows it as a page in the window.

- `GET /api` — today's limit, spent, left and holds.
- `POST /api/hold` `{ "app": "Echo", "usd": 0.5, "what": "a long job", "ttlSec": 600 }` → `{ "ok": true, "id": "…", "leftUsd": …, "until": "…" }`
  or `{ "ok": false, "why": "…" }` when the day's limit would be passed.
- `DELETE /api/hold/{id}` — let a hold go.
- `POST /api/spend` `{ "app": "Echo", "usd": 0.12, "what": "model name", "id": "hold id (optional)" }` — record spending. With the id of a hold, the spending settles that hold (it stops counting as held); the same id again replaces the earlier record.
- `POST /api/limit` `{ "usd": 10, "by": "who" }` — change the day limit.

The money day runs 23:00 to 23:00 local time.

### The spending record

All paid API use on this PC is counted in one file, whichever app spends it. The hub adds what `POST /api/spend` brings. That
is all most apps need. An app that keeps more about each call (the model, the tokens) may write in the file itself. It then
keeps these rules, or money is lost from the count:

- **The place:** `spendFile()` of the hub's JavaScript client ([CLIENTS.md](CLIENTS.md)), asked at every use. By default
  `api-spend.json` in the hub's data folder.
- **The form:** `{ "days": { "2027-01-31": { "calls": [ { "id": "…", "kind": "…", "at": "<ISO time>", "costUsd": 0.12, … } ] } } }`.
  A day is the money day named by the date it starts on. `costUsd` is what counts, every call of every kind. The same `id`
  again replaces the earlier entry. Other fields are the app's own, and other apps leave them as they are.
- **One writer at a time:** create `<record>.lock` exclusively, read, change, write, delete the lock. Wait up to 3 s for
  another's lock. One older than 2 minutes was left by a program that crashed: delete it.
- **Never half a file:** write `<record>.tmp` and rename it onto the record.
- **Never over a record that can't be read** or has no `days`: make no paid call then, and leave the file as it is.
- **A missing record** is an empty one. Be sure the place is right before you believe it.
- **Set the money aside first** (`POST /api/hold`), write the call's highest possible cost before it is sent, and put the real
  cost in its place after.
- The newest 62 days are kept.
