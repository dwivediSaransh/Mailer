# Amazon SES region recommendation for Mailer

December 27, 2026. The owner confirmed AWS as the platform, said the SES region is undecided, and requested a comparison and local queue work. This is the input for MLR-0006 and a recommendation for the owner decision in MLR-0007.

## Recommendation

Use **Asia Pacific (Mumbai), `ap-south-1`**, for Mailer's first transactional route. Mumbai gives Mailer an India-based SES region with the HTTPS API, a direct SMTP submission endpoint if needed later, and no region opt-in. This recommendation assumes there is no existing SES approval or hosting requirement in another region that would outweigh those benefits. If the Mailer worker and feedback queue are already pinned to a different region, compare actual submission latency from the worker and the cost of crossing regions before finalizing. No application-to-SES latency or account capability was measured. [AWS SES endpoints](https://docs.aws.amazon.com/general/latest/gr/ses.html) · [AWS region opt-in status](https://docs.aws.amazon.com/global-infrastructure/latest/regions/aws-regions.html)

| Candidate | AWS service availability | Fit for Mailer |
| --- | --- | --- |
| Mumbai `ap-south-1` | India. Enabled by default. SES HTTPS API, direct SMTP submission, and standard SES email receiving. | Recommended for the first route. Supports existing SES v2 API integration and leaves direct SMTP available for future integrations. |
| Hyderabad `ap-south-2` | India. Account opt-in required. SES HTTPS API is listed. AWS does not list direct SES SMTP submission or standard SES email receiving there. | Viable for an API-only deployment if the worker and feedback services are already placed there. |
| Singapore `ap-southeast-1` | Singapore. Enabled by default. SES HTTPS API, direct SMTP submission, and standard SES email receiving. | Viable if the intended runtime is already in Singapore and the processing location is acceptable. |

Availability and geography come from the [AWS SES endpoint tables](https://docs.aws.amazon.com/general/latest/gr/ses.html) and [AWS region list](https://docs.aws.amazon.com/global-infrastructure/latest/regions/aws-regions.html). The direct SMTP column refers to the Amazon SES sending endpoint. Mail Manager is a separate service capability within SES. [AWS Mail Manager](https://docs.aws.amazon.com/ses/latest/dg/eb.html)

## Cost and capacity inputs

AWS lists US$0.16 per 1,000 outbound recipients for the first Essentials volume tier, up to 10 million per month. Its à la carte page lists US$0.10 per 1,000 outbound recipients. AWS says new accounts and qualifying inactive account/region combinations start on Essentials. Confirm the actual plan, eligibility and effective date in the selected account and region before using either figure as a budget. The published rates do not establish a price advantage among these regions. [AWS SES pricing](https://aws.amazon.com/ses/pricing/)

| Illustrative monthly recipient volume | Essentials base sending | À la carte base sending |
| ---: | ---: | ---: |
| 10,000 | US$1.60 | US$1.00 |
| 100,000 | US$16.00 | US$10.00 |
| 250,000 | US$40.00 | US$25.00 |
| 1,000,000 | US$160.00 | US$100.00 |

These scenarios exclude mail-data charges, feedback infrastructure, taxes and optional paid features. They are volume examples, not Mailer forecasts. Use recipients as the billing and quota unit. Collect actual daily and peak recipients, incumbent spend or an owner-confirmed estimate before preparing a production budget. [AWS SES pricing](https://aws.amazon.com/ses/pricing/) · [AWS SES service quotas](https://docs.aws.amazon.com/ses/latest/dg/quotas.html)

The documented sandbox default is 200 recipients per rolling 24 hours and one per second. Production access, actual quotas, verified identities and feedback settings depend on the AWS account and region. The account-specific values, identity status, event destination and incumbent billing remain unknown. Keep the existing plan for one pinned route and a same-region feedback path. [AWS production access](https://docs.aws.amazon.com/ses/latest/dg/request-production-access.html) · [AWS SES regional settings](https://docs.aws.amazon.com/ses/latest/dg/regions.html)

## Workflow scope

Gemini can capture the sources, recommendation, volume examples and unknowns in one local file, `autopilot/projects/mailer/backend/discovery/RegionCostInputs.md`, under MLR-0006. The signed-off region, production access request, cloud provisioning, DNS writes and live sends do not follow from this recommendation. MLR-0007 records the owner-approved region and validates the remaining inputs through the existing workflow.
