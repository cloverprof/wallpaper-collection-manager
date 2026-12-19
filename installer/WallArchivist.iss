; WallArchivist Standard Windows Installer (Inno Setup 6)
; Consumer-grade per-user installer with zero data loss on upgrade & uninstall.
; Build via: powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1

#ifndef MyAppVersion
  #define MyAppVersion "0.7.0"
#endif

#ifndef MyAppNumericVersion
  #define MyAppNumericVersion MyAppVersion + ".0"
#endif

#ifndef SourceDir
  #define SourceDir "..\artifacts\publish-win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\artifacts\release"
#endif

#ifndef AppIconFile
  #define AppIconFile "..\WallArchivist\Assets\Icons\WallArchivist.ico"
#endif

#ifndef LicenseFilePath
  #define LicenseFilePath "..\LICENSE"
#endif

#ifndef HasWallGlass
  #define HasWallGlass "0"
#endif

#ifndef ChineseIsl
  #if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
    #define ChineseIsl "compiler:Languages\ChineseSimplified.isl"
  #elif FileExists(SourcePath + "\Languages\ChineseSimplified.isl")
    #define ChineseIsl "Languages\ChineseSimplified.isl"
  #endif
#endif

#define MyAppName "WallArchivist"
#define MyAppPublisher "WallArchivist"
#define MyAppURL "https://github.com/cloverprof/wallpaper-collection-manager"
#define MyAppSupportURL "https://github.com/cloverprof/wallpaper-collection-manager/issues"
#define MyAppUpdatesURL "https://github.com/cloverprof/wallpaper-collection-manager/releases"
#define MyAppExeName "WallArchivist.exe"
#define MyAppId "{{8F6E2A5C-7D4B-4E91-9A3C-5B1D2E8F4A60}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppSupportURL}
AppUpdatesURL={#MyAppUpdatesURL}
; Per-user default install (%LOCALAPPDATA%\Programs\WallArchivist) so standard users
; get zero UAC friction, while still allowing custom directories or an all-users override.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
AllowNoIcons=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
WizardStyle=modern
SetupIconFile={#AppIconFile}
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\Assets\Icons\WallArchivist.ico
LicenseFile={#LicenseFilePath}
OutputDir={#OutputDir}
OutputBaseFilename=WallArchivist-Setup-{#MyAppVersion}-win-x64
Compression=lzma2/max
SolidCompression=yes
#if VER >= 0x06030000
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
#endif
CloseApplications=yes
CloseApplicationsFilter=WallArchivist.exe
RestartApplications=no
LanguageDetectionMethod=uilanguage
ShowLanguageDialog=auto
VersionInfoVersion={#MyAppNumericVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoDescription={#MyAppName} Setup

[Languages]
#ifdef ChineseIsl
Name: "chinesesimplified"; MessagesFile: "{#ChineseIsl}"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
english.LaunchApp=Launch {#MyAppName} (Sidebar mode)
english.LaunchWindowed=Launch {#MyAppName} (Windowed mode)
english.WindowedShortcut={#MyAppName} (Windowed)
english.DesktopShortcutTask=Create a &desktop shortcut
english.KeepDataNotice=Your personal wallpaper library, classification rules, and backups (%LOCALAPPDATA%\WallArchivist) are preserved automatically.
english.UpgradePreserveInfo=Upgrading overwrites application files only. WallArchivist.profile.txt, WallArchivist.recovery.txt, wall_glass.dll, your Library, and AutoBackup are never deleted.
#ifdef ChineseIsl
chinesesimplified.LaunchApp=启动 {#MyAppName}（默认侧栏模式）
chinesesimplified.LaunchWindowed=启动 {#MyAppName}（大窗口模式）
chinesesimplified.WindowedShortcut={#MyAppName}（窗口模式）
chinesesimplified.DesktopShortcutTask=创建桌面快捷方式(&D)
chinesesimplified.KeepDataNotice=您的个人壁纸库、分类规则、手动标签及自动备份（%LOCALAPPDATA%\WallArchivist）将完整保留。
chinesesimplified.UpgradePreserveInfo=升级仅更新程序文件，绝不删除 WallArchivist.profile.txt、WallArchivist.recovery.txt、wall_glass.dll、Library 或 AutoBackup。
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopShortcutTask}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
; Overwrite only application binaries & bundled assets.
; Explicitly exclude user profile pointers, optional native wall_glass.dll (handled below),
; user Library folders, backups, and crash logs to guarantee zero data loss on upgrade.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "WallArchivist.profile.txt,WallArchivist.recovery.txt,wall_glass.dll,Library\*,Backups\*,AutoBackup\*,*.log"; Flags: ignoreversion recursesubdirs createallsubdirs

#if HasWallGlass == "1"
; Ship wall_glass.dll only when built into the payload; otherwise preserve any user-installed copy.
Source: "{#SourceDir}\wall_glass.dll"; DestDir: "{app}"; Flags: ignoreversion
#endif

[Icons]
Name: "{autoprograms}\{#MyAppName}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\Icons\WallArchivist.ico"
Name: "{autoprograms}\{#MyAppName}\{cm:WindowedShortcut}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--windowed"; IconFilename: "{app}\Assets\Icons\WallArchivist.ico"
Name: "{autoprograms}\{#MyAppName}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"; IconFilename: "{app}\Assets\Icons\WallArchivist.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\Icons\WallArchivist.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--windowed"; Description: "{cm:LaunchWindowed}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent unchecked

[UninstallDelete]
; Intentionally empty: NEVER delete user Library, %LOCALAPPDATA%\WallArchivist,
; %LOCALAPPDATA%\WallArchivist\AutoBackup, Backups, WallArchivist.profile.txt, or WallArchivist.recovery.txt.

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  // Zero data loss guarantee: uninstall removes only installed binaries & shortcuts.
  // Personal Library, classification rules, and AutoBackup are preserved unconditionally.
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    if DirExists(ExpandConstant('{localappdata}\WallArchivist')) then
    begin
      Log('Preserved user data directory: ' + ExpandConstant('{localappdata}\WallArchivist'));
    end;
  end;
end;
