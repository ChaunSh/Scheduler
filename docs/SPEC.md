# 跨平台个人日程与课表管理应用 — 架构与技术规格说明 (SPEC)

## 1. Monorepo 目录结构

```text
/
├── Cargo.toml
├── .gitignore
├── crates/
│   ├── schedule-core/      # 领域模型、SQLite、L1-L4 求值、SIS 解析、Canvas ICS 幂等同步
│   ├── sync-engine/        # UUIDv7 OpLog、修订追踪、配对鉴权、权威端合并与冲突模型
│   ├── win-ai-mail/        # LLM 预设、DPAPI 凭据、M365 OAuth2 PKCE、IMAP XOAUTH2/LOGIN、m0_poc CLI
│   ├── win-daemon/         # 本机 Loopback HTTP/WS 服务（Bearer Token 鉴权）与局域网同步宿主
│   └── android-ffi/        # UniFFI 绑定导出层（目标：aarch64-linux-android 等 .so）
├── apps/
│   ├── windows/            # C# .NET 10 + WinUI 3（Fluent + Mica）
│   └── android/            # Kotlin + Jetpack Compose (M3 Expressive 1.5.0) + Glance 1.2.0
├── docs/
│   ├── SPEC.md
│   ├── WINDOWS_PLUGINS.md  # Windows 模块使用、插件接口 v1、课程适配和打包
│   ├── plugin-v1.schema.json
│   ├── LLM_PROVIDERS.md    # 4 家模型最新官方 API 核查落盘
│   └── I18N_GLOSSARY.md    # 中英双语术语与防截断宽度规范
└── fixtures/
    ├── sis/                # HKUST PeopleSoft SIS 整页、单门课和续行 HTML 样本
    └── canvas/             # Canvas RFC 5545 .ics v1 与 v2 更新测试样本
```

### Windows 模块边界（Review v22）

- Windows 主程序保留本地日历、编辑器、学期、提醒、托盘和手机同步。由 `Scheduler.Client/Modules/ModuleCatalog.cs` 管理内置包和本地插件，`Scheduler.App` 将已启用的页面和课程来源挂到原生控件。插件设置以 ID 隔离。内置模块可离线重装。
- `Scheduler.PluginHost` 对单次 JavaScript 操作接收 JSON 并返回结果。学校适配器只能生成课程草稿，经过用户核对后才调用 Windows 守护进程写入。整学期替换需校验当前课程 ID 与修订号。完整清单、能力及限制见 [Windows 插件指南](WINDOWS_PLUGINS.md)。
- `win-daemon/src/modules.rs` 负责可选功能的请求准入。Tablink 摆件可独立停用，手机仍可配对、同步和独立分享。启用时沿用 [Tablink v1](TABLINK.md) 的身份、日程计算、分页和传输逻辑。移动端不加载 Windows 插件。
- 统一图标源为 `assets/Scheduler.svg`。可用 `scripts/build-icons.cjs` 重建 Windows 多尺寸 ICO 和 Android 彩色、单色自适应矢量图标。正常应用编译直接使用已生成的资源。

## 2. 四层确定性日历求值与关键不变式

1. **L1 基础规则层**：`Semester` + `Course` + `CourseSlot`。`CourseSlot.start_date` / `end_date` 强制为 `Option<NaiveDate>`，未填时**禁止入库拷贝学期日期**，在求值期动态回退至所属 `Semester` 边界。
2. **L2 独立实体层**：`Exam`、`Activity`、`PersonalEvent`、`CanvasDeadline`、`Holiday`。不随 L3 全校调休漂移。`SEMESTER_WEEK_PARITY`（单/双周）重复规则强制绑定 `semester_id`。
3. **L3 校历覆写层**：`HOLIDAY_CANCEL` / `DAY_SUBSTITUTION`，仅作用于 L1 课程（及显式勾选 `skip_on_holiday = true` 的 L2 事件）。
4. **L4 单课覆写层**：`CANCEL` / `RESCHEDULE` / `MODIFY_LOCATION`，作用于单个 L1 课程实例。
5. **Canvas DDL 硬保护**：按 `ics_uid` 幂等同步；若本地 `is_completed = true`（`manual_override = true`），远端 `.ics` 刷新绝不覆盖完成状态；预留 `CompletionSyncProvider` trait。
6. **并发冲突硬保护**：可变实体采用 UUIDv7 主键 + 单调 `rev` + `OpLogRecord`；两端并发修改落入 `SyncConflictRecord` 审核队列，严禁静默覆盖。
7. **Windows 邮件收件箱与图文解析**　IMAP 和 EML 通过本地过滤后进入收件箱，保留未解析、已解析和没有日程建议的邮件。用户可以设置最近保留的邮箱天数，包含今天，成功同步后清理范围外的本地副本。单封发送或确认批量发送后才解析外部图片并生成一份含正文、图片与 PDF 附件页的 PDF。Gemini、DeepSeek 接收文档，MiniMax、Kimi 通过同一请求接收逐页图像。按 [LLM_PROVIDERS.md](LLM_PROVIDERS.md) 实现。全部发送只处理尚未尝试的邮件。已解析或失败的邮件仅允许手动重试。手动排除可恢复，规则过滤只记录元数据。
8. **全链路日志与 AI 调用审计查看器（System & AI Audit Log Viewer）**：除了常规结构化运行日志（时间戳、级别、模块、IMAP/同步/定时任务事件），`win-ai-mail` 每次调用多模态 LLM 必须完整记录：
   - **发送给 AI 的完整提示词**：System Prompt、含清洗后 MIME 文本的 User Prompt、JSON Schema 配置；
   - **发送给 AI 的文件清单与本地缓存引用**：邮件合成的单份图文 PDF、校历原生 PDF 或栅格化 PNG 页的本地路径、MIME 类型、大小、SHA-256（支持在日志查看器中直接预览/打开）；
   - **AI 返回的原始信息**：HTTP 状态码、耗时、Token 统计、原始响应 JSON/文本/`reasoning_content` 及 Schema 校验结果，与 `AiProposal` 双向关联。
   - 所有日志严禁记录明文 API Key / OAuth2 Token / 密码（自动脱敏），仅保存在 Windows 本地并受定期清理策略管理。

## 3. 关键 Crate 选型清单（版本约束与选用理由）

| Crate | 版本约束 | 所在模块 | 选用理由 |
| :--- | :--- | :--- | :--- |
| `serde` / `serde_json` | `1.0` | 全 workspace | 标准序列化与 JSON Schema/API DTO 传输 |
| `chrono` / `chrono-tz` | `0.4` / `0.10` | `schedule-core`, `win-ai-mail` | 确定性 `NaiveDate`/`NaiveTime` 语义、跨时区与 `TZID` 解析 |
| `uuid` | `1.29` (`v4`,`v7`,`serde`) | 全 workspace | UUIDv7 时间有序主键，支持离线创建与确定性同步追踪 |
| `rusqlite` | `0.43` (`bundled`) | `schedule-core` | 内嵌统一 SQLite 引擎，Windows 与 Android 行为一致，无外部动态库依赖 |
| `dom_query` | `0.30` | `schedule-core`、`win-ai-mail` | 解析浏览器剪贴板里的 SIS 课程表格和邮件 HTML |
| `regex` | `1.13` | `schedule-core` | HKUST SIS 表格中的时间字段与 RFC 5545/HTML 清洗 |
| `thiserror` / `anyhow` | `2.0` / `1.0` | 全 workspace | 库层强类型错误与 CLI/Daemon 层上下文错误链 |
| `tokio` | `1.54` (`full`) | `win-ai-mail`, `win-daemon` | 异步网络、IMAP TLS、Loopback 服务与定时任务 |
| `axum` | `0.8` | `win-daemon`, 测试 | 轻量 HTTP/WebSocket 路由，复用 Tower 中间件实现 Bearer Token 鉴权 |
| `reqwest` | `0.12` (`rustls-tls`,`json`) | `win-ai-mail` | 纯 Rust TLS HTTP 客户端，用于 LLM API、OAuth2 Token 交换与 `.ics` 拉取 |
| `tokio-rustls` / `rustls` / `webpki-roots` | `0.26` / `0.23` / `1.0` | `win-ai-mail` | 纯 Rust TLS IMAP 客户端（隐式 TLS 993 + STARTTLS 143），零 OpenSSL 跨平台痛点 |
| `rcgen` | `0.14` | `win-ai-mail` (dev/self-test) | 自签 TLS 证书生成，用于 M0 本地 IMAP TLS 端到端自测与自动化测试 |
| `sha2` / `base64` / `rand` | `0.11` / `0.22` / `0.10` | `win-ai-mail`, `win-daemon` | PKCE `S256` challenge、SASL XOAUTH2 编码、随机 Bearer Token |
| `url` / `urlencoding` / `form_urlencoded` | `2.5` / `2.1` / `1.2` | `win-ai-mail` | OAuth2 授权 URL 构造、回调解析与表单编码 |
| `keyring` | `3.6` (`windows-native`) | `win-ai-mail` | 对接 Windows Credential Manager（DPAPI 加密），禁止 Token 明文落盘 |
| `open` | `5.4` | `win-ai-mail` | 调用系统外部浏览器完成 M365 OAuth2 登录 |
| `uniffi` | `0.33` | `android-ffi` | 将 Rust 共享核心导出为 Kotlin/Android 强类型绑定（`.so`） |
| `tempfile` | `3.27` | 测试 | 隔离 SQLite 与文件系统测试 |

## 4. 里程碑门禁（M0 → M7）

- **M0（当前阶段）**：Monorepo 骨架、4 家 LLM 官方文档核查落盘、`docs/I18N_GLOSSARY.md`、4 个高风险 PoC（M365 OAuth2+XOAUTH2、通用 IMAP、Canvas ICS 幂等更新、HKUST SIS 解析）、Windows WinUI 3 与 Android Compose/Glance 可编译空壳。
- **M1**：`schedule-core` 完整 SQLite Schema/迁移、CRUD、重复规则引擎、L1–L4 四层求值、Overlap Lanes、全量边界单元测试。
- **M2**：`win-daemon` Loopback HTTP/WS + Token 鉴权、`sync-engine` OpLog/配对/冲突审核队列与双库并发集成测试。
- **M3**：`win-ai-mail` 真实多模态 LLM 适配、IMAP 增量拉取/预过滤/定期清理、PDF 双路管线、AI Proposal Queue，以及全链路系统日志与 AI 调用审计持久化/查询 API（提示词、发送文件引用、原始返回、凭据脱敏）。
- **M4**：Windows WinUI 3 主应用（自研时间轴周/日视图、月/议程视图、Inspector、SIS 向导、AI 审核台、**日志与 AI 审计查看器**、冲突界面、通知）。
- **M5**：Windows 桌面悬浮小组件（Win32 置顶、锁定/穿透、透明度、紧凑模式、托盘）。
- **M6**：Android Jetpack Compose (M3 Expressive) 四视图、UniFFI 全量绑定、离线增删改、局域网同步、精准通知。
- **M7**：Android Jetpack Glance 桌面小组件、真机局域网双向联调、双语截断回归审查。

## Tablink 局域网只读日程

Windows 权威端和 Android 限时分享服务共用 [展示协议 v1](TABLINK.md)。只读授权与手机同步分开签发。展示接口仅输出经日历规则求值的 8 个自然日，不输出实体快照或凭据。设备分别保存两端缓存，缺少可比较的历史或存在未上传修改时由用户选源。
