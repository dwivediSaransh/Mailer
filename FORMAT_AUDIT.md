# Format and execution audit — Mailer Core V4
**As of 2026-12-18**

## Source of truth
Read-only inspection of connected private GitHub repository `dwivediSaransh/Coefficiant`, branch `main`, observed ref `818b33ebc7ace17db837353cbb0f020b3a62f8ea`. The actual Windows local checkout was not mounted. The attached V3 fast-track CSV matched the available V3 artifact byte for byte. Reviewed native `autopilot/AGENTS.md`, README, APP_TEMPLATE, AGENT_RUNTIME, ledger_schema.json, apps.json, run.py, story_workflow.py, execution_policy.py, agent_runtime.py, csv_ledger_utils.py, project_paths.py, sample mission/briefs, and representative native debt-free/content-operations layouts. Local branch may differ; installer and owner must revalidate against it.

## Reconciliation
| V3 issue | V4 native resolution |
|---|---|
| 26-column StoryId backlog, nonnative status convention | Exact 17 columns, Story ID, accepted status vocabulary, strict UTF-8 CSV |
| 119 parents and 357 generic implement/verify/review entries | 247 bounded native development or operator stories; independent review handled by runtime, not a second ledger |
| Fast-track/local copies could diverge | One MASTER_ISSUES.csv; fast-track/task/parent indexes contain no mutable status |
| Separate state machine and evidence helper | No copied runner; native run.py admit/scope/submit/review and shared canonical state |
| Missing native project and package layout | Canonical project directory, registry fragment, app README/instructions, native single-master epic manifest, exact linked Markdown package per story |
| Broad writing rights and global prompts | File-specific paths, focused test, named predecessor and max brief size under 3.3 KB; explicit native backend policy restricted to Mailer roots |
| Production approval possible to confuse with local testing | Disabled-by-default local policy, explicit LOCAL_ENTRY approval, separate held gates for real accounts, DNS, live delivery, app rollout, and later SaaS/self-host |
| Competing Postal versus SMTP route candidates | Separate gates; selected adapter acceptance gate requires real Done evidence of chosen candidate, never mark unchosen one Done merely to satisfy an AND dependency |

## Counts
- 119 V3 parent stories, all mapped in Parent_Coverage.csv.
- 247 native child stories, 247 Markdown briefs, 147 fast-track children (W0–W3b pilots); 116 local-policy candidates, 131 held. Of the 116, 114 have no held predecessor; two retention tasks depend on actual discovery evidence.
- 90 DAG waves across the full 247-story scope; these are dependency depth, not calendar sprints. The native runtime admits one active implementation per app; reviewers are independent. No parallel same-app guarantee.
- Native check: 8/8 pillars, 0 cycles, 0 missing/self dependencies, 100% brief coverage. Largest brief 3,272 bytes.
- Timeboxes are designed 30/60/90 minutes, not measured delivery duration. The 116 local tasks total 151.5 estimated timebox hours (excluding reviews, retries and integration waits); actual engine milestone may finish sooner as subsequent operational work proceeds. Do not promise a calendar date or run many conflicting agents simultaneously.

## Example: prior SES story 03.04
| Child | Assignment |
|---|---|
| MLR-0075 | Add SES SDK dependency inside adapter |
| MLR-0076 | Map canonical MIME to SES v2 request |
| MLR-0077 | Classify SES explicit failures and uncertainty |
| MLR-0078 | Implement AWS SES SDK client wrapper |
| MLR-0079 | Implement SES adapter with nonretry submit seam |
| MLR-0080 | Wire adapter factories behind local/approved nonlocal guard |

Each stands as a claimable story with exact source/test paths; its successor cannot start until the required predecessor is independently Done. Future adapters use the same neutral contract. Local provider calls are fake/mock only, not production SES.

## Scope and caveats
- Contract audit used the native code in an isolated fixture, not the actual local Windows checkout or actual scheduled Hermes job.
- Synthetic git workflow test covered install dry-run, disabled admission, local-only approved activation, initial claim, exact scope, candidate submission, independent reviewer admission, matching-commit acceptance and next story admission. The test commit is a fixture, not source or app acceptance.
- Exact file paths in story briefs are reviewer/agent constraints; native policy mechanically restricts allowed roots and claim conflicts but does not enforce every per-story plannedFiles list. Stop and get scope split/review if a new file is needed.
- Native app registry registration does not itself schedule any job. Operator must approve branch and existing launcher app/queue selection; no scheduler change, source implementation, AWS provisioning, send, DNS change, app integration or deployment was performed.
- Proposed .NET 10, repo paths, SDK/toolchain and contracts are design choices; verify actual repo/runtime versions and reusable core before coding. Domain ownership/current integration entry points are not assumed for Vision Scan, Scapier, Coefficiant or GenZ.blog.
