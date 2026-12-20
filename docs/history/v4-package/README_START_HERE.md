# Mailer Core V4 — Coefficiant native autopilot handoff
**2026-12-18 | One canonical ledger | Small-context task briefs | Local-first**

## 1. What to install
Extract this ZIP outside the target repository. It is an overlay, not a replacement for Coefficiant's autopilot runtime. It includes 247 native stories (119 V3 parent commitments) and 247 focused briefs, 116 local backend policy entries (114 have no dependency on external-owner work), and 131 held entries. The 147 fast-track children cover local core, operational and four-app pilot milestones; the remainder cover future SaaS/self-host/proprietary work. Status is held exclusively in `autopilot/projects/mailer/backlog/MASTER_ISSUES.csv`. Do not import any V3 CSV or standalone runner.

Proposed code root `services/mailer`; app discovery and integration require genuine source/owner evidence. Only Mailer-specific planning files plus an additive app-registry entry are installed. Initial implementation uses .NET 10, durable transactional persistence, portable queue/transport contracts, fake and mocked SES in local tests. Later real Amazon SES, Postal/Postfix/Haraka, then proprietary MTA are separate gated decisions.

Before installation: run `python -B INSTALL/validate_package.py` to check package membership, checksums and native task shape.

## 2. One-time bootstrap (PowerShell)
Hand `HERMES_START_PROMPT.md` to the existing Hermes operator, or run the commands below from the extracted package. Confirm the actual local repository root and explicitly approve a non-main/non-master working branch. Preserve any unrelated local edits. Replace the approval placeholders with actual owner identity/reference; no secrets. No credentials or live mail are needed.

```powershell
$Repo = 'C:\Projects\Coefficiant'
git -C $Repo status --short
git -C $Repo branch --show-current
git -C $Repo rev-parse HEAD
python INSTALL/install_mailer.py --repo $Repo
# Once the actual local branch and scope are approved:
python INSTALL/install_mailer.py --repo $Repo --apply --enable-local --owner '<actual approving owner>' --approval-ref '<actual approval reference>'
Set-Location $Repo
python autopilot/run.py check --app mailer --deep
```

The installer stops on a conflicting existing Mailer directory/registration, unknown ledger schema, dirty registry, invalid branch or native check failure; it does not overwrite existing project assets. It adds only the new Mailer directories and registry entry, marks LOCAL_ENTRY Approved when explicitly requested, and enables the 116-ID local backend policy. Without `--enable-local`, the install is inert. The default dry run writes nothing. Review and locally commit the exact overlay and additive registry change before scheduling; do not stage unrelated work. If installing without enablement, obtain owner approval and separately update only LOCAL_ENTRY, local policy enable/authorization and those 116 metadata executionApproved fields via the approved maintainer workflow; never rerun installer over an existing project.

## 3. Use the shared runtime
Configure the already existing, authorized Hermes launcher to use app `mailer`, queue `backend`, same repository and canonical `autopilot/.state`. Do not create another scheduler if the repository has one. The actual local job/queue configuration must be checked by the operator; the package does not modify Hermes cron, shared runner, queue config, or existing jobs. Keep the native 1-active-claim behavior; independent review is a separately admitted task. Anticipate no-work ticks when blocked. The launcher should use the returned actual story/claim/owner instead of a guessed story or duplicate claim.

```powershell
python autopilot/run.py admit --app mailer --queue backend --owner '<actual session identity>'
# On shouldRun=true use the receipt; never hard-code this example story:
python autopilot/run.py prompt --app mailer --story MLR-0001
```

Follow HERMES_START_PROMPT.md and the native repo rules for exact scope, evidence, local commit, submission, independent review and retry. User does not need to decide each local story; native dependencies and a different reviewer control progress. Stop at real account, DNS, application, customer or infrastructure approval boundaries. No automatic live email or production migration.

## 4. Read only what is needed
- Existing repo's root and autopilot AGENTS, this Mailer project's AGENTS, admitted story brief, relevant predecessor code/tests and named contracts.
- `backlog/Task_Index.csv`: status-free lookup by story/parent, planned file paths, tests, timebox, owner gate.
- `backlog/Parent_Coverage.csv`: preserves original V3 acceptance, maps every parent; not an execution ledger.
- `Agents.csv`: roles for Hermes model assignment, not scheduler config.
- `backlog/FAST_TRACK_INDEX.json`: filter native master for fast-track; never edit a copy's status.
- `governance/stage_gates.csv`: explicit limits; held tasks are not in the default queue.
- `FORMAT_AUDIT.md`: verified format, limitations and fixture results.

## 5. Stop conditions
The package is a plan, not compiled or deployed software. It passed the native contract checker in an isolated fixture for the connected repository's main snapshot. A local check remains mandatory because the Windows checkout may differ. Full actual build, migrations, integration, reliability tests, AWS account approval, DNS authentication, delivery events and real app pilot testing come from completed task evidence, not this package audit. Do not represent fixture workflow checks as production testing.
