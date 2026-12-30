; Scheduler Windows Installer (Inno Setup 6)
#define MyAppName "Scheduler"
#define MyAppVersion "0.1.0"
#define MyAppPublisher "Scheduler"
#define MyAppExeName "Scheduler.App.exe"
#ifndef SourceStageDir
  #define SourceStageDir "..\..\..\target\win-publish-stage"
#endif
#ifndef OutputInstallerDir
  #define OutputInstallerDir "..\..\..\dist\windows"
#endif

[Setup]
AppId={{B7E4A9D1-3F5C-4D2E-9A11-8B2C5D6E7F80}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputInstallerDir}
OutputBaseFilename=Scheduler-Windows-Setup-v{#MyAppVersion}-x64
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
; Let Restart Manager prompt for applications using this installation only.
CloseApplications=yes
CloseApplicationsFilter=Scheduler.App.exe,Scheduler.PluginHost.exe,win-daemon.exe
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\Scheduler.App\Assets\AppIcon.ico
ShowLanguageDialog=auto
AllowNoIcons=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl,ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
Type: files; Name: "{app}\Uninstall.exe"

[Files]
Source: "{#SourceStageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
