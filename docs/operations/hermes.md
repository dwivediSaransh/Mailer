# Local Hermes operations

Mailer uses the existing Hermes job 35d1315f4df3 and Coefficiant's shared native workflow. The Mailer job runs with C:\Projects\Mailer as its working directory. Its Hermes launcher delegates to C:\Projects\Coefficiant\.hermes\mailer_story.py. The Coefficiant registration and CLI adapter are C:\Projects\Coefficiant\autopilot\mailer_external.json and C:\Projects\Coefficiant\autopilot\mailer_external.py.

Both jobs follow the [Coefficiant autopilot instructions](../../../Coefficiant/autopilot/AGENTS.md) and run on the existing Hermes scheduler.

The delivery job pins Nous Portal's free `upstage/solar-mini-4-5:free` model with low reasoning effort. The pin keeps the job independent of the profile's default model and fallback chain. Nous Portal still applies free-tier rate limits. Confirm the model is still listed as free before changing its selection.

The lowest-priced promotion verified on 19 December 2026 was `upstage/solar-mini-4-5` at $0.03 per million input tokens and $0.12 per million output tokens. Use a dedicated capped Portal key for any unattended paid routing. Hermes applies automatic cron fallback to unpinned jobs through their owning profile, so a job-specific fallback requires isolation from the shared default profile. The saved NVIDIA NIM route passed a synthetic tool call. Keep confidential material and personal data out of NVIDIA's hosted trial.

| Job | Native ID | Schedule and responsibility |
| --- | --- | --- |
| Mailer - Local Backend Runner | 35d1315f4df3 | Every 15 minutes, on the quarter hour. Admits one implementation, continuation, or independent review. |
| Mailer - Backend Completion Watchdog | 68f536a91b9e | Every three minutes at minutes 2, 5, 8, and so on. Observes the live delivery runner with no coding model. |

## Shared local integration-test PostgreSQL

The runner must never create Docker containers or volumes during a story or review.
Use the pre-provisioned, loopback-only container **mailer-test-postgres-shared** (postgres:16-alpine)
and its single named volume **mailer-test-postgres-shared-data**. The fixture verifies the
ownership label, starts the same container if stopped, creates a distinct
mailer_test_<guid> database for each fixture, then drops only that database.
Do not pass a live or application database connection as MAILER_POSTGRES_TEST_CONNECTION.
If the shared container is absent or its database limit is reached, report a blocker;
do not provision a replacement, start another database server, or prune storage.
The 32-database safety limit prevents uncontrolled growth after interrupted runs.
Local service credentials are generated on the device, not tracked in source.

## Verify the setup

~~~powershell
git branch --show-current
dotnet --list-sdks
python -B C:/Projects/Coefficiant/autopilot/mailer_external.py check --deep
hermes gateway status
hermes cron list
~~~

Use the [native project](../../autopilot/projects/mailer/) for the [master backlog](../../autopilot/projects/mailer/backlog/MASTER_ISSUES.csv), [backend policy](../../autopilot/projects/mailer/automation/BACKEND_EXECUTION.json), and [gate register](../../autopilot/projects/mailer/governance/stage_gates.csv). Live receipts are kept in the ignored autopilot/.state directory.

## Find Mailer in Desktop

Under **Chats**, expand **Hermes · This device** and look for **Mailer**. The project points to C:\Projects\Mailer. The project chat count covers conversations grouped there.

Under **Routines**, open **Mailer - Local Backend Runner**, then choose **View** on an agent run in **Run history**. The routine keeps results in Runs. A tick that admits no work can have a history row without a transcript. The script-only watchdog records observations without creating agent chats.

Open **Mailer - Backend Completion Watchdog** separately under **Routines** for its run status. A successful script-only run can have no **View** button. Its latest observation is in [the local watchdog report](../../autopilot/.state/backend-completion-watch/mailer/latest.json).

~~~powershell
hermes project show mailer
hermes cron runs 35d1315f4df3
~~~

## Operate the existing job

Use the scheduler's actual receipt and the [root workflow rules](../../AGENTS.md). Each tick assigns one role and targets 15 minutes. Implementation submits a candidate, and a separate later tick checks the exact commit. A silent tick can mean a prior claim is still active. Check the ledger before treating a successful scheduler tick as story completion. Wait for independent acceptance before starting dependent stories.

The admission receipt supplies the brief, exact file scope and direct predecessors. Use `mailer_external.py --compact show --story <id>` for more detail. Use the same adapter with `--compact` for scope, submission, blockers and review so the shared Python workflow writes the ledger and evidence without returning the full historical row.

Run each story in the existing checkout. The adapter stops admission and completion if an extra worktree or tracked service deletion appears. It checks the exact declared scope, requires a story-ID HEAD commit limited to scoped additions or modifications, and records the revision with the submitted evidence. The independent reviewer checks that revision. Delivery instructions prohibit destructive Git operations and source deletion.

Preserve the original owner and claim if an invocation ends early. The policy enables Coefficiant's bounded same-job continuation. The builtin prelude matches a terminal Hermes execution receipt before reusing the original implementation or independent review identity. An unexplained exit, changed candidate, or exhausted continuation requires scoped recovery through the native workflow. Keep the current gate and job records when investigating failures.

The Mailer adapters put the installed Git for Windows at `C:\Program Files\Git\cmd\git.exe` first in their process PATH. The delivery prompt uses that same executable for agent shell commands.

## Inspect the watchdog

The native script mailer_backend_completion_watchdog.py forwards to the [Mailer watchdog adapter](../../.hermes/backend_watchdog.py). The adapter reads the existing runner registration and Hermes execution receipts, then uses Coefficiant's shared backend completion observer. Reports cover runner health, tracked source loss, active or stalled scope, readiness for independent review, and evidence for owner recovery.

Hermes keeps changed reports local and suppresses identical observations. Read the latest report at autopilot/.state/backend-completion-watch/mailer/latest.json. For a matched live execution the report includes its next action, which the runner checks at tool boundaries. A runner still active after three minutes without a matching admission is flagged for inspection. The adapter's `--check` option prints a current observation without writing the snapshot when run in the initialized Hermes Python environment. The watchdog leaves admission, recovery, and review decisions with their native owners. To take the watchdog offline for maintenance, use `hermes cron pause 68f536a91b9e`.

For a fresh installation or gateway diagnostic, the corrected activation package is kept locally under artifacts/bootstrap/external-activation. It contains the original setup instructions, diagnostic script, and manifest. Use the live adapter audit for this working copy and consult the archive only when investigating setup or planning a fresh approved installation.
