"""Where a seat's level names come from (hub_client.py): pinApps in the own-order helper's /state answer, read afresh from
each answer. Made-up states only: no server, no helper, no file of one. levels.test.js asks seat.js the same questions with the
same rows - change both together (its tests 2 to 5; Python hears of an asker only through the helper's advice)."""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import hub_client  # noqa: E402

# nothing here asks anybody; if it did, then this dead address and never this PC's hub or helper (as in test_hub_client.py)
os.environ['CONTROL_HUB_URL'] = os.environ['CONTROL_HUB_STATUS_URL'] = 'http://127.0.0.1:2'

M1 = '192-0-2-10'
# The table as /state sends it. alpha-chat and alpha-batch are in it without a number that counts.
PIN_APPS = [{'app': 'alpha-own', 'name': 'Alpha', 'level': 100}, {'app': 'bravo-render', 'name': 'Bravo', 'level': 90},
            {'app': 'alpha-check', 'name': 'Alpha checks', 'level': 40}, {'app': 'alpha-chat', 'name': 'Alpha chat', 'level': None},
            {'app': 'alpha-batch', 'name': 'Alpha batch', 'level': '40'}, None, {'level': 41}]
TABLE = {'pinApps': PIN_APPS}
WITH_42 = {'pinApps': PIN_APPS + [{'app': '42', 'name': 'a kind that is all digits', 'level': 7}]}
STOPPED = 'stopped from the control hub by you'


def pinned(kind):
    return 'pinned to %s by you' % kind


def why(state, level):
    """Why a seat of this level on M1 must stop when that state says so."""
    return hub_client.hub_stop_for(state, 'c-levels', M1, level)


def reserved(**pin):
    return {'machines': {M1: {'pin': dict({'machine': M1, 'by': 'you'}, **pin)}}}


class Levels(unittest.TestCase):
    def setUp(self):
        # the other suites in this process count on the registrations they loaded: put them back
        for name in ('_kinds', '_apps', '_loaded_at'):
            self.addCleanup(setattr, hub_client, name, getattr(hub_client, name))
        self.registered()

    def registered(self, *apps):
        """The registrations a claim would have left in this process's cache; none: a process that never claimed."""
        hub_client._reset_apps()
        if apps:
            hub_client._load_apps([{'name': a[0], 'kinds': [{'kind': k} for k in a[1:]]} for a in apps])

    def test_names_a_text_that_is_not_all_digits_is_the_kind_itself_a_number_has_one_only_through_pin_apps(self):
        for state, level, name in [
                (TABLE, 'alpha-check', 'alpha-check'),
                (TABLE, 'zulu-job', 'zulu-job'),
                (TABLE, 40, 'alpha-check'),
                (TABLE, '40', 'alpha-check'),
                (TABLE, 41, None),
                (TABLE, '41', None),
                (TABLE, 'inf', 'inf'),
                (TABLE, 'nan', 'nan'),
                (TABLE, '1e3', '1e3'),
                (TABLE, '0x1f', '0x1f'),
                (TABLE, '42', None),
                (WITH_42, '42', '42'),
                (WITH_42, 42, None),
                (WITH_42, 7, '42'),
                ({'pinApps': [{'app': '40', 'name': 'x', 'level': None}] + PIN_APPS}, '40', '40'),   # a kind first, also when it has no number
                (TABLE, '9' * 5000, None),
                (TABLE, True, None),
                (TABLE, None, None),
                ({}, 'alpha-check', 'alpha-check'),
                ({}, 40, None),
                ({}, '40', None),
                (None, 40, None)]:
            with self.subTest(level=str(level)[:20], with_42=state is WITH_42):
                self.assertEqual(hub_client._kind_name(state, level), name)
        # a level no JavaScript number can hold is no number there; here it must not raise
        huge = {'pinApps': [{'app': 'alpha-own', 'level': 10 ** 400}, {'app': 'alpha-idle', 'level': True}]}
        self.assertEqual([hub_client._kind_name(huge, x) for x in (10 ** 400, 1, 'alpha-own')], [None, None, 'alpha-own'])

    def test_a_reservation_is_own_by_kind_by_its_kinds_or_by_the_registered_app(self):
        self.assertIsNone(why(reserved(app='alpha-chat'), 'alpha-chat'), 'one that names only a kind')
        self.assertEqual(why(reserved(app='alpha-chat'), 'bravo-render'), pinned('alpha-chat'))
        kinds = ['alpha-own', 'alpha-chat']
        self.assertIsNone(why(reserved(app='alpha-own', hubApp='Alpha', kinds=kinds), 'alpha-chat'),
                          'its kinds say so, before this process knows any registration')
        self.assertEqual(why(reserved(app='alpha-own', hubApp='Alpha', kinds=kinds), 'bravo-render'), pinned('alpha-own'))
        self.assertEqual(why(reserved(app='alpha-own', hubApp='Alpha'), 'alpha-chat'), pinned('alpha-own'),
                         'no kinds and no registration: nothing says it is its own')
        self.registered(('Alpha', 'alpha-own', 'alpha-chat'), ('Echo', 'delta'), ('Delta',))
        self.assertIsNone(why(reserved(app='alpha-own', hubApp='Alpha'), 'alpha-chat'), 'the registered app')
        self.assertIsNone(why(reserved(app='alpha-own', hubApp='ALPHA'), 'alpha-chat'), 'whatever its capitals')
        self.assertEqual(why(reserved(app='delta', hubApp='Delta', kinds=[]), 'delta'), pinned('delta'),
                         "Echo's kind delta is not the app Delta (an app without kinds is shown under its name in small letters)")
        self.assertIsNone(why(reserved(app='delta', hubApp='Echo', kinds=['delta']), 'delta'))

    def test_a_kind_outside_pin_apps_knows_its_own_reservation_and_stop_and_hears_no_stop_hold(self):
        def state(app, target):
            return {'pinApps': PIN_APPS, 'stops': [{'machine': M1, 'target': target, 'app': app, 'by': 'you', 'until': None, 'status': 'stopping'}]}
        for kind in ('zulu-job', 'alpha-chat'):   # not in the table, and in it without a number
            self.assertIsNone(why(dict(TABLE, **reserved(app=kind, hubApp='Zulu', kinds=[kind])), kind), kind)
            self.assertEqual(why(state(kind, 'c-levels'), kind), STOPPED, kind)
            self.assertIsNone(why(state(kind, 'another'), kind), kind)
        self.assertEqual(why(state('alpha-check', 'another'), 'alpha-check'), STOPPED, 'a kind with a number hears it')
        self.assertEqual(why(state('alpha-check', 'another'), 40), STOPPED, 'and so does its number')
        self.assertIsNone(why({'stops': state('alpha-check', 'another')['stops']}, 'alpha-check'), 'an answer without the table')

    def test_a_level_number_has_no_name_without_pin_apps_so_every_reservation_is_another_apps(self):
        self.registered(('Alpha', 'alpha-own', 'alpha-check'))
        for pin in ({'app': 'alpha-check'}, {'app': 'alpha-own', 'hubApp': 'Alpha', 'kinds': ['alpha-own', 'alpha-check']}):
            for level in (40, '40'):
                self.assertEqual(why(reserved(**pin), level), pinned(pin['app']), 'no table')
                self.assertIsNone(why(dict(TABLE, **reserved(**pin)), level), 'the table names it')


if __name__ == '__main__':
    unittest.main()
