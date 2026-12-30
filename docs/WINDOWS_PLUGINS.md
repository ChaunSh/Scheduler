# Scheduler Windows 模块与插件

适用于 Windows Review v24 x64，插件接口版本为 1。Android 继续作为独立的日程副本，手机不安装这些插件。

## 在应用里使用

打开 **设置 → 模块与插件**。通过开关启用或停用某一项。点右侧「…」查看详情与权限、打开设置或卸载。上方支持按名称、用途、作者和 ID 搜索，按 Ctrl+F 可跳到搜索框。另一份 Scheduler 改动了模块时，点击刷新重新读取。

| 功能 | 启用后的入口 | 停用后的行为 |
| --- | --- | --- |
| 港科大 SIS | 学期与课程 → 导入课表 → 港科大 SIS | 隐藏该来源及对应的教务网站入口 |
| 表格课表 | 学期与课程 → 导入课表 → 表格课表 | 隐藏通用表格来源，其他学校的插件可独立工作 |
| Tablink 摆件 | 设置 → 同步 | 隐藏摆件配对和授权列表，拒绝新的摆件配对、探活和日程读取。保留授权，恢复后原设备可以继续使用 |
| Canvas 订阅 | 待办、设置 → Canvas | 停止新的订阅刷新，已导入的截止任务继续出现在日历中 |
| 邮箱与 AI | 邮件日程、校历 PDF、邮箱和模型设置、AI 审计 | 停止新的收信、发送和清理任务，隐藏相关页面与角标。邮箱、排除记录、已发送状态和审核数据保留 |
| 桌面小组件 | 日历工具栏、托盘、设置 → 桌面 | 关闭小组件窗口并隐藏小组件命令，保留桌面位置和显示偏好 |

首次启动安装并启用上述六项。卸载内置模块后，可直接点「重新安装」。管理器会移除安装登记和相应的本地模块包，应用仍自带恢复用的内置定义和执行这些功能的原生代码。停用或卸载不会撤销已发往外部服务的请求。需要永久撤销某台摆件的授权时，请先在「同步」里撤销该设备。

本地日历、手动编辑、学期管理、提醒、托盘、手机双向同步和冲突处理仍由主程序负责。全部课程来源停用后，可以继续手动添加课程。

### 安装与更新

1. 从可信作者处取得 `.schedplugin`、插件 ZIP 或单文件 JSON。点「安装插件」选择本地文件。开发示例合集请先解压，再选择其中一个 `.schedplugin`。
2. 检查作者、插件 ID、版本、功能、页面和目标网址。可对照作者另行提供的 SHA-256。哈希只能核对内容，无法证明作者身份。联网插件需要额外勾选同意。请确认取课、登录及跳转的每个域名都可信。取消时不会安装或运行脚本。
3. 确认后导航或导入来源立即出现。页面右上角齿轮和模块列表的「… → 插件设置」打开同一组设置。修改后保存。点「恢复默认值」先恢复表单默认值，仍需保存才会写盘。
4. 同 ID 的更高版本可从「安装插件」更新，更新前会再次要求确认。已停用的插件更新后保持停用。卸载保留该 ID 的本机设置，重装后同名有效字段可继续使用。请勿把密码、令牌或密钥填进插件表单。

### 试用示例

- **教务处课表样例**（`example.school`）只包含一份表头映射。选择一个 12 周以上的示例学期，再用这个来源读取 `school/example.csv`。预览会列出 2 门课、3 个时段，其中程序设计的课堂在周一和周三，实验在单周周五。
- **学习计划**（`example.study`）添加两个导航入口和独立设置。打开「学习计划」，输入 120 分钟并执行，默认每段 25 分钟、间隔 5 分钟，结果为 4 段、共学习 100 分钟、剩余 5 分钟。「自习指南」是无需运行脚本的静态页。在「导入课表」选择这个插件，读取 `study/example.json` 可预览按节次转换的 1 门课、2 个时段。
- **在线示例课表**（`example.online`）从本项目公开的样例 JSON 读取 2 个时段。在「示例课程」点「获取课程」只查看数据，在「导入课表」选此来源再点「在线获取」生成可编辑预览。示例不发送表单、设置或学期信息。

预览期间不写入日历。修改教室、时间、星期或周次后可选择追加或整学期替换。**默认追加**，重复导入可能产生重复课程。整学期替换须再次确认，确认期间的课程增删或版本变化会阻止旧预览覆盖新数据。想试用示例时可以只看预览，点取消退出。

## 新学校如何接入

先看学校的数据格式。列含义相同、叫法不同，通常只需要一份 JSON。如果需要把第几节转换成时间，或解析自定义文本和 HTML，可以附加一个脚本。文件方式由用户在浏览器中登录并导出。学校提供在线接口时，可以使用下文的独立 HTTPS 请求和网页登录。插件不能继承外部浏览器的会话。

### 直接导入通用表格

在首行填列名，每行代表一个上课时段，表格可从剪贴板粘贴，也可选择 CSV、TSV、TXT 或 XLSX 文件。可先复制以下 CSV 测试。

```csv
课程代码,课程名称,星期,开始时间,结束时间,地点,教师,班别,周次,单双周
CS101,程序设计,"周一,周三",09:00,10:20,E1-204,张老师,L1,1-12,每周
CS101,程序设计,周五,14:00,16:00,实验室,李老师,LA1,1-12,单周
```

| 字段 | 通用中文列名 | 约定 |
| --- | --- | --- |
| `code` | 课程代码 | 必填。同代码合并，不区分大小写。同代码的课程名必须相同 |
| `title` | 课程名称 | 必填 |
| `days` | 星期 | 必填。支持 1–7、周一至周日、一至日、Mon、Monday、Mo 等。多天可用逗号、顿号、空格或斜杠分隔 |
| `start`、`end` | 开始时间、结束时间 | 必填。推荐 24 小时制 HH:mm。结束早于开始表示跨夜，起止相同无效 |
| `room`、`teacher` | 地点、教师 | 可留空。教师按时段保存 |
| `section`、`type`、`classNo` | 班别、类型、班号 | 类型支持 LEC、TUT、LAB、SEM 等，自定义名称也会保留。省略时按班别推断 |
| `weeks` | 周次 | 如 `1-12` 或 `2-4,6`。连续周存为范围，其余存为指定周，超出教学周会提示 |
| `parity` | 单双周 | 每周、单周、双周或 all、odd、even |
| `from`、`to` | 起始日期、结束日期 | `yyyy-MM-dd`，在所选学期内。留空则沿用学期边界 |

通用表格也接受上表中的英文字段名。推荐 UTF-8 文本。支持逗号、分号或制表符分隔及带引号的字段。XLSX 读取首个工作表、共享字符串和缓存值，可识别 Excel 时间小数及 1900、1904 日期系统。不执行宏、公式或外部链接。请先在电子表格软件中计算并保存结果。

### 只配表头的插件

另存为 UTF-8 的 `plugin.json`，按学校实际表头修改 `columns` 的值，即可直接从设置安装。正式发布前请换成自己的 ID 和作者名。

```json
{
  "apiVersion": 1,
  "id": "campus.example",
  "name": "Campus timetable",
  "nameZh": "校园课表",
  "version": "1.0.0",
  "author": "Campus IT",
  "description": "Import a timetable exported by the registrar.",
  "descriptionZh": "导入教务处导出的表格，每个时段一行。",
  "permissions": ["import"],
  "importer": {
    "format": "table",
    "columns": {
      "code": "课程号",
      "title": "课程名",
      "days": "上课日",
      "start": "上课",
      "end": "下课",
      "room": "上课地点"
    }
  }
}
```

指定 `columns` 时必须映射五个必填字段，其余按需添加。表头不能重复。若需提供网页入口，在 `importer.portal` 写不含用户名或密码的 HTTPS 地址，并在 `permissions` 加入 `portal`。只有用户点击时才会打开网页，网址不能含访问令牌。

## 插件接口 v1

插件只影响当前 Windows 用户。清单使用 camelCase，编码为 UTF-8。安装器拒绝未知字段、重复属性、重复字段键、未知权限和占用内置 ID 的包。

开发时可将 [插件清单 JSON Schema](plugin-v1.schema.json) 关联到编辑器中的 `plugin.json`。请通过编辑器设置关联，清单本身不接受 `$schema` 等额外属性。也可在支持 JSON Schema 2020-12 的 PowerShell 中运行 `Test-Json -Path ./plugin.json -SchemaFile ./plugin-v1.schema.json`。Schema 用于预检，最终由客户端复查字段、权限及安装包内容。

| 清单项 | 说明 |
| --- | --- |
| `apiVersion`、`version` | 数字 1 和三段数字字符串。版本如 `1.0.0`，各段不带多余前导零，最多六位 |
| `id` | 2–6 段小写标识，以点分隔。每段以字母开头，其余允许数字、小写字母或连字符，每段最多 31 字符，总长最多 80。`scheduler.*` 保留给内置模块 |
| `name`、`author`、`description` | 分别最多 64、80、600 字符。可用 `nameZh`、`descriptionZh` 提供中文显示 |
| `importer` | 每包最多一个来源。普通表格用 `format: "table"`。脚本可选 `table`、`html`、`text` 或 `network`，设置 `useScript: true`。脚本自行映射列，不能同时配置 `columns` |
| `pages` | 最多六页。每页在导航区各有一个入口，路由由插件 ID 和页面 key 组成。至少提供一个页面或一个导入来源 |
| `settings` | 与页面字段相同的表单数组。多个页面和导入器共享这组本机设置 |
| `permissions` | 按功能精确声明 `import`、`portal`、`pages`、`settings`、`javascript`、`network`、`webLogin`。多报、少报都会被拒绝。第三方没有设备、邮箱、Canvas、后台服务或数据库权限 |
| `networkHosts` | 允许脚本请求的 API 域名。开启联网时必填 |
| `loginUrl`、`allowedHosts` | 独立登录入口和登录跳转域名。声明网页登录时必填 |

### 独立页面和设置

页面的 `key`、`title` 必填。标题和主按钮文本各不超过 40 字符，`body` 最多 3000 字符。图标可选 `document`、`calendar`、`book`、`clock`、`list`、`star` 或 `calculator`。不填 `action` 时页面为静态说明，需要非空 `body`，不能带输入字段。设置 `action` 后，用户点击按钮才会运行脚本。可用 `titleZh`、`bodyZh`、`actionZh`、`labelZh` 本地化。

页面 `fields` 和插件 `settings` 分别最多 20 项。每项有 `key`、`label`、可选的 `type` 与 `default`。页面和字段 key 均以小写字母开头，之后可用大小写字母、数字、下划线，最长 40 字符，禁用 `prototype` 和 `constructor`。同一表单内的字段 key 不能重复。

**默认值、表单输入和设置值一律为字符串。** `text` 默认空串，上限 256 字符。`multiline` 允许换行，上限 4096。`number` 用小数点，默认值应是可解析的数值字符串。`toggle` 只接受 `"true"` 或 `"false"`。`choice` 需要 1–32 个互不重复的 `choices`，默认值须为其中一项。

下面是一份可独立打包的页面清单和脚本。用户切换显示语言时，缺少中文的文案会回退到默认值。

```json
{
  "apiVersion": 1,
  "id": "campus.reading",
  "version": "1.0.0",
  "name": "Reading time",
  "nameZh": "阅读时间",
  "author": "Campus IT",
  "description": "Calculate reading time locally.",
  "permissions": ["pages", "settings", "javascript"],
  "pages": [
    {
      "key": "estimate", "title": "Reading", "titleZh": "阅读估时", "icon": "book",
      "fields": [{"key":"pages","label":"Pages","labelZh":"页数","type":"number","default":"12"}],
      "action": "Calculate", "actionZh": "估算时间"
    }
  ],
  "settings": [
    {"key":"pace","label":"Minutes per page","labelZh":"每页分钟数","type":"number","default":"3"}
  ]
}
```

```js
function run(input) {
    const minutes = Number(input.fields.pages) * Number(input.settings.pace);
    const label = input.locale === "zh-CN" ? "预计分钟数" : "Estimated minutes";
    return { rows: [{label, value: String(minutes)}] };
}
```

### 脚本的输入和输出

代码文件名固定为 `main.js`，提供同步函数 `run(input)`。每次调用创建全新的执行环境，状态请放在由用户编辑的插件设置里。插件只能返回普通 JSON。不要返回 Promise、HTML 控件或 XAML。

- 点击页面操作时收到 `{kind:"page", page, fields, settings, locale}`。`page` 是页面 key，`locale` 为 `zh-CN` 或 `en-US`。返回 `{text, rows}`，可以只返回其中一项。`text` 最多 8000 字符，`rows` 最多 60 行，单行格式为 `{label:"名称", value:"数值"}`，两项分别最多 90、1024 字符。文本由原生控件显示。
- 用户选择课表后收到 `{kind:"import", format, text, rows, workbook, date1904, settings, semester}`。`semester` 包含 ISO 日期 `start`、`end`、总周数 `weeks` 和周首日 `weekStart`（例如 `Mon`）。不包含用户的其他课程和日历内容。
- `table` 的 `rows` 是含表头的二维字符串数组。XLSX 的 `text` 为空，`workbook` 为 true，`date1904` 标记工作簿日期系统。纯文本格式的 `text` 是原始文本，`rows` 为空。HTML 剪贴板可包含浏览器的 CF_HTML 头。脚本自行处理字符串，不提供 DOM。
- 课表脚本返回对象数组，每个对象代表一个时段，使用上文表格里的英文字段，**值全部为字符串**。例如 `[{"code":"CS101","title":"程序设计","days":"Tue","start":"08:30","end":"09:50","room":"E1"}]`。主程序校验后只生成预览。自定义课程来源一次最多 120 个时段。
- HTML 文件扩展名为 `.htm` 或 `.html`。文本来源接受 `.txt`、`.json`、`.csv`、`.tsv`。第三方来源文件上限 4 MiB，文本上限 1,048,576 字符，表格最多 300 个非空行、64 列，单元格最多 4096 字符。脚本入参序列化后另有 8 Mi 字符上限。

### 独立联网与学校登录

在 `plugin.json` 的 `permissions` 中加入 `javascript` 和 `network`，并在顶层设置 `networkHosts`。用户在安装或升级时勾选授权。未声明联网的脚本没有 `http` 或 `session` 对象。点击页面操作或发起导入时才执行脚本。与 Tablink、手机同步和邮箱服务无关。

- **公开接口**可用 `http.request({url: "https://portal.campus.example/api/terms"})`。不会带上登录 Cookie。
- **登录接口**参考开发包的 `weblogin` 目录。模板使用保留的示例域名，需要替换为学校公布的登录地址、课表接口、字段和插件 ID。额外声明 `webLogin` 权限、`loginUrl` 及 `allowedHosts`。登录入口和所有 `networkHosts` 都必须在 `allowedHosts` 中。只出现在登录名单的统一认证站点不能被脚本直接请求。
- **在线导入**设置 `"importer": {"format":"network","useScript":true}` 并声明 `import`。在「学期与课程 → 导入课表」选插件，点「在线获取」。不读取剪贴板或文件，`text` 为空字符串，`rows` 为空数组。返回的时段仍要经过预览和确认。
- **网页登录**在首次操作时打开单独的 WebView2 InPrivate 窗口。核对域名，完成学校要求的认证后点「使用此会话继续」。主页面和框架跳转受名单限制，不允许打开新窗口、下载或跳过证书检查。页面的普通静态资源仍由浏览器加载。插件的脚本不在网页登录窗口里运行。学校若仅使用浏览器本地令牌、强制外部浏览器或要求弹窗认证，需要另行适配。
- **会话请求**使用 `session.request(options)`。仅在本次应用运行期间按插件包和接口域名在内存保存适用的 Cookie，不提供读取 Cookie 的脚本接口。插件能读取接口返回的正文，也能以用户身份提交请求，因此只授权可信插件。密码、验证码只在学校页面输入。
- **退出登录**可点页面或导入窗口的「退出登录」，也可在模块菜单退出。脚本遇到会话失效时可调用 `session.logout()`，下次操作需重新登录。停用、卸载、替换插件或完全退出 Scheduler 也会清除本地会话。学校服务器的登录状态由学校管理。

```js
const response = session.request({
    url: "https://portal.campus.example/api/timetable",
    method: "POST",
    headers: { "Content-Type": "application/json", Accept: "application/json" },
    body: JSON.stringify({ start: input.semester.start })
});
if (response.status === 401 || response.status === 403) session.logout();
if (!response.ok) throw new Error("Timetable unavailable");
const classes = JSON.parse(response.body);
```

两种请求都同步返回 `{ok, status, contentType, body}`。仅支持 HTTPS 443 端口的 GET、POST，请求默认 GET，POST 正文为 UTF-8 字符串。可选请求头有 `Accept`、`Content-Type`（POST）、`Authorization`、`X-API-Key` 和 `X-Requested-With: XMLHttpRequest`。不允许指定 Cookie 或 Host。HTTP 错误返回状态码，传输失败或越权会中止本次脚本。

每个名单最多 8 个精确的小写 ASCII 域名，不带通配符、端口、路径或 IP。接口请求不自动跟随重定向，按解析结果检查连接地址并禁止本机、内网等目标。使用虚拟 DNS 的 Windows 隧道仅允许通过对应虚拟网卡连接其映射网段。每次运行合计最多 4 次请求，单次最长 8 秒，POST 正文最大 256 KiB， UTF-8 响应正文最大 1 MiB。

### 打包与测试

项目内示例位于 `apps/windows/PluginSamples`。从仓库根目录运行以下 PowerShell 命令。

```powershell
./scripts/package-plugin.ps1 ./apps/windows/PluginSamples/school
./scripts/package-plugin.ps1 ./apps/windows/PluginSamples/study
./scripts/package-plugin.ps1 ./apps/windows/PluginSamples/online
```

如果使用单独下载的示例合集，在解压后的根目录运行 `./scripts/package-plugin.ps1 ./school -OutputDirectory ./out`。开发新学校时复制 `school`，修改 ID、作者和表头后重新打包。脚本仅打包根目录的 `plugin.json` 与可选的 `main.js`，示例课表不会被装入插件。生成同 ID 同版本的不同内容时脚本会拒绝覆盖。最终校验在应用安装时完成。

- 单个包最大 1 MiB，清单不超过 96 KiB，脚本不超过 256 KiB。ZIP 根目录不能有文件夹、额外条目、重复名称或加密条目。不附脚本的清单也可以作为独立 JSON 安装。
- 执行脚本使用独立的 `Scheduler.PluginHost.exe`，使用 [Jint 4.19.0](https://www.nuget.org/packages/Jint/4.19.0) 和 [Acornima 1.9.3](https://www.nuget.org/packages/Acornima/1.9.3)。随应用分发的许可证在 `licenses` 目录中。
- 宿主只向脚本传入上述参数，不提供 .NET 对象、本地文件、数据库或系统凭据接口。限制同时最多 2 个调用，单次离线引擎限时 2 秒、60 万条语句、递归 70 层、内存预算 32 MiB。进程上限 256 MiB，外层 5 秒超时。联网调用的引擎和外层时限分别为 20 秒和 25 秒，含网络等待时间。结果最多 1 MiB。**独立进程和资源限额不能代替操作系统安全沙箱。请只安装可信来源的插件。**
- 安装器按用户确认过的字节保存包。插件安装、启动应用和打开页面时均不自动执行脚本。切离运行中的插件页会取消调用。设置仅在本机按 ID 保存，不随手机同步。经过确认导入的课程仍使用现有日历和同步机制。

## 排查问题

1. 找不到来源或页面时，先查「模块与插件」的启用状态，清空搜索并刷新。已安装总数上限为 48，包含内置模块。包损坏时卸载该条记录，内置模块点「重新安装」，外部插件重新选择可信包。
2. 插件运行失败时检查是否完整解压 Windows 便携目录，检查 `Scheduler.PluginHost.exe` 和它的依赖是否齐全。核对脚本的返回字段与数据类型。面向用户的错误提示会隐藏脚本异常原文，避免泄露课表或输入。
3. 模块目录为 `%LOCALAPPDATA%\Scheduler\modules\`，含 `catalog.json`、`packages\`、`settings\` 和 `write.lock`。目录或登记表异常时，会停止加载可选功能。请先退出应用并备份整个目录，检查权限，或从自己的完整备份恢复。不要通过删除目录解决读取错误。单个插件的设置损坏时，可以在该插件设置页明确保存默认值，取消会保留旧文件。
4. 使用配套版本的 Windows 主程序和守护进程。若开发环境配置了 `SCHEDULER_DAEMON_EXE`，检查它是否仍指向旧的程序。Android 和 Tablink 仍遵循原有协议。
