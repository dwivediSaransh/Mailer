# Mailer agent instructions

Follow the workspace [owner rules](../AGENTS.md) and the story's declared scope. Start with [the project map](README.md) and [the Hermes entry point](HERMES_MAILER_READ_FIRST.md). For delivery work, also read Coefficiant's [repository rules](../Coefficiant/AGENTS.md), [autopilot rules](../Coefficiant/autopilot/AGENTS.md), and Mailer's [external-root contract](autopilot/projects/mailer/docs/EXTERNAL_ROOT_EXECUTION.md).

## Repository boundaries

- Keep service source under services/mailer and the canonical planning ledger and runtime state under autopilot. The Coefficiant adapter delegates to the existing shared workflow. The existing Hermes schedule handles admission, so a scheduled session must consume its actual receipt without admitting again.
- The Mailer completion watchdog follows the shared backend observer and reports progress, failures, and recovery evidence through the existing Hermes scheduler. The delivery runner and independently admitted reviewer own workflow transitions. See the [Hermes runbook](docs/operations/hermes.md).
- Use the globally installed .NET SDK 11.0.101 for local builds and target net10.0. Keep changes on the approved local feature branch and preserve unrelated work.
- Use the existing Mailer checkout. Preserve source files and pending changes. Never create, remove, or prune worktrees, switch branches, stash, reset, or clean the checkout during a story.
- The approved backend lane uses fake or mocked delivery. Keep secrets, real recipients, customer content, and tokens out of source and logs. Changes to other apps, shared packages, remotes, or external systems require separate approval.

## Story delivery

1. Start only when the scheduler's receipt has shouldRun set to true. Use its exact story, mode, owner, claim, target root, and completion entry point. Independent review has its own admission.
2. Read the assigned brief, relevant predecessor evidence, and the named contracts. Compare the brief's exact paths with metadata and the worktree before declaring scope through the adapter. If another file is needed, stop for a scoped change. The runtime enforces repository and overlapping-claim boundaries. The agent and reviewer enforce the brief's exact file list.
3. Aim to finish the assigned implementation or independent review in one 15-minute slot. Use the brief's timebox when focused checks require longer. Run the matching focused test or the explicit checks for an evidence-only story. Verify applicable error and boundary behavior and record actual results.
4. Commit only the declared changes locally and include the story ID. Pass the exact HEAD revision to `submit --revision` with the original owner and claim IDs, verification results and limitations. The adapter checks the Git commit and records its revision with native evidence. An independently admitted reviewer verifies that exact commit before Done.
5. Use the adapter for story reads, scope, submission, blocks and review. The receipt supplies the story brief, exact scope and direct predecessor references. The shared Python workflow owns the CSV and runtime receipts. Preserve claim history through failures and record the actual blocker.

## Gates

The local backend policy covers local fake and mocked delivery. Real SES access, DNS, controlled sends, app changes, paid beta, self-hosted transport, the proprietary MTA, and the public portal require their own approvals. The selected self-hosted adapter must be independently accepted before an owner can approve SELFHOST_SELECTED_ADAPTER_ACCEPTED for parent 13.07. Later app work requires an approved source repository, branch and policy, and passing integration tests.
