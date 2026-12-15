"""Read-only checks for two or three co-op peers at rest on the same level."""
import argparse
import json
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from playtest import Failure, Peer, paired, require
from session_stress import active_registry, sleeping_health


def boss_signature(reply):
    lines = reply.splitlines()
    require(lines and lines[0] == f"count={len(lines)-1}", "invalid boss response")
    result = []
    for line in lines[1:]:
        fields = dict(field.split("=", 1) for field in line.split() if "=" in field)
        result.append(tuple(fields[key] for key in ("id", "type", "life", "phase")))
    return sorted(result)


def validate(row, boss=False):
    probes = row["probe"]
    n = len(probes)
    require(n in (2, 3) and all(len(values) == n for values in row.values()), "missing peer")
    for key in ("pid", "player"):
        require(len({p[key] for p in probes}) == n, f"duplicate {key}")
    require(all(paired(probes[0], p) for p in probes[1:]), "different runs or levels")
    require(all(f"remotes={n-1}" in state.split() and "cine=-" in state.split()
                for state in row["state"]), "waiting for remote heroes or cinematic")
    if boss:
        expected = boss_signature(row["boss"][0])
        require(expected and all(boss_signature(s) == expected for s in row["boss"][1:]),
                "missing boss or different ID, health or phase")
    for i in range(1, n):
        health = row["mobhealth"][0], row["mobhealth"][i]
        entities = row["mobs"][0], row["mobs"][i]
        require(active_registry(health, entities), f"peer {i}: empty or inconsistent live registry")
        require(sleeping_health(health), f"peer {i}: different sleeping HP or MaxHP")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--http", type=int, nargs="+", default=[8790, 8791])
    parser.add_argument("--boss", action="store_true")
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if len(args.http) not in (2, 3) or len(set(args.http)) != len(args.http):
        parser.error("need two or three distinct ports, host first")
    peers = [Peer(port) for port in args.http]
    row = {}
    report = dict(ok=False, data=row)
    try:
        with ThreadPoolExecutor(len(peers)) as pool:
            for command in ("probe", "state", "mobhealth", "mobs", "boss"):
                row[command] = list(pool.map(lambda p: p.request(command, 15), peers))
                if command == "probe":
                    for peer, probe in zip(peers, row[command]):
                        peer.pid = probe["pid"]
        validate(row, args.boss)
        report["ok"] = True
        print("PASS", row["probe"][0]["level"], len(peers), "players",
              row["mobhealth"][0]["trackedCount"], "mobs")
    except Failure as error:
        report["error"] = str(error)
        raise SystemExit(str(error))
    finally:
        args.report.parent.mkdir(exist_ok=True, parents=True)
        args.report.write_text(json.dumps(report, indent=2), encoding="utf8")


if __name__ == "__main__":
    main()
