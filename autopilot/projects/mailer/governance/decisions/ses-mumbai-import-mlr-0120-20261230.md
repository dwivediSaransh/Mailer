# Mumbai SES import approval for MLR-0120

On 30 December 2026, Saransh Dwivedi approved execution of the reviewed change set `mlr-0120-import-existing-ses` and asked to continue the verification and queue work. The decision applies to the Coefficiant AWS account in Asia Pacific (Mumbai), `ap-south-1`, stack `mailer-visionscan-ses-identity`, change set ID `d96123ef-d910-4059-8707-f1f0d67cd72c`.

CloudFormation showed exactly two `Import` actions. The sending identity `mail.visionscan.tech` was imported as `VisionScanSendingIdentity`, and `visionscan-transactional` was imported as `VisionScanTransactionalConfigurationSet`. The approved template has `Retain` for both deletion and update replacement on both resources. The compact template SHA-256 was `852e54d8143213776db76c5dfcbe6f612c3213ed08342a84236443406fca1cf3`. AWS GetTemplate matched the staged payload.

The one-time import was executed in the owner's signed-in AWS console session after their approval. MLR-0120 may record only the resulting provisioning and binding evidence in `autopilot/projects/mailer/backend/evidence/SesIdentityProvisioning.md`. The scheduler may submit this artifact for independent matching-commit review. This decision provides no authority for additional AWS writes, sends, DNS changes, other brands, feedback activation or deployment. MLR-0121 keeps its separate prerequisites and acceptance criteria.
