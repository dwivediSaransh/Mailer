# Quality Gates - Mailer (MLR-0019)

## Scope and gate

- Story: MLR-0019, "Define dependency and security scan gates".
- Parent: V3 01.03 (2/2). Hard dependency: MLR-0018 (Done) - local build and test gate.
- Gate: `LOCAL_ENTRY`; local fake/mock only. No real SES, DNS, live app, controlled send, or provider access.
- Scoped files:
  - `services/mailer/scripts/security-check.ps1` (new)
  - `autopilot/projects/mailer/backend/operations/QualityGates.md` (new)
- This document records the gate and its evidence. It does not edit the ledger, views, claims, or receipts; the shared Python workflow owns those.

## Prerequisites and tool availability

- .NET SDK 11.0.101 (`services/mailer/global.json`, `rollForward: latestPatch`); projects target `net10.0`.
- NuGet package cache containing the restored Mailer solution. There are no `packages.lock.json` files in the Mailer tree.
- Git work tree. The script uses `C:/Program Files/Git/cmd/git.exe` when present, otherwise `git`.
- Windows PowerShell 5.1.26100.10248 (verified). PowerShell 7 and non-Windows shells are untested.
- External scanners `syft`, `trivy`, `grype`, and `osv-scanner` are NOT installed. The script does not invoke them and does not claim their results. The native checks below are the gate.
- NuGet vulnerability audit reaches `https://api.nuget.org/v3/index.json`; observed 12-16 s per audit in this environment. If the host network stalls, rerun; the script has no per-step timeout.
- No real mail provider, recipient, DNS write, or live Mailer process is used.

## Commands

From `services/mailer` (or pass `-Solution` explicitly):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\security-check.ps1
```

Optional focused test with failure propagation (builds and runs the test project):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\security-check.ps1 -RunTests
```

Useful switches:

- `-Solution <path>` - solution to scan (default `Mailer.sln` relative to `services/mailer`).
- `-TestProject <path>` - test project for `-RunTests` (default `tests/Mailer.Tests/Mailer.Tests.csproj`).
- `-TestFilter <filter>` - xUnit filter (default `FullyQualifiedName~SmokeTests`).
- `-LogPath <path>` / `-SbomPath <path>` - transcript and CycloneDX output (default timestamped files under `%TEMP%`).
- `-RepositoryRoot <path>` - tracked-file root for the secret scan (default: the Git work-tree root, `C:\Projects\Mailer` here).
- `-StrictLicense` - fail when any package lacks machine-readable license metadata.
- `-RunTests` - also run the focused test project; non-zero exit or a filter matching no tests fails the gate.

Exit codes:

- `0` - all executed checks passed; no policy violations.
- `1` - policy violation: secret finding, disallowed license, vulnerable package/advisory, SDK/test failure, or a test filter matching no tests.
- `2` - precondition/tooling failure: missing dotnet/solution/Git work tree, unreadable assets, SBOM write/parse failure, or an empty/unrestorable solution. Fail closed.
- `3` - internal error (documented; no path in the current implementation uses it).

The script never prints a matched secret value. Secret findings are reported as `path:line:rule`.

## Gates and policy

1. **SDK/version preflight.** `dotnet --version` must equal the `global.json` SDK (11.0.101). A mismatch exits `2`.
2. **Dependency inventory.** `dotnet list <solution> package --include-transitive`. Empty output, an empty/unrestorable solution, or a command failure exits `2`; this prevents a pass on a solution that did not load.
3. **NuGet vulnerability audit.** `dotnet list <solution> package --vulnerable --include-transitive`. `dotnet` exits `0` even when advisories exist, so the output is parsed: any `has the following vulnerable packages`, `NU1901`, `NU1902`, or `NU1903` is a violation (`1`).
4. **License metadata.** For every resolved package-type library in each project's `obj/project.assets.json`, read the local NuGet cache nuspec `<license>` expression or `<licenseUrl>`. Allowlist: `MIT`, `Apache-2.0`, `BSD-2-Clause`, `BSD-3-Clause`, `ISC`, `MS-PL`, `MIT-0`, `Unlicense`, `CC0-1.0`. `OR` is accepted when an alternative is allowlisted; `WITH`/`AND` and unknown expressions are not allowlisted. A disallowed license exits `1`. Missing metadata is recorded `UNVERIFIED`; it does not fail by default, and `-StrictLicense` turns it into a violation.
5. **SBOM.** Generates CycloneDX 1.6 JSON from the same resolved package set (name, version, license when known), with the script as the tool component. Writes to `-SbomPath`, then validates by JSON round-trip and component-count equality. A write/parse/count failure exits `2`.
6. **Secret scan.** Scans tracked files at the Git work-tree root (`git ls-files`), skipping binaries and files over 2 MiB. Patterns: AWS access-key IDs, private-key blocks, GitHub tokens, Slack tokens, Google API keys, Stripe live secrets. `.env.example` is allowlisted as a documented local fixture placeholder (the real `.env` is gitignored). Any finding exits `1`; the matched value is never written to the log or output.
7. **Optional focused tests.** `dotnet test <test project> --nologo --filter <filter>`. A non-zero exit or a "No test matches the given testcase filter" result exits `1`. Build/test ownership remains with the MLR-0018 `verify.ps1` gate; `-RunTests` is optional propagation, not a replacement.

## Verification evidence (actual runs)

All runs used the installed .NET SDK 11.0.101 and Windows PowerShell 5.1. Logs and SBOMs are preserved under
`C:\Users\DELL\AppData\Local\hermes\cache\scratch\` (outside the repository).

**Acceptance run (positive):**

```text
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\security-check.ps1 -RunTests
  -LogPath ...scratch\mlr0019-acceptance.log
  -SbomPath ...scratch\mlr0019-acceptance-sbom.json
```

Result: exit `0`.

- `secret scan root: C:\Projects\Mailer`
- `LICENSE summary: allowed=15 unverified=1 disallowed=0 distinct packages=16`
- `SBOM written and validated: ...mlr0019-acceptance-sbom.json (16 components)`
- `SECRET summary: files=314 findings=0`
- Focused tests: `Passed! - Failed: 0, Passed: 3, Skipped: 0, Total: 3`
- Final line: `GATE PASSED: SDK, dependency inventory, NuGet audit, license metadata, SBOM and secret scan completed.`

The one `UNVERIFIED` license is `xunit.abstractions 2.0.3`; its nuspec carries only a `licenseUrl` to the upstream xunit repository, not an SPDX expression. It is recorded, not silently pass/fail.

**Negative: vulnerable dependency.** A disposable solution (`Temp\mlr0019-vuln\VulnProbe.sln`) referencing `Newtonsoft.Json 12.0.1` produced exit `1` with `NU1903 ... known high severity vulnerability ... GHSA-5crp-9r3c-p9vr`, the vulnerable-package table row, and `GATE FAILED: 1 violation(s).`

**Negative: secret.** A disposable Git repository containing a file with a syntactically valid AWS access-key-ID pattern produced exit `1`, log line `SECRET config.txt:1:AWS access key ID`, and `Potential secret in config.txt:1 (AWS access key ID).` A leak check confirmed the key value was not printed (`NO SECRET VALUE PRINTED`).

**Negative: failing test.** A disposable xUnit project with one failing test, run with `-RunTests -TestFilter FullyQualifiedName~AlwaysFails`, produced exit `1`, `Failed! - Failed: 1`, and `Focused test failed with exit code 1.`

**Negative: empty test filter.** The same disposable project with the default `FullyQualifiedName~SmokeTests` filter produced exit `1` and `Focused test filter matched no tests; refusing to report a pass.` (a filter typo cannot masquerade as a pass).

**Negative: empty/unrestorable solution.** `VulnProbe.sln.slnx` (no projects) produced exit `2` and `The solution does not contain any restorable projects; refusing to report a pass.`

**Strict license mode.** `-StrictLicense` on the real solution produced exit `1` with `Strict license mode: 1 package(s) without machine-readable license metadata.` (the same `xunit.abstractions 2.0.3` gap).

**Whitespace check.** `git diff --check` on the two scoped files: exit `0`, no whitespace errors.

## Known gaps and untested conditions

- Local fixture evidence only: no real SES, DNS, live Mailer API/worker, or real delivery.
- External SBOM/secret scanners are not installed; this gate uses native .NET/Git checks only. It is not a substitute for an organization-approved SCA/secret-scanning service.
- The NuGet audit depends on nuget.org reachability. One operator-side 180 s timeout occurred while an audit was in flight during a `-RunTests` invocation (network stall); the re-run completed in about 25 s. The script does not impose a per-step timeout.
- License checking uses nuspec metadata and a fixed allowlist. It does not evaluate every SPDX expression form (`WITH`/`AND` are intentionally not allowlisted), does not inspect license texts, and records one package as `UNVERIFIED`.
- The SBOM is generated locally and validated by JSON round-trip/component count; it is not signed, not merged with an external scanner, and includes package-type libraries rather than project-reference components.
- The secret scan covers tracked files only, skips binaries and files over 2 MiB, and uses high-signal provider patterns. It is not a replacement for a dedicated secret-scanner service.
- Only the focused `SmokeTests` filter is exercised by `-RunTests`; the full suite is covered by MLR-0018 `verify.ps1`. PowerShell 5.1 on Windows is the only tested shell/runtime.
- No real provider, DNS, live app, or delivery path was tested.

## Parent coverage

MLR-0018 (Done) supplies the build/test gate. This story adds the dependency inventory, NuGet vulnerability, license, CycloneDX SBOM, and secret-scan gates with fail-closed behavior and negative evidence. Parent V3 01.03 review still requires independent acceptance of this commit; this row is submitted as Done Candidate, not self-accepted Done.