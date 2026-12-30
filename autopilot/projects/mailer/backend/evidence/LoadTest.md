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

The immediate post-run Windows CPU sample was 79%. The smoke missed the stated latency and burst targets. Repeat the bounded smoke when the local fixture has capacity for the load. A passing smoke qualifies the host for a fresh full run at the original rates and durations.
