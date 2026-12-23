# Mailer Core

Mailer is a provider-neutral email delivery service planned for VisionScan, Scapier, Coefficiant, and GenZ.blog. The approved development lane uses fake or mocked delivery. The [architecture index](docs/architecture/README.md) links to the service, API, and transport contracts.

## Repository layout

| Path | Purpose |
| --- | --- |
| services/mailer | .NET solution and foundation projects. Application stories add service source and tests here. |
| [apps/mailer](apps/mailer/) | Mailer app registration and harness entry point |
| [autopilot/projects/mailer](autopilot/projects/mailer/) | Canonical backlog, story briefs, validation contracts, and gates |
| [docs/architecture](docs/architecture/) | Architecture and contract index |
| [docs/operations](docs/operations/) | Local Hermes setup and operating instructions |
| [docs/history](docs/history/) | Superseded bootstrap handoff and package validation |

## Local development

Use the globally installed .NET SDK 11.0.101. Mailer targets net10.0. Build the solution from the repository root.

~~~powershell
dotnet build services/mailer/Mailer.sln
~~~

Read [AGENTS.md](AGENTS.md) before editing. The [Hermes entry point](HERMES_MAILER_READ_FIRST.md) and [operator runbook](docs/operations/hermes.md) describe how to inspect and use the existing local schedule.

## Hosted backend CI

Public PRs and main pushes run isolated GitHub-hosted .NET restore/build and the unfiltered real test project. A single job-owned disposable PostgreSQL 16 service is provisioned on the hosted VM only, bound to loopback and labeled for the existing shared test fixture. Fixtures create and drop their own uniquely named databases. The job verifies a nonempty fully executed passing test report and zero leftover fixture databases before disposing its container and anonymous data volumes. No external DB or mail account secrets are passed. The local test policy is unchanged: reuse the existing labeled shared service, or an explicitly designated disposable connection; never auto-create local Docker resources. No deployment or production access is granted by this workflow.
