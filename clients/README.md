# Clients

Small, dependency-free clients for the GPU control hub API ([docs/API.md](../docs/API.md)). Copy the one you need into your app.

| Language | File | Turn helper |
|---|---|---|
| JavaScript (Node 18+) | `js/control-hub.js` | `hub.withTurn(machine, detail, opts, async signal => ...)` |
| Python 3.8+ | `python/control_hub.py` | `with hub.turn(machine, detail) as t: ... t.stop.is_set()` |
| PowerShell 5.1 / 7 | `powershell/ControlHub.psm1` | `Request-ControlHubTurn` / `Send-ControlHubCheckIn` / `Complete-ControlHubTurn` |

All of them find the hub at `CONTROL_HUB_URL` (default `http://127.0.0.1:8070`) and the app key in `CONTROL_HUB_KEY`,
the file `CONTROL_HUB_KEY_FILE`, or `app-key.txt` in the hub's data folder.

Which address to use for a machine (it changes when a cable goes down or comes back, so ask before each connection):
`hub.addressOf(key, from)`, `hub.address_of(key, frm)`, `Get-ControlHubAddress -Target key [-From key]`. Several machines at
once (all or none): `hub.ask([k1, k2], detail, { stops })`, `hub.ask(machines=[k1, k2], detail=..., stops=...)`,
`Request-ControlHubTurn -Machines k1, k2 [-Stops @{...}]`.

Tests (need Node for the fake hub in `test/fake-hub.js`):

```
node --test clients/js/control-hub.test.js
python -m unittest discover -s clients/python
powershell -File clients/powershell/ControlHub.tests.ps1
```
