"""Report Mailer backend progress using the shared Coefficiant watchdog."""
import argparse
import json
from pathlib import Path
import re
import sys
import time

ROOT = Path(__file__).resolve().parent.parent
HUB = ROOT.parent / "Coefficiant"
sys.path[:0] = [str(HUB / "autopilot"), str(HUB / ".hermes")]

from backend_completion_watch import epoch, known_end, observe_runner, prior_execution, record_observation
from execution_policy import load_policy
from local_backend import native_state
from mailer_external import config_and_root
from story_workflow import Workflow


def describe_recovery(report, policy, executions):
    """Qualify shared recovery observations against the Mailer policy."""
    continuation = policy["enabled"] and policy.get("allow_same_job_continuation") is True
    report["sameJobContinuationEnabled"] = continuation
    by_id = {run["id"]: run for run in executions}
    for item in report["stories"]:
        prior = by_id.get(item.get("priorExecution"))
        if prior:
            item["priorExecutionStatus"] = prior["status"]
            if re.search(r"\bHTTP 429\b", prior.get("error") or ""):
                item["priorExecutionFailure"] = "upstream rate limit"
        if item.get("recovery") == "next-native-tick-can-continue" and not continuation:
            item["recovery"] = "owner-approved-recovery-required"
            item["nextAction"] = "Use the native recovery protocol with explicit approval for this ended claim."
    return report


def record_next_actions(report, root, executions, live):
    """Give live owners one concrete checkpoint and report ended review reservations."""
    state = root / "autopilot/.state"
    path = state / "backend-completion-watch/mailer/prelude-latest.json"
    admission = json.loads(path.read_text()) if path.exists() else {}
    job_id = report["job"]["id"]
    execution_id = admission.get("executionId")
    admitted = admission.get("jobId") == job_id and admission.get("shouldRun") is True
    cutoff = time.time() - 180
    for run in executions:
        started = epoch(run.get("started_at"))
        if (run["id"] in live and started is not None and started <= cutoff
                and (not admitted or run["id"] != execution_id)):
            report["alerts"].append("Live runner has no matching story admission. Inspect its native run before continuing.")
            break
    for item in report["stories"]:
        mode = admission.get("mode")
        if (execution_id in live and admission.get("story") == item["story"]
                and admitted):
            if mode == "independent_review" and item["status"] == "Done Candidate":
                action = "Verify the admitted revision, then record review or request-changes with actual results."
            elif item["status"] == "In Progress" and not item.get("scope"):
                action = "Declare the exact brief scope before editing."
            elif item["status"] == "In Progress":
                action = "Finish the next unchecked acceptance criterion, run focused checks, commit scoped files and submit."
            else:
                continue
            item["liveCheckpoint"] = {"executionId": execution_id, "mode": mode, "nextAction": action}
        elif item["status"] == "Done Candidate" and item.get("reviewOwner") and not live:
            receipt = state / "mailer" / (item["story"] + ".review-admission.json")
            marker = receipt.with_name(item["story"] + ".review-continuation-admission.json")
            if not receipt.is_file():
                continue
            reserved = json.loads(receipt.read_text())
            attempted = json.loads(marker.read_text()) if marker.exists() else {}
            if (attempted.get("fingerprint") == reserved.get("fingerprint")
                    and reserved.get("fingerprint")):
                item["nextAction"] = "Review continuation already used. Inspect the ended native receipt for scoped recovery."
            else:
                prior = prior_execution(job_id, item["reviewOwner"], receipt.stat().st_mtime, executions)
                if known_end(prior) and report["sameJobContinuationEnabled"]:
                    item["nextAction"] = "Next native runner tick can continue the original independent review once."


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true",
                        help="Print an observation without writing the watchdog snapshot.")
    args = parser.parse_args()
    registration, root = config_and_root()
    job_id = registration.get("runnerId")
    if root != ROOT or not isinstance(job_id, str) or not re.fullmatch(r"[a-zA-Z0-9_-]{4,80}", job_id):
        raise ValueError("Invalid Mailer watchdog runner binding")

    job, executions, owner_live = native_state(job_id)
    if job and (job.get("id") != job_id or job.get("no_agent") or
                Path(job.get("workdir") or "").resolve() != root):
        raise ValueError("Native Mailer runner registration does not match the target repository")
    live = {run["id"] for run in executions if run["status"] in ("claimed", "running")
            and owner_live(run["id"], job_id)}
    entry = {"app": "mailer", "lane": "backend", "runnerId": job_id, "enabled": registration["enabled"]}
    report = observe_runner(root, entry, job, executions, live)
    policy = load_policy(Workflow(root, "mailer"), "backend")
    describe_recovery(report, policy, executions)
    record_next_actions(report, root, executions, live)
    result = json.dumps(report, indent=2) if args.check else record_observation(root, "mailer", report)
    if result:
        print(result)


if __name__ == "__main__":
    main()
