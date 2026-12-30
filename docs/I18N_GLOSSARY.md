# 中英双语术语表与界面宽度规范 (I18N Glossary)

> **布局硬规则**：所有网格表头、状态徽章、悬浮胶囊与紧凑按钮，**必须按英文文案（`en-US`）宽度预留最小宽度**，严禁中文正常显示而英文被截断为 `...`。用户自定义创建的事件/课程/活动标题保持原语言，不强行翻译。

---

## 1. 紧凑徽章与语义标签（Compact Badges）

| 语义键 (Key) | 简体中文 (`zh-CN`) | English (`en-US`) | 建议最小宽度 / 约束 |
| :--- | :--- | :--- | :--- |
| `Badge.HolidayShort` | `休` | `Off` | 36px（月格角标） |
| `Badge.HolidayBanner` | `休 · {0}` | `Off · {0}` | 整列宽单行省略 |
| `Badge.SubShort` | `补·{0}`（如 `补·周三`） | `Sub·{0}`（如 `Sub·Wed`） | 64px |
| `Badge.SubBanner` | `补 · 按{0}课表` | `Sub · Follows {0}` | 整列宽单行省略 |
| `Badge.Moved` | `调` | `Moved` | 52px（右上角徽章） |
| `Badge.MovedTo` | `调至 {0}` | `Moved to {0}` | 96px |
| `Badge.Cancelled` | `已停课` | `Cancelled` | 72px |
| `Badge.Exam` | `考` | `EXAM` | 48px |
| `Badge.OddWeek` | `单周` | `Odd Wk` | 58px |
| `Badge.EvenWeek` | `双周` | `Even Wk` | 64px |
| `Badge.TeachingWeek` | `第 {0} 周` | `Wk {0}` | 52px |
| `Badge.RoomTbd` | `教室待定` | `Room TBD` | 76px |
| `Badge.TimeTbd` | `时间待定` | `Time TBD` | 76px |

---

## 2. 核心领域实体与星期缩写

| Key | `zh-CN` | `en-US` |
| :--- | :--- | :--- |
| `Entity.Semester` | 学期 | Semester |
| `Entity.Course` | 课程 | Course |
| `Entity.CourseSlot` | 上课时间槽 | Class Slot |
| `Entity.Exam` | 考试 | Exam |
| `Entity.Activity` | 活动 | Activity |
| `Entity.PersonalEvent` | 个人日程 | Personal Event |
| `Entity.Holiday` | 假期 | Holiday |
| `Entity.CanvasDeadline` | Canvas 截止 | Canvas DDL |
| `Weekday.Mon`..`Sun` | 周一 / 周二 / 周三 / 周四 / 周五 / 周六 / 周日 | Mon / Tue / Wed / Thu / Fri / Sat / Sun |

---

## 3. 视图与导航模块

| Key | `zh-CN` | `en-US` |
| :--- | :--- | :--- |
| `View.Day` | 日 | Day |
| `View.Week` | 周 | Week |
| `View.Month` | 月 | Month |
| `View.Agenda` | 议程 | Agenda |
| `Nav.Calendar` | 日历 | Calendar |
| `Nav.AiInbox` | AI 审核 | AI Inbox |
| `Nav.Courses` | 学期与课程 | Terms & Courses |
| `Nav.CanvasDdl` | Canvas DDL | Canvas DDL |
| `Nav.Sync` | 同步与冲突 | Sync & Conflicts |
| `Nav.Logs` | 日志与审计 | Logs & Audit |
| `Nav.Settings` | 设置 | Settings |

---

## 4. AI 审核、同步状态与表单校验

| Key | `zh-CN` | `en-US` |
| :--- | :--- | :--- |
| `Log.SystemTab` | 常规日志 | System Logs |
| `Log.AiTraceTab` | AI 调用审计 | AI Audit Traces |
| `Log.PromptSent` | 发送提示词 | Sent Prompt |
| `Log.AttachedFiles` | 发送文件 | Sent Files |
| `Log.RawResponse` | 原始返回 | Raw Response |
| `Ai.Approve` | 确认写入 | Approve |
| `Ai.EditAndApprove` | 编辑后写入 | Edit & Approve |
| `Ai.Reject` | 忽略 | Reject |
| `Ai.ConflictWarning` | 检测到时间冲突 | Time conflict detected |
| `Ai.MultimodalRequired` | 仅支持多模态视觉模型，请选择支持图像输入的模型 | Only multimodal vision models are supported. Please select a vision-capable model. |
| `Sync.Synced` | 已同步 · {0} | Synced · {0} |
| `Sync.OfflinePending` | 离线模式 · {0} 条待同步 | Offline · {0} pending |
| `Sync.SyncNow` | 立即同步 | Sync Now |
| `Sync.KeepWindows` | 保留 Windows 版 | Keep Windows |
| `Sync.KeepAndroid` | 采用 Android 版 | Keep Android |
| `Sync.MergeFields` | 字段级合并 | Merge Fields |
| `Form.CourseDateFallbackHint` | 默认跟随学期边界 ({0} ~ {1}) | Follows term bounds ({0} ~ {1}) |
| `Form.ParityRequiresSemester` | 选择单周/双周重复时必须绑定一个学期 | A semester is required for odd/even week recurrence |
