# MLR-0265 local two-file rework approval

On 28 December 2026, the Mailer owner approved adding `CallbackCorrelationStore.cs` to MLR-0265 and directed the original Gemini owner to retest and submit for independent review. The original native owner is `9302771a-185e-48b0-94a8-e1025f39f06c`, claim `29957b6c09f343089fe283df00a422a9`, and prior candidate `051baf7ec9094bc1a0ed973a1063e4d40959d289`. The existing corrective source is `8ecc1801c366899a9533579e7b39c680b89c56ef`.

- `services/mailer/src/Mailer.Persistence.PostgreSql/CallbackCorrelationStore.cs`
- `services/mailer/tests/Mailer.Tests/LocalCanaryRollbackTests.cs`

Preserve both revisions and use native original-owner rework to archive the old submission and declare the two paths. Retest with the existing isolated PostgreSQL fixture, fake transport and synthetic data. Preserve unrelated work. Scope is limited to local canary rollback and durable original-handoff callback attribution. The existing scheduler assigns a distinct Gemini reviewer to a valid resubmission. Record any native submission blocker explicitly if the tested source cannot be submitted under the checkout's revision rules.
