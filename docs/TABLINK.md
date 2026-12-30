# Tablink 只读日程协议 v1

适用于 Scheduler Windows Review v20 和 Android 0.3.1（versionCode 5）。本文供 Tablink T13–T16 对接。Scheduler 已提供两个独立 HTTPS 来源，固件、管理网页、首选源、30 分钟定时器与设备缓存仍由 Tablink 实现。协议不要求摆件回放实体或运行日历计算器。

**开发基线**　使用配套版本，`protocol=1`。v19 / 0.3.0 的默认读取方式仍可用，但这两版没有兑换前约束和可调页长。新客户端按下文发送 `expected_role` 和 `max_bytes`。无需改动 Scheduler 源码或使用真实账户即可[本机联调](#本机双端联调)。

## 用户操作

1. 两端安装配套版本。Windows 打开「设置 → 同步 → 配对只读显示设备」。要连接手机，在 Android 的「局域网同步与配对 → 分享给摆件」点「开启 5 分钟分享」。可以分别配对两端。手机无需先连接电脑。
2. 在摆件管理页为对应来源导入二维码或粘贴票据。只使用标有只读权限的票据。Windows 的「配对 Android 手机」授予双向权限，不能交给摆件。每个来源只保留最新的一张一次性票据。两端界面签发的票据都在 5 分钟后过期。
3. 配对后立即拉取。Windows 运行期间可以定时拉取。手机分享只监听当前 Wi-Fi 或有线网络的一个局域网 IPv4 地址。保持 Scheduler 打开，在分享结束前手动拉取。安卓系统暂停或结束进程、切网可能导致不可达。下一次开启会尽量重用原端口和证书。地址变化时先核对证书和来源 ID，再保存新地址。
4. 停止分享、到期或结束进程后手机停止提供访问。已授权摆件保留在列表中，可在关闭时单独撤销。再次开启无需重复配对。Windows 的「已配对设备」也可以逐台撤销。撤销后下次请求失效，不会删除摆件上已缓存的内容，也不影响另一端。

## 配对与连接

以下地址、票据及占位值都只用于说明，不能用于实际认证。所有 URL 均通过 HTTPS 访问。设备应分别保存来源类型、来源 ID、完整指纹、地址、独立设备 ID、令牌和缓存。不要把令牌交给浏览器或写入日志。

```json
{"code":"012345","endpoints":["192.0.2.10:8443"],"fp":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","role":"display"}
```

- `code` 是保留前导零的 6 位字符串。QR 的 `role` 供识别，实际权限来自服务端签发记录。设备 ID 取独立随机标识，1–128 个 ASCII 字母、数字、连字符、下划线或点，不用单独的点、双点或来源 ID。名称为 1–128 个字符，不含控制字符。
- 请求前固定叶证书 DER 的 SHA-256 完整十六进制指纹。多地址可先无凭据访问 `GET /lan/v1/ping`，预期为 HTTP 401 和文本 `missing bearer token`。只向一个指纹匹配的地址提交一次配对码。禁止代理与重定向。指纹变化时保留缓存，停止自动拉取，人工核对后重新配对。
- Windows 桌面客户端在受保护的本机接口 `POST /api/v1/sync/pairing-ticket` 提交 `{"ttl_secs":300,"role":"display"}`。手机分享通过 UniFFI 本地发票。摆件不得访问桌面本机 API。签发新票据会替换未兑换的旧票据。连续 5 次错码后需重新签发。

```http
POST /lan/v1/pair HTTP/1.1
Host: 192.0.2.10:8443
Content-Type: application/json

{"pairing_code":"012345","device_id":"desk-example","device_name":"书桌","expected_role":"display"}
```

Tablink 每次兑换都传 `expected_role:"display"`，包括手填票据。已知原来源 ID 且只允许同一来源重新配对时，加 `"expected_server_id":"win-example"`。首次配对省略该字段，二维码里没有来源 ID。两项约束对旧客户端可选，权限始终来自票据。有效票据与指定角色或来源不符返回 409，不消耗票据、不更换已有令牌。重新签发或成功兑换同角色同设备 ID 后，分别使旧票据或旧授权失效。响应丢失时先测试已有授权，必要时重新签发。不要自动改角色或去掉约束重试。

```json
{
  "role":"display",
  "server_device_id":"win-example",
  "device_token":"<redacted>",
  "cert_fingerprint_sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "hmac_proof_hex":"<redacted>"
}
```

按现有 Scheduler 配对协议，用六位码的 UTF-8 字节作为 HMAC-SHA256 密钥，消息为小写完整指纹、ASCII 冒号、令牌的顺序拼接。比对小写十六进制证明和实际握手指纹，确认角色为 `display`。保存响应的 `server_device_id`。之后请求都带 `Authorization: Bearer <device_token>`。使用已认证的 `GET /lan/v1/ping` 校验设备和来源身份。

```json
{"status":"ok","device_id":"desk-example","server_device_id":"win-example","role":"display"}
```

Windows 对 `display` 禁止 `POST /lan/v1/sync`，即使 `ops` 为空。Android 分享没有该路由。Windows 的 `sync` 令牌只供手机双向同步，批次和每条操作的设备 ID 必须与令牌一致。角色不同的设备不能覆盖已有同 ID 配对。设备名仅用于显示。

## 读取日程

```http
GET /lan/v1/display/agenda?tzid=Asia%2FHong_Kong&max_bytes=4096 HTTP/1.1
Host: 192.0.2.10:8443
Authorization: Bearer <device_token>
```

| 参数 | 约定 |
| --- | --- |
| `tzid` | 必填 IANA 时区，两个来源用同一个值，建议与 Windows Canvas 设置一致。服务器根据当前 UTC 时间在该时区计算今天，固定返回今天至第 7 天，首尾都算。不接受任意起止日期。 |
| `max_bytes` | 可选十进制整数，2048–16384，省略为 16384。限制成功响应正文的 UTF-8 字节数，包含封装和续页信息。整个批次固定，不含头部、TLS 和 JSON 解码开销。越界返回 400。 |
| `known` | 首次省略。之后可带最多 8 个 `YYYY-MM-DD:version`，以英文逗号分隔，按 URL 查询参数编码。只使用同一来源、同一时区且已完整落盘的日版本。换日可以保留昨天的 8 个版本，窗口外的条目会被忽略。 |
| `page` | 首次省略。后续页原样传上页的 `next` 并做 URL 编码。其余参数和顺序保持一致。不要在翻页期间更新 `known`。 |

[拆页样例](../fixtures/tablink/pages.json) 用真实编码器生成。`max_bytes=2048`，无 `known`。每个 `pages[i]` 的 `page` 是本次查询值，null 时省略，`bytes` 为紧凑 UTF-8 正文字节数，`body` 为 HTTP 200 返回对象。3 页分别为 1976、1925、1034 字节。第一天的 16 项按 9 + 7 拆分，第二页起始 `offset=9`。样例文件为方便阅读额外缩进，不能按文件大小判断是否超限。

完整的 [合成请求参数与响应样例](../fixtures/tablink/agenda.json) 可直接供测试读取。`windows` 是全量响应，`known` 可直接作为后续请求参数值。使用同一组版本，`unchanged` 没有变更，`rollover_without_edit` 只有新进入的一天，`after_delete` 用空数组清掉当天最后一项。`android_before_delete_sync` 是较旧副本，`android_pending` 有离线编辑。下例是其中的删除响应。

```json
{
  "protocol":1,
  "source":{
    "kind":"windows","id":"win-example","authority_id":"win-example",
    "history_id":"00000000-0000-4000-8000-000000000001",
    "cursor":2,"synced_at":null,"pending":false,"conflicts":false
  },
  "tzid":"Asia/Hong_Kong","start":"2026-09-07","end":"2026-09-14",
  "full":false,
  "snapshot":"54c8e75491f06c5cdc1e8e24ffdb44abdbe41cbf652247c6355f07454e349186",
  "days":[{
    "date":"2026-09-07","version":"f302783ea3a39b8da2b301087bf85896e88da1cb7b651852ff1aab7d67cc079f",
    "offset":0,"total":0,"items":[]
  }],
  "next":null
}
```

### 分页、空日与提交

- HTTP 200 返回 UTF-8 JSON，单页正文不超过请求上限，最大 16 KiB。`full` 对整个批次生效，无有效缓存时请求全量。按 `date` 和 `version` 暂存每一天，`offset` 是此片段首项在完整日内的下标，从 0 开始。`total` 是当日项目总数。可跨页拆分同一天，检查连续性、版本与总数。不能将部分列表当成完整日。
- `next` 为非空字符串时继续拉取。每页的 `protocol`、`source`、`snapshot`、`tzid`、`full` 和覆盖范围必须一致。`next:null` 才是末页。全量合并后必须有 8 天。增量时不出现的日期沿用已声明的缓存，`items:[]` 且 `total:0` 明确清空当天。`days:[]` 表示没有变化。合并后核对 8 个自然日均完整，再原子替换该来源缓存，移除窗口外内容。断网或校验失败保留上次完整缓存。
- 每次请求都会按当前本地日期重新求值。每日版本是来源 ID、时区、日期和展示内容的摘要，只用于相等判断。不要比较不同来源的版本、依赖游标跳过换日，或用设备清理动作产生写操作。

### 项目字段

每项有稳定的 `id`、`kind`、`title`。可选 `start`、`end`、`location`、`flags`。日期由外层 `date` 给出。课表和事件按本地墙上时间显示，时间精度为分钟。没有 `start` 表示全天或横幅。截止项只给截止时刻。跨午夜前段用 `24:00` 结束，续段从 `00:00` 开始并带 `continuation`。跨天切片可以共用同一实例 ID，按日处理。

| `kind` | 含义 |
| --- | --- |
| `course`、`exam`、`activity`、`personal` | 课程、考试、活动、个人日程 |
| `holiday`、`no_classes`、`substitution` | 假期、停课横幅、调休横幅 |
| `deadline` | 未完成的 Canvas 任务。定时项按 `tzid` 投影，全天项保留原日期，手动显示日优先 |

其他标志有 `moved`、`modified`、`substituted`、`display_date`。课程调停课及重复例外由 `schedule-core` 计算。原位置占位项、已完成截止项、备注、座位、附件、邮件、订阅链接及凭据均不进入展示响应。标题和地点仍可能含私人信息，只给可信设备授权。

### 双源选择

- `source.kind` 为 `windows` 或 `android`。`source.id` 必须等于该来源配对时的 `server_device_id`。`authority_id` 指向 Windows，`history_id` 是这套权威库的历史标识。Windows 的 `cursor` 为当前权威游标，`synced_at` 为 null。手机报告最近成功回放的主端游标和 UTC 时间、当前是否有待传操作 `pending`，以及上次同步时是否有待审冲突 `conflicts`。未知字段为 null，0 是合法游标。
- 默认优先 Windows。仅配对手机时可独立显示。跨来源自动回退要求主端和历史 ID 都已知且一致、时区一致、两端版本可核实、候选游标不小于缓存游标，且没有待传操作或未解决冲突。已知旧副本、未知元数据、出现分叉迹象或有本机未传编辑时，保留缓存并提供手动选源。时间戳不能证明新旧。同一时刻仅显示一个完整来源。
- `history_id` 随权威库持久化。复制数据库再分别编辑可能产生相同标识的分叉，不能用它证明两个独立克隆的历史一致。新手机尚未完成同步，或旧副本升级后还没有新历史标识时，不能自动替换 Windows 缓存。

### 异常与恢复

| 结果 | 客户端行为 |
| --- | --- |
| 400 或 422 | 检查参数、时区、票据和 JSON 字段。按状态码处理，错误正文格式不固定。 |
| 已认证访问得到 401、403，或 TLS 指纹变化 | 暂停自动访问并提示核对身份与授权。匿名探测的 401 属预期结果。 |
| 404 | 来源没有对应路由。核对配套版本，不回退到实体同步。 |
| 配对 401 / 409 | 401 检查码、时效、设备 ID 及已有角色。409 核对票据角色和目标来源，保留现有绑定。 |
| 日程 409 | 翻页期间窗口、数据、来源状态或查询条件（包括页长）已变化。丢弃本批暂存，使用上次已提交的版本从第一页重试。 |
| 日程 413 | 任意页都可能遇到单项加封装超限。保留旧缓存、丢弃整批暂存。设备有余量时提高页长，从第一页重试，最大 16384。仍失败则提示检查超长标题或地点。服务端不截断。 |
| 429、不可达、5xx | 保留旧缓存，退避重试。错码达上限时重新签发。手机分享结束时通常不可达，刚好到期的请求可能收到 503。保留配对，等用户再次开启。 |

## 本机双端联调

Windows x64 可直接运行 `dist/tablink/Scheduler-Tablink-Lab-v20-x64.exe --check`。源码入口为 `crates/android-ffi/examples/tablink_lab.rs`。程序使用内存日程、内存凭据和临时缓存，仅监听 `127.0.0.1` 的动态端口，关闭 mDNS。两个监听器复用正式的 Windows 守护进程和 Android Rust 分享服务。无需安装应用、打开真实数据库或连接手机。`--check` 自动配对并验证 2 KiB 分页、删除、手机落后、电脑离线和单独撤销，不显示票据。

去掉 `--check` 进入交互模式。程序打印两条带来源标签的单次测试票据，仅复制每行 JSON 部分给同机开发客户端。禁止保存终端输出。两端预先同步 16 条合成日程，日期为启动时 UTC 次日，建议用 `tzid=UTC`。本机联调走真实时间，固定日期和错误注入可用 JSON 样例。正式设备不得为此开放回环地址输入。

| 控制台命令 | 观察结果 |
| --- | --- |
| `pc`、`phone` | 分别换发电脑票据、重开手机 5 分钟分享。再次开启不撤销已授权客户端。 |
| `delete`、`sync` | 前者每次删除一条电脑日程，最多 16 次。后者让手机与电脑同步。取第一页后先删除再续页可验证 409。 |
| `edit`、`stop` | 手机添加本地考试并产生待传操作，或停止分享。 |
| `revoke-pc ID`、`revoke-phone ID` | 将 ID 换成该来源的测试摆件 ID，仅撤销这一端。 |
| `offline`、`quit` | 关闭电脑服务直至重启工具，或退出并释放临时环境。再次运行得到新证书，需创建新的测试配对。 |

## 兼容性与实测边界

配套升级 Windows 客户端、守护进程和 Android。原有手机记录迁移为 `sync`，令牌摘要和离线队列保持不变。新手机同步请求可携带 `history_id`，响应新增该字段。旧守护进程不识别只读权限，授权摆件后不要用旧后台打开同一数据库。当 Android 曾成功同步空电脑，再转到另一台电脑时，旧历史标识会阻止首次同步。本版仅在游标为 0 且没有待传操作时允许跨主端重新配对，原子清理旧同步元数据并保留手机展示授权。已有游标或待传操作时禁止从原主端切到其他电脑。首配手机仍可有本地日程。

| 验证 | 结果 |
| --- | --- |
| 真实 Rust HTTPS 监听器、固定证书客户端、临时 SQLite | Windows 与 Android 分享在本机回环联调通过。含拒绝只读写入和空同步、身份冒用、过期和重放、单独撤销、错误证书、重启恢复、电脑服务关闭后手机直连、停止和自动过期。 |
| 共享规则与协议 | 两端同一批合成数据比对 8 天，覆盖单课取消与改期、补课、重复跳过、全天、跨午夜、跨时区、删除、换日、旧副本、本地待传、分页与过期续页。 |
| Windows Release、Android 构建 | Windows 37/37 控制台检查。五个 Rust 包 70/70，覆盖错角色与错来源不消耗票据、空副本换绑、待传操作保护和多字节小页。Android JVM 9/9，含桌面原生库，Lint 0 错误、9 警告、1 提示。 |
| 仍需设备联调 | 未启动两端 GUI、安装到手机或连接实体摆件。真实 Wi-Fi 隔离、Android 电源策略、MicroPython TLS 与峰值内存、固件选源及掉电落盘仍需实测。 |

### 复现

从 Scheduler 根目录使用 PowerShell。样例命令只输出合成数据。基线示例以 1,000 个分布在一年内的个人日程为输入，每条含 512 字节备注，8 天内有 24 个展示项。修改前首次同步正文 1,138,911 字节，桌面 CPython 跟踪分配峰值 4,884,393 字节。Rust Release 内存库解码与回放约 27.5 ms，求值约 3.1 ms。加历史 ID 后实体响应 1,138,963 字节，展示响应 4,552 字节。Python 测量保留响应、外层 JSON 及所有实体快照，未计入子进程、网络栈或 TLS。设备端采用专用接口可省去实体存储及规则回放。

```powershell
cargo run --offline --locked -p android-ffi --example tablink_lab -- --check
cargo test --offline --locked -p sync-engine --test display
cargo test --offline --locked -p android-ffi --test display_https
cargo test --offline --locked -p android-ffi --lib expires_without_ui_polling
cargo run --offline --locked -p sync-engine --example display_samples
cargo run --offline --locked -p sync-engine --example display_samples -- --pages
cargo build --release --offline --locked -p sync-engine --example display_baseline
python -c "import subprocess, json, tracemalloc; tracemalloc.start(); buf=subprocess.check_output(['target/release/examples/display_baseline.exe']); data=json.loads(buf); items=[json.loads(x['snapshot_json']) for x in data['changes']]; print(len(items),tracemalloc.get_traced_memory())"
```
