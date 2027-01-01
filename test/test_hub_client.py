"""Tests hub_client.py against this folder's stand-ins (test/stand-ins.js run as a program: the hub's and an own-order helper's,
random ports, made-up apps, kinds and systems) and dead ports. Every test sets both CONTROL_HUB_URL and CONTROL_HUB_STATUS_URL.
What the helper's stand-in does by rule and what a test scripts (/_test/... with helper_ctl) stands in the head of fake-helper.js."""
import atexit
import json
import os
import shutil
import socket
import subprocess
import sys
import threading
import time
import unittest
import urllib.request

HUB = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HUB)
import hub_client  # noqa: E402

# While no test has set other addresses this process asks this one, where nobody listens (deadUrl of stand-ins.js): what runs
# outside a class with stand-ins, or is left over after it, never reaches this PC's hub or helper. A test about "no address set"
# takes both away itself, for a child process or for a call that opens no connection.
DEAD = 'http://127.0.0.1:2'
os.environ['CONTROL_HUB_URL'] = os.environ['CONTROL_HUB_STATUS_URL'] = DEAD

# 12-22: a release against a hub that is down sends its done again; tests don't wait the real second between tries
DONE_RETRY_DEFAULT_SEC = getattr(hub_client, 'DONE_RETRY_SEC', None)
hub_client.DONE_RETRY_SEC = 0.02

NODE = os.environ.get('CONTROL_HUB_NODE_EXE') or shutil.which('node') or 'node'
STAND_INS = os.path.join(HUB, 'test', 'stand-ins.js')
# The made-up apps, kinds and systems both stand-ins use (test/made-up.js): one place for the three suites.
LISTS = json.loads(subprocess.run([NODE, STAND_INS, '--print-lists'], capture_output=True, text=True, timeout=30, check=True).stdout)
M1, M2 = LISTS['machines'][1:3]
APP_KEY = 'made-up-key'
_NO_PROXY = urllib.request.build_opener(urllib.request.ProxyHandler({}))


_dead = []   # the sockets of dead_port, kept until the process ends


def dead_port():
    """A port where nothing listens. It stays taken (bound, never listening: a connect is refused), so no server started
    meanwhile, here or by another test run, can get it and answer."""
    s = socket.socket()
    s.bind(('127.0.0.1', 0))
    _dead.append(s)
    return s.getsockname()[1]


atexit.register(lambda: [s.close() for s in _dead])


def dead_url():
    return 'http://127.0.0.1:%d' % dead_port()


def set_env(**values):
    """Sets env vars (None removes one); -> a function that puts the old values back."""
    old = {k: os.environ.get(k) for k in values}
    for k, v in values.items():
        if v is None:
            os.environ.pop(k, None)
        else:
            os.environ[k] = v

    def restore():
        for k, v in old.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v
    return restore


def set_urls(hub_url, status_url):
    """Both addresses (None: unset). -> the undo."""
    return set_env(CONTROL_HUB_URL=hub_url, CONTROL_HUB_STATUS_URL=status_url)


def set_settings_file(path):
    """The hub-down settings file (None: unset, so the place places.json names). -> the undo."""
    return set_env(CONTROL_HUB_SETTINGS_FILE=path)


def start_hubs():
    """The hub's stand-in and the own-order helper's beside it. -> (process, the helper's url, the hub's url)."""
    proc = subprocess.Popen([NODE, STAND_INS], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
    parts = proc.stdout.readline().split()
    assert len(parts) == 4 and parts[0] == 'PORT' and parts[2] == 'HUB', parts
    return proc, 'http://127.0.0.1:%s' % parts[1], 'http://127.0.0.1:%s' % parts[3]


def stop_hubs(proc):
    proc.stdin.close()
    proc.wait(10)
    proc.stdout.close()


def fake2(hub_url, method, path, body=None):
    """A request to the hub's stand-in (its /_test/... controls too). -> the parsed answer."""
    data = None if body is None else json.dumps(body).encode('utf-8')
    req = urllib.request.Request(hub_url + path, data=data, method=method,
                                 headers={'Content-Type': 'application/json'} if data else {})
    with _NO_PROXY.open(req, timeout=5) as r:
        return json.loads(r.read().decode('utf-8'))


def helper_ctl(helper_url, method, path, body=None):
    """The same to the helper's stand-in: what it was sent (/_test/seen) and its scripts. Never recorded there."""
    return fake2(helper_url, method, path, body)


def told_the_key(helper_url):
    """The requests to the helper that carried an app key: always none, the key is for the hub only."""
    return ['%s %s' % (r['method'], r['path']) for r in helper_ctl(helper_url, 'GET', '/_test/seen') if r['key'] is not None]


def wait_for(fn, sec=3.0):
    end = time.time() + sec
    while True:
        v = fn()
        if v or time.time() >= end:
            return v
        time.sleep(0.05)


_seats = []   # the seats made since the last end_seats()


def seat(*args, **kw):
    """A Seat. Every one a test takes is made here, so that end_seats() finds it."""
    _seats.append(hub_client.Seat(*args, **kw))
    return _seats[-1]


def end_seats():
    """After each test: ends the renewals of its seats. One that a test left held (it failed before its release) would go on
    asking, at the stand-ins of the next tests and then at whatever address is set. The hub is told nothing."""
    while _seats:
        s = _seats.pop()
        s._wake.set()
        s.held = False
    for th in threading.enumerate():
        if th.name == 'hub-seat-renew':
            th.join(10)


def load_fixture_apps():
    """The made-up registrations, loaded into hub_client's cache so a test never depends on which test class ran before it."""
    hub_client._load_apps(LISTS['apps'])


def setUpModule():
    load_fixture_apps()


class WithHubs(unittest.TestCase):
    """Both stand-ins for the class, both addresses and a made-up app key set. After each test the helper's stand-in forgets all
    but its lists (the hub's keeps its turns), and the test fails when a request to the helper carried an app key."""
    @classmethod
    def setUpClass(cls):
        cls.proc, cls.status_url, cls.hub_url = start_hubs()
        cls.restore, cls.restore_key = set_urls(cls.hub_url, cls.status_url), set_env(CONTROL_HUB_KEY=APP_KEY)

    @classmethod
    def tearDownClass(cls):
        cls.restore_key()
        cls.restore()
        stop_hubs(cls.proc)

    def tearDown(self):
        # A keeper left by a test (a claim it never released) checks in at the address set at that moment: on the next class's
        # stand-in it would be unknown and ask again there, adding asks the next test reads. End them all after each test, and
        # let what is still on its way to the helper arrive before it forgets.
        end_seats()   # first: a renewal goes through the seat's keeper
        for claim_id in list(hub_client._keepers):
            hub_client._drop(claim_id)
        for th in threading.enumerate():
            if th.name in ('hub-keeper', 'hub-lease-note'):
                th.join(10)
        told = told_the_key(self.status_url)
        helper_ctl(self.status_url, 'POST', '/_test/reset', {})
        self.assertEqual(told, [], 'the app key was sent to the own-order helper')

    def seen(self):
        """Every request the helper got in this test: [{method, path, body, key}]."""
        return helper_ctl(self.status_url, 'GET', '/_test/seen')

    def sent(self, path):
        """The bodies of its requests to one path."""
        return [r['body'] for r in self.seen() if r['path'] == path]

    def advise(self, claim_id, stop, why):
        """Scripts the helper's advice for the turn this claim has at the hub now."""
        helper_ctl(self.status_url, 'POST', '/_test/advice', {'id': hub_client._hub_id_of(claim_id), 'stop': stop, 'why': why})

    def asks(self):
        return fake2(self.hub_url, 'GET', '/_test/asks')

    def grants(self):
        return fake2(self.hub_url, 'GET', '/_test/grants')

    def test_address_of_asks_the_hub(self):
        fake2(self.hub_url, 'POST', '/_test/address', {'atlas': {'address': '198.51.100.2', 'via': 'Cable'}})
        self.assertEqual(hub_client.address_of('atlas'), {'address': '198.51.100.2', 'via': 'Cable'})
        self.assertEqual(fake2(self.hub_url, 'GET', '/_test/address-queries')[-1], 'target=atlas&from=pc')
        hub_client.address_of('atlas', frm='bolt')
        self.assertEqual(fake2(self.hub_url, 'GET', '/_test/address-queries')[-1], 'target=atlas&from=bolt')
        self.assertIsNone(hub_client.address_of('nope'))

    def holder(self, machine=M1):
        return hub_client.helper_state()['machines'][machine]['holder']


class NoAddressSet(unittest.TestCase):
    def test_while_no_test_has_set_one_the_dead_address_is_asked(self):
        self.assertEqual((hub_client._base(), hub_client._status_base()), (DEAD, DEAD))


class HubDown(unittest.TestCase):
    def setUp(self):
        self.restore = set_urls(dead_url(), dead_url())

    def tearDown(self):
        self.restore()

    def test_hub_down_answers(self):
        self.assertEqual(hub_client.claim(M1, 'suite', 'x', 'alpha-night'), {'granted': False, 'reason': 'hub down'})
        self.assertEqual(hub_client.claim(M1, 'Bravo', 'x', 'bravo-render'), {'granted': False, 'reason': 'hub down'})
        self.assertEqual(hub_client.renew('abc'), {'ok': False, 'stop': None})
        self.assertEqual(hub_client.release('abc'), {'ok': False, 'reason': 'hub down'})
        self.assertIsNone(hub_client.helper_state())
        self.assertEqual(hub_client.unwant('w1'), {'ok': False, 'reason': 'hub down'})

    def test_settings_when_the_hub_is_down_file_then_none(self):
        # task AP1: the hub's own file, read only (the hub is its only writer); without it none and 0 (no paid call)
        import tempfile
        d = tempfile.mkdtemp(prefix='hub-settings-py-')
        self.addCleanup(shutil.rmtree, d, True)
        f = os.path.join(d, 'hub-settings.json')
        restore = set_settings_file(f)
        try:
            self.assertEqual(hub_client.get_settings(), {'ok': False, 'apiDayMaxUsd': 0, 'source': 'none'})
            with open(f, 'w', encoding='utf-8-sig') as fh:   # a BOM is fine
                json.dump({'apiDayMaxUsd': 6.5, 'at': 'x', 'by': 'y'}, fh)
            self.assertEqual(hub_client.get_settings(), {'ok': True, 'apiDayMaxUsd': 6.5, 'source': 'file'})
            # review M5: a huge whole number (math.isfinite would raise OverflowError on it) or an overflowing float is none
            for text in ('{"apiDayMaxUsd": ', '{"apiDayMaxUsd": 101}', '{"apiDayMaxUsd": "8"}', '{"apiDayMaxUsd": true}', '[8]',
                         '{"apiDayMaxUsd": 1%s}' % ('0' * 400), '{"apiDayMaxUsd": 1e400}', '{"apiDayMaxUsd": NaN}'):
                with open(f, 'w', encoding='utf-8') as fh:
                    fh.write(text)
                self.assertEqual(hub_client.get_settings(), {'ok': False, 'apiDayMaxUsd': 0, 'source': 'none'}, text)
        finally:
            restore()

    def test_settings_file_forms_the_hub_calls_damaged_are_none_and_cents_are_cut(self):
        # L4 item 8 (AP1 re-review N1): the three clients agree with the hub on a hand-made file
        import tempfile
        d = tempfile.mkdtemp(prefix='hub-settings-py-n1-')
        self.addCleanup(shutil.rmtree, d, True)
        f = os.path.join(d, 'hub-settings.json')
        restore = set_settings_file(f)
        try:
            for what, data in (('a wrong-case key', b'{"ApiDayMaxUsd": 50}'), ('an all-caps key', b'{"APIDAYMAXUSD": 50}'),
                               ('single quotes', b"{'apiDayMaxUsd': 50}"), ('an unquoted key', b'{apiDayMaxUsd: 50}'),
                               ('UTF-16 with a BOM', b'\xff\xfe' + '{"apiDayMaxUsd": 50}'.encode('utf-16-le')),
                               ('a leading zero', b'{"apiDayMaxUsd": 050}'), ('a trailing dot', b'{"apiDayMaxUsd": 5.}')):
                with open(f, 'wb') as fh:
                    fh.write(data)
                self.assertEqual(hub_client.get_settings(), {'ok': False, 'apiDayMaxUsd': 0, 'source': 'none'}, what)
            with open(f, 'w', encoding='utf-8') as fh:
                fh.write('{"apiDayMaxUsd": 12.345}')
            self.assertEqual(hub_client.get_settings(), {'ok': True, 'apiDayMaxUsd': 12.34, 'source': 'file'})
        finally:
            restore()

    def test_silent_hub_times_out_in_1s(self):
        s = socket.socket()
        s.bind(('127.0.0.1', 0))
        s.listen(5)   # accepts, never replies
        try:
            url = 'http://127.0.0.1:%d' % s.getsockname()[1]
            os.environ['CONTROL_HUB_URL'] = url
            os.environ['CONTROL_HUB_STATUS_URL'] = url
            t0 = time.time()
            self.assertEqual(hub_client.claim(M1, 'suite', 'x', 'alpha-night'), {'granted': False, 'reason': 'hub down'})
            self.assertLess(time.time() - t0, 2.0)
        finally:
            s.close()

    def test_status_address_is_dead_when_only_the_hub_address_points_elsewhere(self):
        # Review Focus 1: a test or trial that points CONTROL_HUB_URL at a stand-in never reaches the live helper
        restore = set_urls('http://127.0.0.1:8071', None)
        try:
            self.assertEqual(hub_client._status_base(), 'http://127.0.0.1:1')
        finally:
            restore()
        restore = set_urls(None, None)
        try:
            self.assertEqual((hub_client._base(), hub_client._status_base()), ('http://127.0.0.1:8070', 'http://127.0.0.1:8072'))
        finally:
            restore()


def named_place(key):
    """What this folder's places.json names for key; '' when it names nothing, or is not there (a PC without that place)."""
    try:
        with open(os.path.join(HUB, 'places.json'), encoding='utf-8') as f:
            return (json.load(f).get(key) or '').strip()
    except FileNotFoundError:
        return ''


class Places(unittest.TestCase):
    # 12-23: the helpers name no app and read through no old-path link: the few places they share with other programs
    # are named in places.json beside the code (hub-env.js place; one data file for JS, Python and PowerShell)
    def test_place_from_is_the_named_place_else_the_hub_folders_own(self):
        here = os.path.join('R', 'hub')
        self.assertEqual(hub_client._place_from({'settingsFile': ' X:\\s.json '}, 'settingsFile', here, ('data', 'api-limit.json')), 'X:\\s.json')
        for places in ({}, None, {'settingsFile': ''}, {'settingsFile': 7}, {'other': 'x'}):
            self.assertEqual(hub_client._place_from(places, 'settingsFile', here, ('data', 'api-limit.json')),
                             os.path.join('R', 'hub', 'data', 'api-limit.json'))
            self.assertEqual(hub_client._place_from(places, 'node', here, ()), '', 'no place of its own given: nothing, not a guess')
        self.assertEqual(hub_client._place_from({'node': ' X:\\n.exe '}, 'node', here, ()), 'X:\\n.exe')

    def test_the_hub_down_settings_file_is_the_one_places_json_names_else_the_hub_folders_own(self):
        named = named_place('settingsFile') or os.path.join(HUB, 'data', 'api-limit.json')
        restore = set_settings_file(None)
        try:
            self.assertEqual(hub_client._settings_file(), named)
        finally:
            restore()
        js = subprocess.run([NODE, '-e', "process.stdout.write(require(process.argv[1]).place('settingsFile','data','api-limit.json'))",
                             os.path.join(HUB, 'hub-env.js')], capture_output=True, text=True).stdout
        self.assertEqual(js, named, 'the JS helpers read the same place')


class EnvNames(unittest.TestCase):
    """The settings come from CONTROL_HUB_<NAME>."""
    def test_a_setting_is_read_from_its_name(self):
        for name, read in (('URL', hub_client._base), ('STATUS_URL', hub_client._status_base), ('SETTINGS_FILE', hub_client._settings_file)):
            restore = set_env(**{'CONTROL_HUB_' + name: 'http://set.test'})
            try:
                self.assertEqual((hub_client._env(name), read()), ('http://set.test', 'http://set.test'), name)
            finally:
                restore()


class StatusDown(unittest.TestCase):
    """The hub up, the own-order helper down."""
    def test_status_down_is_hub_down(self):
        proc, _status_url, hub_url = start_hubs()
        restore = set_urls(hub_url, dead_url())
        try:
            self.assertEqual(hub_client.claim(M1, 'batch', 'x', 'alpha-night'), {'granted': False, 'reason': 'hub down'})
            self.assertEqual(hub_client.claim('pc', 'chat', 'x', 'alpha-own'), {'granted': False, 'reason': 'hub down'})
            self.assertEqual(fake2(hub_url, 'GET', '/_test/asks'), [], 'no claim slips past the precheck')
            c = hub_client.claim(M1, 'Bravo', 'chat', 'bravo-render')   # a plain kind: no precheck
            self.assertTrue(c['granted'], c)
            hub_client.release(c['id'])
        finally:
            restore()
            stop_hubs(proc)


class RoundTrip(WithHubs):
    def test_claim_sends_uses_and_memory(self):
        c = hub_client.claim(M1, 'suite', 'cpu build', 'alpha-night', lease_sec=60, uses='cpu', ram_gb=20)
        self.assertTrue(c['granted'], c)
        a = self.asks()[-1]
        self.assertEqual((a.get('uses'), a.get('ramGb'), 'vramGb' in a), ('cpu', 20, False))
        hub_client.release(c['id'])

    def test_claim_sends_by_cut_to_40(self):
        # 12-22 review D10: who asks (hub rule 13); above 40 characters the hub answers 400
        c = hub_client.claim(M2, 'lab session', 'x', 'bravo-aid')
        self.assertTrue(c['granted'], c)
        self.assertEqual(self.asks()[-1].get('by'), 'lab session')
        hub_client.release(c['id'])
        long_by = '  a tool whose name goes on and on, well past the forty characters the hub takes  '
        c = hub_client.claim(M2, long_by, 'x', 'bravo-aid')
        self.assertTrue(c['granted'], c)
        sent = self.asks()[-1].get('by')
        self.assertTrue(sent and 39 <= len(sent) <= 40 and long_by.strip().startswith(sent), sent)
        hub_client.release(c['id'])
        c = hub_client.claim(M2, 'Solo Tool', 'x', None)   # no kind: the asker is an app of its own - not said twice
        self.assertTrue(c['granted'], c)
        self.assertEqual((self.asks()[-1]['app'], 'by' in self.asks()[-1]), ('Solo Tool', False))
        hub_client.release(c['id'])
        c = hub_client.claim(M2, '   ', 'x', 'bravo-aid')    # nothing to say: no by
        self.assertTrue(c['granted'], c)
        self.assertNotIn('by', self.asks()[-1])
        hub_client.release(c['id'])

    def test_a_leading_app_name_is_dropped_from_by(self):
        # 12-22: the hub shows "App (by)" - a by that starts with the app's own name read "Charlie (Charlie job 7 ...)"
        def sent(by):
            c = hub_client.claim(M2, by, 'Render job 7', 'charlie-clip')
            self.assertTrue(c['granted'], c)
            hub_client.release(c['id'])
            return self.asks()[-1].get('by')
        self.assertEqual(sent('Charlie job 7 on 192-0-2-10 (Delta)'), 'job 7 on 192-0-2-10 (Delta)')
        self.assertEqual(sent('charlie: night batch'), 'night batch')
        self.assertEqual(sent('CHARLIE - clip 3'), 'clip 3')
        self.assertEqual(sent('Charlie-clip'), 'clip')
        self.assertEqual(sent('Charlieson test'), 'Charlieson test', 'not the whole word: kept')
        self.assertEqual(sent('Alpha render test'), 'Alpha render test', "another app's name: kept")
        self.assertEqual(sent('job 7 for Charlie'), 'job 7 for Charlie', 'not at the start: kept')
        for by in ('Charlie', ' charlie ', 'Charlie :', 'Charlie - '):
            self.assertIsNone(sent(by), '"%s": nothing left, no by' % by)
        self.assertEqual(sent('Charlie ' + 'a session name that is forty-five letters long'), 'a session name that is forty-five letter',
                         'cut after the name is dropped')

    def test_a_check_in_refused_for_the_app_key_is_stop_now_with_the_reason(self):
        # 12-23: a 401 on a check-in is not a hub that did not answer - the turn is as good as taken away
        restore = set_env(CONTROL_HUB_KEY=None, CONTROL_HUB_KEY_FILE=None)
        c = hub_client.claim(M2, 'runner', 'x', 'bravo-aid')
        self.assertTrue(c['granted'], c)
        fake2(self.hub_url, 'POST', '/_test/require-key', {'key': 'the-real-key'})
        try:
            r = hub_client.renew(c['id'], 'step 2')
            self.assertEqual((r['ok'], r['stop'], r.get('permanent')), (False, 'now', True), r)
            self.assertTrue(r['why'].startswith('the app key is missing or wrong'), r)
            again = hub_client.renew(c['id'])
            self.assertEqual(again['stop'], 'now')
            self.assertTrue(again['why'].startswith('the app key is missing or wrong'), 'a seen refusal keeps its why')
        finally:
            fake2(self.hub_url, 'POST', '/_test/require-key', {'key': None})
            hub_client.release(c['id'])
            restore()

    def test_a_refused_app_key_is_a_refusal_for_good_that_says_so(self):
        # 12-22 review D10: the hub answers 401 to a write without the app key (or with a wrong one)
        restore = set_env(CONTROL_HUB_KEY=None, CONTROL_HUB_KEY_FILE=None)
        fake2(self.hub_url, 'POST', '/_test/require-key', {'key': 'the-real-key'})
        try:
            r = hub_client.claim(M2, 'suite', 'x', 'bravo-aid')
            self.assertEqual((r['granted'], r.get('permanent')), (False, True), r)
            self.assertIn('the app key is missing or wrong', r['reason'])
            os.environ['CONTROL_HUB_KEY'] = 'a-wrong-key'   # from here on there is a key that could go to the helper too
            c = hub_client.claim(M1, 'runner', 'night jobs', 'alpha-night')   # its precheck passed: the ticket is dropped
            self.assertEqual((c['granted'], c.get('permanent')), (False, True), c)
            self.assertTrue(hub_client.claim(M1, 'suite', 'x', 'alpha-night', queue=False).get('permanent'), 'the system is not held by a ticket')
            self.assertEqual({r['key'] for r in self.seen()}, {None}, 'the helper was asked, never with the key')
            os.environ['CONTROL_HUB_KEY'] = 'the-real-key'
            ok = hub_client.claim(M2, 'suite', 'x', 'alpha-own')
            self.assertTrue(ok['granted'], ok)
            self.assertEqual({r['key'] for r in self.seen() if r['path'] == '/note' and (r['body'] or {}).get('id') == ok['id']}, {None},
                             'its notes: without the key the hub got')
            hub_client.release(ok['id'])
        finally:
            fake2(self.hub_url, 'POST', '/_test/require-key', {'key': None})
            restore()

    def test_claim_renew_release(self):
        c = hub_client.claim(M1, 'suite', 'round trip', 'alpha-night', lease_sec=60)
        self.assertTrue(c['granted'], c)
        r = hub_client.renew(c['id'], 'step 1')
        self.assertEqual((r['ok'], r['stop']), (True, None))
        self.assertEqual(wait_for(lambda: (self.holder() or {}).get('progress')), 'step 1')
        sent = [x for x in fake2(self.hub_url, 'GET', '/_test/checkins') if 'progress' in x]
        self.assertEqual(sent[-1]['progress'], 'step 1', 'progress goes to the hub too (its machine card)')
        hub_client.renew(c['id'], 'y' * 120)
        self.assertEqual(fake2(self.hub_url, 'GET', '/_test/checkins')[-1]['progress'], 'y' * 80, 'cut to hubs 80 characters')
        other = hub_client.claim(M1, 'other', 'x', 'alpha-night')
        self.assertFalse(other['granted'])
        self.assertIn('held by suite', other['reason'])
        self.assertEqual(hub_client.release(c['id']), {'ok': True})
        self.assertIsNone(self.holder())
        self.assertEqual(hub_client.renew(c['id']), {'ok': False, 'stop': None, 'lost': True})

    def test_claim_background_only_if_free(self):
        night = hub_client.claim(M1, 'batch', 'run', 'alpha-night')
        self.assertTrue(night['granted'], night)
        self.assertEqual((self.asks()[-1]['app'], self.asks()[-1]['onlyIfFree']), ('Alpha', True))
        chat = hub_client.claim('pc', 'chat', 'reply', 'alpha-own')
        self.assertTrue(chat['granted'], chat)
        self.assertEqual((self.asks()[-1]['app'], self.asks()[-1]['onlyIfFree']), ('Alpha', False))
        coding = hub_client.claim(M2, 'Bravo (desk)', 'chat', 'bravo-render')
        self.assertTrue(coding['granted'], coding)
        self.assertEqual((self.asks()[-1]['app'], self.asks()[-1]['onlyIfFree']), ('Bravo', False))
        # a background part never takes a machine another app holds
        busy = hub_client.claim(M2, 'trainer', 'v7', 'alpha-train', quiet_ok=True)
        self.assertEqual((busy['granted'], busy['holder']), (False, 'Bravo'), busy)
        for c in (night, chat, coding):
            hub_client.release(c['id'])

    def test_detail_carries_level(self):
        c = hub_client.claim(M2, 'py detail', 'bench', 'alpha-check', quiet_ok=True)
        self.assertTrue(c['granted'], c)
        self.assertEqual(self.asks()[-1]['detail'], 'alpha-check: bench')
        hub_client.release(c['id'])
        c = hub_client.claim(M2, 'py detail', None, 'alpha-check', quiet_ok=True)
        self.assertEqual(self.asks()[-1]['detail'], 'alpha-check: py detail')
        hub_client.release(c['id'])
        long = hub_client.claim(M2, 'x', 'w' * 200, 'alpha-check', quiet_ok=True)
        self.assertEqual(len(self.asks()[-1]['detail']), 80)
        hub_client.release(long['id'])

    def test_keeper_lease_end_done(self):
        old = hub_client.CHECKIN_SEC
        hub_client.CHECKIN_SEC = 0.1
        try:
            c = hub_client.claim(M2, 'forgets', 'x', 'alpha-check', quiet_ok=True, lease_sec=0.5)
            self.assertTrue(c['granted'], c)
            self.assertIn(c['id'], [g['id'] for g in self.grants()])
            gone = wait_for(lambda: c['id'] not in [g['id'] for g in self.grants()], 4)
            self.assertTrue(gone, 'the grant ended at the lease end')
            self.assertTrue(wait_for(lambda: self.holder(M2) is None, 2), 'the status helper shows it free')
            # the holder is gone as soon as the hub's turn is; the keeper tells the helper after the hub, so its note may still be on the way
            done = lambda: [b for b in self.sent('/note') if 'done' in b]
            self.assertTrue(wait_for(done), 'the keeper told it')
            self.assertEqual(done(), [{'id': c['id'], 'done': True}])
        finally:
            hub_client.CHECKIN_SEC = old

    def test_keeper_checks_in(self):
        old = hub_client.CHECKIN_SEC
        hub_client.CHECKIN_SEC = 0.1
        try:
            c = hub_client.claim(M2, 'kept', 'x', 'alpha-check', quiet_ok=True)
            n = len([x for x in fake2(self.hub_url, 'GET', '/_test/checkins') if x.get('id') == c['id']])
            self.assertTrue(wait_for(lambda: len([x for x in fake2(self.hub_url, 'GET', '/_test/checkins')
                                                  if x.get('id') == c['id']]) >= n + 3, 3))
            hub_client.release(c['id'])
        finally:
            hub_client.CHECKIN_SEC = old

    def test_renew_ask_again_keeps_id(self):
        c = hub_client.claim(M2, 'survivor', 'x', 'alpha-check', quiet_ok=True)
        self.assertTrue(c['granted'], c)
        fake2(self.hub_url, 'POST', '/_test/forget', {'id': c['id']})   # the hub restarted and forgot it
        r = hub_client.renew(c['id'], 'step 2')
        self.assertEqual((r['ok'], r['stop']), (True, None), r)
        new_id = hub_client._hub_id_of(c['id'])
        self.assertNotEqual(new_id, c['id'])
        self.assertIn(new_id, [g['id'] for g in self.grants()])
        self.assertEqual(wait_for(lambda: (self.holder(M2) or {}).get('by')), 'survivor')
        self.assertEqual(hub_client.release(c['id']), {'ok': True})
        self.assertNotIn(new_id, [g['id'] for g in self.grants()])

    def test_claim_and_renew_of_an_own_order_kind_send_the_lease_end(self):
        """12-13: the holder's until is the claim's lease end, not the status helper's rolling 10 minutes."""
        for machine, level in ((M1, 'alpha-night'), (M2, 'alpha-own')):
            c = hub_client.claim(machine, 'suite', 'lease', level, lease_sec=2400)
            self.assertTrue(c['granted'], c)
            self.assertTrue(wait_for(lambda: (self.holder(machine) or {}).get('until') == c['until']), (level, self.holder(machine), c))
            self.assertEqual(self.holder(machine)['leaseSec'], 2400)
            time.sleep(0.02)
            r = hub_client.renew(c['id'])
            self.assertNotEqual(r['until'], c['until'])
            self.assertTrue(wait_for(lambda: (self.holder(machine) or {}).get('until') == r['until']), (level, 'a renew moves it'))
            hub_client.release(c['id'])

    def test_keeper_reask_keeps_the_lease_end_on_the_new_grant(self):
        old = hub_client.CHECKIN_SEC
        hub_client.CHECKIN_SEC = 0.05
        try:
            c = hub_client.claim(M2, 'suite', 'lease', 'alpha-own', lease_sec=2400)
            self.assertTrue(c['granted'], c)
            fake2(self.hub_url, 'POST', '/_test/forget', {'id': c['id']})   # the hub restarted
            self.assertTrue(wait_for(lambda: hub_client._hub_id_of(c['id']) != c['id']), 'the keeper asked again')
            new_id = hub_client._hub_id_of(c['id'])
            h = wait_for(lambda: (lambda x: x if x and x.get('id') == new_id else None)(self.holder(M2)))
            self.assertEqual((h or {}).get('until'), c['until'], h)
        finally:
            hub_client.CHECKIN_SEC = old
            hub_client.release(c['id'])

    def test_reask_note_names_the_grant_it_replaces(self):
        c = hub_client.claim(M2, 'survivor', 'x', 'alpha-check', quiet_ok=True)
        self.assertTrue(c['granted'], c)
        sent = []
        orig = hub_client._note
        hub_client._note = lambda hub_id, more: (sent.append((hub_id, dict(more))), orig(hub_id, more))[1]
        try:
            fake2(self.hub_url, 'POST', '/_test/forget', {'id': c['id']})
            self.assertTrue(hub_client.renew(c['id'])['ok'])
        finally:
            hub_client._note = orig
        new_id = hub_client._hub_id_of(c['id'])
        self.assertIn((new_id, c['id']), [(i, m.get('replaces')) for i, m in sent], 'the status helper ends the forgotten grant at once')
        hub_client.release(c['id'])

    def test_every_note_of_an_own_order_claim_whole(self):
        """The ask and the notes the helper gets from grant to release, each body whole: a field lost, added or changed shows."""
        for machine, level, quiet, given in ((M1, 'alpha-check', True, None),   # own: fields for the helper, as they are; the claim's own stay the claim's
                                             (M2, 'alpha-night', False, {'lamp': 'on', 'by': 'somebody else', 'id': 'x', 'ticket': 'x', 'until': 'x'})):
            helper_ctl(self.status_url, 'POST', '/_test/reset', {})
            own = {'lamp': 'on'} if given else {}   # sent only when given; quietOk always
            c = hub_client.claim(machine, 'suite', 'the notes', level, lease_sec=600, quiet_ok=quiet, own=given)
            self.assertTrue(c['granted'], c)
            self.assertEqual(self.sent('/precheck'), [dict({'machine': machine, 'by': 'suite', 'what': 'the notes', 'level': level,
                                                            'leaseSec': 600, 'quietOk': quiet}, **own)])
            ticket = self.sent('/note')[0].get('ticket')
            self.assertRegex(str(ticket), '^tk[0-9a-f]+$')
            self.assertEqual(self.holder(machine)['by'], 'suite', 'the ticket is the one the ask got: its record is on the turn')
            r1 = hub_client.renew(c['id'], 'step 1')
            fake2(self.hub_url, 'POST', '/_test/forget', {'id': c['id']})   # the hub restarted: the next renew asks again
            r2 = hub_client.renew(c['id'], 'step 2')
            new_id = hub_client._hub_id_of(c['id'])
            self.assertNotEqual(new_id, c['id'])
            self.assertEqual(hub_client.release(c['id']), {'ok': True})
            self.assertEqual(self.sent('/note'), [
                {'id': c['id'], 'ticket': ticket, 'quietOk': quiet},
                {'id': c['id'], 'until': c['until'], 'leaseSec': 600},
                {'id': c['id'], 'progress': 'step 1'},
                {'id': c['id'], 'until': r1['until'], 'leaseSec': 600},
                {'id': c['id'], 'progress': 'step 2'},
                dict({'id': new_id, 'by': 'suite', 'what': 'the notes', 'level': level, 'quietOk': quiet, 'replaces': c['id'],
                      'until': r1['until'], 'leaseSec': 600}, **own),
                {'id': new_id, 'progress': 'step 2'},
                {'id': new_id, 'until': r2['until'], 'leaseSec': 600},
                {'id': new_id, 'done': True}])
            # a helper that passes the ask but gives no ticket is told who has the turn
            helper_ctl(self.status_url, 'POST', '/_test/precheck', {'answers': [{'status': 200, 'body': {'ok': True}}]})
            n = len(self.sent('/note'))
            c = hub_client.claim(machine, 'suite', 'no ticket', level, quiet_ok=quiet, own=given)
            self.assertTrue(c['granted'], c)
            self.assertEqual(self.sent('/note')[n], dict({'id': c['id'], 'by': 'suite', 'what': 'no ticket', 'level': level, 'quietOk': quiet}, **own))
            hub_client.release(c['id'])

    def test_a_plain_kind_never_reaches_the_own_order_helper(self):
        """12-31: claim, renew with progress, a hub restart, release: such an app deals with the hub alone."""
        c = hub_client.claim(M2, 'suite', 'a job', 'bravo-aid', lease_sec=600)
        self.assertTrue(c['granted'], c)
        self.assertTrue(hub_client.renew(c['id'], 'step 1')['ok'])
        fake2(self.hub_url, 'POST', '/_test/forget', {'id': c['id']})
        self.assertTrue(hub_client.renew(c['id'], 'step 2')['ok'])
        self.assertNotEqual(hub_client._hub_id_of(c['id']), c['id'])
        self.assertEqual(hub_client.release(c['id']), {'ok': True})
        time.sleep(0.1)
        self.assertEqual(self.seen(), [])

    def test_checkin_answered_after_release_never_asks_again(self):
        # a check-in in flight while the caller releases: the hub answers "ask again" (the grant is gone) - no ghost grant
        old = hub_client.CHECKIN_SEC
        hub_client.CHECKIN_SEC = 0.1
        try:
            fake2(self.hub_url, 'POST', '/_test/checkin-delay', {'ms': 400})
            n = len(self.asks())
            c = hub_client.claim(M2, 'trainer', 'v7', 'alpha-train', quiet_ok=True)
            self.assertTrue(c['granted'], c)
            time.sleep(0.15)
            self.assertEqual(hub_client.release(c['id']), {'ok': True})
            time.sleep(0.8)
            self.assertEqual([g for g in self.grants() if g['machine'] == M2], [])
            self.assertEqual(len(self.asks()), n + 1, 'never asked again')
        finally:
            fake2(self.hub_url, 'POST', '/_test/checkin-delay', {'ms': 0})
            hub_client.CHECKIN_SEC = old

    def test_checkin_with_a_stop_recipe_may_take_5_s(self):
        # 12-22 review D6: the hub may ssh to that system to check the recipe's pids inside this check-in; one without a recipe
        # still gives up after 1 s
        c = hub_client.claim(M2, 'slow recipe', 'x', 'bravo-render')
        self.assertTrue(c['granted'], c)
        try:
            fake2(self.hub_url, 'POST', '/_test/checkin-delay', {'ms': 1500})
            t0 = time.time()
            r = hub_client.renew(c['id'], stop_recipe={'pids': [4242]})
            self.assertEqual((r['ok'], r['stop']), (True, None), r)
            self.assertGreaterEqual(time.time() - t0, 1.4)
            self.assertEqual([g['stop'] for g in self.grants() if g['id'] == c['id']], [{'pids': [4242], 'units': []}])
            t1 = time.time()
            self.assertEqual(hub_client.renew(c['id']), {'ok': False, 'stop': None}, 'no recipe: the 1 s limit as before')
            self.assertLess(time.time() - t1, 1.4)
        finally:
            fake2(self.hub_url, 'POST', '/_test/checkin-delay', {'ms': 0})
            time.sleep(0.6)   # the late answer to the second check-in is out before the next test
            hub_client.release(c['id'])

    def test_release_sends_its_done_again_when_it_got_no_answer(self):
        # 12-22 review D3, as client.js: without a done the turn ends only after 90 s of silence
        def tries():
            return fake2(self.hub_url, 'GET', '/_test/done-tries')['n']
        try:
            c = hub_client.claim(M2, 'suite', 'done twice', 'bravo-aid')
            self.assertTrue(c['granted'], c)
            fake2(self.hub_url, 'POST', '/_test/done-drops', {'n': 2})   # the hub busy for a moment: two dones get no answer
            self.assertEqual(hub_client.release(c['id']), {'ok': True})
            self.assertEqual(tries(), 3)
            self.assertNotIn(c['id'], [g['id'] for g in self.grants()], 'the turn ended at the hub with a done')
            # no answer at all: 1 + 3 tries, then 'hub down' as before
            c = hub_client.claim(M2, 'suite', 'done never', 'bravo-aid')
            self.assertTrue(c['granted'], c)
            fake2(self.hub_url, 'POST', '/_test/done-drops', {'n': 99})
            self.assertEqual(hub_client.release(c['id']), {'ok': False, 'reason': 'hub down'})
            self.assertEqual(tries(), 4)
            fake2(self.hub_url, 'POST', '/_test/forget', {'id': c['id']})   # (the fake still has that turn)
            # an answer that says no (the hub does not know the id) is an answer: not sent again
            fake2(self.hub_url, 'POST', '/_test/done-drops', {'n': 0})
            self.assertEqual(hub_client.release('nobody-has-this-id'), {'ok': False, 'reason': 'the hub does not know this claim'})
            self.assertEqual(tries(), 1)
            self.assertEqual(DONE_RETRY_DEFAULT_SEC, 1.0, 'outside tests the tries are 1 s apart')
        finally:
            fake2(self.hub_url, 'POST', '/_test/done-drops', {'n': 0})

    def test_stop_from_the_hub_is_now(self):
        c = hub_client.claim(M2, 'stopped one', 'x', 'alpha-check', quiet_ok=True)
        self.assertTrue(c.get('granted'), c)
        fake2(self.hub_url, 'POST', '/_test/stop', {'id': c['id']})
        r = hub_client.renew(c['id'])
        self.assertEqual((r['ok'], r['stop'], r['why']), (True, 'now', 'stopped from the window'))   # the hub's own why (12-13)
        self.assertEqual(hub_client.renew(c['id'])['why'], 'stopped from the window', 'a seen stop keeps its why')
        hub_client.release(c['id'])

    def test_quiet_ok_passes_the_quiet_gap_and_a_renew_brings_the_helpers_advice(self):
        r = hub_client.claim(M2, 'trainer', 'v7', 'alpha-train')
        self.assertFalse(r['granted'])
        self.assertEqual(r['reason'], 'user active (0 of 15 min quiet)')
        c = hub_client.claim(M2, 'trainer', 'v7', 'alpha-train', quiet_ok=True)
        self.assertTrue(c['granted'], c)
        try:
            self.assertEqual(wait_for(lambda: (self.holder(M2) or {}).get('by')), 'trainer')
            self.advise(c['id'], 'at-next-save', 'wanted by batch (job)')   # what a real helper then says of the holder
            r = hub_client.renew(c['id'])
            self.assertTrue(r['ok'])
            self.assertIsInstance(r['stop'], str)
            self.assertEqual((r['stop'], r['why']), ('at-next-save', 'wanted by batch (job)'))
        finally:
            hub_client.release(c['id'])

    def test_queued_refusal_names_its_waiter(self):
        # final review I3: a queued refusal carries waiterId; unwant(waiterId) ends the waiter at once
        h = hub_client.claim('pc', 'py holder', 'x', 'alpha-night')
        self.assertTrue(h['granted'], h)
        try:
            r = hub_client.claim('pc', 'py waiter', 'x', 'alpha-night')
            self.assertFalse(r['granted'])
            self.assertTrue(r.get('waiterId'), r)
            self.assertEqual([w['by'] for w in hub_client.helper_state()['machines']['pc']['waiting']], ['py waiter'])
            self.assertTrue(hub_client.unwant(r['waiterId'])['ok'])
            self.assertEqual(hub_client.helper_state()['machines']['pc']['waiting'], [])
            once = hub_client.claim('pc', 'py once', 'x', 'alpha-night', queue=False)
            self.assertNotIn('waiterId', once)
            self.assertNotIn('first', once)   # held by someone: nobody is named first
        finally:
            hub_client.release(h['id'])

    def test_waiting_entries_say_what_they_are_and_first_is_named(self):
        # L4 item 1: waiting entries carry kind and lastAt; item 7: a "waiting first" refusal names who is first
        # what a program of the helper's own app does: it asks the helper that a holder hands the system over
        w = fake2(self.status_url, 'POST', '/want', {'machine': 'pc', 'by': 'py first', 'what': 'x', 'level': 'bravo-render', 'ttlSec': 60})
        self.assertTrue(w.get('id'), w)
        try:
            helper_ctl(self.status_url, 'POST', '/_test/precheck',
                       {'answers': [{'refuse': 'waiting first: py first (x)', 'first': {'by': 'py first', 'level': 90}}]})
            r = hub_client.claim('pc', 'py later', 'x', 'alpha-night')
            self.assertFalse(r['granted'])
            self.assertTrue(r['reason'].startswith('waiting first: py first'), r)
            self.assertEqual(r.get('first'), {'by': 'py first', 'level': 90})
            by = {e['by']: e for e in hub_client.helper_state()['machines']['pc']['waiting']}
            self.assertEqual((by['py first']['kind'], by['py later']['kind']), ('want', 'waiter'))
            self.assertTrue(all(e.get('lastAt') for e in by.values()), by)
            hub_client.unwant(r['waiterId'])
        finally:
            hub_client.unwant(w['id'])

    def test_bad_request_is_a_refusal(self):
        c = hub_client.claim('moon', 'suite', 'x', 'alpha-night')
        self.assertFalse(c['granted'])
        self.assertIn('unknown machine', c['reason'])
        self.assertTrue(c['permanent'])
        n = len(self.asks())
        self.assertEqual(hub_client.claim(M1, 'typo', 'x', 'alpha-nightt'),
                         {'granted': False, 'reason': 'no app has registered "alpha-nightt"', 'permanent': True})
        self.assertEqual(len(self.asks()), n, 'a misspelled level never asks as an app of its own')

    def test_settings_from_the_hub(self):
        restore = set_settings_file(os.path.join(HUB, 'test', 'no-such-folder', 'hub-settings.json'))
        try:
            self.assertEqual(hub_client.get_settings(), {'ok': True, 'apiDayMaxUsd': 8, 'source': 'hub'})
        finally:
            restore()


class ProblemFromHub(unittest.TestCase):
    """H1: the hub's `problem` (why the limit is $0) comes through get_settings(), and only when there is one."""
    def test_problem_is_carried(self):
        proc, status_url, hub_url = start_hubs()
        restore = set_urls(hub_url, status_url)
        try:
            self.assertNotIn('problem', hub_client.get_settings())
            fake2(hub_url, 'POST', '/_test/problem', {'text': "can't read hub-settings.json", 'limitUsd': 0})
            s = hub_client.get_settings()
            self.assertEqual((s['ok'], s['apiDayMaxUsd'], s['source'], s.get('problem')), (True, 0, 'hub', "can't read hub-settings.json"))
        finally:
            restore()
            stop_hubs(proc)


def serve(test, answer):
    """A stand-in for both places on one port: answer(method, path, body) -> (status, body). -> the list of (path, body)."""
    import http.server
    seen = []

    class H(http.server.BaseHTTPRequestHandler):
        def handle_one(self, method):
            n = int(self.headers.get('Content-Length') or 0)
            body = json.loads(self.rfile.read(n).decode('utf-8') or '{}') if n else None
            seen.append((self.path, body))
            status, out = answer(method, self.path, body)
            data = json.dumps(out).encode('utf-8')
            self.send_response(status)
            self.send_header('Content-Type', 'application/json')
            self.send_header('Content-Length', str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_POST(self):
            self.handle_one('POST')

        def do_GET(self):
            self.handle_one('GET')

        def log_message(self, *a):
            pass

    srv = http.server.HTTPServer(('127.0.0.1', 0), H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    test.addCleanup(srv.server_close)
    test.addCleanup(srv.shutdown)
    url = 'http://127.0.0.1:%d' % srv.server_address[1]
    test.addCleanup(set_urls(url, url))
    return seen


class Minors(unittest.TestCase):
    """R18: hub_client never raises; None values are left out of the body (like JSON.stringify in client.js)."""

    def test_http_error_with_unreadable_body_is_a_refusal(self):
        import io
        import urllib.error

        class BadBody(io.RawIOBase):
            def read(self, *a):
                raise ConnectionResetError('reset while reading the error body')

        def fake_open(req, timeout=None):
            raise urllib.error.HTTPError(req.full_url, 409, 'Conflict', {}, BadBody())

        self.addCleanup(set_urls(dead_url(), dead_url()))   # nothing is asked there; without it the client looks up this PC's real app key
        old = hub_client._OPENER.open
        hub_client._OPENER.open = fake_open
        try:
            c = hub_client.claim(M2, 'suite', 'x', 'bravo-aid')
        finally:
            hub_client._OPENER.open = old
        self.assertEqual(c, {'granted': False, 'reason': 'hub answered 409'})

    def test_none_values_are_dropped_from_the_body(self):
        seen = serve(self, lambda method, path, body: (200, {'ok': True, 'id': 'c1', 'waitSec': 0}))
        self.assertTrue(hub_client.claim(M2, 'suite', None, 'bravo-aid', lease_sec=None)['granted'])
        hub_client.release('c1')
        self.assertEqual([b for p, b in seen if p == '/ask'],   # by: who asks, sent since 12-22 (hub rule 13)
                         [{'app': 'Bravo', 'detail': 'bravo-aid: suite', 'machine': M2, 'onlyIfFree': False, 'by': 'suite'}])

    def test_old_hub_without_api_counts_as_not_answering(self):
        # a hub that answers 404 for /api: the file is used, as when the hub is down
        import tempfile
        d = tempfile.mkdtemp(prefix='hub-settings-py-')
        self.addCleanup(shutil.rmtree, d, True)
        f = os.path.join(d, 'hub-settings.json')
        with open(f, 'w', encoding='utf-8') as fh:
            json.dump({'apiDayMaxUsd': 3.25}, fh)
        serve(self, lambda method, path, body: (404, {'error': 'not found'}))
        self.addCleanup(set_settings_file(f))
        self.assertEqual(hub_client.get_settings(), {'ok': True, 'apiDayMaxUsd': 3.25, 'source': 'file'})


class RefusalShapes(unittest.TestCase):
    """The hub's refusals in the old shape: a reservation becomes pin (app as the old level name), busy becomes holder; the
    status helper's own refusals (and a want's stop) come through as before; route sends app."""

    def test_reservation_is_a_pin_busy_is_a_holder(self):
        def answer(method, path, body):
            if body and body.get('machine') == M1:
                return 200, {'ok': False, 'id': None, 'waitSec': 0, 'busy': None, 'reservedBy': 'Bravo',
                             'until': '2026-12-13T15:40:00.000Z', 'why': 'reserved by Bravo until 15:40'}
            return 200, {'ok': False, 'id': None, 'waitSec': 0, 'busy': 'Alpha', 'reservedBy': None, 'until': None,
                         'why': 'busy - Alpha has it'}
        serve(self, answer)
        self.assertEqual(hub_client.claim(M1, 'Charlie', 'x', 'charlie-clip'),
                         {'granted': False, 'reason': 'reserved by Bravo until 15:40',
                          'pin': {'machine': M1, 'app': 'bravo-render', 'hubApp': 'Bravo',
                                  'until': '2026-12-13T15:40:00.000Z', 'text': 'reserved by Bravo until 15:40'}})
        self.assertEqual(hub_client.claim(M2, 'Charlie', 'x', 'charlie-clip'),
                         {'granted': False, 'reason': 'busy - Alpha has it', 'holder': 'Alpha'})

    def test_the_helpers_refusal_is_kept(self):
        serve(self, lambda method, path, body: (409, {'ok': False, 'reason': 'held by x', 'holder': {'by': 'x'}}))
        self.assertEqual(hub_client.claim(M1, 'a', 'x', 'alpha-check'), {'granted': False, 'reason': 'held by x', 'holder': {'by': 'x'}})

    def test_every_part_of_the_helpers_refusal_reaches_the_caller(self):
        """Who has it, whose turn is first, the waiter it kept, a reservation, a stop. A part that is not what it should be is left out."""
        parts = {'holder': {'by': 'x'}, 'waiterId': 'w1', 'first': {'by': 'y', 'level': 60}, 'stop': {'id': 'a1', 'status': 'stopped'},
                 'pin': {'machine': M1, 'app': 'bravo-render', 'hubApp': 'Bravo', 'until': '2026-12-13T15:40:00.000Z', 'text': 'reserved'}}
        serve(self, lambda method, path, body: (409, {'ok': False, 'reason': 'reserved', **parts}))
        self.assertEqual(hub_client.claim(M1, 'a', 'x', 'alpha-check'), {'granted': False, 'reason': 'reserved', **parts})
        serve(self, lambda method, path, body: (409, {'ok': False, 'reason': 'odd', 'waiterId': '', 'first': 'y', 'pin': 'reserved', 'stop': 1}))
        self.assertEqual(hub_client.claim(M1, 'a', 'x', 'alpha-check'), {'granted': False, 'reason': 'odd'})

    def test_no_older_names_are_left(self):
        self.assertEqual([n for n in ('state', 'route', 'want', 'hold', 'unhold') if hasattr(hub_client, n)], [])


class RenewAdvice(unittest.TestCase):
    """12-22 review D8: the stop advice in the status helper's /state exists only for kinds with their own order."""

    def tearDown(self):
        for claim_id in list(hub_client._keepers):
            hub_client._drop(claim_id)

    def test_only_an_own_order_kind_reads_the_advice(self):
        load_fixture_apps()
        advice, asked = {}, []

        def answer(method, path, body):
            if path == '/ask':
                asked.append(body)
                return 200, {'ok': True, 'id': 'g%d' % len(asked), 'waitSec': 0}
            if path == '/state':
                return 200, {'advice': advice}
            return 200, {'ok': True, 'stop': False, 'askAgain': False}
        seen = serve(self, answer)
        paths = lambda: [p for p, _ in seen]
        # a kind without its own order (bravo-aid): the hub alone
        a = hub_client.claim(M2, 'suite', 'no advice', 'bravo-aid')
        self.assertTrue(a['granted'], a)
        advice[a['id']] = {'stop': 'now', 'why': 'never read'}
        del seen[:]
        ra = hub_client.renew(a['id'])
        self.assertEqual((ra['ok'], ra['stop'], sorted(ra)), (True, None, ['ok', 'stop', 'until']), ra)
        time.sleep(0.1)
        self.assertEqual(paths(), ['/checkin'])
        # a kind with its own order (alpha-night): as before - check-in, lease note, advice, all done when renew answers
        b = hub_client.claim(M1, 'suite', 'advice', 'alpha-night')
        self.assertTrue(b['granted'], b)
        advice[b['id']] = {'stop': 'at-next-save', 'why': 'wanted by batch (x)'}
        del seen[:]
        rb = hub_client.renew(b['id'])
        self.assertEqual(paths(), ['/checkin', '/note', '/state'])
        self.assertEqual((rb['ok'], rb['stop'], rb.get('why')), (True, 'at-next-save', 'wanted by batch (x)'), rb)
        # an id this process keeps no claim for (a seat resumed elsewhere): its kind is not known here, so the advice is read
        advice['elsewhere'] = {'stop': 'now', 'why': 'wanted by chat (-)'}
        del seen[:]
        rg = hub_client.renew('elsewhere')
        self.assertEqual(paths(), ['/checkin', '/state'])
        self.assertEqual((rg['stop'], rg.get('why')), ('now', 'wanted by chat (-)'), rg)


class LiveWait(WithHubs):
    """12-22: the hub's live take-over wait. /ask still says waitSec (its estimate) and now liveWait: /wait with the granted id
    answers the moment the old holder is really gone."""

    def setUp(self):
        self.old = (hub_client.CHECKIN_SEC, hub_client.MAX_WAIT_SEC, getattr(hub_client, 'LIVE_WAIT_EXTRA_SEC', None))

    def tearDown(self):
        hub_client.CHECKIN_SEC, hub_client.MAX_WAIT_SEC = self.old[0], self.old[1]
        if self.old[2] is not None:
            hub_client.LIVE_WAIT_EXTRA_SEC = self.old[2]
        fake2(self.hub_url, 'POST', '/_test/live-wait', {'on': False})
        for claim_id in list(hub_client._keepers):
            hub_client.release(claim_id)
        super().tearDown()

    def take_over(self, wait_sec, answers=(), not_yet_sec=0, on=True, lease_sec=60):
        """One bravo-aid claim on M2 that the hub grants as a take-over with this estimate. -> (claim, seconds it took)."""
        fake2(self.hub_url, 'POST', '/_test/live-wait', {'on': on, 'answers': list(answers), 'notYetSec': not_yet_sec})
        fake2(self.hub_url, 'POST', '/_test/wait', {'sec': wait_sec})
        t0 = time.time()
        c = hub_client.claim(M2, 'suite', 'take-over', 'bravo-aid', lease_sec=lease_sec)
        return c, time.time() - t0

    def waits(self):
        return fake2(self.hub_url, 'GET', '/_test/waits')

    def gaps(self):
        w = self.waits()
        return [(b['at'] - a['at']) / 1000.0 for a, b in zip(w, w[1:])]

    def test_the_work_starts_when_wait_says_so(self):
        c, took = self.take_over(8, [{'waitSec': 6}, {'waitSec': 4, 'delayMs': 1200}, {'waitSec': 0, 'delayMs': 300}])
        self.assertTrue(c['granted'], c)
        self.assertLess(took, 6, 'sooner than the 8 s estimate')
        self.assertEqual([w['id'] for w in self.waits()], [c['id']] * 3, 'asked /wait until it said 0')
        g1, g2 = self.gaps()
        self.assertGreaterEqual(g1, 0.95, 'a "not yet" answered at once is asked again after 1 s')
        self.assertTrue(1.15 <= g2 < 1.9, 'one held open over 1 s is asked again at once: %s' % g2)

    def test_no_live_wait_in_the_answer_sleeps_as_before(self):
        c, took = self.take_over(2, [{'waitSec': 0}], on=False)   # the hub of today; its /wait would say "start now"
        self.assertTrue(c['granted'], c)
        self.assertGreaterEqual(took, 2.0)
        self.assertEqual(self.waits(), [])

    def test_a_wait_with_no_answer_is_tried_again_and_a_failed_stop_still_starts(self):
        c, took = self.take_over(8, [{'drop': True}, {'waitSec': 0, 'why': "Bravo's programs didn't stop"}])
        self.assertTrue(c['granted'], c)
        self.assertLess(took, 5)
        self.assertEqual(len(self.waits()), 2)
        self.assertGreaterEqual(self.gaps()[0], 0.95)

    def test_a_forgotten_turn_ends_the_wait(self):
        c, took = self.take_over(8, [{'askAgain': True}])
        self.assertTrue(c['granted'], c)
        self.assertLess(took, 3)
        self.assertEqual(len(self.waits()), 1)

    def test_not_yet_for_ever_gives_up_after_the_estimate_and_the_extra_time(self):
        hub_client.CHECKIN_SEC = 0.1
        hub_client.LIVE_WAIT_EXTRA_SEC = 1.5
        c, took = self.take_over(1, not_yet_sec=20)
        self.assertTrue(c['granted'], c)
        self.assertTrue(2.4 <= took < 5, 'gave up after %.1f s (1 s + 1.5 s, in steps of 1 s)' % took)
        checkins = [x for x in fake2(self.hub_url, 'GET', '/_test/checkins') if x.get('id') == c['id']]
        self.assertGreaterEqual(len(checkins), 8, 'the keeper checked in during the wait')
        self.assertEqual(self.old[2], 60, 'outside tests the extra time is 60 s')

    def test_a_stop_the_keeper_hears_ends_the_wait(self):
        hub_client.CHECKIN_SEC = 0.1
        fake2(self.hub_url, 'POST', '/_test/live-wait', {'on': True, 'notYetSec': 20})
        fake2(self.hub_url, 'POST', '/_test/wait', {'sec': 8})
        out = {}
        t0 = time.time()
        th = threading.Thread(target=lambda: out.update(c=hub_client.claim(M2, 'suite', 'take-over', 'bravo-aid')))
        th.start()
        self.assertTrue(wait_for(lambda: [g for g in self.grants() if g['machine'] == M2]), 'granted at the hub')
        time.sleep(0.3)
        fake2(self.hub_url, 'POST', '/_test/stop', {'id': [g for g in self.grants() if g['machine'] == M2][0]['id']})
        th.join(15)
        self.assertLess(time.time() - t0, 4)
        self.assertTrue(out['c']['granted'], out)
        self.assertEqual(hub_client.renew(out['c']['id'])['stop'], 'now')

    def test_the_keeper_never_ends_the_turn_during_the_wait_however_short_the_lease(self):
        hub_client.CHECKIN_SEC = 0.1
        hub_client.LIVE_WAIT_EXTRA_SEC = 3
        hub_client.MAX_WAIT_SEC = 1   # the keeper's own margin: 1 s here, 60 s live
        c, took = self.take_over(1, not_yet_sec=20, lease_sec=1)   # lease 1 s + margin 1 s; the wait lasts about 4 s
        self.assertTrue(c['granted'], c)
        self.assertIn(c['id'], [g['id'] for g in self.grants()], 'the hub still has the turn: the keeper did not say done during the wait')
        self.assertTrue(hub_client.renew(c['id'])['ok'])


class ThirdAppLevel(unittest.TestCase):
    """A kind's number (charlie-clip, 80) and its name, by the table in the helper's /state answer."""

    def test_detail_cut_equals_the_js_helpers(self):
        # 12-13: no app table any more (apps register with the hub); the detail cut matches hub-apps.js
        out = subprocess.run([NODE, '-e', 'process.stdout.write(JSON.stringify(require(process.argv[1]).DETAIL_MAX))',
                              os.path.join(HUB, 'hub-apps.js')], capture_output=True, text=True, timeout=30)
        self.assertEqual(out.returncode, 0, out.stderr)
        self.assertEqual(hub_client.DETAIL_MAX, json.loads(out.stdout))

    def test_a_number_has_its_kind_by_the_table_in_the_answer(self):
        state = {'pinApps': [{'app': 'charlie-clip', 'level': 80}]}
        self.assertEqual(hub_client._kind_name(state, 'charlie-clip'), 'charlie-clip')
        self.assertEqual(hub_client._kind_name(state, 80), 'charlie-clip')
        self.assertIsNone(hub_client._kind_name({}, 80), 'a number has a name only through the answer')

    def test_a_pin_for_its_own_kind_is_its_own(self):
        state = {'machines': {M1: {'pin': {'app': 'charlie-clip', 'by': 'x'}}}, 'pins': []}
        self.assertIsNone(hub_client.hub_stop_for(state, 'id1', M1, 'charlie-clip'))
        self.assertEqual(hub_client.hub_stop_for(state, 'id1', M1, 'alpha-check'), 'pinned to charlie-clip by x')


class ThirdAppSeat(WithHubs):
    def test_a_seat_of_a_plain_kind_asks_as_its_app_and_shows_its_number(self):
        s = seat(M1, 'Charlie tool (Delta 1844)', 'stills', 'charlie-clip', renew_sec=0.1)
        self.assertTrue(s.take())
        self.assertEqual(self.asks()[-1]['app'], 'Charlie')
        self.assertEqual(wait_for(lambda: (self.holder() or {}).get('level')), 80)
        s.release()

    def test_seat_stop_recipe_goes_with_the_ask(self):
        # 12-13: Seat(..., stop=) as claim(stop=) - known units before the work starts
        s = seat(M2, 'Charlie clip', 'clips', 'charlie-clip', renew_sec=0.1, stop={'units': ['charlie-clip.service']})
        self.assertTrue(s.take())
        self.assertEqual(self.asks()[-1].get('stop'), {'pids': [], 'units': ['charlie-clip.service']})
        s.release()

    def test_seat_set_stop_recipe_goes_with_the_next_checkin(self):
        # as seat.js setStopRecipe: a pid known only after the seat is held (a program of its own)
        s = seat('pc', 'Charlie clip', 'clips', 'charlie-clip', renew_sec=0.1)
        self.assertTrue(s.take())
        self.assertNotIn('stop', self.asks()[-1])
        s.set_stop_recipe({'pids': [4242]})
        self.assertTrue(wait_for(lambda: any((c.get('stop') or {}).get('pids') == [4242] for c in fake2(self.hub_url, 'GET', '/_test/checkins'))))
        g = [x for x in self.grants() if x['id'] == s.id][0]
        self.assertEqual(g['stop'], {'pids': [4242], 'units': []})
        s.release()


class AppsRegistry(WithHubs):
    """12-13: the helpers name no app; a claim's kind is looked up in the hub's registrations (GET /apps, cached)."""
    def setUp(self):
        hub_client._reset_apps()

    def tearDown(self):
        super().tearDown()
        load_fixture_apps()   # the next test class finds the usual registrations, whatever the order

    def apps_gets(self):
        return fake2(self.hub_url, 'GET', '/_test/apps-gets')['n']

    def test_register_passes_the_services_it_keeps_running(self):   # 12-14: shown as its programs on the cards
        hub_client.register('Zulu', 'a made-up app', [], [M1], services=[{'machine': M1, 'unit': 'zulu-render.service'}])
        z = [a for a in fake2(self.hub_url, 'GET', '/state')['apps'] if a['name'] == 'Zulu'][0]
        self.assertEqual(z['services'], [{'machine': M1, 'unit': 'zulu-render.service'}])
        hub_client.register('Zulu', 'a made-up app', [], [M1])
        z = [a for a in fake2(self.hub_url, 'GET', '/state')['apps'] if a['name'] == 'Zulu'][0]
        self.assertEqual(z['services'], [], 'none given: none (a registration replaces the last)')

    def test_writes_send_the_app_key(self):   # 12-14: CONTROL_HUB_KEY, else CONTROL_HUB_KEY_FILE, else none to a hub elsewhere
        import tempfile
        old = {k: os.environ.get(k) for k in ('CONTROL_HUB_KEY', 'CONTROL_HUB_KEY_FILE')}
        fd, f = tempfile.mkstemp()
        os.close(fd)
        try:
            os.environ['CONTROL_HUB_KEY'] = 'k-env'
            hub_client.register('Zulu', 'a made-up app', [], [])
            del os.environ['CONTROL_HUB_KEY']
            with open(f, 'w') as fh:
                fh.write('k-file\n')
            os.environ['CONTROL_HUB_KEY_FILE'] = f
            hub_client.register('Zulu', 'a made-up app', [], [])
            del os.environ['CONTROL_HUB_KEY_FILE']
            hub_client.register('Zulu', 'a made-up app', [], [])
            self.assertEqual(fake2(self.hub_url, 'GET', '/_test/keys')[-3:], ['k-env', 'k-file', None])
        finally:
            for k, v in old.items():
                if v is None:
                    os.environ.pop(k, None)
                else:
                    os.environ[k] = v
            os.remove(f)

    def test_register_posts_and_returns_rank(self):
        r = hub_client.register('Zulu', 'a made-up app', [{'kind': 'zulu', 'background': False}], ['pc'])
        self.assertEqual(r['ok'], True)
        self.assertGreaterEqual(r['rank'], 5, 'a new app joins below the four already ranked')
        z = [a for a in fake2(self.hub_url, 'GET', '/state')['apps'] if a['name'] == 'Zulu'][0]
        self.assertEqual((z['about'], z['kinds'][0]['kind'], z['rank']), ('a made-up app', 'zulu', r['rank']))
        bad = hub_client.register('', '', [], [])
        self.assertFalse(bad['ok'])
        self.assertTrue(bad['reason'])

    def test_unknown_kind_refused_permanently_after_one_refresh(self):
        before, asks = self.apps_gets(), len(self.asks())
        r = hub_client.claim('pc', 'x', 'y', 'no-such-kind')
        self.assertEqual(r, {'granted': False, 'reason': 'no app has registered "no-such-kind"', 'permanent': True})
        self.assertEqual(self.apps_gets(), before + 1)
        self.assertEqual(len(self.asks()), asks)

    def test_background_kind_asks_only_if_free(self):
        hub_client.register('Yankee', 'a made-up app', [{'kind': 'yankee-bg', 'background': True}], ['pc'])
        r = hub_client.claim('pc', 'x', 'night job', 'yankee-bg')
        self.assertTrue(r['granted'])
        ask = self.asks()[-1]
        self.assertEqual((ask['app'], ask['onlyIfFree'], ask['detail']), ('Yankee', True, 'yankee-bg: night job'))
        hub_client.release(r['id'])

    def test_old_app_is_the_first_kind(self):
        hub_client._load_apps([{'name': 'Zulu', 'kinds': [{'kind': 'zulu-x'}, {'kind': 'zulu-y', 'background': True}]}])
        self.assertEqual(hub_client._old_app('Zulu'), 'zulu-x')
        self.assertEqual(hub_client._old_app('zulu'), 'zulu-x')
        self.assertEqual(hub_client._old_app('Unknown App'), 'unknown app')
        self.assertEqual(hub_client._app_for('zulu-y', 'by'), ('Zulu', True, False))
        self.assertEqual(hub_client._app_for(None, ' Some App '), ('Some App', False, False))

    # Final review 12-13 (Important 3): the kind cache is looked at again before a claim once it is older than 60 s.
    def test_aged_cache_moved_kind_asks_as_new_app(self):
        hub_client.register('Papa', 'a made-up app', [{'kind': 'py-mover', 'background': True}], ['pc'])
        r1 = hub_client.claim('pc', 'x', 'one', 'py-mover')
        self.assertEqual(self.asks()[-1]['app'], 'Papa')
        hub_client.release(r1['id'])
        self.assertTrue(fake2(self.hub_url, 'POST', '/register', {'app': 'Papa', 'about': 'a made-up app', 'kinds': [{'kind': 'papa-other'}], 'machines': []})['ok'])
        self.assertTrue(fake2(self.hub_url, 'POST', '/register', {'app': 'Quebec', 'about': 'a made-up app', 'kinds': [{'kind': 'py-mover'}], 'machines': []})['ok'])
        hub_client._age_apps(61)
        gets = self.apps_gets()
        r2 = hub_client.claim('pc', 'x', 'two', 'py-mover')
        self.assertTrue(r2['granted'])
        ask = self.asks()[-1]
        self.assertEqual((ask['app'], ask['onlyIfFree'], self.apps_gets()), ('Quebec', False, gets + 1))
        hub_client.release(r2['id'])

    def test_aged_cache_apps_down_claims_with_old_cache(self):
        hub_client.register('Romeo', 'a made-up app', [{'kind': 'py-keep', 'background': True}], ['pc'])
        fake2(self.hub_url, 'POST', '/_test/apps-down', {'down': True})
        try:
            hub_client._age_apps(61)
            r = hub_client.claim('pc', 'x', 'one', 'py-keep')
            self.assertTrue(r['granted'])
            ask = self.asks()[-1]
            self.assertEqual((ask['app'], ask['onlyIfFree']), ('Romeo', True))
            hub_client.release(r['id'])
        finally:
            fake2(self.hub_url, 'POST', '/_test/apps-down', {'down': False})


class AppsHubDown(unittest.TestCase):
    def test_hub_down_while_cache_empty_says_hub_down(self):
        restore = set_urls(dead_url(), dead_url())
        try:
            hub_client._reset_apps()
            self.assertEqual(hub_client.claim('pc', 'x', 'y', 'zulu-bg'), {'granted': False, 'reason': 'hub down'})
        finally:
            restore()
            load_fixture_apps()


if __name__ == '__main__':
    unittest.main()
