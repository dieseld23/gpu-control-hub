# AI Control Hub

A small Windows app that decides **which of your AI apps may use which graphics card right now** — on this PC and on
Linux machines on your network — and stops the ones that must make way.

If you run several local AI models (a coding assistant, a chat model, an image or video generator, or other models), they
all want the same GPUs. Without a referee they crash each other with out-of-memory errors, or a
forgotten server keeps a card busy for hours. The AI Control Hub is that referee.

> Using an AI assistant on this code or from an app? Point it at [AGENTS.md](AGENTS.md).

## What it does

- **Apps ask before they use a machine** and check in while they work. You rank your apps; a higher-ranked app takes a
  machine over, a lower-ranked one waits.
- **The hub stops what must make way** — the programs and systemd user services an app said it runs — after a short
  grace period, on this PC or over ssh. A stop that fails is tried again every minute, and the machine isn't handed
  to anyone else until it works (or you let go), because those programs may still hold the card's memory.
- **You are in charge**: Stop any app, reserve a machine for an app for a while, **PC Game mode** frees this PC for
  you, mark a program as yours so the hub leaves it alone.
- **Several ways to each machine**: Thunderbolt / USB4 cables, Ethernet and Wi-Fi. The hub keeps `ssh <machine>` on the
  fastest one that answers (cable, then Ethernet, then Wi-Fi) and tells apps which address to use.
- **It survives the PC sleeping**: after a pause, every app gets a fresh 90 s to check in instead of losing its turn.
  The state is saved with a backup copy, so a crash or power cut doesn't lose it.
- The hub knows no app by name: apps register themselves (name, what they do, which machines they use) and show up on
  the Apps page.
- Optional: a shared **day budget for paid AI APIs** that apps can hold and record spending against.

## The window

- **Machines**: a card per machine with who has it, how it is reached ("via Ethernet, 0.4 ms"), and its numbers:
  graphics card use, memory (VRAM), processor and RAM as bars, watts and temperature as ring gauges that glide to
  new readings. Programs on a card that no app asked for show as **Not asked** (Stop / That's me / Ignore), and
  programs an app left running are named. This PC's card also names what keeps the processor busy (80% or more for 30 s) or
  the memory nearly full (80%): just to tell you, those programs need no turn. The **…** menu on a card edits that system (name, Linux user, addresses).
- **Apps**: the registered apps in rank order (drag to reorder), what each does, and what it is using right now.
- **Log**: one line per decision, repeats folded, with a find box and a **Clear log** button. Lines go by themselves after 30
  days. Colour marks: red for problems, amber for stops, refusals and take-overs, green for turns, routes and starts.
- **Settings**: start at sign-in, cards as Visual (bars and gauges) or Simple (one line of text), °C or °F, the app
  key, systems, cable links, and About (the version and a link to this page).
- **Tray**: the X and minimize hide the window to the notification area; the icon gets an amber dot while any machine
  is in use and a red dot in PC Game mode. **Quit hub** (in the window or on the icon) ends it.

## Requirements

- Windows 10 or 11, x64.
- NVIDIA GPUs (the hub reads `nvidia-smi`). On a PC without one the hub still runs and shows the processor and memory.
- Linux machines (optional): reachable with ssh from this PC, systemd, `nvidia-smi`. Settings → Add a system gives you
  the one command to run on a new machine (see [docs/SYSTEMS.md](docs/SYSTEMS.md)).
- To build: the .NET 10 SDK.

## Install

Download the zip from the latest GitHub release, unpack it anywhere and run `Hub.App.exe`. In Settings, switch on
**Start when I sign in** to have it start hidden in the tray.

Or build it yourself:

```
dotnet test Hub.slnx
dotnet publish src/Hub.App -c Release -o out
```

Command line: `--port <n>`, `--data <folder>`, `--minimized` (start in the tray), `--quit` (ask the copy on that port
to quit and wait until it has — exit code 0 once it's gone). One copy runs per port; starting a second one brings the
first window forward.

## What is in this folder

| Path | Holds |
|---|---|
| `src\`, `tests\`, `Hub.slnx` | the app (C#) and its tests |
| `docs\` | [APPS.md](docs/APPS.md): the whole way of working, for apps. [API.md](docs/API.md): every call. [CLIENTS.md](docs/CLIENTS.md): the clients that scripts load from this folder. [SYSTEMS.md](docs/SYSTEMS.md): adding a Linux machine |
| `clients\` | a small client each for JavaScript, Python and PowerShell, to copy into an app of your own |
| `client.js`, `seat.js`, `hub_client.py`, `Hub.psm1` and the files they load | the clients that scripts on the hub's own PC load by their path |
| `test\` | the tests of those clients, and stand-ins of the hub to try a script on |
| `tools\` | `make-icon.ps1` draws the icons |
| `Start-ControlHub.vbs` | starts the built app from `bin\` in the tray, with its data in `data\` |
| `AGENTS.md` | the guide for AI assistants |

A PC that runs the hub from this folder has more in it, none of it part of the repository: `bin\` (the built app),
`data\` (its state, key and settings), `logs\`, `places.json` (where that PC keeps the few files the clients share with
other programs; `places.example.json` shows its keys), `AGENTS.local.md` (its own rules for AI assistants), and the
working notes in `ledgers\`.

## Where it keeps its files

The data folder is `%LOCALAPPDATA%\ControlHub` (or `--data <folder>`, or the `CONTROL_HUB_DATA` environment
variable). It holds the state (`hub-state.json` and its backup `hub-state.json.bak`), the log (`hub.log`), the app
key (`app-key.txt`), the window's choices (`window.json`) and an optional `hub-config.json`:

```json
{
  "port": 8070,
  "logFile": "hub.log",
  "apiPage": false,
  "apiLimitFile": "api-limit.json",
  "apiLedgerFile": "api-spend.json",
  "requireAppKey": true,
  "pcCpuMaxWatts": 162,
  "keepLooksOpen": true
}
```

Every field is optional. Relative paths are inside the data folder. `--port <n>` on the command line wins over the file.
`pcCpuMaxWatts` is this PC's processor power limit (Windows doesn't report it): the CPU watt ring on the PC's card fills
toward it. Linux machines report their own. `keepLooksOpen` (default true): the hub reads each Linux machine over one
ssh connection it keeps open (a look takes about 0.1 to 0.2 s and costs no login); `false` goes back to a new ssh for
every look.

## How an app uses it

The hub listens on `http://127.0.0.1:8070` (this PC only). Every call that changes something sends the app key from
`app-key.txt` in the `X-Hub-Key` header (Settings → Copy app key).

1. `POST /register` once at start: your app's name, what it does, the machines it uses.
2. `POST /ask` before using a machine, with the programs or services the hub may stop if it must.
3. `POST /checkin` every 10 s while you work. If the answer says `stop`, finish up and call `/done`. If you know them,
   add your progress, when you expect to be done and what you run next - the machine card shows them, and an app that
   asks meanwhile learns when the machine should be free (the hub never guesses).
   A job that uses only the graphics card or only the processor can say so, with the VRAM and RAM it needs: then a
   job on the other part can run beside it when the memory fits.
4. `POST /done` when you're finished.
5. Connecting to a Linux machine? Ask `GET /address?target=<key>` first: the best route can change.

Busy? Ask with `"wait": true` and the hub keeps your place in its waiting line, then tells you the moment it's your
turn (`POST /wait`). The whole way of working is in [docs/APPS.md](docs/APPS.md) (the running hub serves it at
`GET /guide`). Ready-made clients for JavaScript, Python and PowerShell are in [clients/](clients/); the whole API is in
[docs/API.md](docs/API.md). Scripts on the hub's own PC can load the clients of this folder instead. They also run any
command under a turn: `seat.js` ([docs/CLIENTS.md](docs/CLIENTS.md)).

## Safety

The hub only listens on 127.0.0.1, refuses browser pages and other host names, and needs the app key for every change.
See [SECURITY.md](SECURITY.md).

## License

MIT — see [LICENSE](LICENSE).
