# Native AOT Minimal API verification (2026-12-08)

Test host: `1889u`, 4 CPUs, 15 GiB RAM, Chia mainnet SQLite mounted read-only. The new API was built from this branch as `pawket-api:aot-minimal` using the repository Dockerfile and `--build-arg appUid=1000`, matching the owner of the host's `0600` Chia RPC private key. It ran as UID 1000 in a chiseled .NET 10 runtime-deps image. The previous .NET 10 API remained on port 5059 as the warm-path control. Each load generator used local HTTP, a closed loop of workers and a ten-second measurement window unless noted.

Load measurements preceded the last RPC error-edge and Swagger metadata edits. Those edits do not change the `/Wallet/coins` or `/Wallet/records` hot paths; the final image was rebuilt and reran the 59-case functional suite.

The final delivery image is **16,083,250 bytes** according to `docker image inspect`, versus 264 MB reported for the previous functional .NET 10 delivery image. The final non-root image started without a runtime user override and passed all **59/59** real-data migration xUnit tests. The same 59 tests also passed against the non-AOT Minimal API build. A manually submitted empty-spend invalid `push_tx` returned the same HTTP 400 and BLS error JSON as the previous API; an empty offer also retained its HTTP 400 text response.

## Warm and mixed queries

| Workload | Workers | Previous API req/s | AOT req/s | Previous p95 | AOT p95 | AOT results |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| Cached `/Wallet/coins` page 2 | 16 | 2,660 | 2,108 | 11.0 ms | 15.2 ms | 21,080 × 200 |
| 75 mixed real addresses | 16 | 6,208 | 5,296 | 4.89 ms | 6.08 ms | 52,963 × 200 |

These paired runs show a warm-path throughput reduction of about 21% and 15% respectively. They are short capacity probes, not steady-state guarantees. The AOT image also returned 22,478/22,478 cached pages at 64 workers (2,248 req/s, p95 46.6 ms), 59,259/59,259 mixed-address requests at 64 workers (5,926 req/s, p95 17.9 ms), and 150,295/150,295 expected `409 server_behind` responses at 128 workers (15,030 req/s, p95 13.2 ms). No timed request in these modes failed.

## Large records and distinct addresses

At 32 workers for 15 seconds, the legacy `/Wallet/records` large-address probe returned **544/544 HTTP 200**, p95 **1.05 s**. Its simultaneous `/Wallet/coins` control probe returned **148/148 HTTP 200**, p95 **2.94 ms**. The known large address has about 177,000 coin records; this test confirms that those requests did not prevent unrelated coin requests from responding.

After restarting the AOT API to clear its process cache, the 200-worker distinct-address probe sampled 100,000 real puzzle hashes and issued **66,294** requests during the 15-second send window. **66,292** returned HTTP 200; the same two previously identified high-cardinality hashes (about 177,000 and 202,000 records) exceeded the load client's 15-second timeout. Completed requests had p50 **39.0 ms**, p95 **81.6 ms**, and p99 **130.1 ms**. The API remained running while the two expensive queries drained.

After those queries finished, `/proc/<api-pid>/status` reported **503,148 KiB VmHWM** (about 491 MiB) and the API container's cgroup reported **3,653,095,424 bytes memory.peak** (about 3.40 GiB). The cgroup figure includes reclaimable SQLite file-page cache; it is the observed peak to account for in test-host capacity planning. The earlier 4.40 GiB peak from the previous implementation remains the larger observed machine-capacity figure. These runs do not establish a hard memory upper bound.

## Scope and remaining tradeoff

The delivered image contains Minimal API routes and explicit JSON metadata. The Chia HTTP RPC calls used by this API now have static request/response handling because the official SDK's dynamic RPC dispatch failed in Native AOT. The SDK submodule itself was not changed. The Debug/Development Swagger document lists all 11 routes, declares the coins request body with `puzzleHash`, `matchBy`, `height`, `headerHash`, `pageLength`, and `cursor`, retains the client recovery explanation, and lists 200/400/409 responses. The final Native AOT build reported no AOT or trim analysis warnings. The warm page path is slower than the previous API, while the 32-worker large-record workload and 200-worker distinct workload kept the service responsive apart from the two established high-cardinality timeouts. The price refresh upstream remains a separate task; these tests verify the retained cached price response.
