# Mailer load qualification split

On 30 December 2026 the owner directed Mailer to close MLR-0171 on its passing basic test, unblock the dependent local work, and defer the final load test until the SaaS candidate is ready on a dedicated server.

| Story | Acceptance responsibility |
| --- | --- |
| MLR-0171 | Bounded local harness and the passing 10-second sustained and 3-second burst smoke. Keep prior full-run failures in the evidence. |
| MLR-0172 | Local database, queue and mock provider fault-injection acceptance, after independent acceptance of MLR-0171. |
| MLR-0302 | Full 30-minute sustained test and the 50/s burst on the qualified dedicated server, with p95 at most 300 ms, no missed slots, and no loss of accepted requests. Owns final V3 08.02 acceptance. |

The original 08.02 performance and durability requirements carry forward in MLR-0302. The prior shared-host run still records exit 1 after 8,603 accepts. The dedicated qualification gate remains Pending until the owner qualifies the target, candidate, and isolated traffic. This decision permits local implementation and independent review only.

The historical V3 mapping and original thresholds remain recorded in the immutable Parent_Coverage.csv. The live scope and metadata extend that historical mapping with MLR-0302 as the final unit. The two preceding local units complete their own acceptance independently.
