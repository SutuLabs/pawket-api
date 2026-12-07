# Byte-identical coin JSON optimization experiment (2026-12-08)

On test host `1889u`, `JsonFastPathBench` read one real `/Wallet/coins` page containing 100 coin records. It constructed a response with the same fields and order as the API, computing `name` and `coinId` from one SHA-256 per coin. The 56,046-byte generated JSON was **byte-for-byte identical** to the captured API response in both AOT and JIT. This is an isolated experiment; the production API was not modified.

## Single-process microbenchmark

Each operation ran for four seconds after 1,000 warm-up iterations. Ops/s refer to complete 100-record responses. The original response numbers come from the preceding `JSON-SERIALIZATION-DIAGNOSIS-2026-12-08.md` experiment on the same host.

| Operation | AOT ops/s | JIT ops/s | Allocation/op |
| --- | ---: | ---: | ---: |
| Original response: serialize source SDK objects | 1,302–1,327 | 2,899–2,902 | AOT 433,072 B; JIT 407,472 B |
| Build projected response using one hash per coin | 6,187 | 8,468 | 49,232 B |
| Serialize already projected response | 13,565 | 17,210 | 56,072 B |
| Copy prebuilt JSON bytes | 146,587 | 141,559 | 56,072 B |

The projected model also replaces the SDK's `BigInteger` property graph with an equivalent, fixed output object. Therefore the gain cannot be assigned exclusively to eliminating duplicate hashes. The last row measures an in-memory copy, not an HTTP response.

## HTTP response comparison

The same standalone server exposed `/json` (`Results.Json` over the projected response) and `/bytes` (`Results.Bytes` over prebuilt JSON). Each returned 56,046 bytes. The load client used local HTTP, 16 closed-loop workers and six-second windows; modes ran in alternating order. Neither server performs request parsing, SQLite access, cache lookup or per-request projection.

| Runtime and endpoint | First run | Second run | Errors |
| --- | ---: | ---: | ---: |
| AOT `/json` | 7,450 req/s | 7,299 req/s | 0 |
| AOT `/bytes` | 13,450 req/s | 13,272 req/s | 0 |
| JIT `/json` | 5,358 req/s | 8,353 req/s | 0 |
| JIT `/bytes` | 12,980 req/s | 13,016 req/s | 0 |

JIT's first JSON run was still warming up. The HTTP comparison shows that prebuilt bytes can save response serialization cost for repeated identical pages, but these numbers are not a forecast for `/Wallet/coins` capacity. A full integration needs to generate and cache a byte representation for each page or record range, enforce the existing cache memory limit and expiry, and retain the current snapshot/reorganization checks until the separate `header hash` check issue is resolved.

The practical next step is to store precomputed output fields alongside cached coin rows, reuse the coin ID already read from Chia SQLite, and test byte equality over more amounts and coin kinds. Prebuilding whole response bytes may be worthwhile only for repeatedly requested identical pages; its memory cost is about 56 KB for this 100-record sample, before cache bookkeeping.
