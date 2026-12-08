# Cached coin continuation chain check

Test host `1889u`, 4 CPUs. Compared the previous precomputed Native AOT container on port 5072 with the new Native AOT container on port 5073 against the same read-only Chia SQLite. The existing C# migration suite passed 66/66 against the new container. The new continuation test observed `db-open;dur=0.000` and `chain-check;dur=0.000` for an immediate cache hit.

The cache stores a one-second chain-validation lease with each coin snapshot. A continuation whose cursor identifies that cached snapshot can serve directly from memory while the lease is live. After expiration, it checks the snapshot height/hash and any supplied anchor height/hash in one SQLite read transaction. Concurrent continuations of the same snapshot share that recheck. A changed chain point evicts the snapshot and returns 409. The first page still obtains and validates a current chain point. A reorganization can remain undetected for up to one second, so clients must continue to apply only complete page sets and retry on a later mismatch.

Paired warm, closed-loop `WalletCoinsLoad page` runs used 8-second send windows in old/new/new/old order. Every request returned HTTP 200; no client failures occurred.

| Workers | Previous req/s | New req/s | Previous p95 ms | New p95 ms |
| ---: | ---: | ---: | ---: | ---: |
| 16 | 5,661 / 5,779 | 6,492 / 6,418 | 5.09 / 4.82 | 4.29 / 4.34 |
| 64 | 6,411 / 6,425 | 7,285 / 7,265 | 15.64 / 17.30 | 14.01 / 13.83 |

This is roughly a 13% throughput gain for the repeated cached second page. JSON serialization and response transfer remain significant costs, so removing the SQLite check does not make the whole request instantaneous. These results describe one hot address and cursor; they do not measure first-page queries or distinct-address loads.
