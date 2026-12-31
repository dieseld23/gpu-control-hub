"""GPU control hub client for Python 3.8+ (standard library only). See docs/API.md.

    import control_hub
    hub = control_hub.ControlHub('Echo')
    hub.register(about='makes pictures', machines=['pc'])
    with hub.turn('pc', 'picture 3', pids=[os.getpid()]) as t:
        while not t.stop.is_set():   # set when the hub wants the machine back
            ...

The address: url=, else CONTROL_HUB_URL, else http://127.0.0.1:8070. The app key: key=, else CONTROL_HUB_KEY, else the file
CONTROL_HUB_KEY_FILE, else app-key.txt in CONTROL_HUB_DATA or %LOCALAPPDATA%\\ControlHub.
"""
import atexit
import json
import os
import threading
import time
import urllib.error
import urllib.parse
import urllib.request


class HubSaidNo(Exception):
    """The hub refused (busy, reserved, no app key...). The message says why."""


def _find_key():
    if os.environ.get('CONTROL_HUB_KEY'):
        return os.environ['CONTROL_HUB_KEY'].strip()
    dirs = [os.environ.get('CONTROL_HUB_DATA'), os.environ.get('LOCALAPPDATA') and os.path.join(os.environ['LOCALAPPDATA'], 'ControlHub')]
    files = [os.environ.get('CONTROL_HUB_KEY_FILE')] + [os.path.join(d, 'app-key.txt') for d in dirs if d]
    for f in files:
        if not f:
            continue
        try:
            with open(f, encoding='utf-8-sig') as fh:
                k = fh.read().strip()
            if k:
                return k
        except OSError:
            pass
    return None


def _report_fields(report):
    """The report fields that were given ('', 0 and [] are kept: they clear a value at the hub)."""
    return {k: report[k] for k in ('progress', 'etaSec', 'next') if report and report.get(k) is not None}


class Turn:
    """A machine the hub gave you: id, stop (an Event set when the hub wants it back) and why."""
    def __init__(self, hub, answer):
        self.hub, self.id = hub, answer['id']
        self.stop, self.why = threading.Event(), None
        self._every = max(1, answer.get('checkInSec') or 30)
        self._lock, self._pending = threading.Lock(), {}
        self._ended = threading.Event()
        self._thread = threading.Thread(target=self._keep, daemon=True)
        self._thread.start()   # checking in starts at once, with or without `with`
        atexit.register(self.end)   # a program that ends without end(): the machine goes back now, not after 90 s of silence

    def report(self, progress=None, eta_sec=None, next=None):
        """Say how the job goes; sent with the next check-in. progress: short text ('' clears); eta_sec: seconds until
        done (0 clears); next: [{'detail': ..., 'sec': ...}] jobs you run next on this machine ([] clears)."""
        with self._lock:
            self._pending.update(_report_fields({'progress': progress, 'etaSec': eta_sec, 'next': next}))

    def _keep(self):
        while not self._ended.wait(self._every):
            with self._lock:
                send, self._pending = self._pending, {}
            try:
                c = self.hub.checkin(self.id, report=send or None)
            except Exception:
                with self._lock:
                    self._pending = {**send, **self._pending}
                continue   # the next check-in tries again, report and all
            if c.get('stop') or c.get('askAgain') or c.get('ok') is False:
                self.why = c.get('why') or 'the hub wants the machine back'
                self.stop.set()

    def end(self):
        """Stop checking in and give the machine back (once)."""
        if self._ended.is_set():
            return
        self._ended.set()
        atexit.unregister(self.end)
        try:
            self.hub.done(self.id)
        except Exception:
            pass

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.end()
        return False


class ControlHub:
    def __init__(self, app, url=None, key=None):
        self.app = app
        self.url = (url or os.environ.get('CONTROL_HUB_URL') or 'http://127.0.0.1:8070').rstrip('/')
        self.key = _find_key() if key is None else key
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))   # the hub is on this PC: never through a proxy

    def call(self, method, path, body=None, timeout=10):
        headers = {}
        data = None
        if body is not None:
            data = json.dumps(body).encode('utf-8')
            headers['Content-Type'] = 'application/json'
        if self.key:
            headers['X-Hub-Key'] = self.key
        req = urllib.request.Request(self.url + path, data=data, headers=headers, method=method)
        try:
            with self._opener.open(req, timeout=timeout) as r:
                text = r.read()
        except urllib.error.HTTPError as e:
            if e.code == 401:
                raise HubSaidNo('the hub wants the app key (X-Hub-Key): set CONTROL_HUB_KEY or CONTROL_HUB_KEY_FILE')
            text = e.read()
        try:
            return json.loads(text) if text else {}
        except ValueError:
            return {}

    def register(self, about='', machines=(), services=(), kinds=()):
        return self.call('POST', '/register', {'app': self.app, 'about': about, 'kinds': list(kinds), 'machines': list(machines), 'services': list(services)})

    def ask(self, machine=None, detail='', pids=(), units=(), only_if_free=False, machines=None, stops=None, report=None,
            uses=None, vram_gb=None, ram_gb=None, by=None, wait=False, any_of=None):
        """machines: several keys at once (all granted under one id, or none); stops: their stop recipes by key.
        report: {'progress', 'etaSec', 'next'} - what you can say about the job, each optional.
        wait: join the machine's waiting line when it is busy; any_of: whichever of these keys is free first."""
        extra = {**({'by': by} if by else {}), **({'wait': True} if wait else {})}
        need = {k: v for k, v in (('uses', uses), ('vramGb', vram_gb), ('ramGb', ram_gb)) if v is not None}
        if any_of:
            body = {'app': self.app, 'anyOf': list(any_of), 'detail': detail, 'stop': {'pids': list(pids), 'units': list(units)},
                    'onlyIfFree': only_if_free, **({'stops': stops} if stops else {})}
            return self.call('POST', '/ask', {**body, **_report_fields(report), **need, **extra})
        if machines:
            body = {'app': self.app, 'machines': list(machines), 'detail': detail}
            if stops:
                body['stops'] = stops
            body['onlyIfFree'] = only_if_free
            return self.call('POST', '/ask', {**body, **_report_fields(report), **extra})
        return self.call('POST', '/ask', {'app': self.app, 'machine': machine, 'detail': detail,
                                          'stop': {'pids': list(pids), 'units': list(units)}, 'onlyIfFree': only_if_free,
                                          **_report_fields(report),
                                          **{k: v for k, v in (('uses', uses), ('vramGb', vram_gb), ('ramGb', ram_gb)) if v is not None},
                                          **extra})

    def address_of(self, target, frm='pc'):
        """The address to reach target at: from This PC (default) or from another system (a cable between two systems).
        Ask again before each connection - it changes when a cable goes down or comes back."""
        a = self.call('GET', '/address?' + urllib.parse.urlencode({'target': target, 'from': frm}))
        if not a.get('ok') or not a.get('address'):
            raise HubSaidNo(a.get('why') or 'the hub has no address for ' + target)
        return a['address']

    def checkin(self, turn_id, report=None):
        """report: as for ask - progress ('' clears), etaSec (seconds until done; 0 clears), next ([] clears)."""
        return self.call('POST', '/checkin', {'id': turn_id, **_report_fields(report)})

    def done(self, turn_id):
        return self.call('POST', '/done', {'id': turn_id})

    def wait(self, turn_id):
        """Holds up to 25 s while turn_id waits in the line, and while its turn has started but the app it took over from is
        still being stopped: {'waiting': False, 'machine', 'waitSec'} - waitSec 0 means start now."""
        return self.call('POST', '/wait', {'id': turn_id}, timeout=35)

    def _in_line(self, a, deadline, retry_sec, ask_again):
        """In the hub's line with answer a: /wait until the turn starts (-> the grant) or the deadline (-> leaves the line
        with done, raises the why). A failed /wait is tried again; a hub that forgot the id is asked again."""
        pause = min(1.0, retry_sec)
        while a.get('waiting') and a.get('id'):
            if time.monotonic() >= deadline:
                try:
                    self.done(a['id'])
                except Exception:   # the hub drops a silent waiter by itself after 90 s
                    pass
                raise HubSaidNo(a.get('why') or 'still waiting for the machine')
            try:
                w = self.wait(a['id'])
            except HubSaidNo:
                raise
            except Exception:
                time.sleep(pause)
                continue
            if w.get('ok') and w.get('waiting') is False:
                return {**a, 'ok': True, 'waiting': False, 'machine': w.get('machine'), 'waitSec': w.get('waitSec') or 0,
                        'checkInSec': w.get('checkInSec') or a.get('checkInSec')}
            if w.get('askAgain'):
                again = ask_again()
                if again.get('ok') and again.get('id'):
                    return again
                if not (again.get('waiting') and again.get('id')):
                    raise HubSaidNo(again.get('why') or 'the hub said no')
                a = again
                continue
            if w.get('ok') and w.get('waiting'):
                a = {**a, 'place': w.get('place'), 'why': w.get('why') or a.get('why')}
                continue
            time.sleep(pause)   # a failed answer (the hub restarting): try again
        return a

    def state(self):
        return self.call('GET', '/state')

    def _until_start(self, a, turn):
        """Granted with a wait (a lower-ranked app is being stopped): returns when the work may start. A hub that answers
        liveWait holds /wait until the old holder is really gone - sooner than waitSec when it wraps up fast, later when
        its stop is slow; an older hub: waitSec is all there is. Ends early when the hub takes the turn back (turn.stop)."""
        wait_sec = a.get('waitSec') or 0
        if wait_sec <= 0:
            return
        if not a.get('liveWait'):
            turn.stop.wait(wait_sec)
            return
        give_up = time.monotonic() + wait_sec + 60   # a hub that keeps saying "not yet": start as an older client would
        while time.monotonic() < give_up and not turn.stop.is_set():
            asked = time.monotonic()
            try:
                w = self.wait(a['id'])
            except HubSaidNo:
                raise
            except Exception:
                turn.stop.wait(1.0)
                continue
            if w.get('stop'):   # itself stopped meanwhile (taken over, the user's Stop): said at once
                turn.why = w.get('why') or 'the hub wants the machine back'
                turn.stop.set()
                return
            if w.get('askAgain') or w.get('ok') is False:
                return   # the hub forgot the turn: the next check-in says so
            if not w.get('waiting') and not (w.get('waitSec') or 0) > 0:
                return   # start now (a why: a stop that failed - the old programs may still be there)
            if time.monotonic() - asked < 1.0:
                turn.stop.wait(1.0)   # answered "not yet" at once (not held): no tight loop

    def turn(self, machine, detail, pids=(), units=(), only_if_free=False, wait_busy_sec=0, retry_sec=5, any_of=None):
        """Ask for machine (busy: raise HubSaidNo, or ask again every retry_sec until wait_busy_sec is over), wait while a
        lower-ranked app is stopped, and return a Turn: it checks in while you work; `with` (or t.end()) gives the machine
        back. Any refusal but busy/reserved raises at once. With wait_busy_sec the ask waits in the hub's line (an older hub:
        asked again every retry_sec); any_of (machine None): whichever of these keys is free first."""
        deadline = time.monotonic() + wait_busy_sec
        wait = wait_busy_sec > 0

        def ask():
            return self.ask(machine, detail, pids, units, only_if_free, wait=wait, any_of=any_of)
        while True:
            a = ask()
            if a.get('ok') and a.get('id'):
                break
            if a.get('waiting') and a.get('id'):
                a = self._in_line(a, deadline, retry_sec, ask)
                break
            # A hub with a line (liveWait) that answers neither granted nor waiting has said no for good (Game mode, too many
            # waiting). An older hub: only busy/reserved may change.
            if a.get('liveWait') or not (a.get('busy') or a.get('reservedBy')) or time.monotonic() >= deadline:
                raise HubSaidNo(a.get('why') or 'the hub said no')
            time.sleep(min(retry_sec, max(0, deadline - time.monotonic())))
        t = Turn(self, a)   # checking in from now: a stop while the old holder is still being stopped is heard
        try:
            self._until_start(a, t)
        except BaseException:
            t.end()
            raise
        if t.stop.is_set():
            t.end()
            raise HubSaidNo(t.why or 'the hub wants the machine back')
        return t
