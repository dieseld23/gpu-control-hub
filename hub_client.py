"""Python client for the Control hub, standard library only. Same functions and answer shapes as before the cut-over (12-13);
it now talks to two places, like client.js:
 - the Control hub (env CONTROL_HUB_URL, default http://127.0.0.1:8070): claims (/ask, /checkin, /done) and the paid API
   day limit (/api);
 - an app's own-order helper, a small server of that app (env CONTROL_HUB_STATUS_URL, default http://127.0.0.1:8072): the
   app's own order before a claim (/precheck, for kinds it registered with ownOrder), the stop advice and notes, /state, the end of a waiter.
When CONTROL_HUB_URL points somewhere else (a test) and CONTROL_HUB_STATUS_URL is unset, the status address is a dead one:
such a run can never use the live status helper.

Every call gives up after 1 s (the hub's /ask after 5 s) and never raises: a dead hub answers {'granted': False, 'reason':
'hub down'} (renew: {'ok': False, 'stop': None}, helper_state: None), so the caller keeps what it holds until its claim's until and
takes nothing new. A claim is kept alive by a keeper thread that checks in with the hub every 5 s until release() or the lease
end.
"""
import json
import math
import os
import re
import socket
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request

TIMEOUT_SEC = 1
ASK_TIMEOUT_SEC = 5
CHECKIN_SEC = 5.0          # the keeper's check-in gap (tests make it short)
MAX_WAIT_SEC = 60          # at most this long for a holder the hub is stopping before us
WAIT_TIMEOUT_SEC = 30      # the hub's /wait holds up to 25 s
LIVE_WAIT_EXTRA_SEC = 60   # a live take-over wait goes on this long past the hub's estimate, then the work starts anyway
LIVE_WAIT_PAUSE_SEC = 1.0
DONE_RETRIES = 3           # a release's done that got no answer is sent again this often,
DONE_RETRY_SEC = 1.0       # this far apart (tests make it short)
DEFAULT_LEASE_SEC = 180
STOP_WHY = 'stopped from the control hub'   # only when the hub's stop says no why of its own
NO_KEY = ("the app key is missing or wrong: the hub refused this ask (CONTROL_HUB_KEY, CONTROL_HUB_KEY_FILE, or app-key.txt "
          "in the hub's data folder)")
# the same on a check-in of a turn already held (12-23): the hub will take the turn away, so the app is told to stop now
NO_KEY_CHECKIN = NO_KEY.replace('this ask', 'this check-in')


def _why_of(body):
    """The hub's own words for a stop ('<App> took over', 'stopped from the window'), 200 characters at most; else None."""
    w = body.get('why') if isinstance(body, dict) else None
    return w.strip()[:200] if isinstance(w, str) and w.strip() else None
_LIVE_HUB = 'http://127.0.0.1:8070'
_LIVE_STATUS = 'http://127.0.0.1:8072'
_DEAD = 'http://127.0.0.1:1'
# Loopback only: never route through a proxy from the environment.
_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))

DETAIL_MAX = 80
# hub-env.js in Python: CONTROL_HUB_<NAME>, '' when unset.


def _env(name):
    return os.environ.get('CONTROL_HUB_' + name) or ''


# hub-apps.js in Python: the hub's registrations (GET /apps) kept as a cache; the helpers name no app.
_kinds = {}   # kind -> (app, background, own_order)
_apps = {}    # app name in lower case -> (name, [kinds in the order the app gave them])
_loaded_at = None   # time.monotonic() of the last load (None: never loaded)
_MAX_AGE_SEC = 60


def _load_apps(apps):
    """Fills the cache from a /apps (or /state) list: [{name, kinds: [{kind, background, ownOrder}]}]."""
    global _kinds, _apps
    kinds, names = {}, {}
    for a in apps if isinstance(apps, list) else []:
        if not isinstance(a, dict) or not isinstance(a.get('name'), str):
            continue
        ks = [k for k in (a.get('kinds') or []) if isinstance(k, dict) and isinstance(k.get('kind'), str)]
        names[a['name'].lower()] = (a['name'], [k['kind'] for k in ks])
        for k in ks:
            kinds[k['kind']] = (a['name'], k.get('background') is True, k.get('ownOrder') is True)
    _kinds, _apps = kinds, names
    global _loaded_at
    _loaded_at = time.monotonic()


def _reset_apps():
    global _loaded_at
    _load_apps([])
    _loaded_at = None


def _age_apps(sec):
    """Test hook: makes the cache look sec seconds old."""
    global _loaded_at
    _loaded_at = time.monotonic() - sec


def _refresh_apps():
    """One look at the hub's registrations. -> True when the hub answered."""
    r = _hub('GET', '/apps')
    if not (r and r[0] == 200 and isinstance(r[1], dict) and isinstance(r[1].get('apps'), list)):
        return False
    _load_apps(r[1]['apps'])
    return True


def _apps_stale():
    """A loaded cache older than 60 s: look at /apps again before a claim (keep this copy if the hub does not answer)."""
    return _loaded_at is not None and time.monotonic() - _loaded_at > _MAX_AGE_SEC


def _down():
    return {'granted': False, 'reason': 'hub down'}


def _base():
    return (_env('URL') or _LIVE_HUB).rstrip('/')


def _hub_key():
    """The app key the hub wants with every write (12-14): CONTROL_HUB_KEY, else the file in CONTROL_HUB_KEY_FILE, else - only for
    the hub at its usual address - app-key.txt in CONTROL_HUB_DATA, %LOCALAPPDATA%\\ControlHub or data\\ beside this file. Read on every call."""
    direct = _env('KEY').strip()
    if direct:
        return direct
    if _env('KEY_FILE'):
        files = [_env('KEY_FILE')]
    elif _env('URL'):
        files = []
    else:
        dirs = [os.environ.get('CONTROL_HUB_DATA'), os.environ.get('LOCALAPPDATA') and os.path.join(os.environ['LOCALAPPDATA'], 'ControlHub'),
                os.path.join(os.path.dirname(os.path.abspath(__file__)), 'data')]
        files = [os.path.join(d, 'app-key.txt') for d in dirs if d]
    for f in files:
        try:
            with open(f, encoding='utf-8-sig') as fh:
                k = fh.read().strip()
            if k:
                return k
        except OSError:
            pass
    return None


def _status_base():
    url = _env('STATUS_URL')
    if url:
        return url.rstrip('/')
    hub = _env('URL').rstrip('/')
    return _DEAD if hub and hub != _LIVE_HUB else _LIVE_STATUS


def _known_level(level):
    """A kind some app registered (from the cache)."""
    return isinstance(level, str) and level in _kinds


def _app_for(level, by):
    """(app, only_if_free, own_order): a registered kind gives its app; a registered app name itself; anything else asks as
    the by text (cut to 40) - claim() refuses an unknown kind before it gets here."""
    if _known_level(level):
        return _kinds[level]
    if isinstance(level, str) and level.lower() in _apps:
        return _apps[level.lower()][0], False, False
    return (by.strip()[:40] if isinstance(by, str) else ''), False, False


def _detail_for(level, what, by):
    """the hub's detail: '<level>: <what or by>' cut to 80 characters (no known level: just what or by)."""
    text = what if what is not None and str(what).strip() else ('' if by is None else by)
    text = str(text).strip()
    return ('%s: %s' % (level, text) if _known_level(level) else text)[:DETAIL_MAX]


def _kinds_of(app):
    return list(_apps.get(str(app or '').lower(), ('', []))[1])


def _old_app(app):
    """hub app name -> the old level name callers compare pins and stops against: its first kind (none: its name, lower case)."""
    ks = _kinds_of(app)
    return ks[0] if ks else str(app or '').lower()


def _iso(t):
    return time.strftime('%Y-%m-%dT%H:%M:%S', time.gmtime(t)) + '.%03dZ' % int((t - math.floor(t)) * 1000)


def _call(where, method, path, body=None, timeout=TIMEOUT_SEC):
    """(status, body) or None when that place is down or slow. Every POST sends JSON (R16)."""
    data = None
    headers = {}
    if body is not None:
        body = {k: v for k, v in body.items() if v is not None}   # like JSON.stringify drops undefined (R18)
        data = json.dumps(body).encode('utf-8')
        headers['Content-Type'] = 'application/json'
    key = _hub_key() if where is _base else None   # the app key to the hub only, never to the status helper
    if key:
        headers['X-Hub-Key'] = key
    req = urllib.request.Request(where() + path, data=data, headers=headers, method=method)
    try:
        with _OPENER.open(req, timeout=timeout) as r:
            status, text = r.status, r.read()
    except urllib.error.HTTPError as e:
        status = e.code
        try:
            text = e.read()
        except Exception:   # the error body can fail to read: still an answer with this status (R18)
            text = b''
        try:
            e.close()
        except Exception:
            pass
    except Exception:   # refused, timed out, reset: that place is down
        return None
    try:
        parsed = json.loads(text.decode('utf-8')) if text else None
    except ValueError:
        parsed = None
    return status, parsed


def _hub(method, path, body=None, timeout=TIMEOUT_SEC):
    return _call(_base, method, path, body, timeout)


def _status(method, path, body=None):
    return _call(_status_base, method, path, body)


def _refusal(status, body):
    body = body if isinstance(body, dict) else {}
    out = {'granted': False, 'reason': body.get('reason') or body.get('why') or body.get('error') or 'hub answered %d' % status}
    if 'holder' in body:
        out['holder'] = body['holder']
    if isinstance(body.get('waiterId'), str) and body['waiterId']:
        out['waiterId'] = body['waiterId']   # a queued precheck's waiter: unwant(waiterId) ends it
    if isinstance(body.get('first'), dict):
        out['first'] = body['first']   # a "waiting first" refusal: {by, level} of who goes first in the app's own line
    if isinstance(body.get('pin'), dict):
        out['pin'] = body['pin']   # kept off by a reservation {machine, app, hubApp, by, at, until, text}
    if isinstance(body.get('stop'), dict):
        out['stop'] = body['stop']
    if status == 400:   # unknown machine, bad input: asking again will never help
        out['permanent'] = True
    return out


def _id(claim_id):
    return urllib.parse.quote(str(claim_id), safe='')


# ---------------------------------------------------------------- claims: grants kept alive by a keeper thread

class _Keeper:
    def __init__(self, hub_id, ask, own, by, what, level, quiet_ok, fields, lease_sec):
        self.hub_id, self.ask, self.own = hub_id, ask, own
        self.by, self.what, self.level, self.quiet_ok, self.fields = by, what, level, quiet_ok, fields   # fields: for its helper
        self.lease_sec = lease_sec
        self.lease_end = time.time() + lease_sec + MAX_WAIT_SEC
        self.stop_seen = False
        self.stop_why = None   # the hub's words for the stop it said
        self.lock = threading.RLock()   # one check-in or re-ask at a time
        self.ended = threading.Event()


_keepers = {}   # caller id (the first hub id) -> _Keeper
_keepers_lock = threading.Lock()


def _keeper(claim_id):
    with _keepers_lock:
        return _keepers.get(str(claim_id))


def _drop(claim_id):
    with _keepers_lock:
        k = _keepers.pop(str(claim_id), None)
    if k is not None:
        k.ended.set()
    return k


# Fields for an app's own-order helper alone (claim's own) are sent on as they are, but never in place of the claim's own words.
_CLAIMS_WORDS = frozenset(('id', 'ticket', 'drop', 'done', 'replaces', 'until', 'leaseSec', 'progress', 'machine', 'by', 'what',
                           'level', 'quietOk', 'queue'))


def _own_fields(own):
    return {k: v for k, v in own.items() if k not in _CLAIMS_WORDS} if isinstance(own, dict) else {}


def _note(hub_id, more):
    """What the status helper keeps about a grant of an own-order kind (its precheck ticket: the real by, what, level; quietOk,
    the claim's own fields, progress), so its /state and its stop advice match the claim. Never raises."""
    body = {'id': hub_id}
    body.update(more)
    return _status('POST', '/note', body)


def _lease_note(k):
    """The keeper's lease end for the status helper (kinds with their own order): its until is the claim's, not a rolling 10 min."""
    return {'until': _iso(k.lease_end), 'leaseSec': k.lease_sec}


def _reask(k):
    """The hub forgot the grant (it restarted): ask again with the stored request; the caller keeps its id. Never after a stop."""
    with k.lock:
        if k.stop_seen or k.ended.is_set():   # released or ended: a check-in still in flight must not ask again (a ghost grant)
            return False
        r = _hub('POST', '/ask', k.ask, ASK_TIMEOUT_SEC)
        if not (r and r[0] == 200 and isinstance(r[1], dict) and r[1].get('ok') is True and isinstance(r[1].get('id'), str)):
            return False
        if k.ended.is_set():   # released while asking: hand it back
            _hub('POST', '/done', {'id': r[1]['id']})
            return False
        old = k.hub_id
        k.hub_id = r[1]['id']
        if k.own:   # replaces: the status helper drops the forgotten grant now, not at its next look at the hub
            _note(k.hub_id, dict(k.fields, by=k.by, what=k.what, level=k.level, quietOk=k.quiet_ok, replaces=old, **_lease_note(k)))
        return True


def _tick(claim_id, k):
    """One keeper look: the lease ended -> done; else check in (a stop is remembered, a forgotten grant asked again)."""
    if not k.lock.acquire(blocking=False):
        return
    try:
        if time.time() >= k.lease_end:
            _drop(claim_id)
            _hub('POST', '/done', {'id': k.hub_id})
            if k.own:
                _note(k.hub_id, {'done': True})
            return
        r = _hub('POST', '/checkin', {'id': k.hub_id})
        if r and r[0] == 401:   # the app key is missing or wrong: remembered, the next renew says stop now
            k.stop_seen = True
            k.stop_why = NO_KEY_CHECKIN
            return
        if not (r and r[0] == 200 and isinstance(r[1], dict)):
            return
        if r[1].get('stop'):
            k.stop_seen = True
            k.stop_why = _why_of(r[1])
        elif r[1].get('askAgain') and not _reask(k):
            _drop(claim_id)
    finally:
        k.lock.release()


def _keeper_loop(claim_id, k):
    while not k.ended.wait(CHECKIN_SEC):
        try:
            _tick(claim_id, k)
        except Exception:
            pass


def _keep(claim_id, k):
    with _keepers_lock:
        _keepers[str(claim_id)] = k
    threading.Thread(target=_keeper_loop, args=(str(claim_id), k), daemon=True, name='hub-keeper').start()


def register(app, about, kinds, machines, services=None):
    """An app tells the hub who it is (POST /register). kinds: [{'kind', 'background', 'ownOrder'}]; machines: the keys it uses;
    services: [{'machine', 'unit'}] - systemd units it keeps running (their programs show as its own on the cards, 12-14).
    -> {'ok': True, 'rank'} or {'ok': False, 'reason'}. Safe at every start: the same registration again changes nothing."""
    r = _hub('POST', '/register', {'app': app, 'about': about or '', 'kinds': list(kinds or []), 'machines': list(machines or []),
                                    'services': list(services or [])})
    if r is None:
        return {'ok': False, 'reason': 'hub down'}
    b = r[1] if isinstance(r[1], dict) else {}
    if r[0] == 200 and b.get('ok') is True:
        _refresh_apps()
        return {'ok': True, 'rank': b.get('rank')}
    return {'ok': False, 'reason': b.get('why') or 'hub answered %d' % r[0]}


def _hub_id_of(claim_id):
    """The hub id a caller's claim id has now (it changes when the hub restarted and the keeper asked again)."""
    k = _keeper(claim_id)
    return k.hub_id if k is not None else str(claim_id)


def _who_asks(by, app):
    """The hub's by for an ask (12-22, hub rule 13 "say who you are"): who of the app asks, shown as "App (by)". A leading app
    name is dropped (the whole word, any case, before a space, ":" or "-": "Echo render 3 on lab1" read "Echo (Echo
    render 3 on lab1)"), then it is cut to the 40 characters the hub takes (400 above that). '' = send none: nothing to say, or it
    only named the app (an asker without a kind is named by its by)."""
    if not isinstance(by, str):
        return ''
    who = by.strip()
    name = str(app or '').strip()
    if name and who.lower().startswith(name.lower()):
        rest = who[len(name):]
        if rest == '' or rest[0] in ' \t:-':
            who = rest.lstrip(' \t:-')
    return who[:40].strip()


def _lease(lease_sec):
    ok = isinstance(lease_sec, (int, float)) and not isinstance(lease_sec, bool) and 0 < lease_sec < float('inf')
    return float(lease_sec) if ok else float(DEFAULT_LEASE_SEC)


def claim(machine, by, what, level, lease_sec=180, quiet_ok=False, own=None, queue=True, stop=None, uses=None,
          vram_gb=None, ram_gb=None):
    """-> {granted, id?, until?, reason?, holder?, pin?, waiterId?, first?, permanent?}. quiet_ok skips the quiet gap (R6);
    own {...}: fields for the app's own-order helper, sent on as they are. level is a kind an app registered with the hub (an unknown one: one fresh look at /apps,
    then refused for good; a cache older than 60 s is looked at again first). A kind registered with ownOrder first passes its app's own order at the status helper
    (/precheck; a queued refusal names its waiterId, which unwant(waiterId) ends), then asks the hub - background kinds "only
    if free". stop {'pids': [...], 'units': [...]}: how the hub may force-stop this work (none unless given)."""
    # A cache older than 60 s: one fresh look first (a kind may have moved to another app); the hub not answering keeps the old copy.
    looked = _refresh_apps() if level is not None and _apps_stale() else None
    if level is not None and not _known_level(level):
        if looked is None:
            looked = _refresh_apps()
        if not looked:
            return _down()
        if not _known_level(level):
            return {'granted': False, 'reason': 'no app has registered "%s"' % level, 'permanent': True}
    app, only_if_free, own_order = _app_for(level, by)
    fields = _own_fields(own)
    ticket = None   # a passed precheck holds the machine for us until the grant is noted (or dropped below)
    if own_order:
        p = _status('POST', '/precheck', {'machine': machine, 'by': by, 'what': what, 'level': level, 'leaseSec': lease_sec,
                                          'quietOk': quiet_ok is True, **fields,
                                          'queue': False if queue is False else None})
        if p is None:
            return _down()
        if not (p[0] == 200 and isinstance(p[1], dict) and p[1].get('ok') is True):
            return _refusal(p[0], p[1])
        if isinstance(p[1].get('ticket'), str):
            ticket = p[1]['ticket']

    def drop_ticket():
        if ticket:
            _status('POST', '/note', {'ticket': ticket, 'drop': True})

    ask = {'app': app, 'detail': _detail_for(level, what, by), 'machine': machine, 'onlyIfFree': only_if_free}
    who = _who_asks(by, app)
    if who:
        ask['by'] = who
    if isinstance(stop, dict):
        ask['stop'] = {'pids': stop.get('pids') or [], 'units': stop.get('units') or []}
    # only the GPU or only the CPU, with the VRAM / RAM it needs (docs/API.md): shares the machine with the other part
    for name, value in (('uses', uses), ('vramGb', vram_gb), ('ramGb', ram_gb)):
        if value is not None:
            ask[name] = value
    r = _hub('POST', '/ask', ask, ASK_TIMEOUT_SEC)
    if r is None:
        drop_ticket()
        return _down()
    status, b = r[0], (r[1] if isinstance(r[1], dict) else {})
    if not (status == 200 and b.get('ok') is True and isinstance(b.get('id'), str)):
        drop_ticket()
        if status == 401:
            # 12-22: the hub wants the app key with every write and this one had none or a wrong one. Asking again won't help
            # until someone sets it right, so it is a refusal for good that says so (never 'hub down': the hub answered).
            return {'granted': False, 'permanent': True, 'reason': NO_KEY}
        if status != 200:
            return _refusal(status, b)
        out = {'granted': False, 'reason': b.get('why') or 'refused'}
        if b.get('busy'):
            out['holder'] = b['busy']
        if b.get('reservedBy'):
            out['pin'] = {'machine': machine, 'app': _old_app(b['reservedBy']), 'hubApp': b['reservedBy'],
                          'until': b.get('until'), 'text': b.get('why') or ''}
        return out
    lease = _lease(lease_sec)
    k = _Keeper(b['id'], ask, own_order, by, what, level, quiet_ok is True, fields, lease)
    _keep(b['id'], k)   # the keeper checks in while the hub stops the holder before us
    if own_order:
        _note(b['id'], {'ticket': ticket, 'quietOk': k.quiet_ok} if ticket else
              dict(fields, by=by, what=what, level=level, quietOk=k.quiet_ok))
    try:
        wait = min(max(float(b.get('waitSec') or 0), 0.0), float(MAX_WAIT_SEC))
    except (TypeError, ValueError):
        wait = 0.0
    if wait > 0 and b.get('liveWait') is True:
        _until_start(k, wait)
    elif wait > 0:
        time.sleep(wait)   # an older hub: its estimate is all there is
    k.lease_end = time.time() + lease
    if own_order:
        _note(b['id'], _lease_note(k))
    return {'granted': True, 'id': b['id'], 'until': _iso(k.lease_end)}


def _until_start(k, wait):
    """A turn granted with a wait (the hub is stopping a lower app's work first) on a hub that answers liveWait (12-22): returns
    when the work may start. wait is only the hub's estimate; POST /wait with the id is held open (up to 25 s) and answers
    waitSec 0 the moment the old holder is really gone (with a why: its stop failed, its programs may still be there), or
    the time left. "Not yet" is asked again - after 1 s when it came at once, so never in a tight loop; so is a /wait that
    got no answer. It ends when the hub forgot the turn (the keeper's next check-in asks again), when the keeper heard a stop
    for this turn, and LIVE_WAIT_EXTRA_SEC after the estimate (then the work starts as with an older hub). The keeper thread
    checks in all along."""
    give_up = time.time() + wait + LIVE_WAIT_EXTRA_SEC
    while time.time() < give_up and not k.stop_seen and not k.ended.is_set():
        asked = time.time()
        # the lease has not begun: the keeper's own end stays the lease and its margin ahead, as at the grant
        k.lease_end = asked + k.lease_sec + MAX_WAIT_SEC
        r = _hub('POST', '/wait', {'id': k.hub_id}, WAIT_TIMEOUT_SEC)
        w = r[1] if r and r[0] == 200 and isinstance(r[1], dict) else None
        if w is None:
            k.ended.wait(LIVE_WAIT_PAUSE_SEC)
            continue
        if w.get('askAgain') is True or w.get('ok') is False:
            return
        try:
            left = float(w.get('waitSec') or 0)
        except (TypeError, ValueError):
            left = 0.0
        if w.get('waiting') is not True and not left > 0:
            return
        if time.time() - asked < LIVE_WAIT_PAUSE_SEC:
            k.ended.wait(LIVE_WAIT_PAUSE_SEC)


def renew(claim_id, progress=None, stop_recipe=None):
    """-> {ok, stop: None|str, why?, until?, lost?, recipeRefused?}. Hub down -> {ok: False, stop: None}: keep going.
    stop 'now' when the Control hub stops this work; 'at-next-save'/'now' advice from the app's own order (a higher part wants
    the machine, the claim's quiet time is over) comes from the status helper. stop_recipe {'pids', 'units'}: how the hub may
    force-stop this work from now on; a recipe the hub refuses is left out and named in recipeRefused - the claim goes on."""
    key = str(claim_id)
    k = _keeper(key)
    recipe = {'pids': stop_recipe.get('pids') or [], 'units': stop_recipe.get('units') or []} if isinstance(stop_recipe, dict) else None
    if k is not None and recipe is not None:
        k.ask = dict(k.ask, stop=recipe)   # a re-ask after a hub restart carries it too
    if k is not None and k.own and progress is not None:
        _note(k.hub_id, {'progress': str(progress)})
    if k is not None and k.stop_seen:
        return {'ok': True, 'stop': 'now', 'until': _iso(k.lease_end), 'why': k.stop_why or STOP_WHY}
    body = {'id': k.hub_id if k is not None else key}
    if recipe is not None:
        body['stop'] = recipe
    if progress is not None:   # to the hub too (its machine card), cut to the 80 characters the hub takes
        body['progress'] = str(progress)[:80]
    # a check-in that carries a recipe gets the ask's 5 s (12-22): the hub may ssh to the other system inside it to check the pids
    timeout = ASK_TIMEOUT_SEC if recipe is not None else TIMEOUT_SEC
    r = _hub('POST', '/checkin', body, timeout)
    if 'progress' in body and r is not None and r[0] == 400:   # the hub refused the progress: no hub down - check in without it
        body = {a: v for a, v in body.items() if a != 'progress'}
        r = _hub('POST', '/checkin', body, timeout)
    recipe_refused = None
    if recipe is not None and r is not None and r[0] == 400:   # the hub refused the recipe (a protected program): check in without it
        recipe_refused = (r[1].get('why') if isinstance(r[1], dict) else None) or 'the stop recipe was refused'
        if k is not None:
            k.ask = {a: v for a, v in k.ask.items() if a != 'stop'}
        r = _hub('POST', '/checkin', {'id': k.hub_id if k is not None else key})
    if r is not None and r[0] == 401:   # the app key is missing or wrong (NO_KEY_CHECKIN): stop now, and it stays so
        out = {'ok': False, 'stop': 'now', 'why': NO_KEY_CHECKIN, 'permanent': True}
        if k is not None:
            k.stop_seen = True
            k.stop_why = NO_KEY_CHECKIN
            out['until'] = _iso(k.lease_end)
        return out
    if r is None or r[0] != 200 or not isinstance(r[1], dict):
        return {'ok': False, 'stop': None}
    if r[1].get('stop'):
        if k is not None:
            k.stop_seen = True
            k.stop_why = _why_of(r[1])
        out = {'ok': True, 'stop': 'now', 'why': _why_of(r[1]) or STOP_WHY}
        if k is not None:
            out['until'] = _iso(k.lease_end)
        return out
    if r[1].get('askAgain') or r[1].get('ok') is not True:
        if k is None or not _reask(k):
            _drop(key)
            return {'ok': False, 'stop': None, 'lost': True}
        if k.own and progress is not None:
            _note(k.hub_id, {'progress': str(progress)})
    # The status helper is for kinds with their own order: another kind sends it nothing and reads nothing there (12-31). No
    # keeper here (a claim another process made): the kind isn't known, so its stop advice is read.
    plain = k is not None and not k.own
    if k is not None:
        k.lease_end = time.time() + k.lease_sec
        if k.own:
            _note(k.hub_id, _lease_note(k))
    s = None if plain else _status('GET', '/state')
    advice = s[1].get('advice') if s and s[0] == 200 and isinstance(s[1], dict) else None
    a = advice.get(k.hub_id if k is not None else key) if isinstance(advice, dict) else None
    a = a if isinstance(a, dict) else {}
    out = {'ok': True, 'stop': a.get('stop') or None}
    if k is not None:
        out['until'] = _iso(k.lease_end)
    if a.get('why'):
        out['why'] = a['why']
    if recipe_refused:
        out['recipeRefused'] = recipe_refused
    return out


def _send_done(hub_id):
    """A release's done. One that gets no answer (the hub busy for a moment, or restarting) is sent again, up to DONE_RETRIES
    more times, DONE_RETRY_SEC apart (12-22, as client.js): without a done the turn ends only after 90 s of silence.
    -> the answer, or None."""
    for i in range(DONE_RETRIES + 1):
        r = _hub('POST', '/done', {'id': hub_id})
        if r is not None or i >= DONE_RETRIES:
            return r
        time.sleep(DONE_RETRY_SEC)


def release(claim_id):
    """-> {ok: True} or {ok: False, reason}. The keeper stops either way (a grant nobody checks in for ends at the hub)."""
    key = str(claim_id)
    k = _drop(key)
    hub_id = key
    if k is not None:
        with k.lock:   # a check-in or re-ask in flight finishes first, so the id below is the one the hub has
            hub_id = k.hub_id
    r = _send_done(hub_id)
    if k is None or k.own:
        _note(hub_id, {'done': True})   # the app's own order: the machine is free for its other parts at once
    if r is None:
        return {'ok': False, 'reason': 'hub down'}
    if r[0] == 200 and isinstance(r[1], dict) and r[1].get('ok') is True:
        return {'ok': True}
    return {'ok': False, 'reason': 'the hub does not know this claim' if r[0] == 200 else 'hub answered %d' % r[0]}


# ---------------------------------------------------------------- the status helper

def unwant(waiter_id):
    """Ends the waiter a refused claim named (its waiterId). -> {ok: True} or {ok: False, reason}."""
    r = _status('DELETE', '/want/%s' % _id(waiter_id))
    if r is None:
        return {'ok': False, 'reason': 'hub down'}
    return {'ok': True} if r[0] == 204 else {'ok': False, 'reason': 'hub answered %d' % r[0]}


def address_of(target, frm='pc'):
    """Which address to use for a system (links 12-15): from This PC ('pc', the default) or from another system (a cable
    between two systems). -> {'address', 'via'}, or None when the hub says no or is down (keep your own fallback, e.g. ssh <key>).
    Ask before each new connection: it changes when a cable goes down or comes back."""
    r = _hub('GET', '/address?' + urllib.parse.urlencode({'target': target, 'from': frm}))
    if r is None or r[0] != 200 or not isinstance(r[1], dict) or not r[1].get('ok') or not r[1].get('address'):
        return None
    return {'address': r[1]['address'], 'via': r[1].get('via')}


def helper_state():
    """-> the /state dict of the app's own-order helper, or None when it is down. The hub's own state is its GET /state."""
    r = _status('GET', '/state')
    return r[1] if r is not None and r[0] == 200 else None


# ---------------------------------------------------------------- the paid API day limit (task AP1)

def _place_from(places, key, here, own):
    """hub-env.js placeFrom: the place places names for key; a key that is missing: the hub folder's own place
    (none given: nothing, not a guess)."""
    p = places.get(key) if isinstance(places, dict) else None
    if isinstance(p, str) and p.strip():
        return p.strip()
    return os.path.join(here, *own) if own else ''


def _place(key, *own):
    """Where this PC keeps one of the few files the helpers share with other programs: places.json beside this file
    (data, one place for the JS, Python and PowerShell helpers; 12-23). Read at every ask, so a running program follows a
    place that moved."""
    here = os.path.dirname(os.path.abspath(__file__))
    try:
        with open(os.path.join(here, 'places.json'), encoding='utf-8-sig') as f:
            places = json.load(f)
    except (OSError, ValueError):   # none, or not readable: the hub folder's own places
        places = None
    return _place_from(places, key, here, own)


def _settings_file():
    """The hub's own settings file (the hub is its only writer; places.json settingsFile says where it is); env
    CONTROL_HUB_SETTINGS_FILE points elsewhere (tests)."""
    return _env('SETTINGS_FILE') or _place('settingsFile', 'data', 'api-limit.json')


def _usd(value):
    """A limit as the hub keeps it (a number from 0 to 100), else None."""
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    # Plain comparisons: NaN and infinity fail them, and a huge whole number compares without the OverflowError that
    # math.isfinite would raise on it (AP1 review M5: get_settings never raises).
    return value if 0 <= value <= 100 else None


def _read_settings_file():
    """The limit from the hub's file (strict UTF-8; a BOM is fine), cut to whole cents like the hub's own read
    (L4 item 8, AP1 re-review N1: a hand-written 12.345 is 12.34 for the hub and every client), else None."""
    try:
        with open(_settings_file(), 'r', encoding='utf-8-sig') as f:
            value = json.load(f)
    except Exception:
        return None
    usd = _usd(value.get('apiDayMaxUsd')) if isinstance(value, dict) else None
    return None if usd is None else math.floor(usd * 100 + 1e-9) / 100


def get_settings():
    """The most all paid API use together may spend per budget day (23:00 to 23:00).
    -> {'ok', 'apiDayMaxUsd', 'source', 'problem'?}: source 'hub' (the hub's /api answered); 'file' when it gives no usable
    answer (down, slow): the hub's own file, read only - allowed hub-down fallback on the safe side; 'none' with
    apiDayMaxUsd 0 and ok False when neither answers: make no paid call then. Never raises."""
    r = _hub('GET', '/api')
    if r is not None and r[0] == 200 and isinstance(r[1], dict) and _usd(r[1].get('limitUsd')) is not None:
        out = {'ok': True, 'apiDayMaxUsd': r[1]['limitUsd'], 'source': 'hub'}
        problem = r[1].get('problem')   # why the limit is $0 while the hub can't read its file; absent when there is none
        if isinstance(problem, str) and problem:
            out['problem'] = problem[:200]
        return out
    value = _read_settings_file()
    if value is not None:
        return {'ok': True, 'apiDayMaxUsd': value, 'source': 'file'}
    return {'ok': False, 'apiDayMaxUsd': 0, 'source': 'none'}


# ---------------------------------------------------------------- Seat: wait for, hold and hand back a machine

_START_HUB_EVERY_SEC = 60   # per process: every seat in it together
# The look at the status helper's port before a start (L4 item 11). A refused connect to a closed port on this PC takes about
# 2 s from Python on Windows, so 3 s; no answer in this time = not known down.
_HUB_LOOK_SEC = 3.0
_hub_start_lock = threading.Lock()
_last_hub_start = float('-inf')   # this process's last start (all seats)
_hub_look = None                  # the look in progress (a thread), one at a time
_MAX_POLL_SEC = 30   # the status helper keeps a waiter 90 s after its last try
_RANK = {None: 0, 'at-next-save': 1, 'now': 2}
_PEEK_WAKE_SEC = 1.0        # a held Seat's thread wakes this often ...
_PEEK_STATE_EVERY_SEC = 2.0  # ... and reads /state at most this often (stops, reservations, own-order advice)
_EARLY_RENEW_GAP_SEC = 5.0   # at most one early renewal per 5 s


# The level table: a kind's number is its entry in pinApps ([{app: <kind>, name, level}]) of the helper's /state answer. It is
# read from the very answer a seat is looking at and never kept. seat.js has the same rules (test/test_levels.py,
# test/levels.test.js).
def _table_of(state):
    table = state.get('pinApps') if isinstance(state, dict) else None
    return [e for e in table if isinstance(e, dict) and isinstance(e.get('app'), str)] if isinstance(table, list) else []


def _is_number(value):
    """A finite number (True is none). Compared, not math.isfinite: that raises on a huge whole number."""
    return not isinstance(value, bool) and isinstance(value, (int, float)) and abs(value) <= sys.float_info.max


def _numbered(state, kind):
    """The table's entry for this kind, if it has a number there; else None."""
    return next((e for e in _table_of(state) if e['app'] == kind and _is_number(e.get('level'))), None)


def _kind_name(state, level):
    """A level's kind (seat.js kindName): a text is the kind itself, in the table or not; a number (or a text of digits only
    that is no kind in the table) is the kind that has this number there. None: it has no name."""
    if isinstance(level, str):
        if not re.fullmatch('[0-9]+', level) or any(e['app'] == level for e in _table_of(state)):
            return level
        level = float(level)   # not int: that raises on thousands of digits
    if not _is_number(level):
        return None
    return next((e['app'] for e in _table_of(state) if _is_number(e.get('level')) and e['level'] == level), None)


def _own_pin(pin, name):
    """Is this reservation for the app of this kind (seat.js ownPin)? One that names the hub's app (hubApp): when it lists the
    kind (kinds), or the kind is registered to that app - never by its app, which is only the app's first kind or its name in
    small letters. An older one without hubApp names the kind itself."""
    hub_app = pin.get('hubApp')
    if not (isinstance(hub_app, str) and hub_app):
        return pin.get('app') == name
    if name is None:
        return False
    if isinstance(pin.get('kinds'), list) and name in pin['kinds']:
        return True
    return _app_for(name, None)[0].lower() == hub_app.lower()


def hub_stop_for(state, claim_id, machine, level, now=None):
    """Why the status helper's /state says this claim must stop now, or None (seat.js hubStopFor). A stop whose target is
    the claim and isn't 'stopped' yet, a running stop-hold for the claim's app (its app is the kind; only a kind with a number
    in the answer's table hears one) on its machine, or a pin (a reservation) on the machine for another app (_own_pin). A
    /state without pins or stops is never a hit."""
    if not isinstance(state, dict):
        return None
    now = time.time() if now is None else now
    name = _kind_name(state, level)   # None for a number without a name: then no pin is "its own"
    machines = state.get('machines')
    m = machines.get(machine) if isinstance(machines, dict) else None
    pin = m.get('pin') if isinstance(m, dict) and isinstance(m.get('pin'), dict) else None
    if pin is None and isinstance(state.get('pins'), list):
        pin = next((p for p in state['pins'] if isinstance(p, dict) and p.get('machine') == machine), None)
    if pin is not None and not _own_pin(pin, name):
        return 'pinned to %s by %s' % (pin.get('app'), pin.get('by'))
    stops = state.get('stops')
    for s in stops if isinstance(stops, list) else []:
        if not isinstance(s, dict):
            continue
        own = s.get('target') == claim_id and s.get('status') != 'stopped'
        until = _parse_until(s.get('until') or '') if isinstance(s.get('until'), str) else 0
        hold = s.get('machine') == machine and _numbered(state, name) is not None and s.get('app') == name and not (until and until <= now)
        if own or hold:
            return 'stopped from the control hub by %s' % s.get('by')
    return None


def _advice_for(state, claim_id):
    """The status helper's stop advice for this claim's hub grant (a want, a ready waiter, its quiet time is over), or None."""
    advice = state.get('advice') if isinstance(state, dict) else None
    a = advice.get(_hub_id_of(claim_id)) if isinstance(advice, dict) and claim_id else None
    return (a.get('why') or a.get('stop')) if isinstance(a, dict) and a.get('stop') else None


def _own_order_of(claim_id, level):
    """Does this claim deal with the own-order helper? Its keeper knows; without one, a registered kind's ownOrder does.
    None: not known here."""
    k = _keeper(claim_id)
    if k is not None:
        return k.own
    return _kinds[level][2] if _known_level(level) else None


def _parse_until(value):
    """The claim's until (ISO text from the hub) as epoch seconds; 0 when unreadable."""
    try:
        from datetime import datetime
        return datetime.strptime(value.replace('Z', '+0000'), '%Y-%m-%dT%H:%M:%S.%f%z').timestamp()
    except Exception:
        try:
            from datetime import datetime
            return datetime.strptime(value.replace('Z', '+0000'), '%Y-%m-%dT%H:%M:%S%z').timestamp()
        except Exception:
            return 0


def _hub_refused():
    """True only when nothing listens at the status helper's address (connection refused). A connection, a timeout or any
    other error = not known down. Never raises."""
    try:
        u = urllib.parse.urlsplit(_status_base())
        sock = socket.create_connection((u.hostname, u.port or 80), timeout=_HUB_LOOK_SEC)
    except ConnectionRefusedError:
        return True
    except Exception:
        return False
    try:
        sock.close()
    except Exception:
        pass
    return False


def _reset_hub_start():
    """Tests only: this process's minute starts over."""
    global _last_hub_start
    _last_hub_start = float('-inf')


def _wait_hub_look(timeout=10):
    """Tests only: waits for the look in progress, if any."""
    look = _hub_look
    if look is not None:
        look.join(timeout)


def _recipe_of(stop):
    """{'pids': [...], 'units': [...]} from a caller's dict, or None."""
    if not isinstance(stop, dict):
        return None
    return {'pids': list(stop.get('pids') or []), 'units': list(stop.get('units') or [])}


class Seat:
    """Same behaviour as seat.js: take (waits), keep the claim renewed from a daemon thread, stop, release.

    `with Seat(...) as s:` takes on enter (TimeoutError when it gave up: max_wait/poll go to the constructor for that)
    and releases on exit. renew_sec is for tests. stop {'pids', 'units'}: how the Control hub may end this work after a Stop,
    sent with the ask (opt-in, as claim(stop=)); set_stop_recipe() for one known only once the seat is held.
    """

    def __init__(self, machine, by, what, level, lease_sec=180, quiet_ok=False, own=None, log=None,
                 start_hub=None, max_wait=None, poll=_MAX_POLL_SEC, renew_sec=None, stop=None):
        self.machine, self.by, self.what, self.level = machine, by, what, level
        self._ask_recipe = _recipe_of(stop)   # sent with every ask of this seat
        self._recipe = None                   # set_stop_recipe: sent once with the next renewal
        self._recipe_sent = False
        self.lease_sec = lease_sec
        self.quiet_ok = quiet_ok is True
        self.own = own   # fields for the app's own-order helper, as they are
        self._log = log or (lambda msg: None)
        self._start_hub = start_hub   # how this seat's app starts its own-order helper; None: the seat waits until it answers
        self._max_wait, self._poll = max_wait, poll
        # Cut-over 12-13: at most every 10 s (the hub counts a grant gone after missed check-ins; own-order advice comes with renewals)
        self._renew_sec = renew_sec if renew_sec else max(5.0, min(lease_sec / 3.0, 10.0))
        self.held = False
        self.id = None
        self.stop = None
        self.stop_why = None
        self._until = 0.0
        self._progress = None
        self._lock = threading.RLock()
        self._wake = threading.Event()
        self._thread = None
        self._released = False
        self._on_stop = []
        self.refusal = None   # the reason when it was refused for good (unknown machine or level)

    def log(self, msg):
        try:
            self._log(msg)
        except Exception:
            pass

    def take(self, max_wait=None, poll=_MAX_POLL_SEC):
        """-> True (held) | False (gave up). The first try always happens; max_wait=0 is one try. Giving up ends the waiter
        the status helper keeps for this take at once (final review m5), so lower parts are not held back by it for 90 s."""
        if self.held:
            return True
        poll = max(0.01, min(poll, _MAX_POLL_SEC))
        t0 = time.time()
        last_reason = None
        waiter_id = None   # the waiter the status helper keeps for this take (a queued refusal names it)
        self._released = False
        self.refusal = None
        while True:
            r = claim(self.machine, self.by, self.what, self.level, self.lease_sec, self.quiet_ok, self.own,
                      queue=False if max_wait == 0 else True, stop=self._ask_recipe)   # one try: no waiter left behind
            if r.get('waiterId'):
                waiter_id = r['waiterId']
            if r.get('granted'):
                self._adopt(r.get('id'), _parse_until(r.get('until') or '') or time.time() + self.lease_sec)
                self.log('holding %s' % self.machine)
                return True
            reason = r.get('reason')
            if r.get('permanent'):
                self.refusal = reason
                self.log('refused for good: %s' % reason)
                return False
            if reason != last_reason:
                last_reason = reason
                self.log('waiting for %s: %s' % (self.machine, reason))
            if reason == 'hub down' and self._start_hub and _own_order_of(self.id, self.level) is True:
                self._maybe_start_hub()
            left = float('inf') if max_wait is None else max_wait - (time.time() - t0)
            if left <= 0:
                if waiter_id:
                    unwant(waiter_id)   # never raises; a helper that doesn't answer ends it by itself 90 s after the last try
                return False
            time.sleep(min(poll, left))

    def _adopt(self, claim_id, until):
        """Hold a claim (also one another process of the same tool took) and start renewing it."""
        with self._lock:
            self.id, self._until, self.held = claim_id, until, True
            self.stop = self.stop_why = None
            self._released = False
            self._wake.set()   # an older renew thread (release, then take again) ends; this one gets its own event
            self._wake = threading.Event()
            self._thread = threading.Thread(target=self._loop, args=(self._wake,), daemon=True, name='hub-seat-renew')
            self._thread.start()

    def _maybe_start_hub(self):
        """No answer: start the status helper only when nothing listens at its address (a slow or busy one never gets a
        second copy), at most once a minute per process (L4 item 11, as seat.js). The hub down while the status helper answers
        starts nothing. The look runs in its own thread: take doesn't wait for it. Not a daemon thread (L4 fix round 1,
        review m2): a script whose one-try take ends and that exits at once still waits for the look and the start."""
        global _hub_look
        with _hub_start_lock:
            if _hub_look is not None and _hub_look.is_alive():
                return
            if time.time() - _last_hub_start < _START_HUB_EVERY_SEC:
                return
            _hub_look = threading.Thread(target=self._start_hub_if_refused, daemon=False, name='hub-seat-start')
            _hub_look.start()

    def _start_hub_if_refused(self):
        global _last_hub_start
        if not _hub_refused():
            return   # something listens: slow or busy, not down
        with _hub_start_lock:
            if time.time() - _last_hub_start < _START_HUB_EVERY_SEC:
                return
            _last_hub_start = time.time()
        self.log('status helper down (nothing listens at its address): starting it')
        try:
            self._start_hub()
        except Exception:   # the next try, a minute on, starts it again
            pass

    def progress(self, text):
        self._progress = text

    def on_stop(self, fn):
        self._on_stop.append(fn)
        if self.stop == 'now':   # the stop came before this was registered: call it at once
            try:
                fn(self.stop, self.stop_why)
            except Exception:
                pass

    def _set_stop(self, stop, why):
        with self._lock:
            if _RANK.get(stop, 0) <= _RANK.get(self.stop, 0):
                return
            self.stop = stop
            self.stop_why = why or ('asked to stop now' if stop == 'now' else 'asked to stop at the next save')
            self.log('stop %s: %s' % (stop, self.stop_why))
            callbacks = list(self._on_stop) if stop == 'now' else []
        for fn in callbacks:
            try:
                fn(stop, self.stop_why)
            except Exception:
                pass

    def _loop(self, wake):
        """Renews every renew_sec. Between renewals it wakes each second and renews at once when the claim's own check-ins
        (every 5 s) heard a stop from the hub. A kind registered with ownOrder also reads its own-order helper's /state, at
        most every 2 s (no other kind ever asks that helper): a stop for
        this claim, a reservation for another app or own-order stop advice for it renews early (at most once per 5 s), so a
        "stop now" comes within seconds. A helper that doesn't answer is skipped; the renew answer still decides."""
        next_renew = time.monotonic() + self._renew_sec
        last_look = early_at = float('-inf')
        while not wake.wait(max(0.0, min(_PEEK_WAKE_SEC, next_renew - time.monotonic()))):
            if not self.held or wake is not self._wake:
                return
            now = time.monotonic()
            if now >= next_renew:
                self._renew_now()
                next_renew = time.monotonic() + self._renew_sec
                continue
            if self.stop == 'now':
                continue
            if _own_order_of(self.id, self.level) is False:   # the hub alone: a stop its keeper heard at a check-in
                k = _keeper(self.id)
                if k is not None and k.stop_seen:
                    self._renew_now()
                continue
            if now - last_look < _PEEK_STATE_EVERY_SEC:
                continue
            last_look = now
            try:
                st = helper_state()
                why = hub_stop_for(st, self.id, self.machine, self.level) or _advice_for(st, self.id)
            except Exception:
                why = None
            if why and time.monotonic() - early_at >= _EARLY_RENEW_GAP_SEC and self.held and wake is self._wake:
                early_at = time.monotonic()
                self.log('%s (hub /state): asking the hub now instead of at the next renewal' % why)
                self._renew_now()

    def set_stop_recipe(self, recipe):
        """As seat.js setStopRecipe: {'pids', 'units'} the Control hub may end after a Stop, sent with the next renewal (at
        once when held). A recipe the hub refuses is logged and left out; the seat goes on."""
        rec = _recipe_of(recipe)
        if rec is None:
            return
        with self._lock:
            self._recipe, self._recipe_sent = rec, False
        if self.held:
            self._renew_now()

    def _renew_now(self):
        with self._lock:
            if not self.held:
                return
            recipe = self._recipe if self._recipe is not None and not self._recipe_sent else None
            r = renew(self.id, self._progress, recipe)
            if not self.held:
                return
            if r.get('ok') and recipe is not None:
                self._recipe_sent = True
                if r.get('recipeRefused'):
                    self.log("the hub can't force-stop this work: %s" % r['recipeRefused'])
            if r.get('ok'):
                if r.get('until'):
                    self._until = _parse_until(r['until']) or self._until
                if r.get('stop'):
                    self._set_stop(r['stop'], r.get('why'))
            elif r.get('lost'):
                self.held = False
                self._set_stop('now', 'claim lost')
            elif time.time() >= self._until:
                self.held = False
                self._set_stop('now', "hub down past the claim's until")

    def may_start_job(self):
        """Renews right now. -> '' when held and nobody asked us to stop, else the reason in plain words."""
        if self.held:
            try:
                self._renew_now()
            except Exception:
                pass
        if self.stop:
            return self.stop_why
        return '' if self.held else 'not holding a machine'

    def release(self):
        """Hands the machine back. Never raises; safe to call twice."""
        self._wake.set()
        claim_id, was_released = self.id, self._released
        self._released = True
        self.held = False
        if not claim_id or was_released:
            return
        try:
            r = release(claim_id)
            if not r.get('ok') and r.get('reason') == 'hub down':
                self.log('hub down: the claim ends by itself with its lease')
        except Exception:
            pass

    def __enter__(self):
        if not self.take(self._max_wait, self._poll):
            raise TimeoutError('gave up waiting for %s' % self.machine)
        return self

    def __exit__(self, *exc):
        self.release()
        return False
