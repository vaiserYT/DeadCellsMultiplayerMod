"""Replay two Xbox reports through the local co-op input path on pinned beta saves."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import time

from playtest import Peer, require


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backpack", action="store_true",
                        help="Replace gear on both disposable profiles and test the backpack menu")
    args = parser.parse_args()
    peers = [Peer(8790), Peer(8791)]
    with ThreadPoolExecutor(max_workers=2) as pool:
        def both(cmd):
            return list(pool.map(lambda peer: peer.request(cmd, 8), peers))

        require(all(p["channel"] == "beta" and p["inRun"] and str(p["slot"]) == p["pinnedSlot"]
                    for p in both("probe")), "Need isolated beta saves")
        require([s["device"] for s in both("localprobe")] == ["Pad1", "Pad2"], "Need two pad seats")
        require(all("cine=-" in s for s in both("state")), "Wait for both intros to finish")
        require(all(p["main"] == "MM_Gamepad" for p in both("inputprobe")), "Wrong prompt mode")
        # Both instances receive both devices. Check the game's native button codes,
        # including silence on the other seat and release after each report expires.
        reports = {None: (0, []), "LB": (256, [8]), "RB": (512, [9]),
                   "LT": (255 << 16, [6]), "RT": (255 << 24, [7]), "Y": (32768, [3])}
        for a, b in [("LB", "LT"), ("RT", "RB"), ("RB", "RT"), ("LT", "LB"),
                     ("Y", None), (None, "Y")]:
            (first, left), (second, right) = reports[a], reports[b]
            both(f"localpads {first} {second} 550")
            time.sleep(.15)
            seen = [s["heldPad"] for s in both("inputprobe")]
            require(seen == [left, right], f"{a}/{b} produced {seen}")
            time.sleep(.55)
            require(not any(s["heldPad"] for s in both("inputprobe")), "Stuck button")
            print(f"{a}/{b} OK", flush=True)
        if args.backpack:
            require(all(s["backpack"] is None for s in both("inputprobe")), "Empty both backpacks first")
            for cmd in ("equip 0 Rapier", "equip 1 StartBow"):
                require(all(r["ok"] for r in both(cmd)), cmd)
            require(all(s["slot"] and s["canStore"] for s in both("testbag")), "Backpack unavailable")
            time.sleep(1)
            # Default controls. Pick up the sword, choose the backpack and
            # confirm one seat at a time while the other stays in the menu.
            both("localpads 512 512 135")
            time.sleep(.8)
            require(all(s["modal"] for s in both("inputprobe")), "Missing swap menu")
            for cmd in ("32768 0", "0 32768", "4096 0", "0 4096"):
                both(f"localpads {cmd} 150")
                time.sleep(.9)
                if cmd.startswith("4096"):
                    require([s["backpack"] for s in both("inputprobe")] == ["StartSword", None],
                            "P1 confirmation affected P2")
            require(all(s["backpack"] == "StartSword" and not s["modal"] for s in both("inputprobe")),
                    "Backpack confirmation failed")
            print("Both backpacks OK")


if __name__ == "__main__":
    main()
