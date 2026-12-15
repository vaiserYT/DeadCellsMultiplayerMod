import unittest

from mob_stress import analyze, destination, wave_state


class CombatReportTests(unittest.TestCase):
    @staticmethod
    def replay(client_hp, *, deferred=False):
        def snapshot(hp, role):
            entries = [] if hp is None else [dict(syncId=7, type="Zombie", life=hp,
                                                   maxLife=100, destroyed=False)]
            return dict(role=role, mobs=entries, trackedCount=len(entries))

        yield dict(t=0, target=7, kind="Zombie", at=[4, 5], mode=0)
        yield dict(t=1, hit="realhit 7 10", result=["OK life 100->90"])
        for n, hp in enumerate(client_hp):
            yield dict(t=n+2, step=n+2, health=[snapshot(90, "host"), snapshot(hp, "client")])
        end = snapshot(0 if deferred else None, "client")
        yield dict(t=19, step=19, health=[snapshot(None, "host"), end])
        yield dict(t=19.1, players=[], death=["7:unconfirmed", "7:deferred" if deferred else "7:dead"])
        yield dict(t=20, finished=True)

    def test_transient_prediction_does_not_fail_combat(self):
        self.assertTrue(analyze(self.replay([100, 90, 90]))["ok"])

    def test_persistent_divergence_fails_even_when_unit_later_dies(self):
        for values in ([100]*3, [None]*3, [0]*3):
            with self.subTest(values=values):
                self.assertFalse(analyze(self.replay(values))["ok"])

    def test_absent_host_and_sleeping_corpse_need_a_deferred_confirmation(self):
        events = list(self.replay([90], deferred=True))
        self.assertEqual(analyze(events)["rounds"][0]["status"], "deferred")
        events[-2]["death"][1] = "7:unconfirmed"
        self.assertFalse(analyze(events)["ok"])

    def test_only_sustained_near_position_errors_fail(self):
        for offsets, expected in [([120, 12, 10], True), ([100, 99, 112], False),
                                  ([96, 96, 96], True)]:
            events = list(self.replay([90]*3))
            events[0].update(players=[{}, dict(cx=4, cy=5)], death=["", ""])
            for event, offset in zip(events[2:], offsets):
                for snapshot, dx in zip(event["health"], (0, offset)):
                    snapshot["mobs"][0].update(x=108+dx, y=144)
            self.assertEqual(analyze(events)["ok"], expected)

    def test_partial_report_never_passes(self):
        self.assertFalse(analyze([])["ok"])
        self.assertFalse(analyze(list(self.replay([90]))[:-1])["ok"])

    def test_wave_checks_native_copies_even_if_the_registry_omits_them(self):
        def mobs(*ids):
            return f"count={len(ids)}" + "".join(
                f"\r\nid={i} type=BeholderTtcl life=55" for i in ids)
        a = mobs(1, 2, 3, 4)
        self.assertTrue(wave_state([a, mobs(4, 1, 2, 3)], "BeholderTtcl", 4))
        for b in (mobs(1, 2, 3, 4, -1), mobs(1, 2, 3, 0), mobs(1, 2, 3, 3),
                  mobs(1, 2, 3, 5), a.replace("55", "54"), "ERR no level"):
            self.assertIsNone(wave_state([a, b], "BeholderTtcl", 4))

    def test_floor_coordinate_belongs_to_tile_above(self):
        self.assertEqual(destination(dict(x=49, y=96)), (2, 3))
