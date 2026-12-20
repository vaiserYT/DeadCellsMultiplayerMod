"""Compare one Mama Tick fight recorded by two beta builds with DCCM_GAME_TRACE=1."""
import argparse
import csv
from itertools import zip_longest
from pathlib import Path
import re


ARM = re.compile(r"([\d.]+)s \[tick\] (anim atk\d+|announce) arm=(-?\d+) "
                 r"pos=([-\d.]+),([-\d.]+) body=([-\d.]+) dir=(-?\d+)")


def compare(host, client, csv_path=None):
    pairs = list(zip_longest(ARM.findall(host), ARM.findall(client)))
    if csv_path:
        with csv_path.open("w", newline="") as file:
            writer = csv.writer(file)
            writer.writerow([f"{peer}_{key}" for peer in ("Host", "Client")
                             for key in ("LocalTime_s", "Action", "Arm", "ArmX", "ArmY", "BodyX", "Facing")])
            for a, b in pairs:
                writer.writerow([*(a or [""] * 7), *(b or [""] * 7)])
    if not pairs:
        raise ValueError("No arm traces found")
    for i, (a, b) in enumerate(pairs, 1):
        if not a or not b or a[1:3] != b[1:3] or a[6] != b[6]:
            raise ValueError(f"Event {i} mismatch: {a} vs {b}")
    for kind in sorted({a[1] for a, _ in pairs}):
        group = [(a, b) for a, b in pairs if a[1] == kind]
        delta = [max(abs(float(a[j]) - float(b[j])) for a, b in group) for j in (3, 4, 5)]
        print(f"{kind}: {len(group)}. Max claw X/Y and body X differences (px):", *(round(x, 3) for x in delta))
    for kind in ("i", "s"):
        sent = re.findall(r"skill=@tick:(" + kind + r":\S+)", host)
        received = re.findall(r"replayed (" + kind + r":\S+)", client)
        if sent != received:
            raise ValueError(f"Different {kind} strike sequences: {sent} vs {received}")
        print("Impales" if kind == "i" else "Spits", len(sent))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path)
    parser.add_argument("client", type=Path)
    parser.add_argument("--csv", type=Path)
    args = parser.parse_args()
    compare(args.host.read_text(encoding="utf-8"), args.client.read_text(encoding="utf-8"), args.csv)
