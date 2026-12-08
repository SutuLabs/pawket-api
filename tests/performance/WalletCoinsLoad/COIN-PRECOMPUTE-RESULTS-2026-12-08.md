# Cached coin output precomputation results (2026-12-08)

Test host `1889u`, 4 CPUs, 15 GiB RAM. The old Native AOT API remained on port 5068, and an independent Native AOT build with cached response-field precomputation ran on port 5072 against the same read-only Chia SQLite and RPC settings. The new cache materializes `CoinRecordOutput` once per snapshot, reuses the coin ID returned by Chia SQLite, and raises its conservative size allowance from 512 to 1,024 bytes per row within the same 500 MiB cache limit. The main-chain validation and cursor behavior are unchanged.

The C# migration suite passed **64/64** against the new AOT API, including five new amount-boundary JSON-shape tests. The full JSON responses for the same real hint query with page lengths 1, 100, and 1,000 had identical SHA-256 hashes between old and new AOT containers. This verifies byte parity for those real samples; it is not an exhaustive proof for every possible record.

## Paired warm HTTP load

Local HTTP, closed-loop workers, eight-second windows. Tests ran old/new/new/old to reduce order bias. Each mode returned only HTTP 200, with zero client errors; `coin-load` was zero on cached pages.

| Query | Workers | Old AOT requests/s | Precomputed AOT requests/s | Old p95 | Precomputed p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Cached 100-record page 2 | 16 | 2,323 / 2,379 | 5,707 / 5,734 | 11.47 / 10.79 ms | 4.94 / 4.87 ms |
| 75 mixed real addresses | 16 | 5,729 / 5,751 | 8,859 / 8,995 | 5.11 / 5.01 ms | 3.61 / 3.38 ms |
| Cached 100-record page 2 | 64 | 2,494 / 2,498 | 6,304 / 6,513 | 36.58 / 37.30 ms | 15.95 / 15.65 ms |

The new implementation increased cached-page throughput by about 2.4–2.6× and mixed-address throughput by about 1.5–1.6× in these runs. The query still opens SQLite and checks the snapshot hash on each page; that separate `header hash` check issue remains deferred.

## Cold distinct-address stress

After restarting the new container, the 200-worker, 100,000-address sampler issued 66,856 requests during a 15-second send window. **66,854 returned HTTP 200**, and the two previously identified very large addresses exceeded the load client's 15-second timeout. Completed responses had p50 36.9 ms, p95 81.7 ms, and p99 128.9 ms. The API stayed running. This result is similar to the earlier old-AOT distinct-address run (66,292 HTTP 200 and the same two timeouts), but it was not a same-session paired comparison.

After the stress run, `/proc/<pid>/status` showed `VmHWM=400,264 kB` (about 391 MiB); the container cgroup showed `memory.peak=2,459,824,128 bytes` (about 2.29 GiB), including reclaimable file-page cache. The earlier old-AOT cgroup peak of about 3.40 GiB came from a separate session and must not be interpreted as a controlled memory improvement.
