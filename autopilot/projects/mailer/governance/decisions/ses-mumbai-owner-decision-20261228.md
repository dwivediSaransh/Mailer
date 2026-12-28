# Owner decision for Mailer's SES region

Recorded at 2026-12-27T18:34:04.205304+00:00. Saransh Dwivedi confirmed in this conversation: “Approve Mumbai (ap-south-1) for Mailer.”

**Selected region** Asia Pacific (Mumbai), ap-south-1, for Mailer's initial Amazon SES transactional route. The [region comparison](ses-region-comparison-20261227.md) is the basis for the decision. Its SHA-256 is 10906cd5abd1470882c76e5f33d559c4a9d37feff4baa19e37818c7b166bbe8e.

**Delivery** Queue MLR-0007 on the existing Gemini scheduler. The native hard dependency is MLR-0006 reaching independently reviewed Done. The assigned artifact is autopilot/projects/mailer/backend/discovery/RegionDecision.md. MLR-0007 receives its own independent review.

**Evidence for MLR-0007** Use the independently reviewed MLR-0006 artifact and evidence supplied for the selected AWS account. Record the chosen region, the SES plan and applicable commercial terms, production access and sending limits, baseline volume and incumbent cost, and the availability of any required SES features. Keep any unverified account facts or approvals explicitly open and preserve the original acceptance and parent completion criteria.

This approval selects the region for Mailer planning. AWS account access, a production access request, billing plan changes, provisioning, DNS writes and live sends require their respective separate approvals.
