# Read first — independent Mailer execution
This local registration supersedes the V4 monorepo-targeted installer. Read HERMES_MAILER_READ_FIRST.md and docs/architecture/ADR_MAILER_001_REPOSITORY_AND_INTEGRATION.md as design context; their retargeting hold remains until approved activation and actual local native check.

Read autopilot/projects/mailer/docs/EXTERNAL_ROOT_EXECUTION.md and project AGENTS.md. Mailer has its own canonical Git and state; existing native code is reused from C:/Projects/Coefficiant/autopilot. The only central wrapper is mailer_external.py, not a second workflow. Local source root remains services/mailer relative to Mailer to preserve all 247 exact V4 scopes. Do not manually invoke the old INSTALL/install_mailer.py or edit status outside native workflow. Never run multiple schedulers or start other apps.

No source build, live SES, AWS, DNS, externally scoped app work, push or production activation is granted by registration.
