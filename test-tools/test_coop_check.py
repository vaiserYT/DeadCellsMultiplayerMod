import unittest

from coop_check import validate
from playtest import Failure


class SnapshotTests(unittest.TestCase):
    def setUp(self):
        probes = [dict(pid=10+i, player=i+1, role="Client" if i else "Host", session="s",
                       run=1, runSeed=2, phase="Playing", level="a", branch=0, mapSeed=1,
                       connected=True, inRun=True, life=5) for i in range(3)]
        mob = dict(syncId=5, type="Boss", life=3, maxLife=5, outOfGame=True)
        health = dict(generation=1, trackedCount=1, mobs=[mob], quiesced=False)
        self.row = dict(probe=probes, state=["cine=- remotes=2"]*3, mobhealth=[health]*3,
                        mobs=["count=1\nid=5 type=Boss"]*3,
                        boss=["count=1\nid=5 type=Boss life=3/5 phase=2 action=-"]*3)

    def test_three_peers(self):
        validate(self.row, boss=True)

    def test_rejects_third_outlier(self):
        for key, last in [("state", "cine=- remotes=1"), ("mobs", "count=1\nid=-1"),
                          ("probe", self.row["probe"][1]), ("boss", "count=0"),
                          ("boss", self.row["boss"][2].replace("phase=2", "phase=3"))]:
            row = self.row | {key: self.row[key][:2] + [last]}
            with self.subTest(key=key), self.assertRaises(Failure):
                validate(row, boss=True)
