# Mailer automation

Use the existing Gemini scheduler from the Mailer checkout on feature/mailer-core. Follow the [workspace owner rules](../AGENTS.md) and the [native workflow contract](autopilot/projects/mailer/docs/EXTERNAL_ROOT_EXECUTION.md).

1. Use the scheduler's receipt and the admitted brief. Declare its exact file scope through the native adapter and preserve unrelated changes.
2. Implement and test with .NET SDK 11.0.101, the existing isolated fixtures and fake delivery. Run the brief's checks, git diff --check and a redacted staged secret scan. If Gitleaks is absent from PATH, use C:/Users/DELL/.cache/coefficiant/gitleaks/8.30.1/gitleaks.exe. Commit the scoped files locally and submit the exact revision with test evidence.
3. The scheduler assigns a separate Gemini reviewer for the submitted revision. The original implementer fixes in-scope findings and resubmits for fresh review.
4. Record missing evidence, dependencies or scope through the adapter and let the scheduler continue with eligible work. Keep credentials and real recipient data outside the local lane. Owner approval is required for actual provider, live, production or cross-repository actions.
