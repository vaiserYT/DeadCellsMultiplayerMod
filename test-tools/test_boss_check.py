import unittest

from boss_check import same_stage
from playtest import Failure


class BossCheckTest(unittest.TestCase):
    def test_waits_for_same_phase_and_authoritative_hp(self):
        host = "count=1\nid=42 type=Queen life=22/100 phase=2"
        self.assertTrue(same_stage([host, host], "42", 22))
        for changed in ("phase=2", "life=22", "id=42"):
            other = host.replace(changed, changed[:-1]+"1")
            self.assertFalse(same_stage([host, other], "42", 22))
        self.assertFalse(same_stage([host, host], "42", 20))
        self.assertFalse(same_stage(["count=0", "count=0"], "42", 20))

    def test_rejects_duplicate_and_unassigned_ids(self):
        row = "\nid=12 type=Servant life=50/100 phase=1"
        for raw in ("count=2"+row+row, "count=1"+row.replace("12", "0")):
            with self.assertRaises(Failure):
                same_stage([raw, raw], "12", 50)
