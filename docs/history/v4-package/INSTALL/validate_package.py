#!/usr/bin/env python3
"""Offline integrity/shape check; does not mutate the package or test Mailer source."""
import csv
import hashlib
import json
import re
from pathlib import Path

root = Path(__file__).resolve().parents[1]
p = root / "autopilot/projects/mailer"
def load(rel):
    return json.loads((p / rel).read_text(encoding="utf-8-sig"))
def table(rel):
    with (p / rel).open(encoding="utf-8-sig", newline="") as f:
        r = csv.DictReader(f)
        return r.fieldnames, list(r)
headers, rows = table("backlog/MASTER_ISSUES.csv")
assert headers == "Story ID,Sprint,Epic,Title,Priority,Owner,Layer,Agent Package,Status,Dependencies,User Story,Scope Summary,Acceptance Criteria,Files Changed,What Was Verified,Known Gaps,Notes".split(",")
index = {r["Story ID"]:r for r in rows}
meta = load("backlog/issue_metadata.json")
policy = load("automation/BACKEND_EXECUTION.json")
fast = load("backlog/FAST_TRACK_INDEX.json")
_, parents = table("backlog/Parent_Coverage.csv")
_, gates = table("governance/stage_gates.csv")
_, tasks = table("backlog/Task_Index.csv")
gate_index = {g["Gate ID"]:g for g in gates}
assert len(rows) == len(index) == len(meta) == len(tasks) == 247
assert set(index) == set(meta) == {r["Story ID"] for r in tasks}
assert len(parents) == len({r["Parent V3 ID"] for r in parents}) == 119
mapped = [sid for row in parents for sid in re.findall(r"MLR-\d+", row["Native Child Story IDs"])]
assert len(mapped) == len(set(mapped)) == 247 and set(mapped) == set(index)
local = set(policy["story_ids"])
assert len(local) == 116 and len(fast["ids"]) == 147 and len(set(fast["ids"])) == 147
assert local == set(fast["local_default_ids"]) and local <= set(fast["ids"]) <= set(index)
assert not policy["enabled"] and all(g["Status"] == "Pending" for g in gates)
deps = {sid: set(re.findall(r"MLR-\d+", row["Dependencies"])) for sid,row in index.items()}
briefs = set()
for sid, row in index.items():
    assert row["Status"] == ("To Do" if sid in local else "Backlog")
    assert not row["Files Changed"] and not row["What Was Verified"]
    m = meta[sid]
    assert set(re.split(r"[;,\s]+", m["Entry Gate"])) <= set(gate_index) and not m["requiresScopeSplit"]
    assert not m["executionApproved"]
    assert m["brief"] == row["Agent Package"]
    file = root / row["Agent Package"]
    assert file.is_file() and file.stat().st_size < 4000
    briefs.add(file.resolve())
    assert m["plannedFiles"] and m["testCommand"]
    assert all(not Path(f).is_absolute() and ".." not in Path(f).parts for f in m["plannedFiles"])
    if sid in local:
        assert m["Entry Gate"] == "LOCAL_ENTRY" and not m["operatorOnly"]
        assert all(any(f.startswith(prefix) for prefix in policy["allowed_roots"]) for f in m["plannedFiles"])
    assert sid not in deps[sid] and deps[sid] <= set(index)
assert len(briefs) == 247
done = set()
waves = 0
while len(done)<len(index):
    new = {sid for sid, ds in deps.items() if sid not in done and ds <= done}
    assert new, "Cyclic dependency graph"
    done |= new
    waves += 1
reachable = set()
while True:
    new = {sid for sid in local-reachable if deps[sid] <= reachable}
    if not new:
        break
    reachable |= new
assert len(reachable) == 114
print(f"PASS: {len(index)} rows; {len(parents)} parents; {len(briefs)} briefs; {waves} DAG waves; {len(local)} local; {len(reachable)} reachable without held predecessors")
manifest = root / "SHA256SUMS.json"
if manifest.is_file():
    expected = json.loads(manifest.read_text())
    actual = {f.relative_to(root).as_posix():hashlib.sha256(f.read_bytes()).hexdigest()
              for f in root.rglob("*") if f.is_file() and f != manifest}
    assert actual == expected, "Checksum or package membership mismatch"
    print(f"PASS: {len(expected)} package file hashes")
