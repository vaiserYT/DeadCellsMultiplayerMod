import unittest
from unittest.mock import patch

from mob_perf import measure, summary
from playtest import Failure, Peer


class PairedRun:
    def __init__(self):
        self.peers = [Peer(8790), Peer(8791)]
        self.initial = [dict(role=role, player=i, pid=100+i, session="s", run=1, runSeed=22,
                             phase="Playing", connected=True, inRun=True, life=100,
                             level="PrisonStart", mapSeed=77, branch=0)
                        for i, role in enumerate(("Host", "Client"), 1)]
        self.end = [dict(p) for p in self.initial]

    def check_world(self):
        return self.initial

    def both(self, command):
        if command == "probe":
            return self.end
        if command == "mobhealth":
            return [dict(generation=1, quiesced=False, trackedCount=0, mobs=[])] * 2
        if command == "mobperf 60":
            return ["OK sampling"] * 2
        if command == "mobperf":
            return [dict(frames=60, stages=dict(Total={}))] * 2
        raise AssertionError(command)


class ProfileTests(unittest.TestCase):
    @patch("mob_perf.time.sleep")
    def test_only_measures_the_original_pair_and_level(self, _):
        suite = PairedRun()
        result = measure(suite, 60)
        self.assertEqual(result["probe"], suite.initial)
        self.assertEqual([peer.pid for peer in suite.peers], [101, 102])
        for p in suite.end:
            p["mapSeed"] = 88
        with self.assertRaises(Failure):
            measure(suite, 60)

    def test_median_is_per_peer_and_metric(self):
        def sample(x):
            return dict(stages=dict(Total=dict(meanUs=x, p95Us=x+1, p99Us=x+2, bytesPerFrame=x*8)))
        result = summary([dict(stats=[sample(x), sample(x+10)]) for x in [9, 1, 200]])
        self.assertEqual(result["host"]["meanUs"], 9)
        self.assertEqual(result["client"]["p95Us"], 20)
        self.assertEqual(result["client"]["bytesPerFrame"], 152)
