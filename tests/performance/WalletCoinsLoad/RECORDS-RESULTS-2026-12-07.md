# Legacy `/Wallet/records` load test (2026-12-07)

Tested the dedicated migration API container on `1889u`. The request contained one real puzzle hash with 176,798 coin records, `includeSpentCoins=true`, and `pageLength=100`. Each successful response included `balance` and `balanceInfo`. Unlike `/Wallet/coins`, the legacy route computes a fresh balance by scanning all matching coin records whenever its page is nonempty. The load generator used closed-loop workers and a 60-second client timeout for this mode. During each large-address run it also sent a low-rate `/Wallet/coins` control query for an empty hash to check whether unrelated API/SQLite work remained responsive.

## Before the concurrency gate

| Records workers | Send window | Records responses | Records p50 / p95 | Control responses | Control p50 / p95 |
| ---: | ---: | --- | --- | --- | --- |
| 1 | 5 s | 5 × 200 | 1.16 / 1.22 s | 49 × 200 | 1.1 / 3.1 ms |
| 8 | 10 s | 32 × 200 | 2.66 / 4.08 s | 10 × 200 | 1.22 / 2.20 s |
| 32 | 5 s | 41 × 200 | 9.88 / 11.88 s | 3 × 200 | 0.66 / 10.86 s |

A single large-address request returned 200 in about 1.5 seconds after adding phase timing: Chia peak RPC 312 ms, page SQL 519 ms, `balanceInfo` scan 658 ms. Both SQLite steps matter. All 32-worker responses succeeded, but unrelated coin control requests were delayed severely. The API process high-water RSS was about 249 MiB during that run.

## Protection and retest

The legacy route now allows at most two concurrent database scan sections per API instance. Requests waiting for a slot respect request cancellation. The response body and balance calculation are unchanged. `Server-Timing` includes `rpc`, `queue`, `page`, `balance`, and `action` phases.

| Records workers | Send window | Records responses | Records p50 / p95 | Control responses | Control p50 / p95 / max |
| ---: | ---: | --- | --- | --- | --- |
| 32 | 5 s | 38 × 200 | 13.08 / 20.12 s | 39 × 200 | 1.7 / 222 / 668 ms |

This explicitly trades legacy endpoint latency for isolation: the same large-address workload still completes, while the unrelated coin query remains responsive. The protected API process high-water RSS was about 242 MiB. The API stayed running, and the full migration suite passed 57/57 after the run. This is a bounded five-second stress test, not a sustained-capacity guarantee. Different large addresses or multiple-hash requests could take longer; the two-slot limit bounds simultaneous legacy database scans, not peak-height RPC calls made before the gate.
