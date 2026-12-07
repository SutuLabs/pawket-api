# SQLite 10.x upgrade verification (2026-12-07)

Test host: `1889u` (4 CPUs, 15 GiB RAM). Both API instances ran in isolated ASP.NET 10 Alpine containers against the same read-only Chia SQLite database. The control used commit `3bcc905` (`Microsoft.Data.Sqlite` 6.0.5); the upgraded instance used commit `df3738d` (`Microsoft.Data.Sqlite` 10.0.14 and `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5). All other API code and the official Chia SDK commit were the same. The same .NET 10 load tool sent local HTTP requests to each instance.

The first upgraded run of warm page 2 reached 1,959 requests/s at 16 workers and 2,326 requests/s at 64 workers. Subsequent alternated runs showed that this was a warmup effect, so use the paired measurements below for driver comparison. Each line is a ten-second, closed-loop run; all responses had the expected status and no client failures.

| Mode | Workers | Old SQLite requests/s | New SQLite requests/s | Old p95 ms | New p95 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Cached page 2 | 16 | 2,907 | 2,919 | 8.85 | 9.02 |
| Cached page 2 | 64 | 3,178 | 3,137 | 29.47 | 29.72 |
| 75 mixed addresses | 16 | 6,545 | 6,519 | 4.41 | 4.41 |
| 75 mixed addresses | 64 | 7,251 | 7,180 | 13.81 | 14.19 |

For `/Wallet/records` on the known large address (about 177,000 records), 32 workers for 15 seconds returned 416/416 responses with old SQLite and 512/512 with new SQLite. The p95 request latency was 1.59 s and 1.11 s respectively. Concurrent `/Wallet/coins` control probes returned 200 throughout; their p95 latency was 32 ms and 50 ms. These are short runs and do not establish a sustained capacity difference.

The first upgraded 200-worker cold-distinct run sent 45,141 requests: 45,139 returned 200 and the two previously known high-cardinality addresses hit the load client's 15-second timeout. A later cold-process run after OS file-cache warming sent 55,801 requests, all 200, at 3,720 offered requests/s with p95 90.7 ms. The old-SQLite control run sent 51,323 requests, with 51,322 responses 200 and one of those large addresses timing out, at 3,422 offered requests/s with p95 90.3 ms. The upgraded API container stayed running without OOM; its cgroup `memory.peak` after the later run was 1,032,425,472 bytes (0.96 GiB). These peaks vary with OS page cache and whether the two huge scans complete. The earlier 4.40 GiB observed peak remains the larger machine-capacity observation.

The .NET 10 build resolved `Microsoft.Data.Sqlite` 10.0.14 and `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5 with no NuGet audit or Alpine RID warning. The API ran on Alpine, and the real-data migration suite passed 59/59 after the load tests.

Removing DotNetZip also replaced its GZip writer with the .NET framework writer for `/Wallet/get-block` generators. The Base64 gzip bytes differ, but the decoded generator content matches the retained baseline. The old writer embedded a changing timestamp: two consecutive requests to the old API already produced different gzip bytes. Consumers must decode the gzip content rather than compare the transport bytes.

For a SQLite-specific Native AOT smoke test, an isolated .NET 10 project using these same package versions was published with `mcr.microsoft.com/dotnet/sdk:10.0-noble-aot`. Its output included `libe_sqlite3.so`; the native executable opened an in-memory database and returned SQLite version 3.53.4 when run in another Linux container. This validates the SQLite package path for Linux x64 Native AOT.

The complete `WalletServer` was subsequently published with Native AOT for Linux x64. Compilation finished with many MVC trimming warnings, but the running binary returned 404 for both `/Wallet/network` and `/Wallet/coins`. Its 25 MiB executable is not a functional API delivery artifact. Native AOT delivery requires a separate controller/JSON routing migration and full contract verification; an Alpine/musl AOT image would not resolve these missing routes. Do not use the executable size as an AOT image-size comparison.

The current, functional delivery image built from the repository Dockerfile (`pawket-api:net10-current`) is 264 MB according to `docker image ls` (141.2 MB unique layers according to `docker system df -v`). It passed the 59 real-data migration tests when run as an isolated container.
