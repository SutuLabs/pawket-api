# Pawket 新客户端 API 接入指南

更新日期：2026-12-14。本文面向新客户端开发；接口以当前 WalletServer 实现为准。测试入口为 `https://apijpu.pawket.app/`。所有路径均相对于服务根地址，POST 请求使用 `Content-Type: application/json`。

## 接口取舍

| 状态 | 方法与路径 | 用途 |
| --- | --- | --- |
| 继续维护 | `POST /Wallet/coins` | 按 puzzle hash 或 hint 获取 coin；分页、增量同步、链重组恢复 |
| 继续维护 | `POST /Wallet/pushtx` | 提交交易 |
| 继续维护 | `POST /Wallet/offers` | 上传 offer |
| 继续维护 | `GET /Wallet/network` | 获取网络配置 |
| 继续维护 | `GET /Misc/prices` | 获取 XCH/USD 最近一次缓存价格 |
| 继续维护 | `GET /Misc/taildb` | 获取服务内置的 CAT/Tail 列表 |
| 继续维护 | `GET /Misc/version` | 获取 API 程序版本 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/records` | 旧 coin 查询；由 `/Wallet/coins` 承接 coin 同步 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/get-puzzle` | 旧 puzzle 查询 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/get-coin-solution` | 旧 coin solution 查询 |
| 准备淘汰，新客户端不要调用 | `POST /Wallet/get-block` | 旧区块查询 |

`/Name/*`、`/Inscription/*`、`/Wallet/analysis` 及试验接口 `/Wallet/records-page` 已无路由。`get-puzzle`、`get-coin-solution`、`get-block` 当前没有指定的新 API 替代；若新客户端仍需这些数据，应先确认产品需求和获取方案，不要依赖准备淘汰的路由。

## `POST /Wallet/coins`：coin 同步

每次查询**一个** 32 字节 hash。多个地址由客户端分别查询，且每个查询独立保存同步点。请求字段如下：

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `puzzleHash` | string，必填 | 64 位十六进制 hash，可带 `0x` 前缀。作为本次查询的地址或 hint 值 |
| `matchBy` | string | `puzzleHash`、`hint` 或 `both`，默认 `puzzleHash`；`both` 按 coin ID 去重 |
| `height` | uint | 上次成功保存的同步点高度；与 `headerHash` 成对提供 |
| `headerHash` | string | 该高度的区块头 hash；与 `height` 成对提供 |
| `pageLength` | int | 每页记录数，默认 100，范围 1–1000 |
| `cursor` | string | 上一页返回的 `nextCursor`；首批请求不填 |

不传 `height` 和 `headerHash` 是**全量查询**；同时传入两者是从该链点到当前快照的**增量查询**。增量结果包含该链点之后新确认的 coin，也包含该链点之后花费状态变化的 coin。接口始终提供已花费与未花费记录，不接受旧 `includeSpentCoins`、`coinType`、`includeAnalysis`、`startHeight`、`endHeight` 等字段；额外字段会被拒绝。`matchBy` 的取值区分大小写。

首次查询示例：

```json
{"puzzleHash":"0x0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155","matchBy":"both","pageLength":100}
```

已有同步点时，在首次请求中增加 `height` 和 `headerHash`，例如：

```json
{"puzzleHash":"0x0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155","matchBy":"both","height":9000100,"headerHash":"0x<该高度真实的64位十六进制区块头hash>","pageLength":100}
```

上例中的高度和区块头 hash 仅示意字段位置，实际请求必须使用先前响应保存的一对值。成功响应形状：

```json
{
  "snapshotHeight": 9709746,
  "snapshotHeaderHash": "0x8bbd4a74fe5599c133e900dcd72728c3d353851c0a9810bea1ee75b6bc0caa67",
  "coins": [
    {
      "puzzleHash": "0x0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155",
      "records": [
        {
          "coin": {
            "parentCoinInfo": "0x...",
            "puzzleHash": "0x...",
            "amount": {"isEven": false, "isOne": true, "isPowerOfTwo": true, "isZero": false, "sign": 1},
            "amountHex": "01",
            "name": "49D86D00F54860EC6F08B60203537A572B7525E1F81E6A6813CE55083F487FE4",
            "coinId": "SdhtAPVIYOxvCLYCA1N6Vyt1JeH4HmpoE85VCD9If+Q="
          },
          "confirmedBlockIndex": 2717527,
          "spentBlockIndex": 2717527,
          "spent": true,
          "coinbase": false,
          "timestamp": 1666448600,
          "dateTimestamp": "2022-10-22T14:23:20Z"
        }
      ]
    }
  ],
  "nextCursor": "<不透明字符串>"
}
```

`coins` 是分组数组；无记录时为 `[]`。每个 `records` 元素的 `coin.name` 是十六进制 coin ID，`coin.coinId` 是**同一 ID 的 Base64 字节串**，不要把后者当十六进制字符串。`coin.amount` 是 BigInteger 的属性对象，**不是数值金额**；金额文本在 `coin.amountHex`。客户端应使用可精确表示大整数的方式解析金额（例如 JavaScript `BigInt("0x" + amountHex)`），不能依赖 JavaScript `Number` 保存 mojos。`spentBlockIndex` 为 0 且 `spent=false` 表示截至该快照未花费。`confirmedBlockIndex` 与 `spentBlockIndex` 是客户端回滚 coin 状态需要保存的高度。响应不提供 `balance`、`balanceInfo`、`coinType` 或 `analysis`；余额需由客户端对未花费 coin 求和，分类或 DID 分析须另行设计。

### 续页与本地提交

只要响应含 `nextCursor`，就用**同一** `puzzleHash`、`matchBy`、`height`、`headerHash`、`pageLength` 再请求，并把它放入 `cursor`。不要解析或修改 cursor。末页不含 `nextCursor`；所有页的 `snapshotHeight` 与 `snapshotHeaderHash` 应一致。记录按 `max(confirmedBlockIndex, spentBlockIndex)` 降序排列，同高度按 coin ID 降序；不要以此顺序代替 coin ID 去重。

在收齐全部页面前，**不要把任何一页当成已完成的同步结果写入钱包状态**。先把本次页面暂存；成功取得末页后，在一次本地事务中应用 coin 变更并保存新 `(snapshotHeight, snapshotHeaderHash)`。网络中断时可以用原请求及 cursor 重试该页；若服务端报告快照失效，则丢弃这次未完成的页面，从已保存的同步点重新开始。

### 链重组与错误处理

客户端自己保存一个按高度从新到旧排列的、数量不必很多的已完成同步点列表。每次增量查询先发送最新一对 `(height, headerHash)`；服务端**不接收同步点列表**。

| HTTP / `code` | 客户端动作 |
| --- | --- |
| 200 | 继续取页；末页后一次性提交本次结果 |
| 409 `server_behind` | 服务端比所请求高度低 1–10 块；等待后重试**同一**同步点。响应含 `requestedHeight`、`serverHeight` |
| 409 `height_hash_mismatch` | 该高度的主链头 hash 已不同；尝试客户端保存的下一个更早同步点。若都不匹配，省略高度/hash 做全量查询 |
| 409 `snapshot_mismatch` | 续页的快照不再有效；丢弃未提交的页面，从已保存的同步点重新请求 |
| 400 `invalid_height` | 请求高度超过服务端当前高度 10 块以上；核查本地同步点及服务端选择。响应含两个高度 |
| 其他 400 | 检查请求字段、hash 格式、页长、cursor 或续页参数是否变化 |

找到匹配的旧同步点后，客户端先回滚该点之后的本地 coin 状态：删除之后确认的 coin，撤销之后发生的花费；再应用本次返回的 coin 状态。回滚、应用及新同步点保存必须是**同一事务**。匹配点不必恰好是分叉高度，只须仍在当前主链上。全量查询完成时，用本次完整结果替换该查询对象的本地 coin 集合。保存的区块头 hash 只用于验证链点；仅保存 hash 而不保存 coin 的确认/花费高度，无法正确回滚。

## 其他继续维护的接口

| 接口 | 请求 | 响应及注意事项 |
| --- | --- | --- |
| `POST /Wallet/pushtx` | JSON `{"bundle":{...}}`；bundle 含 `aggregated_signature`、`coin_spends`，spend 含 `coin`、`puzzle_reveal`、`solution` | JSON `{"success":true}`；失败时 `success:false` 且可能有 `error`，按 HTTP 状态处理。提交交易可能产生链上效果，重试由客户端根据交易状态决定 |
| `POST /Wallet/offers` | JSON `{"offer":"<offer字符串>"}` | 成功为 HTTP 200，响应体为空；失败可能为 400 或 502，文本错误信息 |
| `GET /Wallet/network` | 无请求体 | JSON：`name`、`prefix`、`chainId`、`symbol`、`decimal`、`explorerUrl`；来自服务端网络配置 |
| `GET /Misc/prices` | 无请求体 | JSON 数组，元素含 `source`、`from`、`to`、`price`、`time`；当前只提供 XCH→USD。返回的是**上次缓存报价**，不保证每次调用都即时更新 |
| `GET /Misc/taildb` | 无请求体 | JSON 数组，条目含 `id`、`name`、`code`、`description`、`category`、`uri`；为服务端内置列表 |
| `GET /Misc/version` | 无请求体 | `text/plain` 版本字符串，例如 `0.0.1.0`，不是 JSON 对象 |

`/Wallet/pushtx` 的 `bundle.coin_spends` 为数组；每项的 `coin` 含 `amount`、`parent_coin_info`、`puzzle_hash`，还含 `puzzle_reveal`、`solution`、`confirmed_index`、`spent_index`、`timestamp`。这些字段沿用现有接口的 JSON 命名与结构。客户端应提交实际签名并构造有效 spend bundle；不要用空 bundle 测试成功路径。

客户端可以继续使用这六个接口，但不要把 `/Wallet/records`、`/Wallet/get-puzzle`、`/Wallet/get-coin-solution`、`/Wallet/get-block` 纳入新功能。服务端当前仍保留这些旧路由，供已有客户端过渡使用。
