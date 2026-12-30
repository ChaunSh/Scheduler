<p align="center">
  <img src="assets/Scheduler.svg" width="88" alt="Scheduler 日历图标">
</p>

<h1 align="center">Scheduler</h1>

<p align="center">在 Windows 上整理课表、考试和截止任务，在 Android 上离线查看与编辑。</p>

<p align="center">
  <a href="https://github.com/ChaunSh/Scheduler/releases/latest">下载最新版</a> ·
  <a href="docs/ANDROID.md">手机配对</a> ·
  <a href="docs/WINDOWS_PLUGINS.md">适配学校课表</a> ·
  <a href="docs/TABLINK.md">Tablink 摆件</a>
</p>

<p align="center">
  <img src="docs/images/windows-week.png" width="72%" alt="Windows 周视图按所选颜色标注全天事件，翻页按钮固定在右侧">
  <img src="docs/images/android-week.png" width="24%" alt="Android 周视图可滑动日期并查看当天安排">
</p>

Scheduler 把日历保存在本机。Windows 可独立使用，Android 在离线时也能增删改日程。两端回到同一局域网后，手机可以与电脑同步。遇到同一条日程被两端同时修改时，在电脑上选择保留哪一版或逐项合并。

## 安装

| 下载 | 使用方式 |
| --- | --- |
| [Windows 安装版 · x64](https://github.com/ChaunSh/Scheduler/releases/download/review-v24/Scheduler-Windows-Setup-Review-v24-x64.exe) | 退出旧版及托盘程序后覆盖安装。此版本的安装程序未签名。 |
| [Windows 便携版 · x64](https://github.com/ChaunSh/Scheduler/releases/download/review-v24/Scheduler-Windows-Review-v24-x64.zip) | 完整解压，运行 `Scheduler.App.exe`。保留同目录下的后台和插件运行文件。 |
| [Android 0.4.3 · 通用 APK](https://github.com/ChaunSh/Scheduler/releases/download/review-v24/Scheduler-Android-v0.4.3-universal.apk) | Android 8.0 及以上，支持 arm64-v8a 和 x86_64。升级时直接覆盖安装，保留本地修改和待同步操作。 |

可用 PowerShell 的 `Get-FileHash -Algorithm SHA256 文件名` 与[发布校验清单](https://github.com/ChaunSh/Scheduler/releases/download/review-v24/SHA256SUMS.txt)核对。Windows 安装版与便携版默认共用 `%LOCALAPPDATA%\Scheduler`。备份时请完全退出应用，复制整个数据目录。目录中可能含私人邮件和带令牌的订阅地址，请妥善保管。

## 第一次使用

1. 打开 **学期与课程**，设置开学日、结束日和每周第一天。可手动建课，或从港科大 SIS、CSV、TSV、Excel 课表导入。确认前可校对班别、星期、时间和教室。
2. 在日历上切换日、周、月或议程。临时改教室或停课时，可只调整本次上课。日程和截止任务可单独设置提醒。
3. 需要手机同步时，在电脑上打开 **设置 → 同步 → 配对 Android 手机**。在手机的 **局域网同步与配对** 中扫描二维码。给 Tablink 配对时，请使用独立的只读显示设备票据。

课程和日程无需云服务。订阅、收信和模型分析会访问配置的服务。邮件与校历 PDF 经用户选择后才提交给模型，解析建议需审核后才写入日历。

## Windows 模块与插件

在 **设置 → 模块与插件** 中管理港科大 SIS、表格课表、Canvas、邮箱与 AI、Tablink 和桌面小组件。停用模块会保留已有数据和配置。

<p align="center">
  <img src="docs/images/windows-modules.png" width="48%" alt="模块管理页展示已安装的六个内置模块">
  <img src="docs/images/study-plugin.png" width="48%" alt="学习计划插件在侧栏提供独立页面和设置入口">
</p>

- **适配本校课表**。修改[教务处示例](apps/windows/PluginSamples/school)的列名映射，使用附带的 CSV 验证结果。
- **添加独立页面**。[学习计划示例](apps/windows/PluginSamples/study)演示导航、设置表单与本地脚本，也能导入按节次表示的课表。
- **在线取课**。[在线课表示例](apps/windows/PluginSamples/online)可以直接获取公开课表。[校园登录模板](apps/windows/PluginSamples/weblogin)供开发者适配学校统一认证。安装时请核对访问域名，登录只在学校网页完成。
- **试用插件**。解压[示例开发包](https://github.com/ChaunSh/Scheduler/releases/download/review-v24/Scheduler-Plugin-Starter-v1.zip)，点击「安装插件」，选择其中的 `.schedplugin` 文件并核对权限。脚本在独立进程中运行，未提供操作系统级沙箱。请只安装信任的插件。

查看[插件接口与打包指南](docs/WINDOWS_PLUGINS.md)和[清单 Schema](docs/plugin-v1.schema.json)。

## 从源码构建

在 Windows x64 的 PowerShell 中从仓库根目录执行。桌面端使用 .NET 10 SDK、WinUI 3、Windows SDK、MSVC 和 Rust。构建、测试与打包命令见[构建指南](docs/BUILD.md)。

```powershell
cargo build --locked -p win-daemon
dotnet restore apps/windows/Scheduler.Windows.sln -p:Platform=x64 -m:1
dotnet build apps/windows/Scheduler.Windows.sln -c Debug -p:Platform=x64 -m:1 --no-restore
```

Android 使用 Kotlin、Jetpack Compose 和 Rust。首次构建前需生成 UniFFI 绑定和两个架构的原生库。调试构建无需发布密钥。

```powershell
rustup target add aarch64-linux-android x86_64-linux-android
.\scripts\package-all.ps1 -AndroidNativeOnly
.\apps\android\gradlew.bat -p apps/android :app:assembleDebug
```

[架构说明](docs/SPEC.md) · [Android 使用指南](docs/ANDROID.md) · [Tablink 联调](docs/TABLINK.md) · [模型配置](docs/LLM_PROVIDERS.md)

页面截图来自使用示例数据的 Windows 和 Android 测试环境。
