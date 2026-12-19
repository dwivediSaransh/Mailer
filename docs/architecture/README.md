# Mailer architecture

The service lives under services/mailer in the Mailer repository. The core owns message, queue, persistence, and delivery behavior. Each transport implements the same boundary. The local lane uses fake or mocked transport, with SES planned as the first provider adapter. Self-hosted transports and the proprietary MTA have separate gates.

- [Core contract](../../autopilot/projects/mailer/docs/CORE_CONTRACT.md)
- [API contract](../../autopilot/projects/mailer/docs/API_CONTRACT.md)
- [Transport contract](../../autopilot/projects/mailer/docs/Transport_Contract.md)
- [Transport conformance matrix](../../autopilot/projects/mailer/docs/Transport_Conformance_Matrix.csv)
- [External-root execution contract](../../autopilot/projects/mailer/docs/EXTERNAL_ROOT_EXECUTION.md)
