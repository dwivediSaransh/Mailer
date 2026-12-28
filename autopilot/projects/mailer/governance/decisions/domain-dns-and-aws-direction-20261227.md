# Mailer owner confirmation for domain discovery and AWS direction

Recorded at 2026-12-27T18:25:31.334632+00:00. Saransh Dwivedi reconfirmed in this conversation that all domains and DNS for the core Mailer rollout are owned by the team and that the core uses AWS services. Read this together with the prior owner approval to proceed with local Mailer work. For discovery, record ownership and DNS control as owner-confirmed. AWS is the confirmed direction, with Amazon SES v2 the email transport named in the existing Mailer plan.

Use the existing operations handover to identify the four base domains for this Mailer portfolio: Coefficiant at coefficiant.com, GenZ.blog at genz.blog, VisionScan at visionscan.tech and Scapier at scapier.com. These are the recorded brand bases. Use published records and existing approved source evidence to distinguish actual or proposed From domains, MAIL FROM, sender identities and alignment. Assignment is limited to reading the named local records and publicly published DNS. Record any missing DNS records or unavailable evidence as such, and record any material discrepancy in the source names.

## Read-only scope

MLR-0004 records the ownership and public DNS inventory in autopilot/projects/mailer/backend/discovery/DomainInventory.md. MLR-0005 follows its independent review and writes the sender and alignment assessment in autopilot/projects/mailer/backend/discovery/SenderIdentityRisks.md. Use the existing Gemini scheduler and the native independent review flow.

No DNS change, SES console or API access, identity provisioning, mail sends or configuration changes are authorized by this record. SES account/region, production access, quota, approved recipient cohort, actual SES identity status and account-specific configuration remain separate evidence. MLR-0006 and MLR-0007 retain their evidence requirements.

## Existing sources

- C:/Projects/Coefficiant/docs/ops/server-handover.md (local source, SHA-256 06b715e65b5986526a9e2545fa64f97434877c21fc2c27805456d39d03fc6565)
- C:/Projects/Coefficiant/docs/architecture/sending-domain-strategy.md (local source, SHA-256 4c41e8bae21985cd9e571b5c535d8a6527f139133fe55438ba9343f8388d100a)
- C:/Projects/Coefficiant/docs/architecture/email-authentication-dns-checklist.md (local source, SHA-256 2d85aa7775d44cfdd9417cf448828a0bb0de30a64996ca60829c4918d40d38e1)
- autopilot/projects/mailer/backend/operations/SesSetupPlan.md (existing SES v2 planning contract)
