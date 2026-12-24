# Pawket WebSocket API 设计

更新日期：2026-12-24。状态：设计待确认，尚未实现。本文作为 WebSocket 开发与验收的契约；现有 HTTP 接口见 [客户端接入指南](CLIENT-API.md)。

## 连接与消息

统一入口为 `/Wallet/ws`。测试环境计划地址：`wss://apijpu.pawket.app/Wallet/ws`，当前尚不可调用。每个钱包客户端通常建立一条连接，同时完成查询、订阅和交易提交。

使用 UTF-8 JSON 文本消息。客户端请求包含连接内唯一的整数 `id`、`method` 和可选的 `params`；同一连接内允许并发请求，响应顺序不保证与请求顺序一致。

```json
{"id":1,"method":"coins.byHashes","params":{"hashes":["<64位十六进制hash>"],"matchBy":"both","pageLength":100}}
```

成功响应包含原请求 `id` 和非 null 的 `result`，失败响应包含原请求 `id` 和 `error`，两者互斥。没有业务数据的操作也返回明确的结果对象，不使用 `result:null`：

```json
{"id":1,"result":{"snapshotHeight":9730000,"snapshotHeaderHash":"<64位十六进制hash>","coins":[]}}
```

```json
{"id":1,"error":{"code":"height_hash_mismatch","message":"Requested chain point is no longer on the main chain."}}
```

客户端按 `error.code` 处理错误，不解析 `message`。复用 HTTP 接口的业务错误名称；协议错误使用 `invalid_request`、`unknown_method`，资源限制使用 `busy`。无法识别请求 ID 时，错误响应的 `id` 为 `null`。

推送使用 `subscription`、`event` 和 `data`，不带请求 `id`。订阅标识仅在当前连接有效。

## 方法清单

| 方法 | 用途 |
| --- | --- |
| `coins.byHashes` | 主链 coin 查询，复用 `POST /Wallet/coins/by-hashes` 的参数、分页、响应和错误语义 |
| `coins.byIds` | 主链 coin 查询，复用 `POST /Wallet/coins/by-ids` |
| `coins.subscribe` | 订阅关注 coin 的主链变化与 mempool 状态 |
| `blocks.subscribe` | 订阅主链区块通知 |
| `prices.get` | 返回本地 SQLite 中最近一次缓存的 XCH/USD 价格，复用 `/Misc/prices` 的刷新策略和结果 |
| `network.get` | 返回 `/Wallet/network` 的网络配置 |
| `version.get` | 返回程序版本及 WebSocket 协议版本：`{"apiVersion":"…","protocolVersion":1}` |
| `tx.push` | 提交交易，参数与结果复用 `/Wallet/pushtx` |
| `offers.upload` | 上传 offer，参数复用 `/Wallet/offers`，成功返回 `result:{"uploaded":true}` |
| `subscriptions.cancel` | 参数 `{"subscription":"s1"}`，成功返回 `result:{"subscription":"s1","canceled":true}`；订阅不存在则返回 `subscription_not_found` 错误 |

无参数的方法可省略 `params`。不引入已过时的 records、get-block、taildb 等接口。HTTP 与 WebSocket 应共用业务服务、查询限制、价格缓存和 Chia RPC 实现。

取消订阅必须区分实际取消与不存在，示例：

```json
{"id":4,"result":{"subscription":"s1","canceled":true}}
```

```json
{"id":5,"error":{"code":"subscription_not_found","message":"Subscription does not exist on this connection."}}
```

订阅标识仅在所属连接有效；不存在、已取消或来自其他连接的标识均返回 `subscription_not_found`。重复取消不再视为成功。取消成功响应之后，服务端不再发送该订阅的新事件；响应之前已发出的在途事件由客户端忽略。

## 字段与主链查询

coin 字段遵循现有新接口契约：统一使用 `coinId`，金额使用 `amountHex`；所有 hash、ID、CLVM 十六进制无 `0x` 前缀。已花费 coin 的 `puzzleReveal`、`solution` 与其他字段平级。`matchedHashes` 只列出与 coin 自身 puzzle hash 不同的匹配请求 hash。

`coins.byHashes` 仍按 cursor 分页；默认每页 100，最大 1000。各页快照高度与 hash 必须一致，客户端收齐后再一次性应用数据并保存链点。重组时沿用现有客户端自行回退链点的协议。WebSocket 不替客户端保存 checkpoint 列表。

## Coin 订阅

```json
{"id":2,"method":"coins.subscribe","params":{"hashes":["<hash>"],"matchBy":"both","coinIds":["<coin ID>"],"sources":["chain","mempool"]}}
```

`hashes` 与 `coinIds` 至少有一组非空；hash 最多 100 个，coin ID 最多 1000 个，均须为 64 位无前缀十六进制，组内不得重复。`matchBy` 为 `puzzleHash`、`hint`、`both`，默认 `puzzleHash`。`sources` 默认为两者，可指定其中之一。所有筛选条件取并集，同一交易内的同一 coin 变化只返回一次。

hash 订阅用于发现未知的新 coin；coin ID 订阅用于跟踪已知的特定 coin，避免要求客户端先取得该 coin 的 puzzle hash。

```json
{"id":2,"result":{"subscription":"s1"}}
```

每次调用创建一个新订阅；修改筛选条件时先取消旧订阅，再创建新订阅。订阅成功响应先于该订阅的事件发送。客户端忽略已取消订阅的在途事件。

### 主链变化

```json
{"subscription":"s1","event":"chain.changed","data":{"h":9730001}}
```

通知表示关注的 coin 可能发生主链变化，不携带完整 coin 数据。客户端通过 `coins.byHashes` 或 `coins.byIds` 核实。同一订阅的短时间变化可以合并；客户端查询期间再次收到通知，应在查询完成后继续同步。

订阅建立后客户端应立即查询一次主链状态，覆盖建立订阅之前的变化。重组时必须通知可能受影响的订阅；若无法精确确定受影响者，则通知所有启用 chain 的订阅。通知高度不能直接保存为已完成同步链点。

### Mempool 初始状态与 100 条上限

初始状态只包含本订阅命中的内容。**每个订阅最多支持 100 条 coin 变化，不分页、不返回 cursor。**一条变化指一个交易中的一个 `create` 或 `spend` coin；同一 coin 同时被创建与花费计两条，同一变化命中多个筛选条件只计一次。此限制不是 100 笔交易，因为一笔交易本身可能创建大量 coin。

```json
{"subscription":"s1","event":"mempool.snapshot","data":{"items":[{"txId":"<tx ID>","creates":[{"coinId":"<coin ID>","parentCoinId":"<coin ID>","puzzleHash":"<hash>","amountHex":"80"}],"spends":[]}]}}
```

初始快照最多一条消息，空结果发送 `items:[]`，随后发送：

```json
{"subscription":"s1","event":"mempool.ready","data":{}}
```

客户端在收到 ready 后，才用完整结果替换该订阅的旧临时状态。服务端必须保证初始快照与后续增删有一致的交接点，交接期间发生的变化排在 ready 之后发送。

**超过 100 条时不静默截断。**服务端发送以下错误，结束该订阅的 mempool 推送，客户端清除该订阅的临时状态。若同时订阅 chain，chain 通知继续；WebSocket 连接及其他订阅不受影响。客户端可缩小筛选范围后重新订阅。

```json
{"subscription":"s1","event":"mempool.error","data":{"code":"mempool_limit_exceeded","limit":100}}
```

同样的限制适用于持续推送：若一次更新会使当前匹配的 coin 变化总数超过 100，也发送上述错误并停止该订阅的 mempool 推送。这保证初始状态与运行期间采用相同的支持边界。

### Mempool 增删

交易进入池后发送命中的 coin 变化，字段与 snapshot 内条目一致：

```json
{"subscription":"s1","event":"mempool.added","data":{"txId":"<tx ID>","creates":[],"spends":[{"coinId":"<coin ID>","parentCoinId":"<coin ID>","puzzleHash":"<hash>","amountHex":"80"}]}}
```

交易离开池后发送：

```json
{"subscription":"s1","event":"mempool.removed","data":{"txIds":["<tx ID>"]}}
```

客户端按 txId 撤销临时变化；重复 added 应覆盖同 txId 的旧临时条目，移除不存在的 txId 可忽略。只返回命中的 coin，不返回该交易全部无关输入输出。同交易内创建并花费的临时 coin 两侧都可出现，客户端计算临时净变化时应抵消，不能重复计入余额。

mempool 内容不写入已确认 coin 的确认/花费高度。移出池不代表交易确认，服务端不猜测移除原因；正式状态由主链查询确定。收到交易区块通知后，客户端应继续主链同步。

## 区块订阅

```json
{"id":3,"method":"blocks.subscribe"}
```

成功返回订阅标识，后续发送：

```json
{"subscription":"s2","event":"block","data":{"h":9730001,"t":1}}
```

`h` 为高度，`t` 为数字 0/1，表示非交易区块/交易区块。请求不传高度，不提供历史补发；同高度主链替换或高度回退也应通知。语义沿用 `/Wallet/blocks/stream`。

## 上游数据与共享计算

当前测试节点 Chia 2.7.5 的钱包 P2P 协议支持按 hash/hint/coin ID 发送 mempool 增删通知，但管理 RPC/daemon WebSocket 没有通用 mempool 新增通知出口。本方案采用单实例后台 RPC 轮询，初始建议间隔 1–2 秒，调用不重叠，并以有限并发获取新增交易详情。不得按客户端连接分别扫描 mempool。

后台读取 `get_all_mempool_tx_ids`，对新增 ID 调用 `get_mempool_item_by_tx_id`，对消失 ID 移除索引。复用节点已计算的 additions、removals 与 CREATE_COIN 条件，不在 API 重复执行交易 puzzle。创建 coin 的 32 字节 hint 从条件取得；花费已有 coin 的 hint 从 Chia 只读 hint 索引取得；同一池内临时 coin 的 hint 从共享索引取得。共享索引覆盖 puzzle hash、hint、coin ID，供全部订阅复用。

初始化或重新连接 Chia 时先重建一致的池状态；详情查询期间交易消失属于正常竞态，不应产生虚假成功条目。部分获取失败时不能把残缺池当作完整快照发布，应重试或使受影响 mempool 订阅失效，要求重建。

轮询可能遗漏两次检查之间进入又离开的交易。接口保证的是本节点已观察到的池状态，不保证捕获每一次短暂变化或代表全网池状态。断开上游后不能继续把旧缓存作为当前状态推送。

## 断线恢复、并发与资源边界

不提供跨连接消息重放。重连后重新订阅，主链从客户端最后完成的高度/hash 恢复，mempool 接收新快照并替换旧状态。未完成查询可重新发送；`tx.push` 中途断开不代表提交失败，客户端应根据交易标识核查，不能把请求 id 当作跨连接提交去重标识。

服务端每个连接只有一个发送者，以有界队列发送完整 JSON 消息；查询并发、订阅数、消息字节数和发送等待时间均须设限。慢客户端积压到上限时关闭连接并要求重连，不能静默丢掉 mempool 增删。心跳与重连采用有限间隔和退避，释放断开连接的订阅与查询任务。

100 条 mempool 上限限制单订阅输出，不能代替全局索引内存、连接数和 RPC 工作量限制。具体配置默认值在实现前确定并记录。大 puzzle/solution 响应使用既有查询条数限制并额外校验消息大小；超过限制返回明确错误，不能无限排队。

## 实现验收

- 查询方法与相应 HTTP 接口业务结果一致，AOT JSON 序列化保持字段与金额格式。
- 并发请求响应按 id 对应；订阅响应、初始快照、ready、增删顺序正确。
- 操作成功返回明确结果对象；取消存在的订阅返回 canceled，取消不存在或已取消的订阅返回 subscription_not_found。
- puzzle hash、hint、coin ID 匹配及跨条件去重正确，花费 coin 的历史 hint 能匹配。
- 100 条成功、101 条明确报错，不分页，不截断伪装完整；运行期间越限行为一致。
- 交易创建、花费、池内创建后花费、移出池、区块确认及重组均不污染已确认状态。
- 客户端/Chia 断连、重连、详情查询竞态与慢客户端不会造成无限积压或静默状态损坏。
- 多客户端复用上游观察与索引；压测观察 API 内存、RPC 并发和通知延迟。
