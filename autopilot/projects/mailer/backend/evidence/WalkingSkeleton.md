# Local walking-skeleton smoke (MLR-0031)

## Scope

- `services/mailer/scripts/walking-skeleton.ps1` (new) — local smoke that drives the fake and mocked SES seams through the existing `Mailer.Tests` harness and observes the shared contract from actual TRX results.
- `autopilot/projects/mailer/backend/evidence/WalkingSkeleton.md` (this file).
- Gate: `LOCAL_ENTRY`. Local fake/mock only. Hard dependency MLR-0030 is independently accepted Done at commit `f78f800fd3ee9ebda4ac087b137a185617438460`.
- This story changes no application code, no ledger, no views, claims or receipts; the shared Python workflow owns those.

## What the smoke does

1. Preflight: `dotnet` SDK equals `services/mailer/global.json` (11.0.101), the solution and test project exist, and the test project is part of the solution.
2. Builds `Mailer.sln` (net10.0, warnings-as-errors).
3. Runs `FakeHandOffTests` and `MockSesSeamTests` through the existing test project with a TRX logger per seam.
4. Parses both TRX files and requires: a non-empty test set, every executed test `Passed`, and six contract invariants observed by name on both seams:
   - deterministic receipt for an identical envelope;
   - refusal before handoff/capture for invalid, expired, canceled, non-fixture-address or already-handled envelopes;
   - in-memory seam with no network client (and the SES seam with no AWS SDK reference).
5. Prints exact commands, per-test outcomes, the observed contract and explicit non-claims.

It never starts Docker, opens a socket, resolves DNS, contacts SES, or claims durability or inbox delivery. Result and log files go under `%TEMP%`/scratch, never into the repository.

Exit codes: `0` pass; `1` preflight/configuration error; `2` restore/build failure; `3` a seam suite failed or a filter matched no tests; `4` a contract invariant was not observed.

## Environment

- Windows PowerShell 5.1, .NET SDK 11.0.101 (`global.json`, `rollForward: latestPatch`), projects target `net10.0`.
- NuGet package cache populated; no Docker, network provider, credentials or real recipient required.
- PowerShell 7 and non-Windows shells are untested.

## Commands and actual results

Acceptance run (positive):

```text
cd C:\Projects\Mailer\services\mailer
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\walking-skeleton.ps1 `
  -LogPath C:\Users\DELL\AppData\Local\hermes\cache\scratch\mlr0031-walking-skeleton.log
```

Result: exit `0`. Actual log lines:

```text
[INFO] dotnet: 11.0.101
[INFO] == build solution ==
[INFO] COMMAND: dotnet build C:\Projects\Mailer\services\mailer\Mailer.sln --nologo -v minimal
Build succeeded.
    0 Warning(s)
    0 Error(s)
[INFO] EXIT: 0
[INFO] PASS build succeeded
[INFO] == test fake seam ==
[INFO] COMMAND: dotnet test ...\Mailer.Tests.csproj --no-build --nologo --filter FullyQualifiedName~FakeHandOffTests --logger trx;LogFileName=fake-seam.trx --results-directory ...\fake
Passed!  - Failed:     0, Passed:     8, Skipped:     0, Total:     8, Duration: 69 ms - Mailer.Tests.dll (net10.0)
[INFO] EXIT: 0
[INFO] == test mocked SES seam ==
[INFO] COMMAND: dotnet test ...\Mailer.Tests.csproj --no-build --nologo --filter FullyQualifiedName~MockSesSeamTests --logger trx;LogFileName=ses-seam.trx --results-directory ...\ses
Passed!  - Failed:     0, Passed:     6, Skipped:     0, Total:     6, Duration: 87 ms - Mailer.Tests.dll (net10.0)
[INFO] EXIT: 0
[INFO]   observed [fake] Mailer.Tests.FakeHandOffTests.Accepted_synthetic_envelope_returns_deterministic_receipt
[INFO]   observed [ses] Mailer.Tests.MockSesSeamTests.Receipt_is_deterministic_for_an_identical_envelope_and_differs_for_a_distinct_attempt
[INFO]   observed [fake] Mailer.Tests.FakeHandOffTests.Invalid_envelope_is_rejected_before_any_record
[INFO]   observed [ses] Mailer.Tests.MockSesSeamTests.Cancellation_before_submission_does_not_capture
[INFO]   observed [fake] Mailer.Tests.FakeHandOffTests.Handoff_is_in_memory_and_holds_no_network_client
[INFO]   observed [ses] Mailer.Tests.MockSesSeamTests.Mock_seam_holds_no_network_client_and_no_aws_sdk
[INFO]   seam: Mailer.Transport.Fake    tests=8 passed=8
[INFO]   seam: Mailer.Transport.Ses     tests=6 passed=6
[INFO] PASS walking skeleton: both seams ran fully green and the shared contract was observed.
```

Full-suite check on the same tree (no app code changed by this story):

```text
dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --no-build --nologo
  Passed!  - Failed: 0, Passed: 125, Skipped: 0, Total: 125, Duration: 1 s
```

Exit `0`.

Boundary/negative runs (fail-closed behavior):

```text
powershell -File .\scripts\walking-skeleton.ps1 -FakeFilter 'FullyQualifiedName~NoSuchSeamTests' -LogPath ...\scratch\mlr0031-negative-filter.log
  [ERROR] A seam filter matched no tests; refusing to report a pass.
  [INFO] GATE FAILED (exit 3)
  exit 3

powershell -File .\scripts\walking-skeleton.ps1 -ServicesRoot C:\Projects\Mailer\does-not-exist -LogPath ...\scratch\mlr0031-negative-root.log
  [ERROR] global.json not found at C:\Projects\Mailer\does-not-exist\global.json.
  [INFO] GATE FAILED (exit 1)
  exit 1
```

`git diff --check`: exit `0` with no whitespace errors. The only output is the LF-to-CRLF conversion notice for the newly added script and pre-existing LF warnings for `autopilot/projects/mailer/backlog/MASTER_ISSUES.csv` and `_EPIC_MANIFEST.md`, which are outside this story and were not modified by it.

## Observed contract and non-claims

Shared contract observed on both seams through their own passing tests: one synthetic envelope yields a deterministic, transport-prefixed receipt; invalid, expired, canceled or already-handled envelopes are refused before any handoff or capture; neither seam contains a socket, HTTP client or AWS SDK reference.

Differences recorded, not defects: the fake applies a fixture-address policy and terminal/ambiguous fixtures; the mocked SES seam is single-use and returns a typed `SesSubmitReceipt`.

Non-claims: no durability, queue, lease, outbox or retry-cap behavior is exercised; no inbox or delivery claim (an accepted transport receipt is not inbox); no real SES, DNS, network, credentials, live API/worker, or real recipient was used.

## Files and commit

- Implementation commit `2bffbe42185b8f45bdadbed32627cde89d3815e4` — `services/mailer/scripts/walking-skeleton.ps1`, 1 file, 344 insertions.
- This evidence file is committed as the second MLR-0031 commit; `submit` records the final HEAD revision with native evidence.
- No other files changed by this story. Pre-existing unstaged edits to the two backlog files above were left untouched.

## Known gaps / untested

- Local fixture evidence only: no real SES, DNS, live Mailer API/worker, real delivery, or durability.
- The smoke asserts contract by test-name patterns; a rename that removes a matched pattern fails the smoke rather than silently passing (intentionally fail-closed), but it does not prove the seams beyond those named tests.
- TRX results are trusted from the local `dotnet test` run; there is no signing or external attestation.
- The seams' wiring into the worker/API composition root and any durable handoff behavior are out of scope here (MLR-0027 guard and later stories).

## Parent coverage

Satisfies the MLR-0031 walking-skeleton step: fake and mocked SES submit through the existing test harness, the same observed contract is recorded with exact commands and exits, and no durability or inbox claim is made. Next steps (out of scope): wire both seams through the composition root under the local transport guard and add a durable/retry-cap handoff test.