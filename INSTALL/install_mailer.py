#!/usr/bin/env python3
"""One-time overlay registration; never launches a model, sends mail or changes scheduler."""
import argparse
import csv
import json
import shutil
import subprocess
import sys
from pathlib import Path

PACKAGE = Path(__file__).resolve().parents[1]
PROJECT = Path("autopilot/projects/mailer")
APP = Path("apps/mailer")
SERVICE = Path("services/mailer")
REGISTRY = Path("autopilot/apps.json")
MASTER = PROJECT / "backlog/MASTER_ISSUES.csv"
METADATA = PROJECT / "backlog/issue_metadata.json"
GATES = PROJECT / "governance/stage_gates.csv"
POLICY = PROJECT / "automation/BACKEND_EXECUTION.json"


def git(root, *args):
    return subprocess.check_output(["git", "-C", str(root), *args], text=True).strip()


def read_json(p):
    return json.loads(p.read_text(encoding="utf-8-sig"))


def write_json(p, obj):
    p.write_text(json.dumps(obj, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", required=True, type=Path)
    parser.add_argument("--apply", action="store_true", help="Write only the two Mailer directories and one registry entry")
    parser.add_argument("--enable-local", action="store_true", help="Approve LOCAL_ENTRY only; never approves cloud, live sends or app changes")
    parser.add_argument("--owner", help="Actual consenting repository owner")
    parser.add_argument("--approval-ref", help="Actual owner approval reference (no secret)")
    a = parser.parse_args()
    root = a.repo.resolve()
    if a.enable_local and (not a.apply or not a.owner or not a.approval_ref):
        parser.error("--enable-local requires --apply, --owner, --approval-ref")
    if root != Path(git(root, "rev-parse", "--show-toplevel")).resolve():
        raise ValueError("Supply the actual repository root.")
    branch = git(root, "branch", "--show-current")
    if not branch or branch.casefold() in {"main", "master"}:
        raise ValueError("Use an explicitly approved non-main/non-master local branch.")
    head = git(root, "rev-parse", "HEAD")
    for p in (REGISTRY, Path("autopilot/ledger_schema.json"), Path("autopilot/run.py")):
        if not (root / p).is_file():
            raise ValueError(f"Required native harness file missing: {p}")
    for p in (PROJECT, APP, SERVICE):
        if (root / p).exists() or (root / p).is_symlink():
            raise ValueError(f"Existing Mailer path; do not overwrite or merge automatically: {p}")
    if git(root, "status", "--porcelain", "--", str(REGISTRY)):
        raise ValueError("Registry has uncommitted changes; stop rather than overwrite them.")
    for parent in (root / PROJECT.parent, root / APP.parent, root / REGISTRY.parent):
        if parent.resolve() != parent:
            raise ValueError(f"Overlay parent is a symlink/reparse redirect: {parent}")
    schema = read_json(root / "autopilot/ledger_schema.json")
    with (PACKAGE / MASTER).open(encoding="utf-8-sig", newline="") as f:
        rd = csv.DictReader(f)
        if rd.fieldnames != schema.get("columns"):
            raise ValueError("Local native ledger schema differs from package. Reconcile against local harness first.")
        rows = list(rd)
    for row in rows:
        for col, values in schema.get("value_sets", {}).items():
            if col in row and row[col] not in values:
                raise ValueError(f"Illegal native value {col}: {row[col]}")
    fragment = read_json(PACKAGE / "INSTALL/MAILER_APP_REGISTRATION.json")
    registry = read_json(root / REGISTRY)
    if not isinstance(registry.get("apps"), dict):
        raise ValueError("Unknown registry shape; reconcile rather than guess.")
    apps = registry["apps"]
    if "mailer" in apps:
        raise ValueError("Existing Mailer registration; do not overwrite.")
    aliases = {str(x).casefold() for key, val in apps.items()
               for x in [key, *val.get("aliases", [])]}
    if aliases.intersection(x.casefold() for x in fragment["entry"]["aliases"]):
        raise ValueError("Mailer app alias conflicts with an existing app.")
    print(json.dumps({"repo": str(root), "branch": branch, "head": head,
                      "native_stories": len(rows), "write": a.apply,
                      "enableLocalOnly": a.enable_local, "paths": [str(PROJECT), str(APP), str(REGISTRY)]}, indent=2), flush=True)
    if not a.apply:
        print("Dry run OK; no files changed.")
        return 0
    original = (root / REGISTRY).read_bytes()
    created = []
    registry_written = False
    try:
        for p in (PROJECT, APP):
            created.append(root / p)
            shutil.copytree(PACKAGE / p, root / p)
        apps["mailer"] = fragment["entry"]
        registry_written = True
        write_json(root / REGISTRY, registry)
        if a.enable_local:
            approval = f"Owner approval: {a.approval_ref}; branch: {branch}; baseline: {head}; local fake/mock-only backend scope; no external authorization."
            with (root / GATES).open(encoding="utf-8-sig", newline="") as f:
                r = csv.DictReader(f)
                fields, gates = r.fieldnames, list(r)
            local = [g for g in gates if g["Gate ID"] == "LOCAL_ENTRY"]
            if len(local) != 1 or local[0]["Status"] != "Pending":
                raise ValueError("Unexpected LOCAL_ENTRY gate")
            local[0].update(Status="Approved", Owner=a.owner, Evidence=approval)
            with (root / GATES).open("w", encoding="utf-8", newline="") as f:
                w = csv.DictWriter(f, fieldnames=fields, lineterminator="\n")
                w.writeheader()
                w.writerows(gates)
            policy = read_json(root / POLICY)
            meta = read_json(root / METADATA)
            for sid in policy["story_ids"]:
                if meta[sid]["Entry Gate"] != "LOCAL_ENTRY" or meta[sid]["operatorOnly"]:
                    raise ValueError(f"Nonlocal story in local policy: {sid}")
                meta[sid]["executionApproved"] = True
            policy.update(enabled=True, authorization=approval)
            write_json(root / POLICY, policy)
            write_json(root / METADATA, meta)
        subprocess.run([sys.executable, "-B", "autopilot/run.py", "check", "--app", "mailer", "--deep"], cwd=root, check=True)
    except BaseException:
        # Restore only bytes and paths this new installation created, never reset git.
        if registry_written:
            (root / REGISTRY).write_bytes(original)
        for target in reversed(created):
            if target.exists():
                shutil.rmtree(target)
        raise
    print("Overlay registered. No jobs started, commits created, or remote/cloud operations performed.")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (OSError, ValueError, KeyError, TypeError, subprocess.CalledProcessError) as exc:
        print(f"Installation stopped: {exc}", file=sys.stderr)
        raise SystemExit(1)
