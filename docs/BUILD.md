# 构建 Scheduler

下列命令在 Windows x64 的 PowerShell、仓库根目录下运行。Windows 和 Android 共用 Rust 工作区与 `Cargo.lock`。首次构建需要下载依赖。仓库中不含用户数据库、签名密钥、预编译的 Android 原生库和本机 SDK 设置。

## Windows

安装 .NET 10 SDK、Rust MSVC 工具链、Visual Studio 2022 的 C++ 桌面生成工具和 Windows SDK。项目目标为 `net10.0-windows10.0.22621.0`。桌面应用使用 WinUI 3，启动时需要配套的 `win-daemon.exe`。

```powershell
cargo build --locked -p win-daemon
dotnet restore apps/windows/Scheduler.Windows.sln -p:Platform=x64 -m:1
dotnet build apps/windows/Scheduler.Windows.sln -c Debug -p:Platform=x64 -m:1 -p:UseSharedCompilation=false --no-restore
$env:SCHEDULER_DAEMON_EXE = (Resolve-Path target/debug/win-daemon.exe).Path
dotnet apps/windows/Scheduler.Tests/bin/x64/Debug/net10.0/Scheduler.Tests.dll
```

客户端测试以控制台程序运行，集成测试创建临时数据库。运行桌面主程序会使用当前 Windows 用户的 Scheduler 数据目录。测试完成后，可在当前会话执行 `Remove-Item Env:SCHEDULER_DAEMON_EXE`，恢复后台自动查找。

### 生成自包含目录

```powershell
cargo build --release --locked -p win-daemon
dotnet publish apps/windows/Scheduler.App/Scheduler.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -m:1 -o target/windows-stage
Copy-Item target/release/win-daemon.exe target/windows-stage/
```

发布时需要完整的 `target/windows-stage`，含 XBF、PRI、图标、`Scheduler.PluginHost`、脚本引擎和许可证。安装 Inno Setup 6 后，也可以运行 `.\scripts\package-all.ps1 -SkipAndroid` 生成安装器和便携 ZIP。脚本默认使用 Visual Studio 2022 Build Tools 和 Inno Setup 6 的常用路径。若找不到安装器编译器，请设置 `ISCC_EXE`。

## Android

使用 Android Studio 的 JBR、SDK Platform 37、Build Tools 36.0.0 和 NDK 28.2.13676358。脚本按 `ANDROID_HOME` 查找 SDK，未设置时使用 `%LOCALAPPDATA%\Android\Sdk`。若命令行找不到 Java，请将 `JAVA_HOME` 指向 Android Studio 的 `jbr` 目录。

```powershell
rustup target add aarch64-linux-android x86_64-linux-android
.\scripts\package-all.ps1 -AndroidNativeOnly
$env:SCHEDULER_TEST_FFI = (Resolve-Path target/debug/android_ffi.dll).Path
.\apps\android\gradlew.bat -p apps/android :app:assembleDebug :app:testDebugUnitTest -PschedulerUiTests=true
```

`-AndroidNativeOnly` 先构建供 UniFFI 使用的本机 DLL，重新生成 Kotlin 绑定，再为两个 Android 架构生成 `libandroid_ffi.so` 并复制到 `apps/android/app/src/main/jniLibs/`。修改 Rust 共享接口或原生实现后，需再次生成。调试 APK 生成在 `apps/android/app/build/outputs/apk/debug/`。`SCHEDULER_TEST_FFI` 启用桌面端的原生接口测试，`-PschedulerUiTests=true` 启用 Compose 渲染测试。

### 发布签名

发布使用自己的 PKCS#12 密钥库。若要覆盖现有应用，请沿用原签名证书。自行生成的密钥不能更新本项目发布的 APK。

| 配置 | 作用 |
| --- | --- |
| `SCHEDULER_KEYSTORE_PATH` | 密钥库绝对路径，默认 `apps/android/keystore/release.p12` |
| `SCHEDULER_KEYSTORE_PASSWORD` | 密钥库口令。使用默认密钥库时，Gradle 也可读取本机的 `apps/android/keystore/release.password` |
| `SCHEDULER_KEY_ALIAS` | 密钥别名，默认 `scheduler-release` |
| `SCHEDULER_KEY_PASSWORD` | 私钥口令，默认沿用密钥库口令 |

优先通过私密环境变量提供口令。若采用本机口令文件，请使用单行 UTF-8 纯文本并限制访问。整个 `apps/android/keystore/` 目录由 Git 忽略。不要把签名材料、订阅地址或配对票据加入提交或 Release。

确认密钥库已就位、Gradle 依赖已缓存后，运行 `.\scripts\package-all.ps1 -SkipWindows`。该脚本离线构建并检查 APK 签名。如果默认密钥库缺失且已提供环境变量口令，脚本会为新的独立发行版生成密钥。更新已有安装前请先确认密钥库路径和证书。

## 共享逻辑与插件

```powershell
cargo test --locked -p schedule-core -p sync-engine -p win-daemon -p win-ai-mail -p android-ffi
cargo run --locked -p android-ffi --example tablink_lab -- --check
.\scripts\package-plugin.ps1 .\apps\windows\PluginSamples\school
.\scripts\package-plugin.ps1 .\apps\windows\PluginSamples\study
.\scripts\package-plugin.ps1 .\apps\windows\PluginSamples\online
```

校园登录示例 `apps/windows/PluginSamples/weblogin` 使用占位域名，需按学校调整后再打包。网页登录使用 WebView2 Runtime。常规测试以模拟响应检查会话隔离和清除，运行测试不需要学校账号。

[Tablink 联调指南](TABLINK.md)介绍本机模拟和真实设备的差异。[Windows 插件指南](WINDOWS_PLUGINS.md)介绍清单校验、脚本权限与安装流程。
