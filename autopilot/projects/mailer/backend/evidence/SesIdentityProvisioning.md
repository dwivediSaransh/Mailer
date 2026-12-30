# MLR-0120 VisionScan SES provisioning evidence

On 30 December 2026, the Coefficiant AWS account in Asia Pacific (Mumbai), `ap-south-1`, imported the existing VisionScan sending identity and transactional configuration set into CloudFormation. The [scoped owner decision](../../governance/decisions/ses-mumbai-import-mlr-0120-20261230.md) identifies the exact approved operation.

## Applied infrastructure

| Field | AWS result |
| --- | --- |
| Stack | `mailer-visionscan-ses-identity` |
| Stack identifier suffix | `66fa6c20-044c-11f2-9c40-02ffc1ff9af9` |
| Change set | `mlr-0120-import-existing-ses` |
| Change set identifier suffix | `d96123ef-d910-4059-8707-f1f0d67cd72c` |
| Executed operation ID | `ec8322d6-6f2d-4b04-88e9-2456fd912335` |
| Final stack status | `IMPORT_COMPLETE` |
| Stack last updated | `2026-12-30T12:37:03.609Z` |
| Drift check | `DETECTION_COMPLETE`, `IN_SYNC`, zero drifted resources |

| CloudFormation logical ID | Type | Imported physical ID | Drift |
| --- | --- | --- | --- |
| `VisionScanSendingIdentity` | `AWS::SES::EmailIdentity` | `mail.visionscan.tech` | `IN_SYNC` |
| `VisionScanTransactionalConfigurationSet` | `AWS::SES::ConfigurationSet` | `visionscan-transactional` | `IN_SYNC` |

Before execution, `get-template-summary` confirmed the identifier keys `EmailIdentity` and `Name`. `describe-change-set` returned exactly two `Import` actions, and `get-template` matched the approved template in the decision record. The import used the approved `Retain` policies. Execution was initiated through AWS CloudFormation, and `describe-stacks` and `list-stack-resources` returned the stack and physical resources above. The resource summaries returned `UPDATE_COMPLETE` for both physical resources. Drift detection `f59a7500-044d-11f2-8d5f-02ffe501b59d` returned no property differences in `describe-stack-resource-drifts`.

## Post-import SES binding

`aws sesv2 get-email-identity --region ap-south-1 --email-identity mail.visionscan.tech` returned `VerifiedForSendingStatus=true` and `ConfigurationSetName=visionscan-transactional`. Easy DKIM signing was enabled, the DKIM readback showed `SUCCESS`, and the next signing key length was `RSA_2048_BIT`. The custom MAIL FROM `bounce.mail.visionscan.tech` was `SUCCESS` with `REJECT_MESSAGE` on MX failure. Email feedback forwarding was enabled.

`aws sesv2 get-configuration-set --region ap-south-1 --configuration-set-name visionscan-transactional` confirmed sending enabled, `ses-shared-pool`, delivery mode `ACCOUNT`, optional TLS and reputation metrics disabled. These values match the pre-import observations. The API results were read in the authenticated AWS session. Individual shell exit codes were not recorded for that readback.

This evidence covers CloudFormation ownership and the verified VisionScan identity-to-configuration-set binding. Mailer tenant and stream routing, event destinations, simulator delivery and other brands have independent acceptance criteria.
