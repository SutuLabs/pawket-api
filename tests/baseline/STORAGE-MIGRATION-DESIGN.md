# Storage migration design and verification

Updated 2026-12-07. This is the single current migration design document. The frozen old implementation and its snapshots remain in `tests/baseline` as historical evidence, not as a specification for removed features. Work is confined to the isolated test environment; no production action is part of this plan.

## Objective and data sources

Remove the API's large PostgreSQL chain tables and Syncer dependency. Ordinary wallet coin records read the existing Chia full-node v2 SQLite database directly, through a read-only mount and read-only SQLite connection. This does not create a second chain database or copy the 279 GB Chia file. The code checks `database_version=2` and required `coin_record`/`hints` columns before querying. The Chia schema is an explicit dependency, as it was for the former Syncer; a Chia upgrade changing it requires adaptation and tests before use.

`/Wallet/get-puzzle`, `/Wallet/get-coin-solution`, and `/Wallet/get-block` use Chia RPC. `/Misc/prices` retains only a small local SQLite latest-value cache. `/Wallet/pushtx` keeps its Chia RPC behavior and writes diagnostic data to a local rotating JSONL log. `/Wallet/offers`, `/Wallet/network`, `/Misc/taildb`, and `/Misc/version` keep their existing external/config/file behavior, without PostgreSQL construction. All `/Name/*`, all `/Inscription/*`, and `/Wallet/analysis` are removed; their baseline snapshots are not migration gates. The old Syncer remains in the repository for reference but is not built or started by the API deployment script.

## Records contract

`POST /Wallet/records` preserves the old request fields `puzzleHash`, `hint`, `includeSpentCoins`, `startHeight`, `endHeight`, `pageStart`, and `pageLength`, and the response's `peekHeight`, `coins`, `balance`, and `balanceInfo` behavior where applicable. Height bounds apply to confirmation height (`startHeight` inclusive, `endHeight` exclusive); omitted bounds mean all history. Coin records, including spent state, are drawn from Chia's local indexes. `balance` and `balanceInfo` remain all-history values for the requested puzzle hash, not page or height-range totals. There is no coin processor call and no coin-classification/analysis cache.

The legacy fields `coinType` and `includeAnalysis` are deprecated. If either property is present, including `includeAnalysis:false`, return HTTP 200 with the normal outer shape and `coins: []`, silently. Do not classify, analyze, or return an error merely because these properties were supplied. This deliberately changes those legacy requests so the frontend can recognize that path as unavailable. Other request validation remains applicable. No `analysis` field is emitted for ordinary records.

`pageStart`/`pageLength` on the old route remain for compatibility, but offset pagination against a changing chain cannot promise a gap-free complete scan. The separate `POST /Wallet/coins` route provides snapshot pagination and incremental sync. The earlier experimental `/Wallet/records-page` route is removed. The legacy route still returns balances; `/Wallet/coins` does not calculate or return them. Both routes reject malformed 32-byte puzzle hashes with 400. The legacy route skips balance calculation for groups omitted because their requested page has no coins, and reuses the result for repeated hashes within one request. A unique matching hash still requires an all-history balance scan; removing that cost would change the legacy response contract.

## `/Wallet/coins` sync contract

The route's generated Swagger/OpenAPI documentation includes the request, responses, error codes, and client recovery procedure. Swagger is exposed by this repository only in Debug/Development builds.

First page request example (the client supplies one previously observed chain point, not a checkpoint list):

```json
{"puzzleHash":"0x...","matchBy":"both","height":9000100,"headerHash":"0x...","pageLength":100}
```

`matchBy` is `puzzleHash`, `hint`, or `both` (default `puzzleHash`). `both` is set union by coin ID: a coin matching both indexes appears once. `height` and `headerHash` must be supplied together; omit both for a complete fetch. `pageLength` defaults to 100 and is limited to 1–1000. Incremental sync always includes spent coins; it has no `includeSpentCoins`, `startHeight`, or `endHeight` filter. Reject invalid combinations and changed filters on a continuation with 400.

For a supplied chain point, select the current snapshot first. If the supplied height is 1–10 blocks ahead, return 409 `server_behind` with `requestedHeight` and `serverHeight`; the client waits and retries the same pair. If it is more than 10 blocks ahead, return 400 `invalid_height` with those heights. Otherwise compare its hash with the current main-chain block at that height. On mismatch, return 409 with a machine-readable `height_hash_mismatch` code and no coin data. On match, return coins whose confirmation height is greater than the supplied height **or** whose effective spent height is greater than it, up to the snapshot. A complete fetch returns every matching canonical coin as of the snapshot. Response shape:

```json
{"snapshotHeight":9000200,"snapshotHeaderHash":"0x...","coins":[{"puzzleHash":"0x...","records":[]}],"nextCursor":"..."}
```

The last page omits `nextCursor`. The opaque cursor binds the lookup hash, `matchBy`, supplied height/hash (if any), snapshot height/hash, page size, and next array index. Continue with the same request fields and returned cursor. Sort by `max(confirmedHeight, effectiveSpentHeight)` descending, then coin ID descending. Before each page, check that the supplied and snapshot hashes are still on the main chain; if not, return 409 with no coin data. A later reorganization only above the snapshot does not invalidate its coin state. Read `full_blocks` and `coin_record` in one SQLite read transaction per page, so hash checks and coin rows share a consistent database view.

On the first page, materialize and sort the whole result once. Cache this immutable array by lookup fields and snapshot with a dedicated 500 MiB size budget, absolute 10-minute lifetime, and memory-pressure eviction; concurrent requests for one result share one build. Subsequent pages slice the array without repeating the coin query. If an entry was evicted but the snapshot is still canonical, rebuild it from Chia SQLite and continue. New first-page requests select a fresh peak instead of implicitly reusing an older snapshot. A shared one-second peak cache reduces repeated peak selection, but each use is validated against the current SQLite read view; it is not allowed to hide a reorganization. Cache entries are invalidated by failed hash checks rather than repaired across a reorg.

### Client recovery procedure (include in Swagger)

The client owns a small, descending list of previously received `(snapshotHeight, snapshotHeaderHash)` points. It first sends its newest point. On `server_behind`, it waits and retries that same pair. On `height_hash_mismatch`, it tries the next older pair; the server never receives or manages the list. If none match, the client omits height/hash and performs a complete fetch. On `snapshot_mismatch` during pagination, it discards that unfinished result and starts another attempt from its own saved points. It must not apply a partial page set.

After successfully receiving all pages, the client rolls its local coin state back to the matched height: delete coins confirmed later and undo spends recorded later. Apply the returned current coin states and save the returned snapshot together as one local commit. For a complete fetch, replace the local result for that lookup. The client needs coin confirmation and spent heights (or an equivalent saved state) to roll back; a list of header hashes alone cannot restore coin state. A matched height need only be a shared ancestor, not the precise fork height. A notification of a new peak may prompt an early fetch, but correctness depends on these request checks rather than delivery of notifications.

Technical feasibility was checked against the test node's Chia v2 SQLite schema on 2026-12-07: `full_blocks` has `header_hash`, `height`, `in_main_chain`, and an indexed `(height, in_main_chain)` main-chain lookup; `coin_record` has indexed `confirmed_index`, `spent_index`, and `puzzle_hash`; `hints` has an index on `hint`. The generated Debug/Development Swagger JSON was checked for the client recovery explanation and 200/400/409 responses. Initial measurements exposed approximately 250 ms of per-request RPC certificate loading, including on `/Wallet/network`; the RPC clients are now reused across requests. After the fix, one real large-hash `matchBy:both`, 100-record-per-page measurement took 313 ms for an uncached first page (204 ms in coin SQL reading and row conversion), and 7 ms for the cached second page (0 ms in coin SQL). Separate cold `hint` and `puzzleHash` loads took 156 ms and 31 ms in coin loading. The API exposes `Server-Timing` for `db-open`, `chain-check`, `coin-load`, and action time. These are observations, not latency guarantees.

## Other retained contracts

`get-puzzle` and `get-coin-solution` accept optional confirmation-height bounds, and fetch puzzle/solution by the coin's actual spent height. `get-coin-solution` retains both `coinId` and `coinIds` forms. `get-block` keeps the `blocks`/`refBlocks` shape, reference deduplication, ordering, and gzip/Base64 generator representation. Chia RPC errors and absent historical puzzle data are covered by targeted tests; the old limited PostgreSQL snapshot is not a complete live-chain equality oracle.

`/Misc/prices` immediately returns the last stored values and triggers a background refresh only when due. At most one external update runs per API instance; persisted cooldown/backoff prevents restart/request bounce. Failed or partial refreshes do not erase known currencies, and older timestamps do not overwrite newer values. Cold SQLite is seeded from [production-prices-2026-09-29.json](production-prices-2026-09-29.json), retaining the captured timestamps and XCH→CNY/USD/USDT rows, which must not be represented as current quotes. The old `coin_class_cache` table, if present in this API cache file, is dropped and space reclaimed on initialization; price rows remain. A working external price source remains a separately deferred task: Coinbase, CoinGecko, and CoinPaprika timed out from the test machine on 2026-09-29. Do not point this service at itself as a price upstream.

The push log is owner-restricted JSONL with configurable rotation (default 10 × 10 MiB); failure to log does not alter the push result. No PostgreSQL push-log table is used.

## Test baseline and current status

The frozen old API on test port 5057 and its PostgreSQL slice remain untouched. Its C# xUnit baseline previously passed 31/31 and includes real spent/unspent coins, positive puzzle/solution, block generator, and CAT/DID/NFT samples. See [README.md](README.md) for fixture details. That suite preserves the old contract, including now-deprecated class behavior; it is not expected to run unmodified against the new API.

The isolated replacement API runs on test port 5058 against the test machine's local Chia node, with its Chia directory bind-mounted read-only. On 2026-12-07 the updated C# migration suite passed 55/55 against the isolated API, after using the legacy network explorer URL in the test container's environment. The suite covers retained interfaces, deprecation-empty behavior for both legacy fields (including false), full traversal of more than 8,000 real hint coins, cursor filter rejection, wrong height/hash rejection, both-mode deduplication and later-spend selection, concurrent cache build, prices and one-update behavior, removed routes, and file logging. No live reorganization was induced in the full node; reorg-related behavior is checked by synthetic SQLite state and hash-mismatch tests. No live transaction or offer is submitted by automated tests. No complete-chain copy or 100,000-block Syncer replay is needed.

Run the test suite from `tests/migration/WalletBackend.MigrationTests.csproj` with `PAWKET_MIGRATION_URL` pointing to the isolated API. The API requires the full-node RPC host/port/certificate path, `ChiaDbPath` pointing to the mounted v2 SQLite DB, and a persistent small data directory for `prices.sqlite` and `pushtx.jsonl`. The frozen old baseline is separate and uses `PAWKET_BASELINE_URL`. Only test-environment deployment and test verification are in scope here.
