"""Reads the logs of a scripted co-op session (tools/test-local.ps1 -AutoTest, AutoTest/CoopAutoTest.cs) and prints
one timeline: every window's "[autotest]" lines in wall-clock order, then each window's upgrade-pause and update-loop
guard lines, then the checks that failed and each window's result.

    python tools/autotest-report.py dist/test-local/<date-time>
"""
import pathlib
import re
import sys

AUTOTEST = re.compile(r"\[autotest\] (\d\d:\d\d:\d\d\.\d{3}) slot=(\d+) (.*)")


def main(folder: str) -> int:
    logs = sorted(pathlib.Path(folder).glob("LogOutput*.log"))
    if not logs:
        print(f"no LogOutput*.log in {folder}")
        return 2
    timeline, failed, results, other = [], [], [], {}
    for log in logs:
        lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
        other[log.name] = [l for l in lines if "[upgrade-pause]" in l or "[loopguard]" in l or "RECOVERY" in l]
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
