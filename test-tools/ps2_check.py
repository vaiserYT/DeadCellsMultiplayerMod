"""Exercise both PS2 layouts in a running beta local pair, without a virtual driver."""
import argparse
import time
from concurrent.futures import ThreadPoolExecutor

from playtest import Peer, require


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ports", nargs=2, type=int, default=[8790, 8791])
    parser.add_argument("--mutate", required=True, action="store_true",
                        help="Replace the weapons on both disposable test characters")
    peers = [Peer(port) for port in parser.parse_args().ports]
    with ThreadPoolExecutor(max_workers=2) as pool:
        def both(command):
            return list(pool.map(lambda peer: peer.request(command, 8), peers))

        probes = both("probe")
        require(all(p["inRun"] and p["channel"] == "beta" and p["pinnedSlot"] is not None
                    for p in probes), "Need two pinned beta test profiles in a run")
        require([s["device"] for s in both("localprobe")] == ["Pad1", "Pad2"], "Need two gamepad seats")
        require(all("cine=-" in s for s in both("state")), "Wait for both intros to finish")
        for command in ("equip 0 Rapier", "equip 1 StartBow"):
            require(all(result["ok"] for result in both(command)), command)
        time.sleep(1)
        for layout, square, triangle in [(1, 8, 1), (2, 1, 8)]:
            for first, second in [(square, 0), (0, triangle), (triangle, square), (square, triangle)]:
                starts = [int(p["frames"][-1].split()[0]) for p in both("weaponprobe")]
                cmd = f"localps2 {first} {second} {layout} 500"
                require(both(cmd) == ["OK", "OK"], cmd)
                time.sleep(.15)
                held = [p["_held"] for p in both("localprobe")]
                expected = [{0: 0, square: 64, triangle: 128}[b] for b in (first, second)]
                require(held == expected, f"{cmd} routed to {held}, expected {expected}")
                time.sleep(.9)
                require(all(s["_held"] == 0 for s in both("localprobe")), f"Stuck buttons after {cmd}")
                for start, p in zip(starts, both("weaponprobe")):
                    frames = [frame for frame in p["frames"] if int(frame.split()[0]) > start]
                    for owner, mask in enumerate(expected, 1):
                        for bit, name in [(64, "atkRapier"), (128, "startBowShoot")]:
                            seen = any(f" {owner}={name}" in frame for frame in frames)
                            require(seen == (mask == bit), f"{cmd} P{owner} {name} seen={seen}")
                print(f"{cmd} OK on both screens")


if __name__ == "__main__":
    main()
