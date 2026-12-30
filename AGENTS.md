# Scheduler · Agent 接手指南

当前交付为 Windows Review v23 和 Android 0.4.2。全天事件配色、日期工具栏、模块、插件和验证快照见文末，较早版本的测试数字仅供参考。Windows 使用随包交付的守护进程。

## 后续修改约定

用户明确不要求兼容旧版本。后续修改可以同步调整客户端、守护进程、数据结构和接口，直接按当前版本实现，避免保留旧接口或双轨分支。保护用户已有数据，尤其是日历、邮箱排除记录、AI 发送状态和手机待同步操作。开发范围现包括 Windows 权威端和 Android 原生配套应用。每次代码修改完成后必须同步维护本文件（`AGENTS.md`），确保接口、数据结构、核心行为和验证快照与当前源码一致。

## 先定位任务

Scheduler 是面向学生的本地优先日程与课表管理应用。Windows 主程序可独立运行，负责课表、个人日程、Canvas 截止任务、邮件与 PDF 辅助导入、提醒和桌面小组件，也充当局域网同步的权威端。Android 是离线副本，可主动限时向只读摆件分享本地日程。仓库没有要求常驻的云端业务服务器。订阅、邮箱和模型功能各自需要外部服务。

以下路径均从仓库根目录算起。Windows 专项任务优先在 `apps/windows/`、`crates/win-daemon/`、`crates/win-ai-mail/` 定位。共享层 `crates/schedule-core/` 和 `crates/sync-engine/` 同时影响两端。Android 入口为 `apps/android/` 和 `crates/android-ffi/`。Android 设计先读 `.agents/skills/m3-expressive/SKILL.md`。配对和使用见 [Android 指南](docs/ANDROID.md)，当前交付和验证见文末。

- 先看 `git status --short --branch`，同时检查暂存区和未跟踪文件。公开仓库为 [ChaunSh/Scheduler](https://github.com/ChaunSh/Scheduler)，默认分支为 `main`。首次构建见 [构建指南](docs/BUILD.md)。
- 工作区技能在本机的 `.agents/skills/`，独立于仓库安装。若已安装，按任务查 `winui-code-review`、`winui-design`、`winui-dev-workflow` 等目录的 `SKILL.md`。旧版本的人工清单在 `docs/WINDOWS_REVIEW.md`。其中的发布包、测试数和 UI 描述属于历史快照。
- `docs/SPEC.md` 记录分层规则，`docs/I18N_GLOSSARY.md` 记录术语，`docs/LLM_PROVIDERS.md` 记录供应商调研。核实当前实现时优先对照代码与可执行测试。

## 运行路径和数据归属

1. `apps/windows/Scheduler.App/App.xaml.cs` 创建 `MainWindow`。主窗体负责导航、缓存页面、编辑器、托盘和小组件。共享上下文 `AppWindowContext` 定义在 `AppState.cs`。
2. `Scheduler.Client/Services/DaemonProcessManager.cs` 查找并拉起 `win-daemon.exe`。顺序为环境变量 `SCHEDULER_DAEMON_EXE`、应用目录、其 `daemon/` 子目录、向上查找 Cargo 的 `target/debug` 和 `target/release`。切换构建配置时显式指定路径，避免误测旧后台。Review v19 需要配套发布新的 .NET 客户端和只读授权后台。日历时区及待办保存字段见 v14 节，桌面快照和单次调整见 v15 节。
3. 后台入口 `crates/win-daemon/src/main.rs`。Windows 客户端从重定向的 stdout 读取 `daemon_ready` JSON，获得本次动态地址和令牌。HTTP 与 WebSocket 均使用 Authorization 请求头。不要输出握手内容。后台仍支持可选的 `--token-file` 参数，当前客户端不传它。
4. `Scheduler.Client/Services/DaemonApiClient.cs` ↔ `crates/win-daemon/src/loopback.rs`。桌面聚合接口为 `GET /api/v1/desktop/snapshot`。其他常用接口为 `/api/v1/calendar/range`、`/api/v1/sis/preview`、`/api/v1/sis/import` 和 `/ws/events`。调整字段时一起核对 `Scheduler.Client/Models/ScheduleDtos.cs`、`JsonConverters.cs` 和 Rust 的 serde 定义。注意枚举标签、空值、日期、时间和元组表示。
5. `AppState.cs` 聚合实体和角标。日程读操作在同一个 authority 锁内完成。角标通过 `pending_proposal_counts` 和 `count_pending_conflicts` 统计，不下载提案正文与冲突详情。推送经 DispatcherQueue 回 UI 线程，120 ms 内的多条通知共用刷新。显式写入后调用 `RefreshCacheAsync` 即可，`StateRefreshed` 会更新活动页面与小组件。检查请求版本号及取消令牌，防止慢响应覆盖新页面。重连会更换 API 客户端和维护服务。
6. 局域网 HTTPS 路由在 `crates/win-daemon/src/lan.rs`，包含 `/lan/v1/pair`、`/lan/v1/ping`、`/lan/v1/sync` 和 `/lan/v1/display/agenda`。mDNS 用于发现。同步协议、修订、操作日志、权威端和副本逻辑在 `crates/sync-engine/src/`。遇到并发修改保留冲突供用户处理。

Windows 默认数据目录为 `%LOCALAPPDATA%\Scheduler\`。主库是 `scheduler.db`，邮件、提案和审计库是 `ai_mail.db`，另有 `cache/`、`preferences.json` 和异常时的 `crash.log`。调试版与便携版默认共用此目录。后台按主库的**父目录**定位邮件库和缓存，集成测试要使用独立临时目录。真实凭据经 `win-ai-mail/src/credential_store.rs` 访问 Windows 凭据管理器。订阅 URL 可能自带访问令牌，偏好文件、审计原文、配对码、二维码和邮件附件都按敏感数据处理。

## 功能到代码的映射

下表的 App 和 Client 分别指 `apps/windows/Scheduler.App/`、`apps/windows/Scheduler.Client/`。

| 任务 | 优先查看 | 容易破坏的行为 |
| --- | --- | --- |
| 日、周、月、议程视图 | App 的 `Views/CalendarPage.xaml.cs`、`Controls/*ViewControl.cs`、`TimelineSchedulePanel.cs`，Client 的 `Layout/TimelineLayoutCalculator.cs` | 取消前一次加载，日期范围与标题保持一致，重叠时段并排，跨日按天切片 |
| 日程增删改 | App 的 `Controls/ScheduleEditor.cs`、`Controls/QuickTimeInput.cs`、`Controls/ColorField.cs`、`Helpers/CalendarDetails.cs`、`ViewModels/ScheduleAdjustment.cs`、`Views/OtherEventsPage.xaml.cs`，Client 的 `Validation/ScheduleFormValidator.cs` | 编辑草稿和正式记录分离，区分单次例外与整个重复系列，子对话框返回后保留输入。停课和跳过的记录从快照查找，按记录 ID 撤销 |
| 学期、课程、SIS | App 的 `Views/CoursesAndSisPage.xaml.cs`，`crates/schedule-core/src/sis_parser.rs` | 使用浏览器剪贴板 HTML，本地解析，确认前不写库。`CourseSlot`/`ParsedSlotDraft` 原生支持多星期 `weekdays`（Session），按班别前缀自动推断授课类型，切学期、离页或重新粘贴时废弃旧预览。时段教师可覆盖课程教师 |
| Canvas ICS | App 的 `Views/CanvasDdlPage.xaml.cs`，`crates/schedule-core/src/canvas_ics.rs` | 同一 ICS UID 幂等更新。保留已完成、手工截止时间和删除保护。区分实际截止时间、显示日期、本机提醒覆盖 |
| 邮箱、AI 和校历 PDF | App 的 `Controls/MailAccountsControl.cs`、`Views/AiInboxPage.xaml.cs`，`crates/win-ai-mail/src/{service,mail_filter,mime_pipeline,pdf_pipeline,proposals}.rs` | 多邮箱规则隔离，白名单优先，拦截项不调用模型。审核前不写入正式日历。PDF 视图由邮件页创建、课程页承载，按 trace 和页码核实证据 |
| 设置、日志、冲突 | App 的 `Views/{Settings,LogsAndAudit,SyncAndConflicts}Page.xaml.cs`，Client 的 `Sync/ConflictJsonMerger.cs` | 设置页还承载 Canvas 配置。日志详情以 trace ID 定位。冲突可保留 Windows、采用 Android 或按字段合并 |
| 提醒、托盘、小组件 | App 的 `Services/`、`Widget/DesktopWidgetWindow.cs`、`Interop/Win32WidgetInterop.cs`，Client 的 `Notifications/`、`Widget/` | 全天提醒以本地 09:00 为基准。停课、已完成截止项和跨日续段不重复提醒。托盘可解锁小组件，完全退出后定时任务停止 |

## 领域约束

- 日历由 `crates/schedule-core/src/evaluator.rs` 求值，重复规则和重叠布局分别在 `recurrence.rs`、`overlap.rs`。持久化见 `db.rs`、`repository.rs`。
- L1 学期、课程、上课时段。`CourseSlot` 原生持有 `weekdays: Vec<Weekday>`（SQLite schema v4 新增 `weekdays_json` 列并从旧 `weekday` 列自动回填，保留 `slot.id` 与 L4 覆盖外键）。未自定义的起止日保留空值，求值时回退到当前学期边界。教学周按学期设定的周首日算。
- L2 考试、活动、个人事件、截止任务、节假日。单双周重复依赖学期。起止相同无效，结束早于开始表示跨午夜。
- L3 停课及调休主要作用于课程，独立日程按自身跳过假期的设置处理。L4 按时段和原日期取消、调课或修改教室。编辑跨午夜续段时仍要定位原实例。
- Windows 的提醒值为提前分钟数。空列表表示关闭，0 表示准时。Canvas 本机覆盖字典中没有该 ID 时才回退到任务提醒或默认值。
- 邮件同步、EML 导入只在本机入库。手动发送邮件给 AI 或解析校历 PDF 会调用已配置的模型。真实服务测试需有对应授权和可发送的样本。SIS 与本地 PDF 预览可独立于模型使用。

## Windows 构建和验证

在根目录使用 PowerShell、.NET 10 SDK、Rust MSVC 工具链和 Windows SDK。应用为 WinUI 3、x64，目标 `net10.0-windows10.0.22621.0`。项目保留 `WindowsPackageType=None` 和 Windows App SDK 自包含配置。当前交付路径是便携目录或 Inno Setup。

```powershell
cargo build --locked -p win-daemon
cargo test --locked -p win-daemon -p win-ai-mail
dotnet restore apps/windows/Scheduler.Windows.sln -p:Platform=x64 -m:1
dotnet build apps/windows/Scheduler.Windows.sln -c Debug -p:Platform=x64 -m:1 -p:UseSharedCompilation=false --no-restore
$env:SCHEDULER_DAEMON_EXE = (Resolve-Path target/debug/win-daemon.exe).Path
dotnet apps/windows/Scheduler.Tests/bin/x64/Debug/net10.0/Scheduler.Tests.dll
```

- `Scheduler.Tests` 是控制台程序，入口 `Program.cs`，需要实际运行 DLL 并检查退出码和 PASS 汇总。它直接编译 App 的纯 ViewModel，真实后台集成用临时库。测试样本在 `fixtures/{sis,canvas,mail}/`。依赖已缓存时 Cargo 可加 `--offline`。
- `Scheduler.App.csproj` 启用了 .NET 与 WinUI 分析器。优先用 `[ObservableProperty]` partial 属性、强类型 `x:Bind` 和稳定的 `ObservableCollection`。动态标签需要属性通知和 OneWay。UI 类型、画刷和装饰转换放在 App 的 `Helpers/` 或视图。
- 语言资源是 App 的 `Strings/{zh-CN,en-US}/Resources.resw`。Client 的 `LocalizationService` 也会读取嵌入的同一对文件，用下划线映射点分隔键。两边同时改并保持格式占位符一致。明暗和高对比画刷在 `App.xaml`。
- 发布时执行 `cargo build --release --locked -p win-daemon` 和 `dotnet publish apps/windows/Scheduler.App/Scheduler.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -m:1 -o target/windows-stage`，再把 `target/release/win-daemon.exe` 放到发布目录。核对 `Scheduler.App.exe`、`Scheduler.App.pri`、`App.xbf`、`MainWindow.xbf`、`Views/*.xbf` 和图标。切换测试用的环境变量到发布目录里的后台。
- `scripts/package-all.ps1 -SkipAndroid` 提供 Windows 打包流程，会清理自己的 staging 目录并写入 `dist/`。先核对脚本内的本机工具路径和旧产物。安装器脚本在 `apps/windows/installer/Scheduler.iss`。

## Windows 核对记录

以下定位相对 `apps/windows/`，行号为本次修复后的参考位置，后续以符号名为准。

| 级别 | 文件位置 | 问题与已采用的修复 |
| --- | --- | --- |
| 错误 | `Scheduler.Client/Localization/LocalizationService.cs:107`，`Scheduler.App/AppState.cs:111` | 同步与异步保存争用临时文件，退出时可能丢失更新。保存前快照，独立临时文件，按版本原子提交，退出时补写 |
| 错误 | `Scheduler.Client/Services/DaemonProcessManager.cs:41`，`DaemonApiClient.cs:62`，`Scheduler.App/AppState.cs:123` | 启动失败后存在残留进程和会话风险。清理失败启动，令牌改走管道和请求头，后台退出显示重试，重连忽略上个客户端的推送 |
| 错误 | `Scheduler.App/Views/CoursesAndSisPage.xaml.cs:39`、`:157`、`:374` | 旧预览可能跨页面或错用学期周首日。失效时清空预览并按版本丢弃迟到结果 |
| 错误 | `Scheduler.App/Widget/DesktopWidgetWindow.cs:254`，`MainWindow.xaml.cs:142` | 语言切换重复挂载控件，托盘注册失败后主窗体可能无法恢复。复用控件，关闭到托盘前确认图标可用 |
| 错误 | `Scheduler.Client/Validation/ScheduleFormValidator.cs:28`、`:81`、`:122`，`Scheduler.App/Controls/ScheduleEditor.cs:181` | 无效提醒静默回退、隐式日期边界倒置和重复截止条件遗漏。统一校验，保留空提醒和合法跨日时段 |
| 警告 | `Scheduler.App/Scheduler.App.csproj:30`，`ViewModels/SettingsViewModel.cs:11`，`ViewModels/CanvasDdlViewModel.cs:31` | 加入 WinUIAnalyzer，迁移字段式 MVVM 属性。修正语言变更通知和空列表加载结束后的可见性 |
| 警告 | `Scheduler.App/Views/AiInboxPage.xaml.cs:71`，`LogsAndAuditPage.xaml.cs:222`，`SyncAndConflictsPage.xaml.cs:80` | 避免重复订阅主题事件、旧查询覆盖新结果、重复生成配对码和过期二维码残留 |
| 警告 | `Scheduler.App/Views/SettingsPage.xaml.cs:390`，`Scheduler.App/App.xaml:13`，`Scheduler.App/Helpers/CalendarDetails.cs:27` | 手动清理增加范围确认。补齐交互标识和读屏名称，统一截止项主题画刷及常用文字样式 |

## Windows Review v10 补充

- 桌面后台的快照路由只在 loopback 上提供，使用现有 bearer 鉴权。Windows 端变更位于 `apps/windows`、`crates/win-daemon` 和 `crates/win-ai-mail`。Android 与两端共享的 Rust 源码未改动。
- `Scheduler.Client/Services/BackgroundCalendarCache.cs` 供小组件、提醒读无幽灵项日历。相同日期范围共用任务，最长缓存五分钟，快照更新时清空。失败不缓存，断开推送时绕过旧缓存。不要修改返回的日历对象，提醒使用主快照中的 Canvas 截止项。定时器每 30 秒检查，隐藏的小组件停止计时。
- `TimelineViewControl.ApplyZoom` 处理 Ctrl 加滚轮或滑块的缩放。网格线的位置按小时计算，`TimelineLayoutCalculator.CardLayout` 决定文字布局。修改这些逻辑时覆盖半小时线、滚动锚点和短时段。
- `RefreshableCollection<T>.ReplaceAll` 维持列表实例并批量发一次 Reset。Canvas、其他事件、日志列表使用该方法。设置按选中分类取数据，审计附件在打开附件页时读取，切换记录后用版本号废弃旧预览。
- 安装器使用系统的应用关闭流程，不再按进程名强杀其他副本。当前开发构建编号沿用目录约定，保留原应用版本。产物为 `dist/windows/Review-v10-x64/Scheduler.App.exe`、`Scheduler-Windows-Review-v10-x64.zip`、`Scheduler-Windows-Setup-Review-v10-x64.exe` 和本次的 SHA256SUMS 文件。运行便携版需要整个目录。手工编译新一轮安装器时给 ISCC 指定 `/F` 文件名前缀、`/DSourceStageDir` 和 `/DOutputInstallerDir`，以免覆盖旧版本。
- 验证快照为 x64 Debug 和 Release 重建均零警告、零错误，客户端各通过 26 组测试，Windows 两个 Rust 包合计通过 20 项测试。已使用发布后台运行 Release 集成测试，ZIP 与发布目录 528 份文件逐一通过 SHA-256 比对。回归入口从 `Scheduler.Tests/Program.cs` 的测试清单开始。

仍需区分自动化覆盖与实机结果。未启动现有非打包 GUI，未验证系统通知、托盘、读屏、不同 DPI、多屏、真机配对及外部邮箱和模型。当前机器的 WinApp 查询对系统 SDK 回退到 26100，低版本兼容性需单独确认。现有页面仍有部分表单组装与业务协调代码，双语切换沿用项目自有的 RESW 加载器。后续修改这些路径时可将可独立测试的规则继续移到 Client 或 ViewModel。

## Windows 邮件交接

入口是 `Scheduler.App/Views/AiInboxPage.xaml` 和同名后台代码。客户端用 `Scheduler.Client/Services/DaemonApiClient.cs` 调用本机守护进程。路由都受 bearer 校验，沿用 `/api/v1` 前缀。修改收件箱后必须配套发布客户端和 win-daemon。

| 操作 | 入口与行为 |
| --- | --- |
| 收信 | `POST /mail/accounts/{id}/sync?days=N` 和 `POST /ai/ingest-raw-email` 都只收取、筛选和保存。导入优先用 eml_base64 传字节，兼容 raw_eml。不要用 trace_id 判定过滤，要看 is_filtered。每次按日期补齐窗口内的所有缺失邮件 |
| 列表 | `GET /mail/messages` 返回未过滤且未过期的本地记录，按 IMAP 接收时间或 EML 导入时间倒序。UI 用 message_id 保持选择，用 trace_id 关联待审核项。标题旁气泡按本封邮件的待审核 AI 建议计数，列表顶部可循环定位。零提案以及全部已审核的邮件仍保留。has_source 决定能否重发，has_audit 决定能否打开调用记录 |
| 原文预览 | `GET /mail/messages/{id}/content` 与 `GET /mail/messages/{id}/attachments/{index}` 离线解析本地 MIME 原文、清洗 HTML 脚本并过滤追踪像素，不发起外网请求。右侧面板在无 AI 建议时直接展示邮件原文；有 AI 建议时通过 `SelectorBar` 切换「AI 建议」与「邮件原文」 |
| 排除和恢复 | `POST /mail/messages/{id}/exclude` 记录 excluded_at。手动排除不动远端邮箱或已批准日程。active_ai_proposals 视图同时控制待审核列表、角标和审批权限。`GET /mail/filtered` 分页。只有手动排除项能经 `POST /mail/messages/{id}/restore` 恢复。规则过滤项只存元数据 |
| 发送 | `POST /mail/messages/{id}/send` 对单封邮件加发送标记。成功后在一个事务内替换旧的待审项并保存摘要和新 trace。发送失败保留之前的建议，退出或取消时释放标记。没有自动审批 |
| 进度 | `MaintenanceService.IsMailSyncing` 是收信状态来源，手动和定时收信共用。AppState 转发状态变化。邮件页刷新和收信分别维护 IsRefreshing 与 IsSyncing，IsLoading 汇总两者和批量发送状态。校历 PDF 有独立刷新版本和提案列表 |

### 本地存储和请求

- 在 `crates/win-ai-mail/src/audit_log.rs` 迁移 ai_mail.db。首次升级才用旧 trace_id 是否为空推断旧过滤结果。后续使用 is_filtered。mail_processed_messages 的 (account_id, message_key) 唯一键防止 UID 重放，message_id 用于界面操作。旧版缺少原文的邮件仍可查阅，需重新导入 EML 才能再发送。
- `service/inbox.rs` 管理本地收件箱。mail_sources 的 MIME BLOB 可能含附件和私人信息。它属于收件箱数据，日志清理不会清空它，过期或移除对应账号时清除原文。手动排除保留原文便于恢复。不要提交用户数据库或用用户实际邮件做集成测试。
- `service.rs::send_mail_to_ai` 仅在明确发送时调用 `mime_pipeline.rs`。按策略读取 CID、独立图片、内嵌数据和外部图片。外链下载会接触发件人指定的服务器。按尺寸筛小图，限制外链读取时间和大小。输入为不可信数据，严禁执行邮件脚本。
- `email_pdf.rs` 使用 krilla 排版正文并嵌入 Windows 字体子集，按图像追加图片和原 PDF 附件页面。正文重新排版，非网页像素截图。保留一份图文 PDF 审计文件，暂存素材在临时目录中。邮件文档上限 64 页，超限或加密 PDF 报错。不要悄悄降级为仅文本。
- `llm_client.rs` 分发模型请求，见 [厂商接口说明](docs/LLM_PROVIDERS.md)。Gemini 使用 inlineData 或 Files，DeepSeek 使用 rich_layout_recognition 与 file_id，MiniMax 和 Kimi 使用 WinRT 将同一 PDF 逐页转 PNG，按序发到单次对话。自定义网关需确认对应的原生 PDF 格式。
- 邮件提示词在 `email_pdf.rs::PROMPT`。改变输出字段需一并检查 `proposals.rs` 的 JSON Schema、反序列化、时间校验、同日课程定位和客户端审核表单。禁止对缺少明确时间的考试或调课填入猜测值。

### 回归入口

- `crates/win-ai-mail/tests/m3_ai_mail_pipeline.rs` 覆盖旧库升级、重启、空解析、失败重试、合并中文多页 PDF、DeepSeek 文件引用、Gemini 内联、MiniMax 页图、人工排除和恢复。
- `crates/win-daemon/tests/m3_daemon_ai_and_logs.rs` 覆盖 Kimi 页图、鉴权、WS、提案和单个 PDF 文件流。测试模型均为本地模拟。
- `apps/windows/Scheduler.Tests/Program.cs` 中 TestInboxProgress 和 TestMailRules 检查页面刷新与同步交错、EML 原始字节和过滤权限。可视验收应额外检查悬浮按钮、触屏与键盘详情操作、窄窗、切页后收信环、重发确认及高对比度。

### Windows Review v12 行为与约束

- 用户不要求旧版兼容。新版客户端与新版守护进程一起构建交付。开发范围为 Windows，Android 后续另行安排。
- `SettingsPage.xaml` 的“邮件保留天数”使用 `AppPreferences.MailRetentionDays`。默认 30，范围 1–3650，包含今天，独立于审计日志的 RetentionDays。修改在该账号下次成功同步时生效。自动和手动收信调用同一路径。
- `crates/win-ai-mail/src/service/window.rs` 每次在 Windows 本地日期计算起始日，执行 IMAP EXAMINE 和 UID SEARCH SINCE，比较本地未过期的 UID，按新到旧每批 5 封请求 UID、INTERNALDATE 和 BODY.PEEK[]。5 是单次网络请求大小，不限制总量。按邮件逐封入库，重接时补齐缺项。last_uid 仅供记录，不能用它跳过范围内的旧 UID。日期边界使用服务器 INTERNALDATE 的日历日，显示时间存储为 UTC。
- 成功拉取后清理范围外的本地 IMAP 原文、发件人、主题和摘要。保留去重标识、发送标志、过滤与审批关联。过期和手动排除项都从待审核列表及角标隐藏。范围扩大时可以补回服务器仍有的邮件，不重置 attempted 或排除状态。手动导入 EML、远端邮箱及正式日历不受影响，AI 审计仍按独立策略管理。
- `mail_text.rs` 配合 mail-parser 的 full_encoding 解析 MIME 字符集。收取时只解析头部，发送时再执行正文解码。保留原始 MIME 字节，避免在客户端把 .eml 当 UTF-8 字符串打开。错误标注的字符集只能尽力修复。
- `MailBatch.cs` 固定确认时的邮件 ID 列表，逐封调用普通 send，排除 attempted、已有 trace、无源及正在处理项。中止只阻止下一封。守护进程在事务中检查 attempted 和 sending。普通发送要求未尝试，只有手动点击重试才带 `?retry=true`。首个实际处理动作先持久化 attempted，成功无提案和失败都不会自动重试。重发失败保留上次成功的提案。批量遇到 409 跳过，限流、未配置密钥或服务不可用时暂停，避免整批重复调用。
- 回归重点为 `service/window.rs`、`imap_client.rs` 中的模拟邮箱、`mail_text.rs` 中的多字符集测试、`m3_daemon_ai_and_logs.rs` 中的重复发送保护和 `Scheduler.Tests/Program.cs` 的 TestMailBatch。用真实邮箱或模型前需要授权。
- 发布位置为 `dist/windows/Review-v12-x64/`、同级 v12 ZIP、安装程序及哈希清单。
- v12 验证结果为 Windows x64 Debug 和 Release 重建均零警告、零错误，两种配置各通过 28 组客户端检查。Windows 两个 Rust 包共通过 23 项测试。模拟邮箱首次收到 47 封，重复同步未再次下载。ZIP 内 528 个文件全部与便携目录逐项核对 SHA-256。未连接真实邮箱、未调用真实模型且未启动 GUI 实测。

### Windows Review v13 历史变更：邮件原文预览、原生多星期 Session 与事件弹窗优化

- **邮件原文离线预览**：`win-ai-mail`（`service/inbox.rs`）新增 `message_content` 与 `message_attachment_bytes`，`win-daemon`（`loopback.rs`）暴露 `GET /api/v1/mail/messages/{id}/content` 与 `/attachments/{index}`（Bearer 鉴权、`X-Content-Type-Options: nosniff`），不下载外链图片且不执行脚本。`AiInboxPage.xaml.cs` 在无待审核 AI 建议时直接渲染邮件原文（元信息、附件列表、正文与本地图片预览），有建议时通过 `SelectorBar` 切换，并用版本号防并发乱序。
- **原生多星期 CourseSlot（Session）**：`schedule-core` 将 `CourseSlot` 与 `ParsedSlotDraft` 从单星期 `weekday` 升级为 `weekdays: Vec<Weekday>`（客户端 DTO 对应 `List<RustWeekday>`），`db.rs` 升至 schema v4 新增 `weekdays_json` 列并从旧 `weekday` 列自动回填后直接删除旧 `weekday` 列（不保留双轨兼容列），同时保留既有 `slot.id` / L4 外键；`sis_parser.rs` 对 `MoWe` 等多天排课直接生成一条多星期记录，不再拆分；`CourseComponent::infer_from_section` / `CourseComponentValue.InferFromSection` 按 `L*`/`T*`/`LA*`/`S*` 自动推断授课类型。`android-ffi` 已同步适配编译检查。
- **高效事件、课程、SIS 导入与紧凑星期显示**：新增 `Controls/QuickTimeInput.cs`（配合 `ScheduleFormValidator.TryParseFlexibleTime` 支持 `9`、`930`、`1030`、`14：20`、`8.05` 与 `TimePickerFlyout`，标题带省略号截断）及 `ColorField.cs` 紧凑弹出模式；`ScheduleEditor.cs` 适配 WinUI 3 `ContentDialog` 默认内框（宽度 `320–488`、最大高度 `300–620` 配合纵向滚动），支持新建日程类型切换并保留草稿、快捷键 `Ctrl+Enter` 保存、时长与提醒快捷芯片、自动聚焦、重复课程编码检测、Session 卡片实时显示自动识别/手选授课类型（`自动识别 (Type)`）、日历点击课程呈现「仅调整本次 / 编辑课程」双标签，并将低频选项收进 `Expander`；`OtherEventsPage.xaml(.cs)` 顶部新增「+ 新建」按钮；`Client/Layout/CourseDisplayFormatter.cs` 将课程列表中同 Session（同班别+类型）合并为一行并去重同时间/教室段；`CoursesAndSisPage.xaml(.cs)` 将 SIS 导入改为响应式 `ContentDialog`（2 行自适应预览卡片 + 可折叠高级项），提供「打开 SIS 网页」下拉按钮（`AppPreferences.SisPortalUrl` 默认 HKUST(GZ) SIS，支持 MyPortal 与清水湾 SIS）；`LocalizationService.cs` 与双语 `Resources.resw` 统一将 `WeekdayShort` 与 `WeekdayLetter` 简化为 `一`–`日` 与 `Mo`–`Su`。
- **设置页规范化布局、AI 模型回显、取色器与通知倒计时**：`SettingsPage.xaml(.cs)`、`SyncAndConflictsPage.xaml` 与 `ColorField.cs` 按 `winui-design` / `SettingsCard` / `SettingsExpander` 规范重构：根容器左右边距 `20` 与 `MainWindow.xaml` `PageHeading` 左对齐，左侧分类栏 `Margin="-4,-2,0,0"` 补偿 `ListViewItem` 内边距并在 `<640` / `640–839` / `≥840` 断点间平滑切换（`0` / `200` / `220` 宽度）；右侧内容区以 `ColumnDefinition Width="*" MaxWidth="1000"` 左对齐自适应铺开，统一使用 `SettingsCardSpacing=4`、`SettingsCardWrapThreshold=480`、`SettingsRightControlWidth=200` 与语义 `HeaderIcon`。修复 AI 模型页加载空白：`LlmProviderConfig`（`win-ai-mail/src/llm_presets.rs`、`service.rs` 与 `LlmProviderConfigDto`）返回 `has_api_key` 状态（库内不持久化密钥状态），`SettingsPage` 通过 `SelectedIndex` 与已应用状态比对避免 WinUI 延迟 `SelectionChanged` 覆写已保存的 `BaseUrl`/`ModelId` 并在重连守护进程时自动刷新；`ColorField.cs` 调大色块按钮至 `32×32` 圆形防裁切；`MainWindow.xaml(.cs)` 在 `StatusInfoBar` 底部新增无底色 `NoticeProgressBar`（普通通知按 `NotificationSeconds` 33 ms 线性倒计时至消失，报错通知保持 100% 且永不自动关闭）。
- **Canvas 时区下拉选择与日历切换动画**：`Client/Localization/CanvasTimezoneOptions.cs` 与 `AppPreferences.CanvasTimezone` 默认改为跟随系统时区（空串，下拉首位为「跟随系统 (UTC±HH:MM IANA)」），后接常用 IANA 时区选项；`CanvasDdlPage.xaml.cs` 将时区输入改为 `ComboBox`，切换后立即保存并刷新截止显示，同步与自动维护任务（`MaintenanceService.cs`）通过 `ResolveIanaId` 传给后台；`UiHelpers.GetCanvasTimeZone` 通过 `ResolveTimeZoneInfo` 解析显示时区。`CalendarPage.xaml(.cs)` 为 `ViewHost` 增加 `TranslateTransform` 与 `Storyboard`（遵守系统 `UISettings.AnimationsEnabled`），在切换上一页/下一页、今天、以及日/周/月/议程视图时按方向播放左/右滑入与淡入动画（`±56px` / `220ms`）。
- **Canvas 订阅 403 修复、三分类待办卡片（含折叠展开与完成动画）及日历快捷键提示优化**：`win-daemon/src/loopback.rs` 的 `sync_canvas_url`（及 `CanvasDdlPage.xaml.cs`）将 `webcal://`/`webcals://` 规范化为 `https://`，并在 `fetch_canvas_feed` 中附带浏览器 `User-Agent`、`Accept: text/calendar, ...`、`Accept-Language` 与 `Cache-Control: no-cache` 请求头以通过 Canvas/WAF 校验。`Client/Layout/CanvasDeadlineFilter.cs` 将 Canvas 待办按 `IsCompleted` 与 `DueAtUtc < UtcNow` 划分为 `Due`（待完成）、`Missed`（v14 起显示为“已逾期”）和 `Done`（已完成）三类；`CanvasDdlPage.xaml(.cs)` 与 `CanvasDdlViewModel.cs` 顶部提供等宽三色数字统计卡片按钮切换过滤，灰色说明默认限制 2 行折叠并在 `IsTextTrimmed` 溢出时显示「展开 / 收起」按钮（跨刷新保留展开状态），勾选或取消完成待办时播放 650 ms 对钩缩放、删除线与整行滑出淡入动画后再刷新列表。`CalendarPage.xaml` 在根 `UserControl` 设置 `KeyboardAcceleratorPlacementMode="Hidden"` 并将 `Alt+Left`/`Alt+Right`/`Ctrl+T` 绑定到对应导航按钮，消除鼠标悬停日历空白处出现「Alt+向左键」提示的问题。
- **日历等宽列、有限视口约束与有截止时间待办按时段排布**：`TimelineLayoutCalculator` 新增 `ComputeHorizontalScrollLayout`、`ComputeDayColumnWidth`、`ResolveDeadlineLocalTime`、`ComputeDeadlineSlot`、`GroupTimedDeadlines` 与 `AssignDayLanes`（并支持 `ComputeVisibleWindow` 传入 `deadlineTimeZone` 自动扩展早/晚溢出时段）；`CalendarPage.xaml(.cs)` 为外层 `CalendarScrollViewer` 监听尺寸并显式约束 `ViewHost.Width`（窄屏启用横向滚动并固定 `700`/`680` 有限宽度，宽屏禁用横向滚动避免 `ScrollViewer` 以 `PositiveInfinity` 测量导致 `1*` 列退化为 `Auto`）；`TimelineViewControl` 将 `_headerRow` 拆为「日期行」与「全天栏」（左侧时间槽显示本地化 `Common.AllDay`「全天 / All Day」，顶部仅保留校历横幅、全天事件与 `IsAllDay` 待办），各日列像素宽度与 `TimelineSchedulePanel` 严格锁定一致；非全天待办按当前 Canvas 时区对应截止时间放入 `TimelineSchedulePanel`（30 分钟视觉槽、`23:31–23:59` 贴底 `23:30–24:00`、最低 `26px` 可读高度并与课程/考试/活动共同参与重叠分道，同分钟多项待办自动聚合为卡片点击弹出清单）；`MonthViewControl` 禁用内层横向滚动并约束 7 列等宽与单行省略。
- **Windows 全面 UI、稳定性与资源占用优化**：
  - **守护进程与 IPC**：`crates/win-daemon/src/loopback.rs` 将 `pump_ws_events` 改为 `tokio::select!`，在 `RecvError::Lagged` 时主动发送 Close 帧触发客户端重连补齐；`DaemonAppState`（`lib.rs`）复用单个 `reqwest::Client` 并在 `fetch_canvas_feed` 流式限制 16 MB 响应上限；`get_ai_log_file_bytes` 改用 `tokio::fs::read`；`lan.rs` 将冲突查询合并为单次 pending 索引查表。`DaemonProcessManager.cs` 绑定 Win32 Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）防止主程序异常退出遗留孤儿进程，并在读取 `daemon_ready` 后异步排空 stdout 防止 4 KB 管道阻塞。`DaemonApiClient.cs` 幂等化 `Dispose()` 并抑制断连重连风暴。`AppState.cs` 防止自触发 WS 通知导致双重快照与提前取消显式刷新。`MaintenanceService.cs` 补齐幂等 `Dispose()`、无账号时跳过全量快照。
  - **托盘、小组件与主窗体**：`SystemTrayService.cs` 补全 x64 Vista+ `NotifyIconDataW`（976 字节）并在退出时注销窗口类；`Win32WidgetInterop.cs` 修复多屏副显示器 `WorkArea` 双重偏移；`MainWindow.xaml.cs` 最小化到托盘期间延迟页面刷新并暂停通知计时器、为 `async void` 事件补齐异常捕获、修复跳转 AI 审计时的并发竞态；`WidgetSnapshotBuilder.HasSameContent` 对进行中课程忽略逐分钟倒计时变动以消除小组件 60 秒全量重建；`DesktopWidgetWindow.cs` 仅在可见状态变更时写盘并处理 `PointerCaptureLost`。
  - **界面交互、内存与 WinUI 主题/高对比度**：`ScheduleEditor.cs` 修复课程双标签二次切换 `saveBtn` 重复挂载崩溃、校验失败自动展开折叠区并补齐 L4 教室非空校验；`CoursesAndSisPage.xaml.cs` 重构 SIS 导入弹窗状态机（移除 `Task.Delay(50)` 轮询与双重 `ContentDialog` 竞态）、修复窄窗 `MaxWidth` 锁死与行内 Tab 焦点丢失；`AiInboxPage.xaml.cs` 保持 `_pdfStream` 与 `_pdfDoc` 同生命周期（修复原生 PDF `RO_E_CLOSED`）、限制内联图片解码高度（`840`）与正文缓存容量（40 条）；`MaintenanceService.MailAsync` 汇总各邮箱 `PassedFilter`（同步封数）与 `SkippedFilter`（排除封数），配合 `Ai_SyncedMailCount` 在手动与自动邮件同步完成后展示「已同步 X 个邮箱 · 同步 Y 封 · 排除 Z 封」反馈；`CanvasDdlPage.xaml(.cs)` 协调勾选动画与 WS 刷新并用 `ContainerContentChanging` 同步回收行展开按钮；`ColorField.cs` 修复紧凑模式 `Flyout` 订阅泄漏；`MonthViewControl.cs` 改为监听 `ScrollViewer` 尺寸消除高度反馈循环；`SyncAndConflictsPage.xaml(.cs)` 将二维码千余 `Rectangle` 改为单张 `WriteableBitmap`；`LogsAndAuditPage.xaml(.cs)` 与 `SettingsPage.xaml(.cs)` 修复加载态卡死与模型页锁定；`UiHelpers.cs`、`App.xaml`、`AppAccent.cs`、`CalendarDetails.cs`、`TimelineViewControl.cs`、`TimelineSchedulePanel.cs`、`CalendarPage.xaml` 与 `AgendaViewControl.cs` 缓存 `AccessibilitySettings` 实例（不订阅非打包桌面端会抛 `0x80070490` 的 `HighContrastChanged` 事件）并支持 `MergedDictionaries`（含 `"Default"`）主题查找、修正深色/高对比度徽章与边框对比度、精简无障碍标签构建并增加时间轴底部避让边距。
- **v13 验证快照**：Rust 端 `win-ai-mail`（20 项）与 `win-daemon`（5 项）共 25 项测试全部通过，`win-daemon.exe` Release 零警告编译；Windows x64 Debug 与 Release 全解决方案构建均零警告、零错误；使用发布目录 `dist/windows/Review-v13-x64/win-daemon.exe` 运行 Release `Scheduler.Tests` 29/29 项全部通过（含 `WidgetSnapshot.HasSameContent` 进行中课程稳定性单测）。已实际启动 `dist/windows/Review-v13-x64/Scheduler.App.exe` 冒烟验证 4 秒内主程序与 `win-daemon.exe` 正常存活且 `crash.log` 无新增异常。已按 `Review-v13-x64`（版本号未递增）覆盖打包至 `dist/windows/`（保留旧版 `Review-v12-x64` 产物不变），包含便携目录 `dist/windows/Review-v13-x64/`（530 份文件，含 `Scheduler.App.exe`、`win-daemon.exe`、`Scheduler.App.pri`、`App.xbf`、`MainWindow.xbf`、`Views/*.xbf`（8 项）及 `Assets/AppIcon.ico`）、便携压缩包 `Scheduler-Windows-Review-v13-x64.zip`（与便携目录逐文件比对 530/530 SHA-256 一致）、Inno Setup 安装包 `Scheduler-Windows-Setup-Review-v13-x64.exe` 与 `Scheduler-Windows-Review-v13-x64-SHA256SUMS.txt`。尚未进行人工点击交互、DPI 缩放、系统高对比度或外部真实邮箱/模型联调验收。

## Windows Review v14 · 日历、Canvas 和托盘

本轮只改 Windows 客户端、Windows 守护进程及测试。未改共享 Rust 层、Android、SQLite 表结构或邮件状态。下表的 App 和 Client 路径以 `apps/windows/` 为基准，行号供本轮检索，后续以符号为准。

| 级别 | 文件位置 | 核对结果与处理 |
| --- | --- | --- |
| 错误 | `crates/win-daemon/src/loopback.rs:441`、`Scheduler.App/AppState.cs:70` | 仅转换时分会让跨日截止项落到错误日期或跑出查询范围。`GET /api/v1/calendar/range` 支持 `canvas_tzid`（IANA）。在锁内读取快照，释放锁后按指定时区投影非全天项的 `due_local_date`，再进行日期范围求值。全天项保留原日期，显式 `display_date` 优先。此投影不写库，桌面快照与待办列表接口仍返回持久化日期。Windows 日历和后台日历读取传入选定时区，切换时清除范围缓存并更新角标和小组件。 |
| 错误 | `Scheduler.App/Controls/ScheduleEditor.cs:613`、`Scheduler.Client/Layout/CanvasDeadlineTime.cs:10`、`crates/win-daemon/src/loopback.rs:953` | 原编辑器只改显示日也可能重算截止时刻。新版 `PUT /api/v1/canvas/deadlines/{id}` 提交 `expected_rev`、`display_date`（空值表示跟随）与可选 `due`。只有主动改动截止日、分钟或全天开关才传 `due = { due_at_utc, due_local_date, is_all_day }` 并设 `due_overridden`。保留未改动的秒数及夏令时回拨时刻，拒绝跳过的本地时间。守护进程持同一把 authority 锁核对版本并写入，旧版本返回 409，已删除返回 404，提示重新打开。 |
| 错误 | `Scheduler.App/AppState.cs:251`、`Views/CalendarPage.xaml.cs:307`、`ViewModels/CalendarViewModel.cs:30` | 显式刷新只合并请求发出前排队的推送，保留读取期间到达的新推送。切换模式或范围先隐藏旧卡片和缩放条，失败显示重试；同一时段刷新可保留卡片。 |
| 错误 | `Scheduler.Client/Layout/AgendaSummary.cs:7`、`Scheduler.App/MainWindow.xaml.cs:181`、`:391`、`:558` | 议程考试摘要限定在当前页，排除当天已结束的考试。关闭到托盘时同时暂停通知计时器和秒表，隐藏期间新提示恢复显示后开始计时。 |
| 警告 | `Scheduler.App/ViewModels/CanvasDdlViewModel.cs:87`、`Views/CanvasDdlPage.xaml.cs:132`、`:261` | 搜索标题、课程标签和说明时三类计数同步过滤。可见页面每 15 秒检查逾期状态，发生转换才按时间触发重绘。截止日期、时间和课程独立于可展开说明。回收行时停止动画，保存状态绑定在单项上，断连时撤销未提交的勾选。 |
| 改进 | `Scheduler.App/Views/CalendarPage.xaml.cs:123`、`CanvasDdlPage.xaml.cs:146`、`OtherEventsPage.xaml.cs:105` | 日历工具栏、Canvas 搜索和行操作、设置中的订阅控件及其他事件筛选在窄窗分行。明确区分无数据和无搜索结果，提供清空搜索或清除筛选，中英文资源同步维护。 |

### v14 验证快照

- `cargo test --offline --locked -p win-daemon -p win-ai-mail` 通过 25/25 项（5 + 20）。Debug 和 Release 后台均已构建。Windows x64 全解决方案 Debug、Release 分别使用 `-t:Rebuild` 重建，均为零警告、零错误。两个配置的 `Scheduler.Tests` 均为 34/34 通过，退出码为 0。Debug 指向 `target/debug/win-daemon.exe`，Release 指向便携目录内的后台。
- 新增入口为 `Scheduler.Tests/Program.cs` 中的 `TestCalendarLoading`、`TestAgendaSummary`、`TestCanvasTime`、`TestCanvasList`、`TestCanvasSearch`。临时库 `TestLiveDaemonIntegration` 增加单日跨时区边界、全天日期、显示日独立修改、409 过期写入及删除后 404 保护。未使用真实日历、邮箱或模型。
- Release 便携构建在 `dist/windows/Review-v14-x64/`，保留原应用版本与 v12/v13 产物。目录共 530 份文件，已检查主程序、配套后台、客户端 DLL、PRI、应用和主窗体 XBF、8 个页面 XBF 及图标，后台与 Cargo Release 文件的 SHA-256 一致。未生成新版 ZIP 或安装器。
- 按用户要求本次只构建并运行非界面测试，未启动 WinUI 窗口。窄窗布局、主题、DPI、键盘、读屏、动画和托盘恢复尚未实机验收。WinApp CLI 0.9.0 使用项目引用查询，系统 SDK 从 22621 回退到本机 26100，低版本系统仍需单独确认。

## Windows Review v15 · 撤销补课、单次调整与邮件气泡

本轮改动限于 Windows App、Client、Tests 和 win-daemon。没有变更 SQLite 表结构、共享 Rust 求值器、Android、邮件排除和发送状态。下表中的 App、Client 路径从 `apps/windows/` 起算。

| 级别 | 文件位置 | 核对结果与处理 |
| --- | --- | --- |
| 错误 | `crates/win-daemon/src/loopback.rs:402`、`Scheduler.Client/Models/ScheduleDtos.cs:556`、`Scheduler.App/AppState.cs:29` | `GET /api/v1/desktop/snapshot` 在同一把 authority 锁内增加四个必需数组 `holidays`、`day_overrides`、`instance_overrides`、`recurrence_exceptions`。只读未删除记录，客户端可定位当前日历隐藏的调整。 |
| 错误 | `Scheduler.App/Controls/ScheduleEditor.cs:495`、`:2393`、`Helpers/CalendarDetails.cs:16` | 补课、停课、假期标记原先只有创建入口。日历横幅按 `source_id` 打开，补课及被替换课程详情也可进入。修改和确认撤销分别走 `PUT` / `DELETE /api/v1/overrides/day/{id}` 或 `/api/v1/holidays/{id}`。保留学期、源教学周及假期备注。假期并停课由一个假期标记和逐日停课组成，无分组外键，独立管理，禁止猜测同名条目后批量删除。 |
| 错误 | `Scheduler.App/Controls/ScheduleEditor.cs:1510`、`:2299`、`ViewModels/ScheduleAdjustment.cs:7`、`Views/OtherEventsPage.xaml.cs:101` | 日期详情和“其他日程 → 校历与单次调整”可查假期、补课、停课、单课调整及重复日程例外。移期按原日与新日查找。单课按时段与原日期回填，已有记录用 `PUT /api/v1/overrides/instance/{id}` 修改，撤销用 DELETE。历史上同一天已存多条调整时可从列表逐条选择。课程菜单明确标注“删除整门课程”。 |
| 错误 | `crates/win-daemon/src/loopback.rs:708` | 跳过或修改过的重复活动、个人日程可通过 `DELETE /api/v1/recurrence-exceptions/{id}` 恢复原日程。再次 `POST /api/v1/recurrence-exceptions` 在同一把锁内按所属类型、实体 ID 和原日期查找并复用记录 ID，保留同步修订链，避免软删除后再次插入触发唯一键冲突。 |
| 改进 | `Scheduler.App/ViewModels/AiInboxViewModel.cs:51`、`Views/AiInboxPage.xaml:134`、`Views/AiInboxPage.xaml.cs:405` | 导航数字统计有效的待审核邮件建议。同一邮件的多条建议共用一个数字气泡，按非空 trace 匹配，排除校历 PDF 和已审核项。建议清零后隐藏气泡。点击列表顶部“待审核”循环滚动至下一封并切回 AI 建议，原收件顺序不变。 |

### v15 验证快照

- `cargo test --offline --locked -p win-daemon -p win-ai-mail` 通过 25/25 项。Windows x64 Debug、Release 均已构建配套后台，.NET 解决方案分别使用 `-t:Rebuild` 完整重建，均为零警告、零错误。两种配置运行 `Scheduler.Tests` 均通过 36/36 组，退出码为 0。
- `Scheduler.Tests/Program.cs` 新增 `TestMailBadges`、`TestScheduleAdjustments`。临时库 `TestLiveDaemonIntegration` 中的 `CheckAdjustmentLifecycle` 验证补课增改撤销及被替换课程定位、假期与停课独立管理、单节课从停课改为调课再改教室并还原。另验证恢复后再次跳过同一日程、原 ID 复用和撤销后快照移除。
- 便携版为 `dist/windows/Review-v15-x64/`，保留旧版目录与应用版本。共 530 份文件，主程序、DLL、PRI、主窗体及 8 页 XBF、图标和后台已核对。后台与 Cargo Release 产物 SHA-256 一致，Release 集成测试使用此目录内的后台。
- Inno Setup 6 以 v15 便携目录为来源，使用 `apps/windows/installer/Scheduler.iss` 生成 `dist/windows/Scheduler-Windows-Setup-Review-v15-x64.exe`（83,083,757 字节，内部版本 0.1.0，未签名）。编译日志确认压缩 530 项，已检查 PE 文件头和版本信息。同目录 `Scheduler-Windows-Review-v15-x64-SHA256SUMS.txt` 含安装程序、主程序、两个应用 DLL 与后台的 5 条 SHA-256，均已回读核对。未执行安装或卸载，未生成新版 ZIP。
- 按用户要求仅构建及非界面测试。未启动 WinUI，未访问真实日历、邮箱或模型。气泡在列表回收、不同 DPI 与高对比下的视觉效果，弹窗切换、键盘和读屏仍待实机验收。WinApp CLI 查询使用项目引用，目标 SDK 22621 在本机回退至 26100。

## Android 0.2.0 与 Windows Review v16

### 手机端

- `apps/android/app/src/main/java/com/scheduler/app/` 下的 `MainActivity.kt`、`ui/SchedulerStateController.kt` 和 `ui/theme/SchedulerTheme.kt` 使用 Kotlin、Jetpack Compose、Material 3 Expressive、系统动态配色和深浅主题。宽度 600 dp 起使用导航轨，较窄时用底栏。日、周、月、议程共享选中日期和按月加载的时间窗，包含六周网格及所选日起 31 天。宽屏月历分栏。相机、日期时间选择、发现、提醒和小组件均走原生接口。
- `data/ScheduleRepositoryHolder.kt` 单例通过 UniFFI 打开应用私有 `filesDir/scheduler.db`。日历与待同步操作保存在 SQLite。设备身份及本机偏好在 SharedPreferences，配对令牌和指纹在副本元数据中，不得输出。禁止备份迁移复制配对身份。日历编辑与查询在 IO 线程，取消过期的加载。
- `crates/android-ffi/src/lib.rs` 的时段概览使用多星期 `weekdays`。`list_adjustments` 返回 `FfiAdjustment`，带实体类型、原日期、目标日期和可选单节课表单。`ui/sheets/AdjustmentsSheet.kt` 可撤销补课、假期、停课、课程变动和重复例外。单节课改动沿用原 ID。跳过本次取 `originalDateIso`，恢复后再次跳过复用软删除记录。编辑器提供重复间隔、每月日期或星期、次数及截止日，单双周需要学期。删除系列需确认，新增学期后返回原草稿。空提醒保留为空，0 为准时，全天以 09:00 为基准，跨午夜续段不重复提醒。Canvas 待办保留自身默认值策略。
- `notifications/ReminderAlarmScheduler.kt` 记录已安排的提醒 ID，成功重算后取消失效闹钟。开机和时区变化用 WorkManager 重排。Glance 小组件与提醒在本机编辑和收到变更后刷新。应用启动会请求通知权限，只有主动扫码才请求相机权限。界面资源同步维护 `res/values/` 和 `res/values-zh-rCN/`。

### 局域网

- Windows 仍是权威端，手机是离线副本。`crates/win-daemon/src/tls.rs` 将局域网证书及私钥用当前 Windows 用户 DPAPI 保护，保存于本地 `sync_meta.lan_tls_dpapi_v1`。恢复时需要相同用户的解密环境。`lib.rs` 默认重用 `lan_listener_port`，端口被占用时重新分配。旧版临时证书切换后可能要重新配对。
- `SyncPairingSheet.kt` 与 `PairingCamera.kt` 用 Camera2 和 ZXing 在本地解析 Windows 的 `{code,endpoints,fp,role}` 二维码，扫码后用户确认才发送。`parse_pairing_ticket` 检查 6 位码、可用地址和完整证书摘要。`pair_verified` 在 TLS 握手阶段验证扫码指纹。手动配对首次连接通过一次性码和响应校验建立信任，后续固定完整指纹。HTTPS 禁止自动重定向和代理。
- `data/LanDiscovery.kt` 使用 Android NSD 发现 `_scheduler-sync._tcp.` 的 IPv4 主机，限时收集。TXT 中的 `device_id`、`fp` 前缀及 `proto=v1` 仅用于筛选。原地址失败可重新发现或手工输入地址。`sync_at` 必须通过完整证书及权威端 ID 验证才保存新地址。配对和同步串行执行。解除配对保留日历、离线队列和原权威端标识，已同步的副本拒绝混入其他权威端的数据。
- 自动同步默认开启，在 Wi-Fi、有线网络或 VPN 上回前台、修改完成后以及前台每分钟尝试，编辑器打开时暂缓。支持手动同步。后台无常驻同步服务。`sync-engine` 把本地修改与操作日志放在同一事务，权威端接收和副本回放分别使用事务。按依赖层级并保留操作顺序，拒绝非法游标，避免覆盖仍有待传操作的实体。手机显示待传条数、上次同步时间及 Windows 待审冲突数，冲突在 Windows 处理。

### 构建与验证快照

- Android 应用 ID 为 `com.scheduler.app`，versionCode 2，minSdk 26，targetSdk 36，compileSdk 37。使用 Android Studio JBR、NDK 28.2.13676358、Build Tools 36.0.0 与项目 Gradle Wrapper。先在仓库根目录运行 `cargo build --locked -p android-ffi --lib`、`cargo run --locked -p android-ffi --bin gen_kotlin`。`uniffi.toml` 启用 Android 和 Java 8 兼容，避免低 API 调用高版本 Cleaner。生成的 `ffi/android_ffi.kt` 不手改。用 NDK API 26 链接器编译 `aarch64-linux-android`、`x86_64-linux-android` 的 Release 库，strip 后放入对应的 `app/src/main/jniLibs/`。`scripts/package-all.ps1 -SkipWindows` 已同步生成步骤，并按 Gradle 输出的版本名命名 APK。
- 本机设置 `$env:SCHEDULER_TEST_FFI=(Resolve-Path target/debug/android_ffi.dll).Path` 后运行 `apps/android/gradlew.bat -p apps/android --offline :app:testDebugUnitTest :app:assembleRelease :app:lintDebug --rerun-tasks`。该变量让 JVM 测试使用桌面 JNA 和本次构建的 DLL，未设置时跳过原生联调一项。7/7 通过，包括 Kotlin 绑定调用 Rust 内存库、旋转和带行填充的二维码、发现地址、时间窗和提醒。Lint 0 错误、9 警告、1 提示。警告为目标 SDK、依赖版本、英文复数建议和旧版备份配置。
- `cargo test --offline --locked -p schedule-core -p android-ffi -p sync-engine -p win-daemon -p win-ai-mail --no-fail-fast` 通过 56/56。覆盖两库 HTTPS、错误证书、进程重启、原端口被占、离线补传和冲突。Windows Release 控制台检查使用 v16 目录内后台通过 36/36。未实机安装或启动 GUI，未测试真实手机相机、跨设备发现、系统闹钟、Glance 或多尺寸外观，未连接真实邮箱或模型。
- `dist/android/Scheduler-Android-v0.2.0-universal.apk` 为 33,164,805 字节，沿用 0.1.0 证书，APK v2 验签成功。arm64-v8a 与 x86_64 各 117 个绑定符号及 Rust 库 SHA-256 已核对。6 份原生库的 ELF 段与 APK 的 16 KB 对齐检查通过。`dist/windows/Review-v16-x64/` 逐项对比 v15 的 530 个文件，只有 `win-daemon.exe` 不同。`dist/windows/Scheduler-Windows-Setup-Review-v16-x64.exe` 为 83,101,557 字节，Inno Setup，沿用内部版本 0.1.0，未签名。两个产物的 SHA-256 清单均在对应目录。

## Android 0.2.1 与 Windows Review v17 · 配对后同步失败

- schema v4 已迁移课表表结构，之前写入同步日志的课程 JSON 仍可能带单值 `weekday`。在全量或增量回放时，即使该课程已删除，按当前 `CourseSlot` 反序列化仍会报缺少 `weekdays`，导致整批事务回滚。先检查配对、鉴权、错误类别和课程快照字段，避免将所有错误归为连接问题。
- `crates/sync-engine/src/storage.rs` 在同步库初始化时使用事务及 `sync_meta` 标记 `course_snapshot_weekdays_v4` 一次性规范化 `authority_changelog`、`client_oplog`、`sync_conflicts` 中的 COURSE 嵌套 slots 及独立 COURSE_SLOT 快照。只把时段单星期变成数组，保留已有数组、实体 ID、修订、删除状态、日志顺序、冲突状态和游标。禁止用当前课程覆盖历史快照。`replica.rs` 回放旧电脑已生成的批次时共用该迁移逻辑。其他无法处理的数据仍整批回滚，允许原游标重试。配对和同步协议未变。
- `lan_client.rs` 区分证书不符和网络不可达。Android 扫码遇到多个候选地址时，`locate_pairing_host` 使用二维码完整指纹并行检查已有 `GET /lan/v1/ping` 的无凭据 401 应答。仅向匹配的主机发送一次配对请求，仍允许指定单一地址。`android-ffi` 与 `SchedulerStateController.kt` 区分授权、证书、超时、服务响应与本机写库失败。按已保存地址同步时，`lan_last_sync_error` 记录简短分类，临时检查其他地址不会覆盖原故障，成功后清除。同步失败时优先覆盖升级手机、保留配对并点「立即同步」。v15 升级后证书变更时核对电脑再重新扫码。
- 非界面验证在临时数据库复现了 `missing field weekdays`。修正后 `m2_dual_sqlite_sync.rs` 覆盖新旧星期混合、已删除课程、待上传修改、模拟迁移写入失败回滚、冲突记录保留及重试幂等。`m6_android_engine.rs` 通过真实 HTTPS 测试同一配对从写入失败到成功重试、错误证书和多地址选择。五个 Rust 包共 59/59 通过，Windows Release 控制台测试使用 v17 后台通过 36/36。Android 的 8/8 JVM 测试含本机 Rust 库联调，Lint 0 错误、9 警告、1 提示。Windows 实现生成的合成二维码也通过 ZXing 解码核对。未安装覆盖用户应用、未修改真实库或防火墙，未进行真机界面或跨设备复测。
- 交付为 `dist/android/Scheduler-Android-v0.2.1-universal.apk`（versionCode 3，33,381,889 字节，v2 验签通过，证书与 0.2.0 相同，两种 ABI 各 119 个符号、Rust 库哈希、16 KB 对齐已核对）及 `dist/windows/Scheduler-Windows-Setup-Review-v17-x64.exe`（83,106,414 字节，530 个文件，未签名）和 `dist/windows/Review-v17-x64/`。各目录附 SHA-256 清单。

## Windows Review v18 · 托盘退出后安装文件仍被占用

- 旧版托盘和后台退出后，隐藏的 WinUI 窗口仍可能让 `Scheduler.App.exe` 占用安装文件。本次向确认属于旧安装的残留窗口发送正常关闭请求后，Windows Restart Manager 检查主程序、两个客户端 DLL 和后台，返回 0 个占用进程。未确定该隐藏窗口的具体来源。安装器继续使用 Restart Manager，不按进程名强杀。
- `Scheduler.Client/Services/DesktopLifetime.cs` 在 UI 线程区分关闭到托盘、请求退出和主窗口已关闭。`Scheduler.App/MainWindow.xaml.cs` 仅在启用关闭到托盘且托盘可用时取消普通关闭。托盘「退出」绕过隐藏逻辑，主窗口 `Closed` 时仅清理一次，关闭小组件、释放托盘和提醒、落盘设置并停止自有后台，随后经 UI 队列调用 `Application.Exit()`。退出后忽略排队的托盘和小组件操作，避免重新打开窗口。未改数据结构、同步接口或手机端。
- Windows x64 Debug 和 Release 构建均 0 警告、0 错误，分别用 v17、v18 发布目录中相同的后台运行控制台测试，均通过 37/37。`Scheduler.Tests/Program.cs` 的 `TestDesktopLifetime` 覆盖关闭到托盘、托盘不可用、重复退出、重入和清理异常。未启动新版 GUI、运行安装器或实测托盘操作。WinApp 查询系统 SDK 回退至 26100。
- `dist/windows/Scheduler-Windows-Setup-Review-v18-x64.exe`（Inno Setup，83,107,531 字节，内部版本 0.1.0，未签名）包含 `dist/windows/Review-v18-x64/` 的 530 个文件。与 v17 逐项比较 SHA-256，仅 `Scheduler.App`、`Scheduler.Client` 的 DLL 与 PDB 改变。`dist/windows/Scheduler-Windows-Review-v18-x64-SHA256SUMS.txt` 中 5 项校验通过。

## Windows Review v19 与 Android 0.3.0 · Tablink 只读摆件

当前协议、兼容性与复现步骤见 [Tablink 对接说明](docs/TABLINK.md) 和 [合成响应](fixtures/tablink/agenda.json)。本轮只实现 Scheduler 来源端。Tablink T13–T16 负责网页、固件、30 分钟轮询、离线缓存和实际选源。旧后台不认识展示授权，授权摆件后不得让旧版后台共用主库。

- `crates/sync-engine/src/{pairing,storage,protocol}.rs` 在同步层事务迁移 `pairing_tickets.role` 和 `paired_devices.role`。旧记录默认 `sync`，保留令牌摘要、撤销状态、日历和同步队列。日历 schema 仍为 v4，邮件库不变。`PairingStore` 在当前来源签发最新一张一次性票据，5 次错码锁定，兑换和设备授权原子提交。不同角色不可覆盖同一设备 ID。认证按令牌查设备和权限。
- Windows `SyncAndConflictsPage` 在「设置 → 同步」区分「配对 Android 手机」与「配对只读显示设备」。受保护的本机 `POST /api/v1/sync/pairing-ticket` 必传 `role`，二维码为 `{code,endpoints,fp,role}`。展示票据可选中复制。收到 DevicePaired 后清除票据并刷新设备列表。列表显示权限、名称、最近连接和撤销入口。双语资源同步维护。配套更新客户端和守护进程。
- Windows `lan.rs` 对 `display` 仅开放已认证的 ping 和日程，拒绝包括空批次的通用同步。手机 `sync` 批次和各 op 的 device_id 都要与令牌一致。`authority_history_id` 持久化在权威端 sync_meta，`SyncBatchRequest.history_id` 可空，响应必带。副本在回放事务内记录 `last_authority_id/history/time/conflicts/cursor`（各项均带 last_authority_ 前缀），拒绝历史不符的请求或回放。未知字段为 null。手机普通配对拒绝展示二维码及展示授权响应。
- `sync-engine/src/display.rs` 提供共用 `GET /lan/v1/display/agenda?tzid=Asia%2FHong_Kong`。服务端限定时区今天至第 7 天，按 schedule-core 求值、处理 Canvas 日期与显示日、过滤幽灵和已完成项。只输出展示字段。按来源、时区、日期与内容生成每日版本。可传 `known`，清空返回完整空日。16 KiB 分页用 `next` 回传 `page`，校验 snapshot、offset、total，窗口或内容变化返回 409，单项超限 413。不能用同步游标跳过换日或离线编辑。自动切换需要核实主端、历史、游标、时区、待传及冲突状态。
- `android-ffi/src/sharing.rs` 与 `ui/sheets/DisplaySharing.kt` 新增独立 5 分钟 HTTPS 分享。UniFFI 的 `start_display_share`、`display_share_status`、`stop_display_share`、`revoke_display` 对应开始、倒计时与设备、停止、单独撤销。监听一个局域网 IPv4，使用应用私有库 sync_meta 的 `display_tls_v1` 与 `display_port`，禁止日志输出或备份密钥、票据与令牌。仅分享期间可访问，无常驻后台。停止不删除授权，不改手机上行配对和待传操作。
- 合成联调入口为 `crates/sync-engine/tests/display.rs`、`crates/android-ffi/tests/display_https.rs`、`sharing.rs` 到期测试、AndroidClientTest 和 Windows TestLiveDaemonIntegration。`display_baseline` 比较 1,000 条合成日程的实体首包与 8 天展示结果（当前 1,138,963 与 4,552 字节）。`display_samples` 生成脱敏样例。五个 Rust 包共 67/67，真实回环 HTTPS 覆盖两端证书、重连、权限、旧副本与电脑服务关闭后的直连。Windows x64 Release 构建 0 警告、0 错误，用便携目录中的后台运行 37/37。WinApp API 查询回退到本机 SDK 26100。Android 9/9 JVM 测试含本机 DLL，Lint 0 错误、9 警告、1 提示。未运行 GUI、安装器、真实手机或摆件，未访问真实日历、邮箱或模型。
- 发布目录 `dist/windows/Review-v19-x64/` 共 530 个文件，8 个页面 XBF、主程序及后台哈希已核对。`dist/windows/Scheduler-Windows-Setup-Review-v19-x64.exe` 为 83,164,085 字节，Inno Setup，内部版本 0.1.0，未签名。`dist/android/Scheduler-Android-v0.3.0-universal.apk` 为 41,858,557 字节，versionCode 4，沿用 0.2.1 证书，v2 验签通过。arm64-v8a 与 x86_64 两种 ABI 各 127 个绑定名及原生库哈希、6 份 ELF 和 APK 的 16 KB 对齐已核对。两端 SHA-256 清单在对应目录且已回读验证。

## Windows Review v20 与 Android 0.3.1 · Tablink 开发基线

- [当前协议与联调工具](docs/TABLINK.md)配套 [6 个单页场景](fixtures/tablink/agenda.json) 和 [2 KiB 跨页样例](fixtures/tablink/pages.json)。版本号仍为 1，日历表、同步表、UniFFI 方法和 UI 均无变更。Tablink 按只读接口独立开发。手机与电脑的双向操作仍使用 sync 角色。
- `crates/sync-engine/src/{protocol,pairing}.rs` 增加可选 `expected_role` 与 `expected_server_id`，在消费票据和替换授权之前核对。目标不符为 409，旧授权和本次票据保留。摆件每次传 display，手机传 sync。`display.rs` 与 `lan_client.rs` 的 `display_agenda_limited` 支持 `max_bytes=2048..16384`，默认上限保持 16384。较小页长参与 snapshot。翻页改预算为 409，超长单项为 413，预算越界为 400。样例生成器追加 `--pages`。`display_https.rs` 覆盖两端真实监听器。
- `crates/android-ffi/src/lib.rs` 在已有同步进度或待传操作时携带原主端 ID，拒绝换库并在本机写入事务再检查。先前成功同步空库的手机换主端时只移除旧库同步元数据，防止沿用旧 history 导致 409。重新配对同一来源保留历史校验。`sharing.rs` 分享刚好过期时返回 503 或断开监听，避免误判撤销。见 [Android 说明](docs/ANDROID.md)。
- `crates/android-ffi/examples/tablink_lab.rs` 是仅供开发的本机回环程序，使用临时数据与内存凭据。发行版 `dist/tablink/Scheduler-Tablink-Lab-v20-x64.exe --check` 通过。交互模式会在终端显示短期测试票据，请勿转存。它不随正式 App 安装。
- 验证用 `cargo test --offline --locked -p schedule-core -p android-ffi -p sync-engine -p win-daemon -p win-ai-mail --no-fail-fast` 共 70/70。新版后台搭配 Windows Release 测试 37/37。`Scheduler.Tests/Program.cs` 的配置往返断言改为向客户端传入与原状态相反的布尔值，并确认保存不改变系统凭据存在状态，避免假设测试机没有配置凭据。测试未写入密钥。设置 `SCHEDULER_TEST_FFI` 指向本次桌面 DLL，Android JVM 强制重跑 9/9，Lint 0 错误、9 警告、1 提示。未启动 GUI、安装到手机或摆件、测试真实局域网或测量目标固件内存与功耗。
- Windows 复用 Review v19 的桌面程序。`dist/windows/Review-v20-x64/` 530 项逐项比对仅后台二进制变化，`Scheduler-Windows-Setup-Review-v20-x64.exe` 为 83,165,401 字节，内部版本 0.1.0，未签名。`dist/android/Scheduler-Android-v0.3.1-universal.apk` 为 41,891,325 字节，versionCode 5，v2 验签通过且同 0.3.0 证书，两种 ABI 主库比对及 6 个 ELF 与 APK 16 KiB 对齐通过。三个发行物的 SHA-256 清单在各自目录。

## Windows Review v21 与 Android 0.4.1 · 日历与编辑体验

- 本轮限于两端 UI、本地显示计算、表单校验、交互测试和使用指南。上文 Review v20 与 [Tablink 协议](docs/TABLINK.md) 仍是数据基线。不得为页面排序和筛选改动获取范围或传输行为。未改 Rust、API/DTO、表结构、UniFFI、配对授权、发现、同步、分享窗口、分页、证书、邮箱收发或模型调用。日历的界面顺序不写回缓存，也不影响摆件顺序。
- Windows 见 `MainWindow.xaml(.cs)`、`Views/CalendarPage.xaml(.cs)`、`Controls/{Timeline,Month,Agenda}ViewControl.cs`、`App.xaml`。宽屏用四段选择器，窄窗下拉框与快捷键共用同一模式。日期标题及 Ctrl+G 打开日期选择，时间轴缩放在工具栏和 Ctrl+滚轮。缓存页面重新挂载时检查实际主题。浅色、深色、高对比画刷分开，课程颜色只作窄标记。短事件、截止项和幽灵项按屏幕最小高度重叠分道。月历用实际 4–6 周，容量不足仍优先有效考试和待完成任务，展示按全天、起始时间与实际截止时间排序。
- 议程按所选日期及后续 30 天本地筛选。Windows 的 `Client/Layout/{LocalSearchQuery,AgendaFilter,MonthLayout}.cs` 与 Android 的 `ui/views/AgendaProjection.kt` 只从已有快照投影。条件之间取交集，保留显示日、实际截止时间和原对象。Windows 使用 ItemsRepeater 按日复用，宽屏日期、时间、标题、地点分列。Ctrl+F 可从日历进入议程，待办、学期与课程、其他日程、日志和收件箱也可使用。收件箱仅查找已加载的发件人和主题，输入不改变选中邮件，回车或箭头定位结果。待办的三个分类用下划线标示选择，保留时区、完成动画和说明展开状态。
- 编辑见 Windows 的 `QuickTimeInput.cs`、`ScheduleEditor.cs`、`ScheduleFormValidator.cs`、`MonthlyWeekdayOptions.cs` 和 Android 的 `ui/sheets/{ScheduleInputs,EntityEditorSheet}.kt`。校验有效日期、提醒和跨午夜边界，每周与每月按星期单独保留选择，允许第 1–5 个或倒数第 1–5 个星期。手机旋转用 Compose retain 保留内存草稿，不承诺进程被系统杀死后恢复。手机重复日程可按日期跳过本次，删除前明确提示将删除整个系列。学期列表刷新保留输入。
- Android 见 [使用指南](docs/ANDROID.md)。`MainActivity.CalendarSurface`、`ui/theme/SchedulerTheme.kt`、`ui/views/{TimelineGeometry,DayWeekTimelineView,MonthExpressiveView,AgendaTimelineView,CalendarClock}.kt` 管理底栏/侧栏、对齐的日期与时间栏、月历展开及前台时钟。小组件使用明暗主题、本地日期和实际截止时间，打开时只定位唯一有效实例，避免从旧卡片编辑错误日期。设置显示应用通知、提醒频道和精确闹钟状态，沿用原有提醒调度。
- Android 运行 `apps/android/gradlew.bat -p apps/android :app:testDebugUnitTest :app:lintDebug`。设置 `SCHEDULER_TEST_FFI` 为 `target/debug/android_ffi.dll` 可实际跑原生集成。附加 `-PschedulerUiTests=true` 时才编入 `app/src/uiTest` 的 Robolectric API 35 合成场景，`-PschedulerShots=<绝对目录>` 可选输出截图。不把测试依赖带入发行 APK。
- 窄窗周视图由 `TimelineLayoutCalculator.FitSevenDays` 算出可见整列和首次偏移，`CalendarPage.UpdateTimeRail` 让 `TimelineSchedulePanel.TimeRail` 与表头的时钟在横滚时固定。刷新同一周时保留用户的横向位置。课程页限定当前学期，可查课程代码、名称、教师、时段及地点。其他日程页可查标题、地点、日期和时间。两页切到窄窗时重排搜索和操作区。
- Android 顶部日期可跳转。窗口宽度达到 600 dp 用侧栏，其余用底栏。周视图左右滑动时固定左侧小时，点日期进入日视图，切回周视图保留选中日。议程输入时为软键盘让出空间。`ScheduleInputs.EditorSheet` 顶部固定关闭与保存，`OptionRows` 按可用宽度、字体大小排列星期与时长。系统旋转时保留个人日程、活动和考试等表单的内存草稿。日程的起止时间允许跨日，开始与结束相同会阻止保存。

### Review v21 / 0.4.1 交付与验证快照

- Windows x64 的 Debug、Release 重建均为 0 警告、0 错误。`Scheduler.Tests` 两种配置各通过 42/42，使用独立临时库。最终便携目录的后台也已用于 Release 复测。隔离 WinUI 测试窗口使用合成数据，在 150% 缩放检查中英文、明暗、宽中窄布局、缩放、窄窗周末时间栏、4–6 行月历、议程排序与筛选、待办、收件箱选择、课程切换学期、其他日程、跨日及按星期重复。未用真实用户库启动正式版。
- Android 默认 JVM 测试 23/23，含桌面原生库集成。启用 UI 测试的最终全量运行共 42/42，零跳过，包含上述 23 项、18 项 `CalendarScreenTest` 和 1 项 `DraftRecreationTest`。覆盖周视图点选与返回、查找和切页、暗色小屏、横屏、150% 字号、移动端待办详情与勾选分离、草稿重建、调整和删除确认。Debug Lint 0 错误、6 警告（5 项 GradleDependency、1 项 OldTargetApi）。中英文资源键与格式占位符一致，Windows 各 590 项，Android 各 241 项。
- 使用上文 Review v20 的五个 Rust 包命令复测 70/70。核对改前清单中的 99 个来源、接口、同步、分享代码和样例文件均无变化。运行 `dist/tablink/Scheduler-Tablink-Lab-v20-x64.exe --check`，两端均为 3 页、8 天、16 项。电脑删一项后为 15 项，离线手机保留 16 项，独立撤销通过。没有测试真实手机、摆件、跨设备网络、真实邮箱、模型、系统通知或安装升级。
- Windows 发布在 `dist/windows/Review-v21-x64/`，配套 `Scheduler-Windows-Setup-Review-v21-x64.exe`（83,189,465 字节，内部版本 0.1.0，未签名）及 `Scheduler-Windows-Review-v21-x64.zip`（101,611,937 字节）。ZIP 的 530 个文件逐项与便携目录核对，使用时完整解压。`Scheduler-Windows-Review-v21-x64-SHA256SUMS.txt` 共 532 项。后台沿用 v20 原文件，SHA-256 为 `3e0d3b246689fdd354b24c2a0aeea108053e1c5c19ba7b098d2181270fbb78e5`。
- Android 交付 `dist/android/Scheduler-Android-v0.4.1-universal.apk`（41,958,265 字节，versionCode 7，minSdk 26，targetSdk 36），校验见同级 `Scheduler-Android-v0.4.1-SHA256SUMS.txt`。已通过 APK v2 验签，与 0.3.1 同签名证书和权限。arm64-v8a 与 x86_64 共 6 个原生库字节未变，ELF 和 APK 16 KiB 对齐通过。0.4.1 替换本轮较早的 0.4.0 预览版，请覆盖安装，保留手机待同步操作。
- `dist/preview-v21/index.html` 为本地预览，含 9 组 Windows 与 Android 合成场景的原始截图。用独立 Edge 在 320、390、1024、1470 像素宽度核对切换、键盘选项、无水平溢出和原图链接。测试中间产物与日志在 `target/review21-checks/`，不随应用安装。

## Windows Review v22 模块与插件，Android 0.4.2 图标

### 当前边界

- Windows 默认安装并启用 `scheduler.hkust`、`scheduler.table`、`scheduler.tablink`、`scheduler.canvas`、`scheduler.mail`、`scheduler.widget`。设置页的「模块与插件」使用分类 ID 8，筛选分类后仍按 ID 选择。主程序保留本地 CRUD、手动学期和课程、已保存的截止任务、提醒、托盘、手机配对和双向同步。卸载移除模块登记和独立包，保留用户数据、插件设置、设备授权以及应用内置的原生实现与重装资源。
- 入口为 `apps/windows/Scheduler.Client/Modules`。随附的 JSON 清单由 Client 项目嵌入。模块根目录为 `%LOCALAPPDATA%\Scheduler\modules`，`catalog.json` 格式为 `{schema:1,revision:UUID,installed:{id:{enabled,digest,importer}}}`。`packages/<sha256>.schedplugin` 存安装时核对的原始字节，`settings/plugin-<id>.json` 存本机表单字符串。写入用 `write.lock`、修订校验和原子替换，首次成功后锁文件留标志以区别已丢失的登记表。表损坏或遗失时停止装载，单包损坏只隔离该项。不要静默重置或自动打开分享。另一实例变更后可在管理页刷新，调用脚本前后会重新检查修订与包内容。
- `AppWindowContext` 可传独立数据目录，绑定临时偏好、模块目录和日历库。正式客户端在 `--db` 之外传 `--managed-modules`，校验本地 stdout 中 `daemon_ready.module_api == 1`。诊断仍不能输出握手。请同时更新客户端和守护进程。独立内存实验或没有模块目录的非托管实例保留默认服务。后台从主库父目录的 `modules` 只读检查登记、开关、清单摘要和内置 ID，停用时拒绝相关请求。
- `crates/win-daemon/src/modules.rs` 和 `lan.rs` 只给摆件增加入口控制。停用时隐藏 Windows 摆件界面、清理显示中的配对码、阻止新的摆件票据、兑换、探活和日程请求，保留既有授权。手机仍能配对和同步，手机独立分享也不受此开关影响。启用时保持原有日程数据获取、分页、鉴权、编码和传输。与 v21 对照，`agenda_handler` 与 `sync_handler` 函数内容一致。不要改动外部 Tablink 项目或两端共享的日程、同步、Android FFI 代码来实现 Windows 模块。
- `MainWindow.ApplyModules` 管理导航、角标、页面切换、托盘与小组件生命周期。`SettingsPage` 按分类延迟加载，`ModulesView` 提供搜索、安装、权限复核、启停、卸载与离线重装。`MaintenanceService` 按模块限制定时刷新，邮箱模块还管理 AI、PDF 与清理。关闭订阅不移除已有 Canvas 截止任务。关闭小组件不影响关闭到托盘的偏好。
- 课程入口在 `CoursesAndSisPage`。保留原 HKUST 剪贴板 HTML 和 `hkust-peoplesoft-html` 解析，其他来源通过 `CourseDocument` 和 `CourseImport` 转为同一预览。支持 CSV、TSV、首工作表 XLSX、按学校映射列和脚本输入。切换来源或学期作废旧预览，切离页面取消脚本。Windows `POST /api/v1/sis/import` 使用 `preview_override`、`expected_module_digest`、`expected_semester_rev`。整学期替换必须同时传 `expected_course_revisions`（课程 UUID 到 rev 的字典，空学期也传空字典）。守护进程在 authority 锁内比较课程集合和修订，变化返回 409，模块不可用返回 503。确认前不写入，仍走原权威导入事务。
- 插件接口 v1 见 [Windows 插件指南](docs/WINDOWS_PLUGINS.md) 和 [清单 Schema](docs/plugin-v1.schema.json)。`IPluginSource` 只负责提供候选包，目前提供本地安装。无在线市场。脚本包为 ZIP，根目录仅 `plugin.json` 和 `main.js`，配置型可直接装 JSON。声明的导入、HTTPS 入口、页面、设置和脚本能力必须匹配。独立页面以 `plugin/<id>/<key>` 注册，由 `PluginSurfacePage` 和 `PluginUi` 构建原生表单，不注入 XAML。示例源码在 `apps/windows/PluginSamples/{school,study}`，打包用 `./scripts/package-plugin.ps1 ./apps/windows/PluginSamples/study`。
- `Scheduler.PluginHost` 使用 Jint 4.19.0 与 Acornima 1.9.3。只在用户提交页面或主动导入时为单次调用启动进程。传入 JSON，不向脚本开放 CLR、文件、网络、凭据或后台令牌。执行器限时 2 秒，外部超时 5 秒，输出上限 1 MiB。进程由单进程、256 MiB 的 Windows Job Object 限制。此机制没有操作系统级沙箱隔离，只应安装可信来源的脚本。`PluginHost.targets` 接入 App 和 Tests，发布除原文件外还必须带脚本宿主的 exe、dll、deps.json、runtimeconfig.json、Jint.dll、Acornima.dll 和两份 licenses 文本。
- 图标源是用户给出的 [assets/Scheduler.svg](assets/Scheduler.svg)。生成方式写在 `scripts/build-icons.cjs` 开头。Windows 使用 `Assets/AppIcon.ico`，含 16–256 像素的 18 个尺寸。Android `drawable/ic_launcher.xml` 是含彩色和系统单色层的自适应矢量图标。Android 源码差异仅此资源及 `app/build.gradle.kts` 的 versionName 0.4.2、versionCode 8。不要调整 Android 功能、界面、原生库和传输。

### Review v22 交付与验证快照

- .NET x64 Debug、Release 重建均零警告、零错误，分别用对应的 `win-daemon` 运行 `Scheduler.Tests` 各通过 55/55。使用发布目录的守护进程复测 Release 55/55。双语 RESW 每种 677 项。隔离 WinUI 测试包使用合成学期和临时库，关闭 mDNS，已测试安装取消和确认、导航、设置、禁用/卸载/重装、搜索、切换四个来源、改教室后写入、过期确认、取消与重新替换、窄窗和明暗主题。测试包已注销。未启动用户的正式数据副本。
- Rust 五个包离线锁定测试通过 70/70。`cargo run --offline --locked -p android-ffi --example tablink_lab -- --check` 的两端均返回 3 页、8 天、16 项，电脑删除后 15 项，离线手机仍有 16 项，独立撤销通过。Windows 托管模式还以独立临时库测试了停用与恢复、匿名角色限制、原配对复用、损坏登记、手机同步和权限隔离。
- Windows 交付在 `dist/windows/Review-v22-x64/`、`Scheduler-Windows-Setup-Review-v22-x64.exe` 和 `Scheduler-Windows-Review-v22-x64.zip`。安装器沿用内部版本 0.1.0，未签名。发布目录、便携目录、ZIP 的 539 个文件逐一相符，安装器纳入同样的 539 份源文件。SHA256SUMS 共 541 项，发布后台 SHA-256 为 `bb19c8f58122d24f460af9bbcbbf56d6551f6546b70f4fbfc7d1a2b0c11bab8f`。已核对主程序和安装器全部 18 帧图标以及 Win32 大小图标提取。
- `dist/plugins/Scheduler-Plugin-Starter-v1.zip` 含两个可安装包、源码、CSV 和 JSON 样本、开发指南、Schema 与打包脚本。重新解压打包后两包与实测文件一致。已用发布版 Client 和脚本进程验证合集和指南中的四个插件。Schema 测试通过 4 个正例与 7 个反例。`dist/preview-v22/index.html` 提供 9 组本地预览，独立 Edge 断网检查 320、390、790、1024、1470 像素宽度、键盘切换、链接与横向溢出。
- Android 交付为 `dist/android/Scheduler-Android-v0.4.2-universal.apk`，配套同目录 SHA256SUMS。已运行 42 项原有检查和一项临时 Robolectric 图标渲染检查，共 43/43。lint 为 0 错误和 6 项原有目标 SDK、依赖版本提示。v2 签名与 0.4.1 同证书，权限、3 份 DEX、6 份原生库均未变，两种 ABI 的 ZIP 与 ELF 16 KiB 对齐通过。对照 1,117 个归档条目，仅图标和清单中的版本号有差异。请直接覆盖安装保留数据。
- 本轮中间产物和测试日志在 `target/review22-checks`，不随应用安装。未实测 Android 真机升级、跨设备局域网、真实 Tablink 硬件、真实邮箱或模型。

### 公开源码与安装验证

- 发布标签为 `review-v22`。将两端安装包、Windows 便携 ZIP、插件开发包、两个示例插件及 `SHA256SUMS.txt` 放在 GitHub Releases。仓库忽略 `dist/`、`target/`、本机配置、工作区工具、签名目录和生成的 JNI 库。示例图使用合成数据。禁止发布实际日程、订阅、账号、凭据、备份和诊断日志。
- 在 Windows x64 上验证了原位安装。先在应用完全退出时复制整个本地数据目录，使用 Inno Setup 的当前用户静默模式，禁止自动重启应用。安装器返回 0。安装目录 539 份发布文件均与校验清单一致，原 28 份数据和设置与备份的 SHA-256 一致，未启动主程序。
- `scripts/package-all.ps1 -AndroidNativeOnly` 仅生成 UniFFI 绑定和两种架构的原生库，Android SDK 可由 `ANDROID_HOME` 指定。Gradle 的发布签名优先读取环境变量。使用默认密钥库时，还支持本机 `apps/android/keystore/release.password`。生成新密钥时从环境读取口令，避免在脚本与命令参数中写入口令内容。修改打包配置后，原 APK 的签名证书和文件哈希不变。Android 运行时代码和 Tablink 数据逻辑未调整。
- 仅复制 Git 待提交的项目文件后，Windows Release 还原与编译零警告、零错误，配套后台集成测试再次通过 55/55。Android 从源码生成的 Kotlin 绑定及两种架构的原生库均与原文件逐字节相同。未提供发布密钥或本机配置的副本生成调试 APK，启用 FFI 和 Compose 的仓库内测试 42/42 通过，无跳过项。

## Windows Review v23 · 全天事件颜色和日期翻页

- 全天活动和个人事件沿用 `EvaluatedAllDayItemDto.ColorHex`。`UiHelpers.CalendarMarker` 为全天项提供所选颜色，未设置时使用默认标记，高对比度下使用系统主题。`CalendarDetails.AllDayChip`、`AllDayButton` 在日、周、月和单日清单中显示同色边条与浅底，议程使用同一标记。保留详情、右键菜单和读屏名称。节假日、调休和 Canvas 待办仍使用各自的样式。
- `CalendarPage.xaml` 由星号列容纳日期和学期文字，右端依次为上一时段、今天、下一时段。缩放按钮在这组操作左侧。`CalendarPage.OnCalendarSizeChanged` 负责窄窗换行和对齐。加载期间用 `CalendarViewModel.IsTimeline` 保留缩放按钮位置，用 `CanZoom` 控制可用性。翻页时不重新测算固定标题宽度。
- `Scheduler.Tests/Program.cs` 覆盖跨年换日时的缩放状态、全天活动与个人事件的颜色及单项改色。Windows x64 Debug、Release 均零警告和零错误，分别通过 55/55，配套发布后台复测 55/55。隔离 WinUI 测试使用临时库，验证四种视图在改色前后的控件颜色、明暗主题、中文与英文，11 种宽度共 28 组布局和 112 次前后翻页均通过。测试包已注销，未切换系统高对比度。
- 交付路径为 `dist/windows/Review-v23-x64/`、同目录的 v23 安装包、便携 ZIP 和 SHA256SUMS。安装器未签名，内部版本仍为 0.1.0。已备份后原位覆盖 v22，539 个程序文件与发布目录、ZIP 逐项一致，36 个数据及偏好文件安装前后哈希一致，未启动安装版。GitHub 标签为 `review-v23`，附件校验清单在 `dist/github/review-v23/SHA256SUMS.txt`。守护进程、Android 0.4.2、插件开发包与示例沿用 v22 原文件。共享引擎、Tablink 取数与传输逻辑均未改变。

## Windows Review v24 与 Android 0.4.3 · 独立联网、校园登录与平板导航

- Android `MainActivity.kt` 的 `CalendarSurface` 在宽度 ≥ 600 dp 时固定导航栏高度，滚动只作用于内层 Column，新建和四个视图按剩余高度均布。小窗保留底部导航。versionCode 9。Robolectric 新增中英文平板竖屏、深色横屏和低高度大字体滚动检查，45/45 通过，lint 0 错误及 6 项已有提示。APK 通过签名与 16 KiB ZIP 对齐检查，证书、权限和 6 个原生库与 0.4.2 一致。截图为模拟数据，未做真机验证。
- Windows 插件 API 1 新增 `network` 与 `networkHosts`，可选 `webLogin`、`loginUrl`、`allowedHosts`。安装与更新时需勾选授权。脚本操作和 `format: "network"` 导入由用户触发，在线导入不读文件和剪贴板。旧的离线插件不获得新权限。清单、登录及请求限制详见 [插件指南](docs/WINDOWS_PLUGINS.md)。`PluginSamples/online` 读取本仓库公开样本，`weblogin` 是需替换学校域名和数据映射的开发模板。
- `PluginRuntime.ServeAsync` 通过子进程管道处理操作码 1 普通请求、2 会话请求、3 退出。请求有 4 字节小端长度，响应为单行 JSON，0 后为最终 JSON。客户端 `PluginHttp` 负责 HTTPS GET/POST、可信目标检查、超时及限流。每次最多 4 次，单次 8 秒，联网引擎 20 秒、进程 25 秒。脚本进程不接收 Cookie 容器，普通 `http.request` 不带登录会话。替换 Windows 客户端时必须带上同版脚本进程。
- `PluginLogin.ShowAsync` 使用全新私密 WebView2，限制登录与框架跳转。用户明确继续后，`ModuleCatalog` 仅在内存按包摘要和取课域名维护 `PluginSession`。页面、导入器、模块菜单和 `session.logout()` 可清除本地会话。停用、卸载和升级会撤销旧会话。不可记录请求正文、含票据的登录地址、凭据或 Cookie。依赖浏览器本地令牌、弹窗或禁止内嵌登录的学校需另行适配。
- x64 Debug、Release 均零警告和零错误，客户端和配套发布后台各轮 58/58 通过。隔离 WinUI 以临时库验证联网授权与取消、真实公开样例页面和导入、模拟校方登录、带会话取课、退出清空预览与取消不写库。未登录真实学校。守护进程与旧版二进制一致，Tablink 取数、传输、同步及共享 Rust 均未改。便携 ZIP 和发布目录逐一核对 539 个文件。安装程序未签名。产物在 `dist/windows`、`dist/android`、`dist/plugins/review-v24`，GitHub 标签 `review-v24`，校验清单在 `dist/github/review-v24/SHA256SUMS.txt`。
