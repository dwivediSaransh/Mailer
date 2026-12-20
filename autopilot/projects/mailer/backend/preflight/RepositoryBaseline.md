# MLR-0001 — Approved branch and tool preflight

Recorded: 2026-12-19 13:26 IST (07:56 UTC) during the scheduled MLR-0001 run.

## 1. Story, claim and scope

- Story: MLR-0001 — Record approved branch and tool preflight
- Parent V3: 00.05 (1/1); Priority: P0; Wave: W0; Role: A00; Layer: Planning
- Scheduler receipt: `shouldRun=true`, `mode=implementation`, `app=mailer`, target root `C:\Projects\Mailer`
- Owner / claim: `hermes:35d1315f4df3:3f07b134b80a46219ef6e6e38ab9fa1c` / `f30375ec4d72480eb38f5a49389b8924`
- Hard dependencies: none. Gate: `LOCAL_ENTRY` (local fake/mock only).
- Exact scope: `autopilot/projects/mailer/backend/preflight/RepositoryBaseline.md` — the only path changed by this story.
- Scope was declared through the adapter before writing: `scope --story MLR-0001 --owner ... --claim-id ... --files autopilot/projects/mailer/backend/preflight/RepositoryBaseline.md` exited 0 and the claim now records that file in `files`.

## 2. Repository baseline

- Absolute target path: `C:\Projects\Mailer\autopilot\projects\mailer\backend\preflight\RepositoryBaseline.md`
- Git root (`git rev-parse --show-toplevel`): `C:/Projects/Mailer`
- Git directory (`git rev-parse --git-dir`): `.git` (`C:/Projects/Mailer/.git`)
- Intended/current branch (`git rev-parse --abbrev-ref HEAD`): `feature/mailer-core`
- HEAD (`git rev-parse HEAD`): `95f6d7dedf363942394c6d6bebb0747ee26c709d`
- HEAD commit: `2026-12-19 13:22:39 +0530` — `Authorize second MLR-0001 ended claim handoff`
- Worktrees (`git worktree list`): exactly one — `C:/Projects/Mailer 95f6d7d [feature/mailer-core]`
- Authorization baseline: `2af5199b804b492a51582c30f41bedbd14fdc6b8`; it is an ancestor of HEAD (`git merge-base --is-ancestor` exit 0). Three commits lie between it and HEAD: `beca2d7`, `dc091b2`, `95f6d7d` (the MLR-0001 handoff authorizations recorded in `autopilot/projects/mailer/automation/BACKEND_EXECUTION.json`).
- Approved branch: `feature/mailer-core`, the branch named in the execution authorization and the current HEAD branch.
- Remote (inspection only; no fetch/push/remote change): `origin https://github.com/dwivediSaransh/Mailer.git` (fetch and push).
- Independence: Mailer is its own Git root and is not nested inside the Coefficiant checkout. `C:/Projects/Mailer` and `C:/Projects/Coefficiant` are sibling roots; this repository owns its planning ledger under `autopilot/projects/mailer/`.

## 3. External adapter registration

- Adapter / completion entry point: `C:\Projects\Coefficiant\autopilot\mailer_external.py` (thin adapter delegating to the existing shared workflow).
- `python -B C:/Projects/Coefficiant/autopilot/mailer_external.py check --deep` → exit 0:
  - `valid: true`, `score: 8/8`, `stories: 247`, `policyEnabled: true`, `registrationEnabled: true`, `runnerId: 35d1315f4df3`
  - pillars: `1_identity`, `2_readme`, `3_instructions`, `4_docs`, `5_master_csv`, `6_epic_sheets`, `7_agent_ops`, `8_dependency_dag` — all `PASSED`.
- No registration, policy, scheduler, claim or ledger change was made by this run; the adapter was invoked for its read-only deep check and the story's scope/submission actions.

## 4. Working tree and tracked deletion inventory

Status at run start (`git status --porcelain=v1`): **dirty** (pre-existing), with no staged entries.

- Staged changes: none (`git diff --cached --name-only` is empty).
- Modified (7): `.gitignore`, `MAILER_EXTERNAL_EXECUTION.md`, `apps/mailer/AGENTS.md`, `apps/mailer/HERMES_INSTRUCTIONS.md`, `autopilot/projects/mailer/AGENTS.md`, `autopilot/projects/mailer/README.md`, `autopilot/projects/mailer/backlog/MASTER_ISSUES.csv`.
- Tracked deletions (8, all pre-existing before this run and left untouched/unstaged):

| Path | Status | HEAD blob SHA-1 | HEAD size (bytes) |
|---|---|---|---|
| `FORMAT_AUDIT.md` | D | `9361b3df803f9014ce720cec888faf9bc2d2969d` | 5114 |
| `HERMES_START_PROMPT.md` | D | `ad2f66d52c775615203d69112fa62e71f4c1bff6` | 4879 |
| `INSTALL/MAILER_APP_REGISTRATION.json` | D | `35f0b9afce7303397b26a3f7674ef0df64f508ca` | 1151 |
| `INSTALL/install_mailer.py` | D | `35c37886ef337d995c9f8f973478fd6ddc4dfa11` | 6984 |
| `INSTALL/validate_package.py` | D | `3d47715b7572d5237b6db3a1871adb5d47f5a0e7` | 3783 |
| `README_START_HERE.md` | D | `b51d2cd7c825ee72a9857c9473b3afcc3d29f973` | 5570 |
| `SHA256SUMS.json` | D | `652ee991f646e7a54677b4e550f60f00b3494276` | 36196 |
| `VALIDATION_RESULTS.txt` | D | `adcb2bbce4b5063023bc500873eacac3cf3fad69` | 2478 |

- Untracked (5): `.hermes/`, `AGENTS.md`, `HERMES_MAILER_READ_FIRST.md`, `README.md`, `docs/`.
- None of the above were staged, restored, committed or removed by this story. The only new/changed path is this artifact.

## 5. Toolchain (actual command output)

- .NET SDK: `11.0.101 [C:\Program Files\dotnet\sdk]` (`dotnet --list-sdks`; target `net10.0` per Mailer rules).
- Node: `v24.14.0` (`node --version`).
- Docker: `Docker version 29.9.2, build a82e528` (`docker --version`).
- Python: `3.14.3` (`python3 --version`) and `3.11.15` (`python --version`). The workflow was invoked with `python -B` (3.11.15); `python3` is 3.14.3.

## 6. Path scope and credential handling

- Authorized roots from `BACKEND_EXECUTION.json`: `services/mailer/` and `autopilot/projects/mailer/backend/`.
- `services/mailer/` does not exist in this checkout. `CORE_CONTRACT.md` describes it as a proposed .NET 10 modular monolith/worker, not a deployed solution. No .NET projects/solution exist at the repository root, so no build or test was possible or attempted in this planning story.
- `autopilot/projects/mailer/backend/preflight/RepositoryBaseline.md` is created inside the authorized `autopilot/projects/mailer/backend/` root (parent directories created by the writer).
- Planning ledger: `autopilot/projects/mailer/backlog/MASTER_ISSUES.csv` exists and is tracked; planning state remains under Mailer's `autopilot`. The shared workflow owns ledger updates; this run did not edit the ledger or CSV directly.
- `apps/mailer/` contains only `AGENTS.md`, `HERMES_INSTRUCTIONS.md`, `README.md` (future portal; no application source in this checkout).
- All artifact, source and ledger paths resolve inside `C:\Projects\Mailer`. The only external process used is the authorized read-only adapter `C:\Projects\Coefficiant\autopilot\mailer_external.py`; no source, ledger or credential file outside Mailer was read or written.
- Credential stores: none read, opened, copied or searched. No secrets, tokens, real recipients, customer content or production data were accessed. Commands were limited to Git metadata, tool versions and repository text.

## 7. Verification commands and results

1. `git diff --check` (before and after writing this artifact) → exit 0. Output contained only LF→CRLF normalization warnings for the seven pre-existing modified files; no whitespace errors.
2. `python -B C:/Projects/Coefficiant/autopilot/mailer_external.py check --deep` → exit 0; `valid: true`, `score: 8/8`, all pillars `PASSED`.
3. `python -B C:/Projects/Coefficiant/autopilot/mailer_external.py scope --story MLR-0001 --owner hermes:35d1315f4df3:3f07b134b80a46219ef6e6e38ab9fa1c --claim-id f30375ec4d72480eb38f5a49389b8924 --files autopilot/projects/mailer/backend/preflight/RepositoryBaseline.md` → exit 0; story/owner/claim accepted and the artifact recorded in the claim's `files`.
4. `git rev-parse --show-toplevel`, `git rev-parse --abbrev-ref HEAD`, `git rev-parse HEAD`, `git worktree list`, `git merge-base --is-ancestor 2af5199b804b492a51582c30f41bedbd14fdc6b8 HEAD` → outputs in section 2 (ancestor exit 0).
5. `git ls-files --deleted | wc -l` → `8`; `git diff --cached --name-only | wc -l` → `0`; `git status --porcelain=v1` → the 20 entries listed in section 4 (7 M, 8 D, 5 untracked).
6. `dotnet --list-sdks`, `node --version`, `docker --version`, `python3 --version`, `python --version` → outputs in section 5.
7. `git diff --check` after writing this artifact → exit 0 (re-verified before staging).

## 8. Decision and known gaps

- Decision: local preflight is complete for this planning story. The independent Mailer root, approved `feature/mailer-core` branch, and registered Coefficiant external adapter are confirmed; the tracked deletion inventory and tool versions are recorded above.
- Known gaps: local fixture evidence only; real SES, DNS, live app change, controlled sends and real delivery are outside this task. `services/mailer/` and all .NET projects are absent, so no build, test or runtime verification was performed or can be claimed for backend implementation. No remote/push, worktree, branch, stash, reset or clean operations were performed. Existing dirty work and all pre-existing deletions were preserved.
- No placeholder approval is used; independent reviewer verification of this exact commit is required.

## 9. Evidence references

- Brief: `autopilot/projects/mailer/agent-packages/backend/mlr-0001.md`, SHA-256 `7075ad77f7b236bf3f197f0c990e31c42fee71cf7b7b3565fee612de1681601b`.
- Execution authorization: `autopilot/projects/mailer/automation/BACKEND_EXECUTION.json`, SHA-256 `1643df781cff2fe02fd4b0738fb87413548df86aafaf28471fde2f09303ba118`.
- Contracts: `autopilot/projects/mailer/docs/CORE_CONTRACT.md` and `autopilot/projects/mailer/docs/EXTERNAL_ROOT_EXECUTION.md` (read-only).
- Baseline HEAD: `95f6d7dedf363942394c6d6bebb0747ee26c709d` on `feature/mailer-core`.
- Artifact commit: the scoped submission revision recorded by `mailer_external.py submit` (the commit containing this file and nothing else in the story's scope).
