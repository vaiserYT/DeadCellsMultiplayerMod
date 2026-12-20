import unittest

from world_check import compare


def peer():
    return {"generation": 3, "local": {"Rooms": 1, "Enemies": 2, "Objects": 3},
            "host": {"Rooms": 1, "Enemies": 2, "Objects": 3}, "sequence": 7, "missing": 0,
            "retired": 0, "initial": ["mob 1,2 Rat", "mob 1,2 Rat"], "live": ["1 Rat", "2 Rat"],
            "actors": [{"id": 1, "x": 10, "y": 2, "hp": 5, "maxHp": 10}]}


class WorldCheckTests(unittest.TestCase):
    def test_profile_difference_is_reported_without_invalidating_roster(self):
        guest = peer()
        guest["local"]["Objects"] = 10
        guest["initial"].append("object 1,5 Mirror")
        report = compare(peer(), guest)
        self.assertTrue(report["aligned"])
        self.assertEqual(report["different"], ["Objects"])
        self.assertEqual(report["initial"]["guestOnly"], ["object 1,5 Mirror"])

    def test_shrine_displacement_excludes_profile_specific_items(self):
        host, guest = peer(), peer()
        host["initial"] += ["object 1,5 UpgradeShrine", "object 2,4 ShopCategory"]
        guest["initial"] += ["object 3,5 UpgradeShrine", "object 2,4 ShopBooth"]
        difference = compare(host, guest)["landmarks"]
        self.assertEqual(difference["hostOnly"], ["object 1,5 UpgradeShrine"])
        self.assertEqual(difference["guestOnly"], ["object 3,5 UpgradeShrine"])

    def test_duplicate_or_missing_twin(self):
        guest = peer()
        guest["initial"].pop()
        guest["live"][1] = "1 Rat"
        report = compare(peer(), guest)
        self.assertFalse(report["aligned"])
        self.assertEqual(report["initial"]["hostOnly"], ["mob 1,2 Rat"])
        self.assertEqual(report["live"]["hostOnly"], ["2 Rat"])
        self.assertEqual(report["live"]["guestOnly"], ["1 Rat"])

    def test_refuse_stale_or_unverified_world(self):
        for change in ({"generation": 4}, {"sequence": 0}, {"host": None}, {"inRoom": True}):
            with self.assertRaises(ValueError):
                compare(peer(), dict(peer(), **change))

    def test_motion_and_damage_are_reported_separately(self):
        guest = peer()
        guest["actors"][0].update(x=7, y=3, hp=2)
        report = compare(peer(), guest)
        self.assertEqual(report["offsets"], {1: [-3, 1]})
        self.assertEqual(report["health"], {1: [5, 10, 2, 10]})
