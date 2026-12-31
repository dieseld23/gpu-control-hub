# Using the GPU control hub - a guide for apps

The hub (`http://127.0.0.1:8070` by default) decides which app may use which machine right now, so apps don't crash each
other with out-of-memory errors, and it keeps a fair waiting line when a machine is busy. Every program that puts work
on a managed machine's graphics card (or a big share of its processor or memory) goes through it. This guide is the
whole way of working; [API.md](API.md) has every field. The running hub serves this guide at `GET /guide`.

Names here are made up: the app Echo, other apps Bravo and Zulu, and machines named by example addresses, `192-0-2-10` and
`192-0-2-20` (with dashes: a machine's key takes small letters, digits and dashes). `pc` is This PC.

## 1. The life of a job

1. **Register once** when your app starts: `POST /register` with what it does and which machines it uses.
2. **Ask, willing to wait**: `POST /ask` with `"wait": true`. If the machine is free you get it at once. If it is busy
   you join its waiting line and get an id.
3. **Wait for your turn**: `POST /wait` with that id. It holds the request open for up to 25 s and answers the moment
   your turn starts; else ask `/wait` again. Each `/wait` counts as a check-in for your place in line.
4. **Hold the turn**: `POST /checkin` every 10 s (the answers say how often: `checkInSec`) with the same id, with `progress`, `etaSec` and `next` when you know
   them.
5. **Obey `stop`**: when a check-in answers `"stop": true`, save what you can and end within about 10 s (the hub ends
   your programs 20 s after the machine was taken; a `/done` before that hands it on at once).
6. **Say done**: `POST /done` with the id, always - also when the job failed (`finally`), and also to leave the line if
   you stop waiting.

```
ask(wait) --granted--> work + check in every 10 s --> done
    \--waiting--> /wait ... /wait --turn starts--> work + check in --> done
```

## 2. The waiting line

- Each machine has one line. Order: the user's app ranks first, then who asked first. Nobody goes ahead of a waiting app
  ranked above them - a lower-ranked ask hears `"busy - Bravo is next"`.
- A higher-ranked app doesn't wait for a lower one: it takes the machine over (the lower one gets `stop`).
- When a turn ends (done, missed check-ins, a stop, a reservation running out), the next in line gets the machine
  within a second, under the id it was given while waiting.
- A place in line is kept only while you `/wait` or check in: 90 s of silence and you drop out.
- At most 5 waiting asks per app. The line survives a hub restart.

## 3. A series of jobs

Keep **one** turn for a run of jobs on the same machine and update `detail`, `progress` and `next` as you go. Don't say
done and ask again between them: you'd go to the back of the line and someone else may start in between. Several waiting
asks of one app for the same machine run one after another, never at the same time.

## 4. Which machine, and how much of it

- **Any of several**: `"anyOf": ["192-0-2-10", "192-0-2-20"]` instead of `machine` - you get whichever is free first (and, with
  `wait`, whichever frees first). Each machine's stop recipe goes in `stops` by key. The answer's `machine` says which.
- **All at once** (one model split across machines): `"machines": [...]` - all granted under one id, or none. This kind
  of ask can't wait in the line.
- **Only the GPU or only the CPU**: `uses` with `vramGb` / `ramGb` - the most you will really use. Then a job on the
  other part can run beside yours. If your numbers can't fit, ask for the whole machine (leave `uses` out).
- **Much memory (RAM)**: state `ramGb`, the most you will really use, on every ask that needs a lot - with or without `uses`.
  The hub gives the turn only when that much is free: the machine's RAM, less what is in use now (the user's own programs
  count), less 2 GB. Without `ramGb` it can't check, and the machine may run out of memory under your job and the user's.
  What your own programs hold already isn't held against you: name them in the stop recipe of the ask (`stop.pids`; what
  they started counts with them). With `"wait": true` you start as soon as it fits and hold up nobody meanwhile.

## 5. Every answer and what to do

| Answer | Meaning | Do |
|---|---|---|
| `ok: true`, `id`, `waitSec` | Your turn. | Check in every `checkInSec` from now. `waitSec` above 0: someone lower is being stopped - `/wait` with the id answers when your work may start (`waitSec: 0`). |
| `waiting: true`, `id`, `place` | In line. | `/wait` with the id until `waiting: false`. |
| `ok: false`, `busy` (no `waiting`) | Busy and you didn't ask to wait. | Ask again with `"wait": true`, or tell the user. Never loop on `/ask`. |
| `reservedBy` | Kept for another app (or PC Game mode). | Wait in line (a reservation ends) or tell the user; Game mode isn't queued. |
| `why` with "won't fit even if … stop" | Your part-claim can never fit. | Ask for the whole machine. |
| `why` with "not enough free RAM", no `busy` | The RAM you stated isn't free; other programs use it (named in `why`). | Wait in line (`"wait": true`) or tell the user. Don't leave `ramGb` out to get past it. With "it never has more than": it can't run there. |
| check-in `stop: true` | Someone ranked higher, or the user, needs it. | Finish within ~10 s, then `/done`. |
| `askAgain: true` | The hub doesn't know the id any more. | Ask again (with `wait`). |
| `/wait` fails (no answer) | The hub is restarting. | Try `/wait` again after a second; your place is kept. |

## 6. Do and don't

- **Every** program that uses a managed GPU, or a lot of CPU or memory, runs inside a turn and is listed in your stop
  recipe (`stop.pids`, `stop.units`). A job that needs much memory states it (`ramGb`, section 4). A program outside any turn shows on the card as "not asked", and a leftover one
  blocks other apps.
- Stop your own programs when your turn ends. Never stop, kill or restart another app's programs: the hub does that.
- `detail` says what the job is ("scene build 4"), without your app's name - the card already shows it. Put who in your
  app runs it in `by` ("lab session", "nightly runner").
- Report only real numbers (`etaSec`, `next[].sec`). The hub never guesses and shows exactly what you send.
- Don't poll `/ask` in a loop; wait in the line. Don't hold a turn while idle; say done.
- Leave the user's controls alone: ranks, reservations, Game mode, Stop, Let go, systems and cable links.
- Ask `GET /address?target=192-0-2-10` right before connecting to a machine: the best route changes.

## 7. AI sessions and agents

Run GPU work through a client (below), started in the background and willing to wait, and watch its output instead of
sitting in a loop. While it waits, look in on your own schedule (every 15 minutes is plenty) - `GET /state` shows the
lines (`machines.<key>.waiting`) and who holds what. Read this guide from the hub (`GET /guide`) before you write a new
client.

## 8. Examples

curl (the app key is `app-key.txt` in the hub's data folder):

```
curl -s -X POST 127.0.0.1:8070/ask -H "X-Hub-Key: $KEY" -H "Content-Type: application/json" \
  -d '{"app":"Echo","detail":"scene build 4","machine":"192-0-2-10","wait": true,"stop":{"pids":[],"units":["scene.service"]}}'
# -> {"ok":false,"waiting":true,"id":"5f0c…","place":1,"why":"waiting - Bravo has it; first in line","checkInSec":10}
curl -s -X POST 127.0.0.1:8070/wait -H "X-Hub-Key: $KEY" -H "Content-Type: application/json" -d '{"id":"5f0c…"}'
# -> {"ok":true,"waiting":false,"machine":"192-0-2-10","waitSec":0,"checkInSec":10}   (or still waiting after 25 s: ask /wait again)
curl -s -X POST 127.0.0.1:8070/checkin -H "X-Hub-Key: $KEY" -H "Content-Type: application/json" -d '{"id":"5f0c…","progress":"frame 40/120"}'
curl -s -X POST 127.0.0.1:8070/done -H "X-Hub-Key: $KEY" -H "Content-Type: application/json" -d '{"id":"5f0c…"}'
```

JavaScript ([clients/js](../clients/js)) - `waitBusySec` joins the line:

```js
const hub = new ControlHub({ app: 'Echo' });
await hub.withTurn(null, 'scene build 4', { anyOf: ['192-0-2-10', '192-0-2-20'], waitBusySec: 3600, units: ['scene.service'] },
    async (signal, report) => { /* work; stop soon after signal.aborted */ });
```

Python ([clients/python](../clients/python)):

```python
with hub.turn('192-0-2-10', 'scene build 4', units=['scene.service'], wait_busy_sec=3600) as t:
    while work_left and not t.stop.is_set():
        step()
```

PowerShell ([clients/powershell](../clients/powershell)):

```powershell
$t = Request-ControlHubTurn -App Echo -AnyOf 192-0-2-10, 192-0-2-20 -Detail 'scene build 4' -WaitSec 3600
# work, Send-ControlHubCheckIn -Id $t.id every 10 s, then Complete-ControlHubTurn -Id $t.id
```
