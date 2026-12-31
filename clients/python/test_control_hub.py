"""Tests for control_hub.py against the fake hub (clients/test/fake-hub.js, needs node on PATH or in NODE)."""
import json
import os
import shutil
import subprocess
import sys
import threading
import time
import unittest
import urllib.request

import control_hub

NODE = os.environ.get('NODE') or shutil.which('node')
FAKE = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'test', 'fake-hub.js')


@unittest.skipUnless(NODE, 'node is needed for the fake hub')
class ControlHubTests(unittest.TestCase):
    def setUp(self):
        self.proc = subprocess.Popen([NODE, FAKE, 'test-key'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        self.url = self.proc.stdout.readline().strip()
        self.hub = control_hub.ControlHub('Echo', url=self.url, key='test-key')

    def tearDown(self):
        self.proc.stdin.close()
        self.proc.wait(10)
        self.proc.stdout.close()

    def fake(self, path, body=None):
        req = urllib.request.Request(self.url + path, data=None if body is None else json.dumps(body).encode(),
                                     headers={'Content-Type': 'application/json'}, method='GET' if body is None else 'POST')
        with urllib.request.urlopen(req, timeout=5) as r:
            return json.loads(r.read())

    def test_address_of_and_a_refusal(self):
        self.assertEqual(self.hub.address_of('atlas'), '192.0.2.26')
        self.assertEqual(self.fake('/_test/log')[-1]['query'], 'target=atlas&from=pc')
        self.hub.address_of('bolt', frm='atlas')
        self.assertEqual(self.fake('/_test/log')[-1]['query'], 'target=bolt&from=atlas')
        self.fake('/_test/next', {'address': {'_status': 400, 'ok': False, 'why': 'no such system: nope'}})
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'no such system: nope'):
            self.hub.address_of('nope')

    def test_several_machines_ask_sends_machines(self):
        self.hub.ask(machines=['atlas', 'bolt'], detail='split', stops={'atlas': {'units': ['split.service']}})
        self.assertEqual(self.fake('/_test/log')[-1]['body'], {'app': 'Echo', 'machines': ['atlas', 'bolt'], 'detail': 'split',
                                                            'stops': {'atlas': {'units': ['split.service']}}, 'onlyIfFree': False})

    def test_reports_go_with_ask_checkin_and_the_next_check_in_of_a_turn(self):
        self.hub.ask('pc', 'scene', report={'progress': 'frame 1/120', 'etaSec': 1800, 'next': [{'detail': 'render', 'sec': 1200}]})
        body = self.fake('/_test/log')[-1]['body']
        self.assertEqual((body['progress'], body['etaSec'], body['next']), ('frame 1/120', 1800, [{'detail': 'render', 'sec': 1200}]))
        self.hub.checkin('g-1', report={'progress': 'frame 2/120'})
        self.assertEqual(self.fake('/_test/log')[-1]['body'], {'id': 'g-1', 'progress': 'frame 2/120'})
        self.fake('/_test/next', {'checkin': {'ok': True, 'stop': True, 'why': 'enough'}})
        with self.hub.turn('pc', 'scene') as t:
            t.report(progress='frame 40/120', eta_sec=600)
            t.stop.wait(5)
        checkins = [l['body'] for l in self.fake('/_test/log') if l['path'] == '/checkin']
        self.assertEqual(checkins[-1], {'id': 'g-1', 'progress': 'frame 40/120', 'etaSec': 600})

    def test_ask_sends_uses_and_memory_only_when_given(self):
        self.hub.ask('lab1', 'build', uses='gpu', vram_gb=13, ram_gb=6)
        b = self.fake('/_test/log')[-1]['body']
        self.assertEqual((b['uses'], b['vramGb'], b['ramGb']), ('gpu', 13, 6))
        self.hub.ask('lab1', 'x')
        self.assertNotIn('uses', self.fake('/_test/log')[-1]['body'])

    def test_ask_sends_by_only_when_given(self):
        self.hub.ask('lab1', 'smoke test', by='lab session')
        self.assertEqual(self.fake('/_test/log')[-1]['body']['by'], 'lab session')
        self.hub.ask('lab1', 'x')
        self.assertNotIn('by', self.fake('/_test/log')[-1]['body'])

    def test_register_then_a_turn_until_the_hub_says_stop(self):
        self.assertTrue(self.hub.register(about='tests', machines=['pc'])['ok'])
        self.fake('/_test/next', {'checkin': {'ok': True, 'stop': True, 'askAgain': False, 'why': 'Bravo took over'}})
        with self.hub.turn('pc', 'picture 1', pids=[42]) as t:
            self.assertTrue(t.stop.wait(10))
        self.assertEqual(t.why, 'Bravo took over')
        log = self.fake('/_test/log')
        self.assertEqual([l['path'] for l in log], ['/register', '/ask', '/checkin', '/done'])
        self.assertEqual(log[1]['body'], {'app': 'Echo', 'machine': 'pc', 'detail': 'picture 1', 'stop': {'pids': [42], 'units': []}, 'onlyIfFree': False})
        self.assertTrue(all(l['key'] == 'test-key' for l in log))

    def test_busy_raises_or_asks_again(self):
        self.fake('/_test/next', {'ask': {'ok': False, 'busy': 'Bravo', 'why': 'busy - Bravo has it'}})
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'busy - Bravo has it'):
            with self.hub.turn('pc', 'x'):
                pass
        self.fake('/_test/next', {'ask': {'ok': False, 'busy': 'Bravo', 'why': 'busy - Bravo has it'}})
        with self.hub.turn('pc', 'x', wait_busy_sec=10, retry_sec=0.05) as t:
            self.assertIsNotNone(t.id)
        self.assertEqual(len([l for l in self.fake('/_test/log') if l['path'] == '/ask']), 3)

    def test_the_work_raises_the_turn_is_still_given_back(self):
        with self.assertRaises(ZeroDivisionError):
            with self.hub.turn('pc', 'x'):
                1 / 0
        self.assertEqual(self.fake('/_test/log')[-1]['path'], '/done')

    def test_a_refusal_that_is_not_busy_raises_at_once(self):
        self.fake('/_test/next', {'ask': {'ok': False, 'why': 'PC Game mode is on'}})
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'Game mode'):
            self.hub.turn('pc', 'x', wait_busy_sec=10, retry_sec=0.05)
        self.assertEqual(len([l for l in self.fake('/_test/log') if l['path'] == '/ask']), 1)

    def test_a_turn_without_with_still_checks_in_and_end_gives_it_back(self):
        import time
        t = self.hub.turn('pc', 'x')
        time.sleep(1.6)
        t.end()
        paths = [l['path'] for l in self.fake('/_test/log')]
        self.assertIn('/checkin', paths)
        self.assertEqual(paths[-1], '/done')

    def test_no_key_a_clear_error(self):
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'app key'):
            control_hub.ControlHub('Echo', url=self.url, key='').register()


    def test_waiting_line_waits_then_runs_with_the_same_id(self):
        self.fake('/_test/next', {'ask': {'ok': False, 'waiting': True, 'id': 'g-1', 'place': 1, 'busy': 'Bravo', 'why': 'waiting - Bravo has it; first in line'}})
        self.fake('/_test/next', {'wait': {'ok': True, 'waiting': True, 'place': 1}})
        with self.hub.turn('pc', 'x', wait_busy_sec=10, retry_sec=0.05):
            pass
        log = self.fake('/_test/log')
        self.assertTrue([l for l in log if l['path'] == '/ask'][0]['body']['wait'])
        self.assertEqual([l['body']['id'] for l in log if l['path'] == '/wait'], ['g-1', 'g-1'])
        self.assertEqual([l['body']['id'] for l in log if l['path'] == '/done'], ['g-1'])

    def test_waiting_line_gives_up_with_done(self):
        self.fake('/_test/next', {'ask': {'ok': False, 'waiting': True, 'id': 'g-1', 'place': 1, 'busy': 'Bravo', 'why': 'waiting - Bravo has it; first in line'}})
        for _ in range(300):
            self.fake('/_test/next', {'wait': {'ok': True, 'waiting': True, 'place': 1, 'why': 'waiting - Bravo has it; first in line'}})
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'waiting - Bravo has it'):
            self.hub.turn('pc', 'x', wait_busy_sec=0.2, retry_sec=0.05)
        self.assertEqual([l['body']['id'] for l in self.fake('/_test/log') if l['path'] == '/done'], ['g-1'])

    def test_waiting_line_retries_a_failed_wait_and_any_of(self):
        self.fake('/_test/next', {'ask': {'ok': False, 'waiting': True, 'id': 'g-1', 'place': 1, 'busy': 'Bravo', 'why': 'waiting'}})
        self.fake('/_test/next', {'wait': {'_status': 500, 'ok': False, 'why': 'the hub failed'}})
        with self.hub.turn(None, 'x', any_of=['atlas', 'bolt'], wait_busy_sec=10, retry_sec=0.05):
            pass
        log = self.fake('/_test/log')
        self.assertEqual([l for l in log if l['path'] == '/ask'][0]['body']['anyOf'], ['atlas', 'bolt'])
        self.assertEqual(len([l for l in log if l['path'] == '/wait']), 2)

    def paths(self):
        return [l['path'] for l in self.fake('/_test/log')]

    def test_take_over_live_wait_asks_wait_until_the_work_may_start(self):
        self.fake('/_test/next', {'ask': {'ok': True, 'id': 'g-1', 'waitSec': 23, 'checkInSec': 30, 'liveWait': True}})
        self.fake('/_test/next', {'wait': {'ok': True, 'waiting': False, 'machine': 'pc', 'waitSec': 20, 'checkInSec': 30}})
        t0 = time.monotonic()
        with self.hub.turn('pc', 'x'):
            pass
        self.assertLess(time.monotonic() - t0, 5)   # not a sleep of 23 s
        self.assertEqual(self.paths(), ['/ask', '/wait', '/wait', '/done'])

    def test_take_over_on_an_older_hub_waits_wait_sec_as_before(self):
        self.fake('/_test/next', {'ask': {'ok': True, 'id': 'g-1', 'waitSec': 1, 'checkInSec': 30}})
        t0 = time.monotonic()
        with self.hub.turn('pc', 'x'):
            pass
        self.assertGreaterEqual(time.monotonic() - t0, 0.95)
        self.assertEqual(self.paths(), ['/ask', '/done'])

    def test_a_stop_while_waiting_to_start_raises_and_gives_the_turn_back(self):
        self.fake('/_test/next', {'ask': {'ok': True, 'id': 'g-1', 'waitSec': 23, 'checkInSec': 1, 'liveWait': True}})
        self.fake('/_test/next', {'wait': {'ok': True, 'waiting': False, 'machine': 'pc', 'waitSec': 20, 'checkInSec': 1, '_repeat': True}})
        self.fake('/_test/next', {'checkin': {'ok': False, 'stop': True, 'why': 'Alpha took over'}})
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'Alpha took over'):
            self.hub.turn('pc', 'x')
        self.assertEqual(self.paths()[-1], '/done')
        self.assertLessEqual(self.paths().count('/wait'), 4)   # a quick "not yet" is not asked again in a tight loop

    def test_a_hub_with_a_line_that_does_not_wait_has_said_no_for_good(self):
        # the real shape of a Game mode refusal: reservedBy is set
        self.fake('/_test/next', {'ask': {'ok': False, 'reservedBy': 'Game mode', 'why': 'PC Game mode is on', 'liveWait': True, '_repeat': True}})
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'Game mode'):
            self.hub.turn('pc', 'x', wait_busy_sec=10, retry_sec=0.05)
        self.assertEqual(self.paths().count('/ask'), 1)

    def test_a_turn_stopped_while_it_waits_to_start_hears_it_from_wait(self):
        self.fake('/_test/next', {'ask': {'ok': True, 'id': 'g-1', 'waitSec': 23, 'checkInSec': 30, 'liveWait': True}})
        self.fake('/_test/next', {'wait': {'ok': True, 'waiting': False, 'machine': 'pc', 'waitSec': 0, 'stop': True, 'why': 'Alpha took over'}})
        with self.assertRaisesRegex(control_hub.HubSaidNo, 'Alpha took over'):
            self.hub.turn('pc', 'x')
        self.assertEqual(self.paths(), ['/ask', '/wait', '/done'])

    def test_a_turn_left_open_is_given_back_when_the_program_ends(self):
        here = os.path.dirname(os.path.abspath(__file__))
        code = ("import sys; sys.path.insert(0, %r); import control_hub; "
                "t = control_hub.ControlHub('Echo', url=%r, key='test-key').turn('pc', 'x')") % (here, self.url)
        subprocess.run([sys.executable, '-c', code], check=True, timeout=30)
        self.assertEqual(self.paths()[-1], '/done')

    def test_a_system_proxy_is_not_used_for_the_hub(self):
        # a program started with a proxy set for all http (nothing listens there): the hub on 127.0.0.1 is still reached
        here = os.path.dirname(os.path.abspath(__file__))
        code = ("import sys; sys.path.insert(0, %r); import control_hub; "
                "sys.exit(0 if control_hub.ControlHub('Echo', url=%r, key='test-key').register().get('ok') else 1)") % (here, self.url)
        env = {k: v for k, v in os.environ.items() if k.lower() != 'no_proxy'}
        env['http_proxy'] = env['HTTP_PROXY'] = 'http://127.0.0.1:9'
        r = subprocess.run([sys.executable, '-c', code], env=env, timeout=30, capture_output=True)
        self.assertEqual(r.returncode, 0, r.stderr[-300:])


if __name__ == '__main__':
    unittest.main()
