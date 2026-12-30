param(
    [switch]$SkipRust,
    [switch]$SkipWindows,
    [switch]$SkipAndroid,
    [switch]$AndroidNativeOnly
)

$ErrorActionPreference = 'Stop'
if ($AndroidNativeOnly) {
    if ($SkipAndroid -or $SkipRust) { throw 'AndroidNativeOnly requires Android and Rust.' }
    $SkipWindows = $true
}
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$Version = '0.1.0'
$DistWin = Join-Path $RepoRoot 'dist\windows'
$DistAnd = Join-Path $RepoRoot 'dist\android'
New-Item -ItemType Directory -Force -Path $DistWin, $DistAnd | Out-Null

$VcVars = 'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat'
$JavaHome = 'C:\Program Files\Android\Android Studio\jbr'
$AndroidHome = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
$NdkBin = Join-Path $AndroidHome 'ndk\28.2.13676358\toolchains\llvm\prebuilt\windows-x86_64\bin'
$BuildToolsDir = Join-Path $AndroidHome 'build-tools\36.0.0'

function Find-Iscc {
    $candidates = @()
    if ($env:ISCC_EXE) { $candidates += $env:ISCC_EXE }
    $candidates += @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    $pathCmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($pathCmd) { $candidates += $pathCmd.Source }
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    throw 'Inno Setup 6 (ISCC.exe) not found. Install Inno Setup 6 or set ISCC_EXE.'
}

function Invoke-Checked([string]$Command, [string]$Label) {
    Write-Host "==> $Label" -ForegroundColor Cyan
    & cmd /c $Command
    if ($LASTEXITCODE -ne 0) {
        throw "Step failed ($LASTEXITCODE): $Label"
    }
}

if (-not $SkipRust) {
    if (-not $SkipWindows) {
        Invoke-Checked "call ""$VcVars"" >nul && cargo build -p win-daemon --release" "Build win-daemon (release)"
    }
    if (-not $SkipAndroid) {
        $env:CARGO_TARGET_AARCH64_LINUX_ANDROID_LINKER = Join-Path $NdkBin 'aarch64-linux-android26-clang.cmd'
        $env:CARGO_TARGET_X86_64_LINUX_ANDROID_LINKER = Join-Path $NdkBin 'x86_64-linux-android26-clang.cmd'
        $env:CC_aarch64_linux_android = Join-Path $NdkBin 'aarch64-linux-android26-clang.cmd'
        $env:CC_x86_64_linux_android = Join-Path $NdkBin 'x86_64-linux-android26-clang.cmd'
        $env:AR_aarch64_linux_android = Join-Path $NdkBin 'llvm-ar.exe'
        $env:AR_x86_64_linux_android = Join-Path $NdkBin 'llvm-ar.exe'
        Invoke-Checked "call ""$VcVars"" >nul && cargo build --locked -p android-ffi --lib && cargo run --locked -p android-ffi --bin gen_kotlin" "Generate Android UniFFI bindings"
        Invoke-Checked "call ""$VcVars"" >nul && cargo build --locked -p android-ffi --lib --release --target aarch64-linux-android --target x86_64-linux-android" "Cross-compile android-ffi (.so) release"

        $strip = Join-Path $NdkBin 'llvm-strip.exe'
        $jniArm = Join-Path $RepoRoot 'apps\android\app\src\main\jniLibs\arm64-v8a'
        $jniX64 = Join-Path $RepoRoot 'apps\android\app\src\main\jniLibs\x86_64'
        New-Item -ItemType Directory -Force -Path $jniArm, $jniX64 | Out-Null
        Copy-Item (Join-Path $RepoRoot 'target\aarch64-linux-android\release\libandroid_ffi.so') (Join-Path $jniArm 'libandroid_ffi.so') -Force
        Copy-Item (Join-Path $RepoRoot 'target\x86_64-linux-android\release\libandroid_ffi.so') (Join-Path $jniX64 'libandroid_ffi.so') -Force
        foreach ($abi in @($jniArm, $jniX64)) {
            & $strip (Join-Path $abi 'libandroid_ffi.so')
            if ($LASTEXITCODE -ne 0) { throw "Could not strip Android library in $abi" }
        }
        if ($AndroidNativeOnly) { return }
    }
}

if (-not $SkipWindows) {
    $StageDir = Join-Path $RepoRoot 'target\win-publish-stage'
    if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $StageDir | Out-Null

    Write-Host '==> Publish Scheduler.App (Release win-x64 self-contained)' -ForegroundColor Cyan
    & dotnet publish (Join-Path $RepoRoot 'apps\windows\Scheduler.App\Scheduler.App.csproj') -c Release -r win-x64 -p:Platform=x64 --self-contained true --no-restore -m:1 -nodeReuse:false -o $StageDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish Scheduler.App failed' }

    $DaemonExe = Join-Path $RepoRoot 'target\release\win-daemon.exe'
    if (-not (Test-Path $DaemonExe)) { throw "Missing $DaemonExe" }
    Copy-Item $DaemonExe (Join-Path $StageDir 'win-daemon.exe') -Force

    foreach ($reqFile in @(
        'Scheduler.App.exe', 'win-daemon.exe', 'App.xbf', 'MainWindow.xbf', 'Scheduler.App.pri',
        'Assets\AppIcon.ico', 'Scheduler.PluginHost.exe', 'Scheduler.PluginHost.dll',
        'Scheduler.PluginHost.runtimeconfig.json', 'Scheduler.PluginHost.deps.json', 'Jint.dll', 'Acornima.dll',
        'licenses\Jint.txt', 'licenses\Acornima.txt'
    )) {
        if (-not (Test-Path (Join-Path $StageDir $reqFile))) {
            throw "Published stage missing required file: $reqFile"
        }
    }

    $PortableZip = Join-Path $DistWin "Scheduler-Windows-Portable-v$Version-x64.zip"
    if (Test-Path $PortableZip) { Remove-Item $PortableZip -Force }
    Write-Host "==> Creating portable zip: $PortableZip" -ForegroundColor Cyan
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $PortableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    $Iscc = Find-Iscc
    $IssFile = Join-Path $RepoRoot 'apps\windows\installer\Scheduler.iss'
    Write-Host "==> Compiling Inno Setup installer via $Iscc" -ForegroundColor Cyan
    & $Iscc "/DSourceStageDir=$StageDir" "/DOutputInstallerDir=$DistWin" $IssFile
    if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed ($LASTEXITCODE)" }
}

if (-not $SkipAndroid) {
    $env:JAVA_HOME = $JavaHome
    $env:ANDROID_HOME = $AndroidHome
    $KeystoreDir = Join-Path $RepoRoot 'apps\android\keystore'
    $KeystoreFile = if ($env:SCHEDULER_KEYSTORE_PATH) {
        $env:SCHEDULER_KEYSTORE_PATH = (Resolve-Path -LiteralPath $env:SCHEDULER_KEYSTORE_PATH -ErrorAction Stop).Path
        $env:SCHEDULER_KEYSTORE_PATH
    } else {
        Join-Path $KeystoreDir 'release.p12'
    }
    $PasswordFile = Join-Path $KeystoreDir 'release.password'
    if (-not $env:SCHEDULER_KEYSTORE_PASSWORD -and ($env:SCHEDULER_KEYSTORE_PATH -or
        -not (Test-Path -LiteralPath $PasswordFile -PathType Leaf) -or
        [string]::IsNullOrWhiteSpace([IO.File]::ReadAllText($PasswordFile)))) {
        throw 'Provide SCHEDULER_KEYSTORE_PASSWORD or the local keystore/release.password file.'
    }
    if (-not (Test-Path -LiteralPath $KeystoreFile -PathType Leaf)) {
        if (-not $env:SCHEDULER_KEYSTORE_PASSWORD) { throw 'A new key requires SCHEDULER_KEYSTORE_PASSWORD.' }
        New-Item -ItemType Directory -Force -Path $KeystoreDir | Out-Null
        $Keytool = Join-Path $JavaHome 'bin\keytool.exe'
        $KeyAlias = if ($env:SCHEDULER_KEY_ALIAS) { $env:SCHEDULER_KEY_ALIAS } else { 'scheduler-release' }
        & $Keytool -genkeypair -v -keystore $KeystoreFile -storetype PKCS12 -alias $KeyAlias -keyalg RSA -keysize 2048 -validity 3650 -storepass:env SCHEDULER_KEYSTORE_PASSWORD -keypass:env SCHEDULER_KEYSTORE_PASSWORD -dname 'CN=Scheduler, OU=Mobile, O=Scheduler, L=HK, S=HK, C=CN'
        if ($LASTEXITCODE -ne 0) { throw 'keytool failed' }
    }

    Write-Host '==> Gradle assembleRelease (offline)' -ForegroundColor Cyan
    & (Join-Path $RepoRoot 'apps\android\gradlew.bat') -p (Join-Path $RepoRoot 'apps\android') assembleRelease --no-daemon --offline
    if ($LASTEXITCODE -ne 0) { throw 'Gradle assembleRelease failed' }

    $SrcApk = Join-Path $RepoRoot 'apps\android\app\build\outputs\apk\release\app-release.apk'
    $apkMetadata = Get-Content -Raw -LiteralPath (Join-Path (Split-Path $SrcApk) 'output-metadata.json') | ConvertFrom-Json
    $androidVersion = $apkMetadata.elements[0].versionName
    if ($androidVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Missing or invalid Android versionName' }
    $DstApk = Join-Path $DistAnd "Scheduler-Android-v$androidVersion-universal.apk"
    Copy-Item $SrcApk $DstApk -Force

    $Apksigner = Join-Path $BuildToolsDir 'apksigner.bat'
    & $Apksigner verify --verbose $DstApk
    if ($LASTEXITCODE -ne 0) { throw 'apksigner verification failed' }
}

$SumsFile = Join-Path $RepoRoot 'dist\SHA256SUMS.txt'
$Lines = @()
Get-ChildItem -Path (Join-Path $RepoRoot 'dist') -Recurse -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object FullName | ForEach-Object {
    $hash = (Get-FileHash -Algorithm SHA256 -Path $_.FullName).Hash.ToLowerInvariant()
    $rel = $_.FullName.Substring($RepoRoot.Path.Length + 1).Replace('\', '/')
    $Lines += "$hash  $($_.Length)  $rel"
}
Set-Content -Path $SumsFile -Value $Lines -Encoding UTF8
Write-Host "`nPackaging complete. Checksums written to $SumsFile" -ForegroundColor Green
$Lines | ForEach-Object { Write-Host $_ }
