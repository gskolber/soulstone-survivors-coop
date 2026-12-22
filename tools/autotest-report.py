"""Reads the logs of a scripted co-op session (tools/test-local.ps1 -AutoTest, AutoTest/CoopAutoTest.cs) and prints
one timeline: every window's "[autotest]" lines in wall-clock order, then each window's upgrade-pause and update-loop
guard lines, then the checks that failed and each window's result.

    python tools/autotest-report.py dist/test-local/<date-time>
"""
import pathlib
import re
import sys

AUTOTEST = re.compile(r"\[autotest\] (\d\d:\d\d:\d\d\.\d{3}) slot=(\d+) (.*)")
# Issue #11 (Loot/LootSync.cs): how each drop's items reached the player, and what the end of the run saved.
LOOT_KEYS = ("Run summary at SaveToProfile", "awarding them ourselves", "Building List<ItemDropRuntimeData>",
             "ProcessLoot with the host's item list", "ItemProjectile for", "Awarding item")


def loot_lines(lines):
    """The issue #11 lines of one log, plus its last periodic "run items:" telemetry line."""
    picked = [l for l in lines if "[loot]" in l and any(k in l for k in LOOT_KEYS)]
    last = [l for l in lines if "[loot]" in l and "run items:" in l]
    if last:
        line = last[-1]
        picked.append("(last telemetry) " + line[line.find("run items:"):])
    return picked


def main(folder: str) -> int:
    logs = sorted(pathlib.Path(folder).glob("LogOutput*.log"))
    if not logs:
        print(f"no LogOutput*.log in {folder}")
        return 2
    timeline, failed, results, other, loot = [], [], [], {}, {}
    for log in logs:
        lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
        other[log.name] = [l for l in lines if "[upgrade-pause]" in l or "[loopguard]" in l or "RECOVERY" in l]
        loot[log.name] = loot_lines(lines)
        for line in lines:
            m = AUTOTEST.search(line)
            if not m:
                continue
            clock, slot, text = m.groups()
            timeline.append((clock, int(slot), log.name, text))
            if "CHECK FAIL" in text:
                failed.append((clock, int(slot), text))
            if text.startswith("RESULT"):
                results.append((int(slot), log.name, text))
    timeline.sort()
    print("=== timeline (all windows) ===")
    for clock, slot, name, text in timeline:
        print(f"{clock} slot {slot} [{name}] {text}")
    for name, lines in other.items():
        print(f"\n=== {name}: upgrade pause / loop guard ({len(lines)} lines) ===")
        for l in lines[:400]:
            print(l[l.find("["):][:300] if "[" in l else l[:300])
    materials = [(c, s, t) for c, s, _, t in timeline
                 if " X11 " in f" {t} " or t.startswith(("X guest hit", "X heal", "X host items"))]
    if materials or any(loot.values()):
        print("\n=== issue #11: weapon materials / healing crystal ===")
        for clock, slot, text in materials:
            print(f"{clock} slot {slot} {text[:600]}")
        if not any(" X11 " in f" {t} " for _, _, t in materials):
            print("no X11 check ran (tools/test-local.ps1 -AutoTest -Objects)")
        for name, lines in loot.items():
            print(f"--- {name}: loot ({len(lines)} lines)")
            for l in lines[:40]:
                print(l[l.find("[SoulstoneCoop]"):][:600] if "[SoulstoneCoop]" in l else l[:600])
    print("\n=== failed checks ===")
    for clock, slot, text in failed:
        print(f"{clock} slot {slot} {text}")
    if not failed:
        print("none")
    print("\n=== results ===")
    for slot, name, text in sorted(results):
        print(f"slot {slot} [{name}] {text}")
    passed = sum(1 for _, _, _, t in timeline if "CHECK PASS" in t)
    print(f"\n{passed} checks passed, {len(failed)} failed, {len(results)} window(s) finished")
    return 1 if failed or not results else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1] if len(sys.argv) > 1 else "."))
