# Local Mailer intake load test

MLR-0171 uses the [.NET loopback load harness](../../../../../services/mailer/scripts/local-load.ps1). The harness starts its own Kestrel listener on an ephemeral loopback port and refuses an external Docker endpoint or a supplied database connection. It uses the existing labeled PostgreSQL test fixture, the real intake and quota transaction, and only synthetic recipients. The local host registers no worker or outbound transport.

## Measured smoke run

From `services/mailer` on December 30, 2026 local time, `.\scripts\local-load.ps1 -SustainedSeconds 10 -BurstSeconds 3` exited 0. The generated harness built with zero warnings and errors.

| Phase | Configured duration | Target requests/sec | Sent | Accepted | Missed | p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Sustained | 10 s | 10 | 100 | 100 | 0 | 57.41 ms |
| Burst | 3 s | 50 | 150 | 150 | 0 | 32.03 ms |

The disposable database contained 253 messages, 253 recipients, 253 quota reservations, and 253 pending outbox rows, including the three warmup requests.

The first unpooled prototype timed out during warmup. After enabling a bounded fixture connection pool and separating warmup from measurement, an earlier short run reached 10 requests per second at p95 188.74 ms, but missed 44 burst slots and recorded a burst p95 of 2,227.85 ms. The measured passing smoke above used the same pooled code in a quieter local environment. The runner reports missed slots and request failures and returns a failure when any slot is missed or either measured p95 exceeds 300 ms.

## Default full scenario

From `services/mailer`, `.\scripts\local-load.ps1` offers 18,000 requests at 10 per second over a 30-minute window, then 500 at 50 per second over 10 seconds. It permits at most 32 in-flight requests. The smoke measurements above cover only their stated durations.

### Interrupted full run

The run started at `2026-12-29T20:30:46Z` against Mailer `9b8147800c60eb3ef8133e33f14f222ab78ed2b1` and script SHA-256 `41792ad0326ef4c00892073ec6d82d409f562967fd423f9b763530dbaf7d872f`. It exited 1. The fixture recorded 16,784 messages, 16,784 recipients, 16,784 quota reservations, and 16,784 pending outbox rows, including the three warmup requests. Every request that was sent received HTTP 202.

| Phase | Offered | Sent | Accepted | Missed | p95 | Elapsed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Sustained | 18,000 | 16,633 | 16,633 | 1,367 | 115.79 ms | 2,521.22 s |
| Burst | 500 | 148 | 148 | 352 | 22,081,957.24 ms | 22,086.46 s |

Windows Kernel-Power recorded standby entry at `20:58:21Z` on December 29, 2026, before the sustained window should have ended. It also recorded standby entry at `21:13:00Z` and exit at `03:21:05Z` on December 30, spanning the burst. Those interruptions invalidate the offered-load and latency targets for this run. The original summary and exit code remain in the checkpointed local run directory.

The harness now requests a Windows idle-sleep hold for the duration of the fixture process and clears it on exit. It records long gaps in scheduling and treats a phase interrupted by a host pause as a failed measurement. Windows can still honor a manual sleep request. [Microsoft SetThreadExecutionState documentation](https://learn.microsoft.com/en-us/windows/desktop/api/winbase/nf-winbase-setthreadexecutionstate)

### Smoke after the Windows sleep fix

On December 30, 2026, `.\scripts\local-load.ps1 -SustainedSeconds 10 -BurstSeconds 3` at script SHA-256 `af7631f1fc0b70f1e8f48009ff32266da333ff2b218590974b860cf1e19cb645` built with zero warnings and errors and exited 1. Neither phase reported a host interruption. All 173 measured requests and three warmup requests reached HTTP 202 and produced matching message, recipient, quota reservation, and pending outbox rows.

| Phase | Offered | Sent | Accepted | Missed | p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Sustained | 100 | 100 | 100 | 0 | 423.62 ms |
| Burst | 150 | 73 | 73 | 77 | 4,000.57 ms |

The immediate post-run Windows CPU sample was 79%. The smoke missed the stated latency and burst targets.

### Full run after the Windows sleep fix

The two rates passed in the preceding 13-second smoke with p95 of 42.46 ms sustained and 65.47 ms burst. The full run started at `2026-12-30T03:45:51Z` from `8d31e3920bb915db8c555d0dbbd87a1dcf2df0c4` with script SHA-256 `af7631f1fc0b70f1e8f48009ff32266da333ff2b218590974b860cf1e19cb645`. The harness built with zero warnings and errors and exited 1. Neither phase reported a host interruption. The fixture persisted 17,717 rows in each of messages, recipients, quota reservations, and outbox, including the three warmup requests. Every request that reached the server received HTTP 202.

| Phase | Offered | Sent | Accepted | Missed | Observed requests/sec | p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Sustained | 18,000 | 17,214 | 17,214 | 786 | 9.56 | 2,387.09 ms |
| Burst | 500 | 500 | 500 | 0 | 50 | 875.87 ms |

The full run missed the sustained rate and both latency targets. The shared test container reported no restarts or out-of-memory kill. The result does not isolate the source of intake delay.

### Bounded diagnostic run

The harness now distinguishes elapsed scheduling slots, missed slots at the 32-request sender limit, and slots left unattempted after an interruption. It records peak in-flight requests and uses the same acceptance criteria. The 10-second sustained and 3-second burst diagnostic at script SHA-256 `98d143b5f0e79d53854b6896861ad44e8223fa16797a6df685385f2d6d15bd80` built with zero warnings and errors and exited 1.

| Phase | Offered | Accepted | Scheduler misses | Sender capacity misses | Interrupted slots | Peak in flight | p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Sustained | 100 | 100 | 0 | 0 | 0 | 3 | 224.92 ms |
| Burst | 150 | 74 | 16 | 60 | 0 | 32 | 4,236.05 ms |

All 174 requests reached HTTP 202. Including three warmups, 177 rows appeared in each of the four persistence counts. Sender saturation accounted for 60 of 76 burst misses in this short run. Resume full qualification after a measured correction in the intake path or a qualified change to the test host. Keep the original source checkpoint and logs.

### Retry after the quota change

The independently reviewed quota change at `751314458f32a7c02abd8e6e9bef2c23a7c288c1` passed the 10-second sustained and 3-second burst smoke on a quieter host. It accepted 100 and 150 requests with p95 of 35.72 ms and 45.96 ms. Each persistence count was 253, including three warmups.

The full retry started at `04:47:19Z` on December 30, 2026. The fixture snapshot at `05:00:23Z` contained 6,605 rows in each of messages, recipients, quota reservations, and outbox. The interval since the first measured request represents approximately 7,708 sustained slots. Subtracting persisted measured requests and the 32-request in-flight allowance still leaves a deficit of approximately 1,074 slots. Four host CPU samples at `04:57Z` reached 100%. The matching benchmark child was stopped after preserving the fixture snapshot and the wrapper exited `-1`. The burst and final latency summary were unavailable. The full qualification remains open.

### Early termination verification

The harness now stops issuing requests when a missed slot, failed response, or excessive number of slow responses makes acceptance impossible. It drains the requests already in flight, reports the reason and the remaining unattempted slots, and runs the burst only if the sustained phase passes. The default rates, durations, p95 target, and persistence checks remain in force.

On December 30, 2026, the unchanged verification command `.\scripts\local-load.ps1 -SustainedSeconds 10 -BurstSeconds 3` ran the new script at SHA-256 `c3f2a8be522e9544cb25115d75d323ffa91ef546e1bdad62600fe6d630a751db`. The sustained phase accepted 100 of 100 requests at p95 54.43 ms. The burst stopped on its first scheduling miss after 45 accepted requests, leaving 104 slots unattempted. The command exited 1 with 148 matching rows in each persistence count, including three warmups.

A disposable copy injected a 250 ms sender delay at the second sustained slot. It stopped after 0.37 seconds, reported one scheduler miss and 98 unattempted slots, skipped the burst, persisted all four accepted requests including warmups, and exited 1. The original and fault-injected receipts remain under `MLR-0171-fail-fast-a0de2d9d45314201a2b4a2b09193d973` in the local run state.

### Full qualification after moving quota reservation to the end of intake

MLR-0279 was independently accepted at `6a356d9d1e544d93a05501af0d131886fa35dafd`. It verified that another request in the same scope could commit while the first was paused during staging. On that revision, the unchanged harness passed the 10-second sustained and 3-second burst smoke. It accepted 100 and 150 requests at p95 of 65.93 ms and 53.47 ms. All four persistence counts were 253 with warmups. During the last 15 one-second host CPU samples, utilization ranged from 45.59% to 65.08%.

The checkpointed full run started at `05:44:51Z` on December 30, 2026 with source `6a356d9d1e544d93a05501af0d131886fa35dafd` and script SHA-256 `c3f2a8be522e9544cb25115d75d323ffa91ef546e1bdad62600fe6d630a751db`. It built with zero warnings and errors and exited 1. The sustained phase stopped on the first scheduler miss at 25.63 seconds, including the drain of in-flight requests. At that point 249 requests had been accepted, 17,750 slots had been left unattempted, and the partial p95 was 310.84 ms. The longest scheduling gap was 202.56 ms. Peak in flight was seven and no slots were missed at the sender capacity limit. The burst was skipped. All four persistence counts were 252 with warmups.

This result leaves the full throughput and latency qualification open. Before another full run, isolate the sender scheduling delay and verify a correction that addresses the missed slots and partial latency. The exact smoke and full outputs remain in the local run state.

### Release build and sender timer qualification

The Release build alone accepted all 100 sustained requests but stopped the 3-second burst after 51 of 150 accepted requests. The sender missed a scheduled slot with only three requests in flight. Measured p95 was 55.11 ms sustained and 45.31 ms in the partial burst. The Debug control accepted all 100 and 150 with p95 of 62.47 ms and 52.48 ms. All accepted requests persisted in both runs. These short comparisons did not establish Release alone as a correction.

A disposable Release pilot paced requests on a dedicated Windows thread using a high-resolution waitable timer. It passed a 30-second sustained window and the full 10-second burst. It retained the same slot deadlines, concurrency cap, intake path, latency threshold and persistence checks.

| Phase | Target requests/sec | Offered | Accepted | Scheduler misses | Sender capacity misses | p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Sustained | 10 | 300 | 300 | 0 | 0 | 51.41 ms |
| Burst | 50 | 500 | 500 | 0 | 0 | 37.39 ms |

The pilot built with zero errors and one inherited Visual Studio LIB path warning and exited 0. All four persistence counts were 803 including three warmup requests. This exceeded the previous failing sustained interval of 25.63 seconds and exercised the entire burst. It qualifies the revised harness for exact-source smoke and full validation. The full 30-minute acceptance remains open until that run completes.

### Exact-source full qualification after the sender timer correction

The tracked harness at 3ba878f3dcb8a92b956d59a670f3507ad6ed2d9b, SHA-256 BE7197B2BAB609F4D6799B33E9EFB6FA76FDC8750D1E11F26BA17E2774FB0C71, passed the 10-second sustained and 3-second burst smoke. It accepted 100 and 150 requests with no misses and p95 of 103.16 ms and 83.82 ms. Each of the four persistence counts was 253 including warmups.

The subsequent default full run started at 15:29:43 UTC on 30 December 2026. The Release build completed with one inherited Visual Studio LIB search-path warning and zero errors. The test exited 1 after 860.49 seconds of sustained measurement when one 100 ms request slot was missed.

| Phase | Offered | Sent and accepted | Scheduler misses | Sender capacity misses | Unattempted after stop | Partial p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Sustained | 18,000 | 8,603 | 1 | 0 | 9,396 | 267.00 ms |

The longest gap was 205.37 ms and peak in flight was 14, below the limit of 32. The burst was skipped. Every submitted request received HTTP 202. Each of messages, recipients, outbox and quota reservations contained 8,606 rows including three warmups. Windows recorded no Kernel-Power event in the three minutes before the stop. The local fixture reported zero restarts and no OOM kill. The final CPU sample was 67.9%. This run establishes neither the cause of the scheduling gap nor the full 30-minute throughput result. Preserve the exact receipt under the local run checkpoint and qualify the sender/host before another full run.

### Owner-approved local smoke acceptance

The owner-approved split assigns the full dedicated-server run to MLR-0302. The prior shared-host failure above remains part of the record. This result is the local MLR-0171 acceptance only.

At Mailer source ea3da853aefeb6a280dc641afcede7643ced4d68, the unchanged harness ran from services/mailer using:

~~~powershell
pwsh -NoProfile -File scripts/local-load.ps1 -SustainedSeconds 10 -BurstSeconds 3
~~~

The labeled loopback PostgreSQL 16 fixture was running. The harness exited 0. The build recorded zero errors and inherited Visual Studio LIB search-path warnings.

| Phase | Requested rate | Offered and accepted | Missed | p95 intake |
| --- | ---: | ---: | ---: | ---: |
| Sustained smoke (10 seconds) | 10/sec | 100 | 0 | 47.21 ms |
| Burst smoke (3 seconds) | 50/sec | 150 | 0 | 41.43 ms |

Messages, recipients, outbox rows and quota reservations each counted 253 including three warmups. The exact source, script digest, output and exit code are preserved in the local smoke checkpoint. Dedicated load qualification remains Pending in MLR-0302.
