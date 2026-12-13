import unittest

from types import SimpleNamespace
from unittest.mock import Mock, patch

from playtest import Failure, Suite
from session_stress import sleeping_health, active_registry, offline, clean, cycle, watchdog


class LifetimeTests(unittest.TestCase):
    def test_sleeping_health_uses_ids_and_checks_both_values(self):
        mob = dict(syncId=4, outOfGame=True, life=30, maxLife=50)
        active = dict(syncId=5, outOfGame=False, life=1, maxLife=10)
        host = dict(mobs=[mob, active])
        client = dict(mobs=[active | dict(life=3), mob])
        self.assertTrue(sleeping_health((host, client)))
        for change in (dict(life=31), dict(maxLife=51), dict(syncId=3)):
            self.assertFalse(sleeping_health((host, dict(mobs=[mob | change]))))

    def test_old_title_reference_during_play_does_not_count_as_exit(self):
        menu = dict(title=True, inRun=False, connected=False, role="None", level=None, phase="Disconnected")
        self.assertTrue(offline(menu))
        for change in (dict(inRun=True), dict(connected=True), dict(role="Client"),
                       dict(level="PrisonStart"), dict(phase="LoadingLevel")):
            with self.subTest(change=change):
                self.assertFalse(offline(menu | change))

    def test_disposed_wrappers_are_different_from_live_sessions(self):
        stable = dict(role="None", phase="Disconnected", transport=False, ready=False,
                      inRun=False, ghosts=0, activeMenus=1, menus=3, countdown=False)
        self.assertTrue(clean(stable))
        for change in (dict(role="Host"), dict(phase="Playing"), dict(transport=True),
                       dict(inRun=True), dict(ready=True), dict(ghosts=1),
                       dict(activeMenus=2), dict(countdown=True)):
            with self.subTest(change=change):
                self.assertFalse(clean(stable | change))

    def test_watchdog_requires_idle_pinned_beta_slots_before_listening(self):
        host = dict(title=True, inRun=False, connected=False, role="None", level=None,
                    phase="Disconnected", channel="beta", protocol=28, version="v",
                    pid=12, slot=2, activeSlot=2, pinnedSlot="2")
        client = host | dict(pid=13, slot=3, activeSlot=3, pinnedSlot="3")
        for change in (dict(pid=12), dict(activeSlot=2), dict(pinnedSlot=None),
                       dict(inRun=True), dict(channel="stable"), dict(phase="Lobby")):
            with self.subTest(change=change):
                suite = Suite([Mock(), Mock()], SimpleNamespace(timeout=1, mutate=True), None, [])
                suite.both = Mock(return_value=(host, client | change))
                suite.call = Mock()
                with self.assertRaises(Failure):
                    watchdog(suite)
                suite.call.assert_not_called()

    def test_restart_requires_same_seed_and_session_and_full_life(self):
        menu = dict(title=True, inRun=False, connected=False, role="None", level=None,
                    phase="Disconnected")
        idle = dict(role="None", phase="Disconnected", transport=False, ready=False,
                    inRun=False, ghosts=0, activeMenus=1, countdown=False, generation=8)
        run = dict(session="new", runSeed=1, life=100)
        for change in (dict(runSeed=2), dict(session="next"), dict(life=1)):
            with self.subTest(change=change):
                suite = Mock()
                suite.both.side_effect = [(menu, menu), (idle, idle), (dict(generation=9),) * 2,
                                          ("localDowned=1",) * 2]
                with patch("session_stress.play", side_effect=[(run, run), (run, run | change)]):
                    with self.assertRaisesRegex(Failure, "restart changed"):
                        cycle(suite, set(), 1, 0)
                suite.call.assert_not_called()

    def test_matching_registry_also_requires_ids_on_actual_enemies(self):
        state = dict(generation=12, trackedCount=2, quiesced=False,
                     mobs=[dict(type="Zombie", syncId=i) for i in (10, 11)])
        rows = "count=2\nid=10 type=Zombie\nid=11 type=Zombie"
        self.assertEqual([10, 11], active_registry((state, state), (rows, rows)))
        for wrong in (rows.replace("11", "-1"), rows.replace("11", "10"),
                      rows.replace("11", "21"), "ERR no level"):
            with self.subTest(rows=wrong):
                self.assertIsNone(active_registry((state, state), (rows, wrong)))
        stale = state | dict(mobs=[dict(type="Zombie", syncId=i) for i in (1, 2)])
        self.assertIsNone(active_registry((state, stale), (rows, rows)))

    def test_resume_rechecks_foreign_tag_without_triggering_death(self):
        menu = dict(title=True, inRun=False, connected=False, role="None", level=None,
                    phase="Disconnected")
        idle = dict(role="None", phase="Disconnected", transport=False, ready=False,
                    inRun=False, ghosts=0, activeMenus=1, countdown=False, generation=8)
        run = dict(session=None, foreign=False, gameSeed=123)
        suite = Mock()
        suite.both.side_effect = [(menu, menu), (idle, idle), (dict(generation=9),) * 2, (run, run)]
        with patch("session_stress.play", return_value=(run, run | dict(foreign=True))), \
                patch("session_stress.paired", return_value=True):
            with self.assertRaisesRegex(Failure, "lost host profile"):
                cycle(suite, set(), 1, 0, resume=True)
        suite.run.assert_called_once_with("continue")
        self.assertNotIn("die", [args[0][0] for args in suite.both.call_args_list])
