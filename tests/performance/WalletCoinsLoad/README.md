# `/Wallet/coins` concurrency probe

Run on the test host with the existing .NET 6 SDK image. This program sends only read requests to the migration API. It uses a fixed number of workers and a fixed duration; each worker waits for its previous response before sending another request.

```sh
dotnet run --project tests/performance/WalletCoinsLoad/WalletCoinsLoad.csproj -- http://127.0.0.1:5058 page 16 10
```

Modes:

- `page`: repeatedly fetch page 2 of the known large hint result. This measures a warm materialized coin snapshot plus per-request SQLite chain checks.
- `addresses`: query up to 500 distinct real puzzle hashes sampled from the known large hint result. This measures concurrent cache misses and mixed small queries.
- `ahead`: send a checkpoint ten blocks ahead of the initial peak. This measures `server_behind` handling and the shared ahead-height peak refresh.
- `distinct`: read up to 100,000 distinct real puzzle hashes from the Chia SQLite database using a read-only connection, then send each hash only once. Mount the Chia database at `/chia/db/blockchain_v2_mainnet.sqlite`, or set `CHIA_DB_PATH`. The duration is an upper bound; the run ends early if all hashes have been queried. Restart the test API between runs to clear its process-local cache.
- `records-small`: repeatedly query a real address sampled from the large hint through the legacy `/Wallet/records` route.
- `records-large`: repeatedly query a known address with about 177,000 coin records through `/Wallet/records`, including `balanceInfo`. It uses a 60-second client timeout and sends a low-rate `/Wallet/coins` control probe during the measured interval to detect interference with other requests. Use no more than 32 workers for this mode.

For a slow address, run `WalletCoinsLoad inspect <sqlite-path> <puzzle-hash>` to count matching records and confirm the lookup index used by SQLite.

Output is one JSON object with request count, status counts, throughput, latency percentiles, and `coin-load` timing when returned by the API. Run modes separately. Sample the API container's CPU and memory while the probe is active. The probe is a bounded capacity measurement, not a maximum throughput guarantee.
