"""Tests the Seat class of hub_client.py against this folder's stand-ins (test/stand-ins.js run as a program: the hub's and an
own-order helper's, random ports, made-up apps, kinds and systems) and dead ports. Every test sets both addresses."""
import os
import subprocess
import sys
import threading
import time
import unittest
from unittest import mock

HUB = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HUB)
import hub_client  # noqa: E402
from test_hub_client import (APP_KEY, LISTS, M1, M2, WithHubs, dead_url, end_seats, fake2, helper_ctl, load_fixture_apps, seat,  # noqa: E402
                             set_env, set_urls, start_hubs, stop_hubs, told_the_key, wait_for)


def setUpModule():
    load_fixture_apps()


# L4 item 11: the once-a-minute start is per process; these reset it and wait for a look at the port in flight.
def reset_hub_start():
    hub_client._reset_hub_start()


def wait_hub_look():
    hub_client._wait_hub_look()


def make(**kw):
    args = dict(machine=M1, by='py-seat-test', what='a test', level='alpha-night', renew_sec=0.1)
    args.update(kw)
    return seat(**args)


class RenewGap(unittest.TestCase):
    def test_seat_renew_at_most_10s(self):
        self.assertEqual(hub_client.Seat(M1, 'x', 'y', 'alpha-night')._renew_sec, 10.0, 'lease 180 s')
        self.assertEqual(hub_client.Seat(M1, 'x', 'y', 'alpha-night', lease_sec=15)._renew_sec, 5.0)
        self.assertEqual(hub_client.Seat(M1, 'x', 'y', 'alpha-night', lease_sec=18)._renew_sec, 6.0)
        self.assertEqual(hub_client.Seat(M1, 'x', 'y', 'alpha-night', lease_sec=3600)._renew_sec, 10.0)
        self.assertEqual(hub_client.Seat(M1, 'x', 'y', 'alpha-night', renew_sec=0.1)._renew_sec, 0.1, 'tests set their own')


class WithHub(WithHubs):
    def test_take_progress_release_round_trip(self):
        s = make(own={'lamp': 'on'})
        self.assertTrue(s.take())
        self.assertTrue(s.held)
        self.assertTrue(s.id)
        s.progress('step 3 of 9')
        self.assertEqual(s.may_start_job(), '')
        self.assertEqual(wait_for(lambda: (self.holder() or {}).get('progress')), 'step 3 of 9')
        self.assertEqual(self.sent('/precheck')[-1]['lamp'], 'on', "the app's own field reaches its helper")
        s.progress('step 4 of 9')
        self.assertEqual(wait_for(lambda: (self.holder() or {}).get('progress') == 'step 4 of 9' and 'ok'), 'ok',
                         'the thread renews by itself')
        s.release()
        s.release()
        self.assertFalse(s.held)
        # asked at the hub: the helper hides a turn it was told is done for 2 s, whether the hub was told or not
        self.assertNotIn(s.id, [g['id'] for g in self.grants()], 'the turn ended at the hub')
        self.assertIsNone(self.holder())

    def test_take_waits_and_gives_up(self):
        a = make(by='a')
        self.assertTrue(a.take())
        b = make(by='b')
        t0 = time.time()
        self.assertFalse(b.take(max_wait=0.4, poll=0.1))
        self.assertGreaterEqual(time.time() - t0, 0.35)
        self.assertFalse(b.take(max_wait=0))
        threading.Timer(0.3, a.release).start()
        self.assertTrue(b.take(max_wait=5, poll=0.1))
        b.release()

    def test_the_helpers_advice_sets_the_stop_and_only_now_calls_back_once(self):
        s = make(level='alpha-idle', machine=M2)
        self.assertTrue(s.take())
        self.assertEqual(wait_for(lambda: (self.holder(M2) or {}).get('by')), 'py-seat-test')
        calls = []
        s.on_stop(lambda stop, why: calls.append((stop, why)))
        self.assertEqual(s.may_start_job(), '')
        self.assertIsNone(s.stop)
        self.advise(s.id, 'at-next-save', 'wanted by batch (the night run)')
        why = s.may_start_job()
        self.assertEqual(s.stop, 'at-next-save')
        self.assertIn('wanted by batch', why)
        self.assertEqual(s.stop_why, why)
        self.assertEqual(calls, [], 'at the next save: nobody is called')
        self.advise(s.id, 'now', 'wanted by chat (a photo)')
        try:
            s.may_start_job()
            s.may_start_job()
            self.assertEqual(s.stop, 'now')
            self.assertEqual(len(calls), 1)
            self.assertEqual(calls[0], ('now', 'wanted by chat (a photo)'))
            self.advise(s.id, 'at-next-save', 'wanted by batch (the night run)')
            s.may_start_job()
            self.assertEqual((s.stop, s.stop_why), ('now', 'wanted by chat (a photo)'), 'a stop never goes back to a later one')
        finally:
            s.release()

    def test_lost_claim(self):
        s = make()
        self.assertTrue(s.take())
        hub_client.release(s.id)
        self.assertEqual(s.may_start_job(), 'claim lost')
        self.assertEqual(s.stop, 'now')
        self.assertFalse(s.held)
        s.release()

    def test_context_manager_releases(self):
        with make() as s:
            self.assertTrue(s.held)
            self.assertEqual(wait_for(lambda: (self.holder() or {}).get('by')), 'py-seat-test')
        self.assertNotIn(s.id, [g['id'] for g in self.grants()], 'the turn ended at the hub')
        self.assertIsNone(self.holder())

    def test_context_manager_times_out(self):
        a = make(by='a')
        a.take()
        try:
            with self.assertRaises(TimeoutError):
                with make(by='b', max_wait=0.2, poll=0.1):
                    pass
        finally:
            a.release()


class DeadHubs(unittest.TestCase):
    """Nobody listens at either address."""
    def setUp(self):
        self.restore = set_urls(dead_url(), dead_url())

    def tearDown(self):
        end_seats()
        self.restore()


class HubDown(DeadHubs):
    def test_hub_down_calls_start_hub_once(self):
        reset_hub_start()
        calls = []
        s = make(start_hub=lambda: calls.append(1))
        self.assertFalse(s.take(max_wait=0.6, poll=0.1))
        wait_hub_look()   # the look at the port (a refused connect takes about 2 s on Windows)
        self.assertEqual(len(calls), 1)

    def test_a_refused_address_starts_a_hub_once_a_minute_per_process(self):
        # L4 item 11: per process, not per seat
        reset_hub_start()
        calls = []
        self.assertFalse(make(by='seat a', start_hub=lambda: calls.append('a')).take(max_wait=0.3, poll=0.1))
        wait_hub_look()
        self.assertFalse(make(by='seat b', start_hub=lambda: calls.append('b')).take(max_wait=0.3, poll=0.1))
        wait_hub_look()
        self.assertEqual(calls, ['a'])

    def test_a_hub_that_accepts_but_does_not_answer_starts_nothing(self):
        # L4 item 11: a slow or busy status helper (its port listens) is not down: no second copy
        import socket
        srv = socket.socket()
        srv.bind(('127.0.0.1', 0))
        srv.listen(8)   # connections complete into the backlog; nothing ever answers
        os.environ['CONTROL_HUB_STATUS_URL'] = 'http://127.0.0.1:%d' % srv.getsockname()[1]
        try:
            reset_hub_start()
            calls = []
            self.assertFalse(make(start_hub=lambda: calls.append(1)).take(max_wait=1.5, poll=0.1))
            wait_hub_look()
            self.assertEqual(calls, [])
        finally:
            srv.close()

    def test_a_one_try_seat_in_a_process_that_exits_at_once_still_starts_a_down_hub(self):
        # L4 fix round 1 m2: the look at the port (about 2 s from Python on Windows) finishes before the process ends
        import shutil
        import tempfile
        d = tempfile.mkdtemp(prefix='hub-seat-m2-')
        self.addCleanup(shutil.rmtree, d, True)
        mark = os.path.join(d, 'started')
        code = ('import sys; sys.path.insert(0, %r); import hub_client\n'
                'hub_client._load_apps([{"name": "Alpha", "kinds": [{"kind": "alpha-night", "ownOrder": True}]}])\n'
                's = hub_client.Seat(%r, "one try", "x", "alpha-night", start_hub=lambda: open(%r, "w").write("started"))\n'
                'sys.exit(1 if s.take(max_wait=0) else 0)\n') % (HUB, M1, mark)
        r = subprocess.run([sys.executable, '-c', code], env=dict(os.environ), timeout=30)
        self.assertEqual(r.returncode, 0)
        self.assertTrue(os.path.exists(mark), 'the status helper was started before the process ended')

    def test_a_seat_whose_app_gave_no_start_starts_nothing_and_looks_at_no_port(self):
        # 12-31: the helper is its app's business
        reset_hub_start()
        logs = []
        with mock.patch.object(hub_client, '_hub_refused') as look:
            self.assertFalse(seat(M1, 'x', 'y', 'alpha-night', log=logs.append).take(max_wait=0))
            wait_hub_look()
        self.assertEqual((look.call_count, [m for m in logs if 'starting it' in m]), (0, []))

    def test_hub_down_while_held_ends_with_the_claims_until(self):
        s = make()
        s._adopt('some-id', time.time() + 2.5)   # a refused connection can take up to 1 s on Windows
        calls = []
        s.on_stop(lambda stop, why: calls.append((stop, why)))
        self.assertEqual(s.may_start_job(), '')
        time.sleep(3.5)
        self.assertEqual(s.stop, 'now')
        self.assertEqual(s.stop_why, "hub down past the claim's until")
        self.assertEqual(len(calls), 1)
        s.release()


class PlainKind(WithHubs):
    def test_a_plain_kind_deals_with_the_hub_alone(self):
        """12-31: its seat hears a stop from its own check-ins, long before the next renewal, and never asks the helper."""
        with mock.patch.object(hub_client, 'CHECKIN_SEC', 0.1):
            s = make(machine=M2, level='bravo-aid', renew_sec=60)
            self.assertTrue(s.take())
            calls = []
            s.on_stop(lambda stop, why: calls.append(stop))
            fake2(self.hub_url, 'POST', '/_test/stop', {'id': s.id})
            self.assertTrue(wait_for(lambda: calls, 4), 'the stop came')
            self.assertEqual(calls, ['now'])
            s.release()
        self.assertEqual(self.seen(), [])

    def test_the_hub_down_starts_no_helper_for_it(self):
        restore = set_urls(dead_url(), dead_url())
        try:
            s = make(level='bravo-aid')
            with mock.patch.object(s, '_maybe_start_hub') as start:
                self.assertFalse(s.take(max_wait=0))
            self.assertEqual(start.call_count, 0)
        finally:
            restore()


class HubNotUp(unittest.TestCase):
    def test_hub_down_status_up_starts_nothing(self):
        # the seat never starts the hub (it starts at sign-in); the status helper answers, so nothing is started
        proc, status_url, _hub_url = start_hubs()
        restore, restore_key = set_urls(dead_url(), status_url), set_env(CONTROL_HUB_KEY=APP_KEY)
        try:
            reset_hub_start()
            calls = []
            logs = []
            s = make(start_hub=lambda: calls.append(1), log=logs.append)
            self.assertFalse(s.take(max_wait=0.6, poll=0.1))
            wait_hub_look()
            self.assertEqual(calls, [])
            self.assertIn('waiting for %s: hub down' % M1, logs)
            self.assertIn('/precheck', [r['path'] for r in helper_ctl(status_url, 'GET', '/_test/seen')], 'the helper was asked')
            self.assertEqual(told_the_key(status_url), [])
        finally:
            end_seats()
            restore_key()
            restore()
            stop_hubs(proc)


class FixRound(WithHubs):
    def test_permanent_refusal_fails_fast(self):
        s = make(machine='moon')
        t0 = time.time()
        self.assertFalse(s.take(poll=0.1))
        self.assertLess(time.time() - t0, 2)
        self.assertIn('unknown machine', s.refusal)
        with self.assertRaises(TimeoutError):
            with make(level='nope'):
                pass

    def test_release_then_take_leaves_one_renew_thread(self):
        s = make(machine=M2)
        self.assertTrue(s.take())
        s.release()
        self.assertTrue(s.take())
        time.sleep(0.4)
        n = len([t for t in threading.enumerate() if t.name == 'hub-seat-renew' and t.is_alive()])
        s.release()
        self.assertEqual(n, 1)

    def test_late_on_stop_is_called_at_once(self):
        s = make(machine=M2)
        self.assertTrue(s.take())
        hub_client.release(s.id)
        s.may_start_job()
        calls = []
        s.on_stop(lambda stop, why: calls.append((stop, why)))
        self.assertEqual(calls, [('now', 'claim lost')])
        s.release()


class OneTry(WithHubs):
    def waiting(self):
        return hub_client.helper_state()['machines'][M1]['waiting']

    def test_take_max_wait_zero_leaves_no_waiter(self):
        a = make(by='a')
        self.assertTrue(a.take())
        try:
            self.assertFalse(make(by='once').take(max_wait=0))
            self.assertEqual(self.sent('/precheck')[-1].get('queue'), False, 'one try asks not to be queued')
            self.assertEqual([r['path'] for r in self.seen() if r['method'] == 'DELETE'], [], 'so there is no waiter to take back')
            self.assertEqual(self.waiting(), [])
            seen = []   # the waiting list while 'waits' waits (looked at from another thread)
            timer = threading.Timer(0.2, lambda: seen.append([w['by'] for w in self.waiting()]))
            timer.start()
            self.assertFalse(make(by='waits').take(max_wait=0.5, poll=0.05))
            timer.join()
            self.assertEqual(seen, [['waits']], 'queued while it waits')
            # L4 (final review m5): giving up ends its waiter at once, not 90 s after its last try
            self.assertEqual(self.waiting(), [])
        finally:
            a.release()

    def test_claim_queue_false_and_unwant(self):
        a = make(by='a2')
        self.assertTrue(a.take())
        try:
            hub_client.claim(M1, 'b2', 'x', 'alpha-night', queue=False)
            self.assertNotIn('b2', [w['by'] for w in self.waiting()])
            w = hub_client.claim(M1, 'c2', 'x', 'alpha-night')
            self.assertIn('c2', [x['by'] for x in self.waiting()])
            self.assertEqual(hub_client.unwant(w['waiterId']), {'ok': True})
            self.assertNotIn('c2', [x['by'] for x in self.waiting()])
            self.assertEqual(hub_client.unwant('nope'), {'ok': True})
        finally:
            a.release()


class PeekHub(WithHubs):
    """A held Seat reads the status helper's /state itself and renews early on a stop of its grant, a reservation for
    another app or the helper's advice for it (its renewals are 60 s apart here)."""

    def tearDown(self):
        fake2(self.hub_url, 'POST', '/_test/reserve', {'app': 'Alpha', 'machine': M2, 'minutes': 0})   # ends at once
        super().tearDown()

    def held(self):
        s = make(machine=M2, level='alpha-check', quiet_ok=True, renew_sec=60)
        self.assertTrue(s.take(max_wait=10))   # nobody holds it: a refusal fails here instead of waiting on
        calls = []
        s.on_stop(lambda stop, why: calls.append((stop, why, time.time())))
        return s, calls

    def count_renews(self):
        renews = []
        real = hub_client.renew
        hub_client.renew = lambda *a, **k: renews.append(a) or real(*a, **k)
        self.addCleanup(setattr, hub_client, 'renew', real)
        return renews

    def test_peek_stop_for_own_claim_renews_early(self):
        s, calls = self.held()
        t0 = time.time()
        fake2(self.hub_url, 'POST', '/_test/stop', {'id': s.id})   # the user's Stop in the Control hub
        wait_for(lambda: calls, 4)
        s.release()
        self.assertEqual([c[:2] for c in calls], [('now', 'stopped from the window')])   # the hub's own why (a2465ab)
        self.assertLess(calls[0][2] - t0, 3.2)

    def test_peek_reservation_for_another_app_renews_early_one_for_its_own_app_does_nothing(self):
        s, calls = self.held()
        renews = self.count_renews()
        fake2(self.hub_url, 'POST', '/_test/reserve', {'app': 'Alpha', 'machine': M2, 'minutes': 30})
        self.assertEqual((hub_client.helper_state()['machines'][M2]['pin'] or {}).get('hubApp'), 'Alpha', 'the seat can see it')
        time.sleep(2.5)
        self.assertEqual(renews, [], 'its own app')
        fake2(self.hub_url, 'POST', '/_test/reserve', {'app': 'Bravo', 'machine': M2, 'minutes': 30})
        self.assertTrue(wait_for(lambda: renews, 4), 'renewed early')
        self.assertIsNone(s.stop, 'a reservation alone stops nobody; the reserved app takes the machine when it asks')
        s.release()

    def test_peek_advice_for_its_grant_renews_early(self):
        s, calls = self.held()
        renews = self.count_renews()
        real_state = hub_client.helper_state
        view = {'machines': {M2: {'holder': None, 'want': None, 'waiting': []}}, 'advice': {}}
        hub_client.helper_state = lambda: view
        self.addCleanup(setattr, hub_client, 'helper_state', real_state)
        time.sleep(2.5)
        self.assertEqual(renews, [])
        view['advice'][hub_client._hub_id_of(s.id)] = {'stop': 'at-next-save', 'why': 'wanted by batch (x)'}
        self.assertTrue(wait_for(lambda: renews, 4), 'renewed early')
        s.release()

    def test_hub_stop_for_shapes(self):
        pin_apps = [{'app': kind, 'level': level} for kind, level in LISTS['levels'].items()]   # the table as /state sends it

        def f(state, *rest):
            return hub_client.hub_stop_for(state and dict({'pinApps': pin_apps}, **state), *rest)
        future = '2999-01-01T00:00:00.000Z'
        past = '2000-01-01T00:00:00.000Z'

        def stop(**kw):
            d = {'id': 's1', 'machine': M1, 'target': 'abc', 'app': 'alpha-check', 'by': 'hub app', 'until': future, 'status': 'asked'}
            d.update(kw)
            return d

        def pin(app, machine=M1):
            return {'machine': machine, 'app': app, 'by': 'hub app', 'at': future, 'text': 't'}

        self.assertEqual(f({'stops': [stop()]}, 'abc', M1, 'alpha-check'), 'stopped from the control hub by hub app')
        self.assertEqual(f({'stops': [stop(status='stopped', app='alpha-own')]}, 'abc', M1, 'alpha-check'), None)
        for table, said in ((pin_apps, 'stopped from the control hub by hub app'), (None, None)):   # no table: no stop-hold is heard
            self.assertEqual(f({'pinApps': table, 'stops': [stop(target='o')]}, 'abc', M1, 'alpha-check'), said)
        self.assertIsNone(f({'stops': [stop(target='o', app='alpha-own')]}, 'abc', M1, 'alpha-check'))
        self.assertIsNone(f({'stops': [stop(target='o', machine=M2)]}, 'abc', M1, 'alpha-check'))
        self.assertIsNone(f({'stops': [stop(target='o', until=past)]}, 'abc', M1, 'alpha-check'))
        self.assertEqual(f({'machines': {M1: {'pin': pin('bravo-render')}}}, 'abc', M1, 'alpha-check'), 'pinned to bravo-render by hub app')
        self.assertEqual(f({'pins': [pin('bravo-render')]}, 'abc', M1, 40), 'pinned to bravo-render by hub app')
        self.assertIsNone(f({'pins': [pin('alpha-check')]}, 'abc', M1, 'alpha-check'))
        self.assertIsNone(f({'pins': [pin('alpha-check')]}, 'abc', M1, 40))
        self.assertIsNone(f({'pins': [pin('bravo-render', M2)]}, 'abc', M1, 'alpha-check'))
        self.assertIsNone(f(None, 'abc', M1, 'alpha-check'))
        # cut-over 12-13: a hub reservation (pin with hubApp) is its own when it is for the level's app (each kind of Alpha's asks as Alpha)
        def res(hub_app, app):
            return {'machine': M1, 'app': app, 'hubApp': hub_app, 'by': 'you', 'text': 't'}
        for level in ('alpha-check', 'alpha-night', 'alpha-idle', 'alpha-train', 'alpha-own'):
            self.assertIsNone(f({'pins': [res('Alpha', 'alpha-own')]}, 'abc', M1, level), level)
        self.assertIsNone(f({'machines': {M1: {'pin': res('Alpha', 'alpha-own')}}}, 'abc', M1, 'alpha-check'))
        self.assertEqual(f({'pins': [res('Bravo', 'bravo-render')]}, 'abc', M1, 'alpha-check'), 'pinned to bravo-render by you')
        self.assertIsNone(f({'pins': [res('Bravo', 'bravo-render')]}, 'abc', M1, 'bravo-aid'), 'bravo-aid asks as Bravo')
        self.assertIsNone(f({'pins': [res('Charlie', 'charlie-clip')]}, 'abc', M1, 'charlie-clip'))
        self.assertEqual(f({'pins': [res('Alpha', 'alpha-own')]}, 'abc', M1, 'charlie-clip'), 'pinned to alpha-own by you')
        # an older shape: no pins, stops, pinApps, machineNames
        self.assertIsNone(hub_client.hub_stop_for({'machines': {M1: {'holder': None, 'want': None, 'waiting': []}}, 'apps': {}}, 'abc', M1, 'alpha-check'))

    def test_old_hub_state_shape_changes_nothing(self):
        s, calls = self.held()
        renews = []
        old_state, old_renew = hub_client.helper_state, hub_client.renew
        hub_client.helper_state = lambda: {'machines': {M2: {'holder': {'by': 'x'}, 'want': None, 'waiting': []}}, 'apps': {}}
        hub_client.renew = lambda *a, **k: renews.append(a) or old_renew(*a, **k)
        try:
            time.sleep(3.2)
        finally:
            hub_client.helper_state, hub_client.renew = old_state, old_renew
        self.assertEqual(renews, [])
        self.assertEqual(calls, [])
        self.assertIsNone(s.stop)
        s.release()


class PeekHubDown(DeadHubs):
    def test_peek_hub_down_keeps_going(self):
        s = make(level='alpha-check', renew_sec=60)
        s._adopt('some-id', time.time() + 120)
        calls = []
        s.on_stop(lambda stop, why: calls.append((stop, why)))
        time.sleep(2.6)   # at least one peek read of a dead helper
        self.assertTrue(s.held)
        self.assertIsNone(s.stop)
        self.assertEqual(calls, [])
        s.release()

    def test_renewals_survive_the_wall_clock_stepping_back(self):
        s = make(level='alpha-check', renew_sec=0.5)
        s._adopt('some-id', time.time() + 600)
        renews = []
        old_renew, real = hub_client.renew, time.time
        hub_client.renew = lambda *a, **k: renews.append(a) or {'ok': True, 'stop': None}
        time.time = lambda: real() - 1000   # the system clock steps back 1000 s
        try:
            time.sleep(2.6)
        finally:
            hub_client.renew, time.time = old_renew, real
        s.release()
        self.assertGreaterEqual(len(renews), 3, renews)


if __name__ == '__main__':
    unittest.main()
