# `/Wallet/coins` JSON serialization diagnosis (2026-12-08)

Test host: `1889u`, 4 CPUs. `JsonSerializationBench` reconstructed one real 100-record `/Wallet/coins` response (56,046 bytes) from the running API. Its serialized bytes matched the captured response exactly. The benchmark used the same source-generated JSON options as the API and ran AOT and JIT sequentially, in alternating AOT/JIT/JIT/AOT order, without concurrent compilation. Each measurement ran for four seconds after 1,000 warm-up iterations. These are isolated process microbenchmarks, not HTTP throughput guarantees.

| Operation per 100-record response | AOT runs | JIT runs | AOT allocation/op | JIT allocation/op |
| --- | ---: | ---: | ---: | ---: |
| Read `AmountHex`, `Name`, `CoinId`, `DateTimestamp` | 1,492 / 1,502 ops/s | 3,500 / 3,484 ops/s | 377,000 B | 351,400 B |
| Serialize to UTF-8 byte array | 1,327 / 1,302 ops/s | 2,899 / 2,902 ops/s | 433,072 B | 407,472 B |
| Serialize to `MemoryStream` asynchronously | 1,182 / 1,169 ops/s | 2,555 / 2,405 ops/s | 437,440 B | 411,840 B |

The AOT slowdown reproduces without HTTP, SQLite, cache lookup, request parsing, or routing. Reading the SDK's computed properties alone accounts for most of the per-response work in this benchmark. `Coin.Name` and `Coin.CoinId` independently parse the parent, puzzle hash and amount from hex, concatenate byte arrays through LINQ, and compute SHA-256. Both are emitted in the current JSON. This occurs twice per coin, or 200 hashes for a 100-record response. The response also serializes `BigInteger Amount` as an object. Removing or renaming any of these fields would break the current response contract, so an optimization must preserve the exact JSON.

The expanded JIT-only benchmark measured `Name` at 7,041 ops/s and 188,128 B/op, `CoinId` at 7,567 ops/s and 157,728 B/op, `AmountHex` at 183,452 ops/s and 5,544 B/op, and `DateTimestamp` at 1,824,984 ops/s with no allocation. Thus `Name` and `CoinId` dominate the computed-property cost. AOT-specific per-property figures are still missing: the expanded AOT build could not complete offline because the test host's NuGet cache lacks some project dependencies. The earlier combined AOT build and its exact-response check did complete successfully.

The existing `header hash` check issue is separate and deferred. It is present in both AOT and JIT implementations. The benchmark does not prove that all HTTP throughput loss comes from computed properties; JSON writing and other HTTP costs remain. The most direct next experiment is to reuse the coin ID already read from Chia SQLite, compute the other emitted fields once per record, and compare byte-identical responses plus AOT/JIT throughput before adopting the change.
