# Mailer agent instructions

Follow the workspace [owner rules](../AGENTS.md) and the story's declared scope. Start with [the project map](README.md) and [the Hermes entry point](HERMES_MAILER_READ_FIRST.md). For delivery work, also read Coefficiant's [repository rules](../Coefficiant/AGENTS.md), [autopilot rules](../Coefficiant/autopilot/AGENTS.md), and Mailer's [external-root contract](autopilot/projects/mailer/docs/EXTERNAL_ROOT_EXECUTION.md).

## Repository boundaries

- Keep service source under services/mailer and the canonical planning ledger and runtime state under autopilot. The Coefficiant adapter delegates to the existing shared workflow. The existing Gemini Mailer scheduler runs the local backend lane. Use the adapter path in the scheduler prompt and get exactly one role-bound receipt. If the scheduler supplied a receipt, use it directly.
- The Gemini scheduler owns local delivery and dispatches separate implementation and independent review conversations. The native workflow owns state transitions. Use its observer for progress and recovery evidence.
- Use the globally installed .NET SDK 11.0.101 for local builds and target net10.0. Keep changes on the approved local feature branch and preserve unrelated work.
- Use the existing Mailer checkout. Preserve source files and pending changes. Never create, remove, or prune worktrees, switch branches, stash, reset, or clean the checkout during a story.
- The approved backend lane uses fake or mocked delivery. Keep secrets, real recipients, customer content, and tokens out of source and logs. Changes to other apps, shared packages, remotes, or external systems require separate approval.

## Story delivery

1. Start only when the scheduler's receipt has shouldRun set to true. Use its exact story, mode, owner, claim, target root, and completion entry point. Independent review has its own admission.
2. Read the assigned brief, relevant predecessor evidence, and the named contracts. Compare the brief's exact paths with metadata and the worktree before declaring scope through the adapter. If another file is needed, stop for a scoped change. The runtime enforces repository and overlapping-claim boundaries. The agent and reviewer enforce the brief's exact file list.
3. Aim to finish the assigned implementation or independent review in one 15-minute slot. Use the brief's timebox when focused checks require longer. Run the matching focused test or the explicit checks for an evidence-only story. Verify applicable error and boundary behavior and record actual results.
4. Commit only the declared changes locally and include the story ID. Pass the exact HEAD revision to `submit --revision` with the original owner and claim IDs, verification results and limitations. The adapter checks the Git commit and records its revision with native evidence. An independently admitted reviewer verifies that exact commit before Done.
5. Use the adapter for story reads, scope, submission, blocks and review. The receipt supplies the story brief, exact scope and direct predecessor references. The shared Python workflow owns the CSV and runtime receipts. Preserve claim history through failures and record the actual blocker.

## Continuous Gemini delivery

- The existing 15-minute scheduler aims for six independently reviewed completions per run. Finish the role from the receipt and return control to the scheduler. The scheduler dispatches all independent reviews and can start the next eligible story in the same batch. As implementer, submit the candidate and leave review dispatch and admission to the scheduler. If the batch exits after a submission, the next scheduler tick handles that candidate. Leave held stories for their named owner or prerequisite.
- Implementation runs the brief's focused positive and negative checks and relevant regressions, fixes in-scope failures, then runs the scoped staged secret scan and diff check. If Gitleaks is absent from PATH on this workstation, the installed default scanner is `C:/Users/DELL/.cache/coefficiant/gitleaks/8.30.1/gitleaks.exe`. Run the staged scan from the Mailer root with redaction. Report actual test counts and the exact submitted commit. Mailer tests use synthetic data, the fake transport and the existing isolated PostgreSQL fixture when the brief requires it.
- Independent review uses a different native conversation owner. Verify the admitted commit and test evidence, exercise the relevant behavior, and record review or request-changes on that revision. For changes requested, specify the failing check, file, and expected behavior. The original implementer resumes that claim through the adapter, fixes in-scope findings and submits a new revision for a fresh independent review.
- Record any genuine scope, dependency, provider evidence or owner gate once with the exact action or decision needed. Leave historical claims and reviews intact. Keep working through other eligible stories via the scheduler. Owner-authorized local stories enter through the backend policy and exact story brief. Only the project owner or their explicitly authorized queue operator records approvals in the planning metadata. The queue operator enrolls approved local story IDs in the backend policy. Use the native readiness, scope and review checks for every story.

## Gates

The local backend policy covers local fake and mocked delivery. Real SES access, DNS, controlled sends, app changes, paid beta, self-hosted transport, the proprietary MTA, and the public portal require their own approvals. The selected self-hosted adapter must be independently accepted before an owner can approve SELFHOST_SELECTED_ADAPTER_ACCEPTED for parent 13.07. Later app work requires an approved source repository, branch and policy, and passing integration tests.
