# Pawket 新客户端 API 接入指南

更新日期：2026-12-24。本文定义新客户端使用的 HTTP 接口契约，供前端开发及接口验收使用。测试入口为 `https://apijpu.pawket.app/`；路径均相对于该根地址，POST 使用 `Content-Type: application/json`。统一 WebSocket 查询、coin/mempool 订阅及断线恢复见独立的 [WebSocket API 接入文档](WEBSOCKET-API.md)。

## 接口清单

| 状态 | 方法与路径 | 用途 |
| --- | --- | --- |
| 继续维护 | `GET /Wallet/ws`（WebSocket 升级） | 统一查询、交易提交及 coin/mempool/区块订阅，见独立接入文档 |
| 继续维护 | `POST /Wallet/coins/by-hashes` | 按 puzzle hash、hint 或两者查询；全量和增量同步、分页、重组恢复 |
| 继续维护 | `POST /Wallet/coins/by-ids` | 按 coin ID 批量查询状态和已花费时的 puzzle/solution |
| 继续维护 | `GET /Wallet/blocks/stream` | 实时通知新区块高度及是否为交易区块 |
| 继续维护 | `POST /Wallet/pushtx` | 提交交易 |
| 继续维护 | `POST /Wallet/offers` | 上传 offer |
| 继续维护 | `GET /Wallet/network` | 获取网络配置 |
| 继续维护 | `GET /Misc/prices` | 获取最近一次缓存的 XCH/USD 价格 |
| 已过时，新客户端不要调用 | `GET /Misc/taildb` | 旧 CAT/Tail 列表；未来不再维护 |
| 继续维护 | `GET /Misc/version` | 获取 API 程序版本 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/records` | 旧 coin 查询 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/get-puzzle` | 旧 puzzle 查询 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/get-coin-solution` | 旧 coin solution 查询 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/get-block` | 旧区块查询 |

现有 `POST /Wallet/coins` 将由上述两个明确入口取代，新客户端不要调用它。`/Name/*`、`/Inscription/*`、`/Wallet/analysis` 及试验接口 `/Wallet/records-page` 已无路由。新 coin 接口覆盖旧接口的 coin、puzzle reveal、solution 查询能力；不提供旧 `records` 的服务端余额、coin 分类或 `analysis`，也不提供旧 `get-block` 的区块数据。

## 两个 coin 接口的共同格式

- 统一称为 **coin ID**：字段使用 `coinId`、`coinIds`、`parentCoinId`，不再使用 `coinName`、`name` 或 Base64 形式的 ID。
- 所有十六进制字符串**不带 `0x` 前缀**。coin ID、puzzle hash、hint 值、区块头 hash 固定为 64 位；`puzzleReveal`、`solution` 是长度可变的序列化 CLVM 十六进制。请求可用大小写十六进制，响应统一小写；请求中的 `0x` 前缀不合法。此规则只适用于两个新 coin 接口，其他继续维护的接口沿用原有格式。
- `amountHex` 是 mojo 数量的**无符号十六进制字符串**，不是 JSON 数字。使用最短的完整字节表示：偶数位，无多余前导 `00`，零为 `"00"`，128 为 `"80"`。客户端应以大整数解析，如 JavaScript `BigInt("0x" + amountHex)`，不要用 `Number` 保存 mojo。
- `spentBlockIndex == 0` 表示截至响应快照未花费，`> 0` 表示已花费；不另传 `spent` 布尔值。数据库中的 `-1` 等未花费哨兵值在响应中统一为 `0`。
- 已花费 coin 在记录**平级**返回非空 `puzzleReveal`、`solution`；未花费 coin 不返回这两个字段。二者必须对应返回的 `spentBlockIndex`，不得用空字符串代替缺失数据。
- 成功响应的 `snapshotHeight`、`snapshotHeaderHash` 标明本次所有 coin 状态所属的同一个主链快照。

两种入口都返回扁平的 coin 记录。以下只示意字段形状；实际 `puzzleReveal`、`solution` 是完整数据：

```json
{
  "coinId": "49d86d00f54860ec6f08b60203537a572b7525e1f81e6a6813ce55083f487fe4",
  "parentCoinId": "fc788c6963b693ab5a40f618974360fa7c5cc16420cd0d6cd05b8fbd4dd530ab",
  "puzzleHash": "0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155",
  "amountHex": "01",
  "confirmedBlockIndex": 2717527,
  "spentBlockIndex": 2717527,
  "coinbase": false,
  "timestamp": 1666448600,
  "puzzleReveal": "ff01",
  "solution": "ff02"
}
```

`confirmedBlockIndex` 与 `spentBlockIndex` 是客户端链重组回滚所需的高度。`timestamp` 是 Unix 秒数，客户端自行转换日期。不返回重复的数值 `amount`、金额属性对象、`dateTimestamp`、`balance`、`balanceInfo`、`coinType` 或 `analysis`。余额由客户端对持有的未花费 coin 求和；分类与 DID 分析不属于这两个接口。

## `POST /Wallet/coins/by-hashes`

一次按一个或多个 hash 查询；`matchBy` 对本次所有 hash 使用相同规则。适用于钱包按地址或 hint 同步。

```json
{
  "hashes": ["0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155"],
  "matchBy": "both",
  "pageLength": 100
}
```

| 请求字段 | 规则 |
| --- | --- |
| `hashes` | 必填，1–100 个不同的 64 位 hash |
| `matchBy` | `puzzleHash`、`hint`、`both`；默认 `puzzleHash`。`both` 按 coin ID 去重 |
| `height`、`headerHash` | 可选，必须成对提供。省略为全量；提供为从已保存链点开始的增量查询 |
| `pageLength` | 整次查询每页最多返回的 coin 数，默认 100，范围 1–1000 |
| `cursor` | 续页时填上一页的 `nextCursor`；首次请求不填 |

增量查询返回请求链点之后**新确认**或**花费状态发生变化**的 coin；已花费 coin 仍包含 `puzzleReveal`、`solution`。不接受旧 `includeSpentCoins`、`coinType`、`includeAnalysis`、`startHeight`、`endHeight` 等额外字段。

成功响应示意：

```json
{
  "snapshotHeight": 9709746,
  "snapshotHeaderHash": "8bbd4a74fe5599c133e900dcd72728c3d353851c0a9810bea1ee75b6bc0caa67",
  "coins": [{
    "coinId": "49d86d00f54860ec6f08b60203537a572b7525e1f81e6a6813ce55083f487fe4",
    "parentCoinId": "fc788c6963b693ab5a40f618974360fa7c5cc16420cd0d6cd05b8fbd4dd530ab",
    "puzzleHash": "0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155",
    "amountHex": "01",
    "confirmedBlockIndex": 2717527,
    "spentBlockIndex": 0,
    "coinbase": false,
    "timestamp": 1666448600
  }],
  "nextCursor": "不透明的续页字符串"
}
```

`coins` 是扁平数组，空结果为 `[]`。同一 coin 即使命中多个请求 hash、同时命中 puzzle hash 和 hint，也只出现一次。为减少传输，`matchedHashes` **只包含命中且与该 coin 自身 `puzzleHash` 不同的请求 hash**；没有这种值时省略该字段。由 `puzzleHash` 直接命中的请求 hash 不重复传输。例如 coin 的 `puzzleHash` 是请求中的 A，同时通过 hint 命中 B，则仅附 `"matchedHashes":["B"]`。客户端结合原请求的 `hashes`、coin 的 `puzzleHash` 和 `matchedHashes` 确定匹配关系。

记录按 `max(confirmedBlockIndex, spentBlockIndex)` 降序，同高度按 coin ID 降序。仅当还有下一页时返回 `nextCursor`。续页必须原样保留 `hashes` 的内容和顺序、`matchBy`、`height`、`headerHash`、`pageLength`，增加上一页返回的 `cursor`。cursor 不透明，客户端不得解析或修改。

### 客户端同步与重组

客户端为已完整同步的 hash 集合保存少量由新到旧的 `(snapshotHeight, snapshotHeaderHash)` 链点；服务端一次只接收当前尝试的一对 `height`、`headerHash`，不接收客户端的链点列表。新加入钱包、尚未全量同步的 hash，不能沿用其他 hash 的增量高度，否则会遗漏其历史 coin。

客户端先从最新的已保存链点尝试。不匹配时依次尝试更早的点；都不匹配则省略 `height`、`headerHash` 做全量。匹配点只需是双方共同历史点，不必精确等于分叉高度。客户端回滚该点之后确认的 coin，并撤销该点之后的花费，再应用本次返回的状态。

**收齐全部页面前不得提交任何一页。**所有页的 `snapshotHeight`、`snapshotHeaderHash` 应一致；末页到达后，在同一客户端事务中完成回滚、应用结果与保存新链点。全量查询则用完整结果替换所查 hash 集合的本地 coin 集合。网络中断可重试相同 cursor；快照失效则丢弃尚未提交的页面，重新开始。

## `POST /Wallet/coins/by-ids`

按明确的 coin ID 批量取得状态，适合核查指定 coin，或取得已花费 coin 的 puzzle reveal 与 solution。

```json
{"coinIds":["49d86d00f54860ec6f08b60203537a572b7525e1f81e6a6813ce55083f487fe4"]}
```

`coinIds` 必填，1–1000 个；不分页。响应仍为 `snapshotHeight`、`snapshotHeaderHash`、扁平的 `coins` 数组。结果按请求 ID 的顺序返回；重复 ID 只返回一次，以首次出现的位置为准。未找到的 ID 不返回占位对象，客户端对比请求与响应即可得知。已花费记录和 `by-hashes` 一样，平级返回 `puzzleReveal`、`solution`；未花费记录不返回。此入口不返回 `matchedHashes` 或 `nextCursor`。

默认查询最新快照。如需与先前取得的 `by-hashes` 结果严格对齐，可在请求中**成对**加入 `snapshotHeight`、`snapshotHeaderHash`，按这个仍在当前主链上的快照查询：该高度之后确认的 coin 不返回；该高度之后才花费的 coin 返回 `spentBlockIndex:0`，且不返回 puzzle reveal、solution。响应仍带实际使用的快照高度和 hash。

`by-ids` 不接受 `hashes`、`matchBy`、`height`、`headerHash`、`pageLength`、`cursor` 等 `by-hashes` 专用字段。

## `GET /Wallet/blocks/stream`

客户端使用 SSE 订阅区块通知。请求不带高度、链点或请求体；服务端响应 `Content-Type: text/event-stream`。每当本服务观察到 Chia 主链新增区块，就发送一条 `block` 事件，交易区块与非交易区块都发送：

```text
event: block
data: {"h":9709747,"t":1}

```

`h` 是区块高度；`t` 为数字 `1` 表示 Chia 交易区块，`0` 表示非交易区块。事件只通知客户端有区块变化，不包含 coin、区块头 hash 或交易详情；客户端需要数据时调用相应查询接口。客户端不能仅凭 `t:1` 判断该区块有与自己有关的 coin 变化。

此订阅不保证历史消息补发。首次连接和断线重连后，客户端应通过现有 coin 同步流程核对自己的已完成链点，补齐连接前或断线期间遗漏的变化。收到高度跳跃、重复或回退时，也应重新查询链状态并按“客户端同步与重组”一节处理；同一高度的通知不代表相同区块。SSE 连接期间服务端可发送注释心跳，客户端忽略即可。客户端不得把通知高度直接当作已完成同步的 checkpoint。

## 接口验收要点

- 两个入口对同一 coin 返回相同的 coin 状态；已花费 coin 的 `puzzleReveal`、`solution` 与其他字段平级，未花费 coin 均不返回这两项。
- `spentBlockIndex` 单独表达花费状态；响应不出现 `spent`。金额是无 `0x` 的无符号十六进制字符串，所有 hash、ID 和序列化 CLVM 十六进制均无 `0x`。
- `by-hashes` 对跨 hash、跨 puzzle hash/hint 的同一 coin 只返回一次；`matchedHashes` 仅列出与 coin 的 `puzzleHash` 不同的命中 hash，相同时不返回该值，空列表时省略字段。
- 大结果能以 cursor 取到全部记录；增量查询、快照高度/hash、链重组后的 409 与客户端回滚流程符合本指南。`by-ids` 指定快照时不能混入该快照之后的状态。
- 无法取得已花费 coin 的 puzzle/solution 时返回 `spend_unavailable`，不返回空字符串或部分成功响应。

## 错误与完整性

服务端不能把不同链快照的 coin 状态和 puzzle/solution 拼成成功响应。已花费 coin 的真实 puzzle reveal 或 solution 无法取得时，整页或整次查询返回 `spend_unavailable`，**不返回成功的部分结果，也不以空字符串替代**。客户端可稍后重试；持续不可用的历史数据须单独处理。

| HTTP / `code` | 客户端处理 |
| --- | --- |
| 200 | `by-hashes` 继续取页并在末页一次性提交；`by-ids` 使用完整响应 |
| 409 `server_behind` | 请求链点比服务端新 1–10 块；等待后重试同一点。响应含 `requestedHeight`、`serverHeight` |
| 409 `height_hash_mismatch` | `by-hashes` 请求的链点已不在主链；尝试更早的已保存链点，必要时全量 |
| 409 `snapshot_mismatch` | 续页快照或 `by-ids` 指定快照已失效；丢弃未提交结果并重新请求 |
| 400 `invalid_height` | 请求高度比服务端高超过 10 块；核查本地链点。响应含请求与服务端高度 |
| 其他 400 | 检查十六进制格式、数量限制、必填字段、游标及续页参数 |
| 502 `spend_unavailable` | puzzle reveal 或 solution 暂无法取得；本次无部分成功结果，稍后重试 |

## 其他继续维护的接口

这些接口继续沿用**现有**请求和响应格式；上文无 `0x` 前缀的规则不改变它们。

| 接口 | 请求 | 响应及注意事项 |
| --- | --- | --- |
| `POST /Wallet/pushtx` | JSON `{"bundle":{...}}`；bundle 含 `aggregated_signature`、`coin_spends`，spend 含 `coin`、`puzzle_reveal`、`solution` | JSON `{"success":true}`；失败时 `success:false` 且可能有 `error`，按 HTTP 状态处理。提交交易可能产生链上效果，重试由客户端根据交易状态决定 |
| `POST /Wallet/offers` | JSON `{"offer":"<offer字符串>"}` | 成功为 HTTP 200，响应体为空；失败可能为 400 或 502，文本错误信息 |
| `GET /Wallet/network` | 无请求体 | JSON：`name`、`prefix`、`chainId`、`symbol`、`decimal`、`explorerUrl`；来自服务端网络配置 |
| `GET /Misc/prices` | 无请求体 | JSON 数组，元素含 `source`、`from`、`to`、`price`、`time`；当前只提供 XCH→USD，返回的是上次缓存报价 |
| `GET /Misc/version` | 无请求体 | `text/plain` 版本字符串，例如 `0.0.1.0`，不是 JSON 对象 |

`GET /Misc/taildb` 已过时，未来不再维护；现有路由暂供旧客户端使用，新客户端不要依赖其数据或接入该接口。

`/Wallet/pushtx` 的 `bundle.coin_spends` 为数组；每项的 `coin` 含 `amount`、`parent_coin_info`、`puzzle_hash`，还含 `puzzle_reveal`、`solution`、`confirmed_index`、`spent_index`、`timestamp`。这些字段沿用现有接口的 JSON 命名与结构；客户端应提交有效的已签名 spend bundle。
