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

The first protection experiment allowed at most two concurrent database scan sections per API instance. Requests waiting for a slot respected request cancellation. The response body and balance calculation were unchanged. `Server-Timing` includes `rpc`, `queue`, `page`, `balance`, and `action` phases.

| Records workers | Send window | Records responses | Records p50 / p95 | Control responses | Control p50 / p95 / max |
| ---: | ---: | --- | --- | --- | --- |
| 32 | 5 s | 38 × 200 | 13.08 / 20.12 s | 39 × 200 | 1.7 / 222 / 668 ms |

The two-slot version explicitly traded legacy endpoint latency for isolation: the same large-address workload completed, while the unrelated coin query remained responsive. Its API process high-water RSS was about 242 MiB.

## CPU-sized gate and in-flight sharing

The requested scan limit is now `max(4, Environment.ProcessorCount × 2)` per API instance. On this four-core test host it is eight. With only that limit, the 32-worker run completed 40/40 large-address requests with p95 12.34 seconds, but just three control requests completed during the send window (control p95 10.96 seconds). Raising the gate alone therefore removed most of the isolation benefit.

The final version keeps the eight-slot limit and shares one in-flight database calculation among concurrent `/Wallet/records` requests with identical lookup fields and peak height. It retains no result after that calculation finishes; later requests still compute the balance again. A 32-worker, five-second run then completed **128/128** large-address requests with p50 1.24 seconds and p95 **2.41 seconds**. The control probe completed **38/38** requests, p50 1.37 ms and p95 **191 ms** (maximum 756 ms). API process high-water RSS was about 263 MiB. The API stayed running and the full migration suite passed 57/57 afterward.

These are bounded five-second comparisons, not sustained-capacity guarantees. Different page offsets, filters, or addresses are not coalesced, though the CPU-sized gate still limits their simultaneous database work. Peak-height RPC calls occur before that gate. The final result specifically demonstrates that repeated identical requests for this large address no longer duplicate the expensive scan.

Shared work now tracks its active HTTP callers. When the last caller disconnects, it cancels a pending wait for the database gate and checks cancellation while reading SQLite rows and between page/balance queries. One caller disconnecting does not cancel work still needed by another. `Microsoft.Data.Sqlite` 6.0 runs SQLite statements synchronously, so an individual blocking `ExecuteReader`/`Read` step is not guaranteed to stop immediately. After this change, the migration suite passed 58/58; a repeated 32-worker large-address run returned 160/160 responses with p95 1.29 seconds, while the control query had p95 39 ms.
