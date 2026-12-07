; Video2Subtitle 安装器（Inno Setup 6）。由 scripts/Build-Release.ps1 调用：
;   ISCC.exe /DAppVersion=1.2.3 /DSourceDir=<发布目录> /DOutputDir=<输出目录> installer\Video2Subtitle.iss
; 安装时可选「为所有用户安装」（需要管理员，装到 Program Files）或「仅为我安装」（装到用户目录）。

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#ifndef SourceDir
  #error 需要用 /DSourceDir=<发布目录> 指定要打包的文件
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

#define AppName "Video2Subtitle"
#define AppExe "Video2Subtitle.App.exe"
; 文件版本只能是数字，去掉 -beta 这类后缀
#define NumericVersion Copy(AppVersion, 1, Pos("-", AppVersion + "-") - 1)

[Setup]
; AppId 决定升级和卸载的身份，发布后不要再改
AppId={{C5C90B82-951E-4A7F-8C24-16D8AF7B739A}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
VersionInfoVersion={#NumericVersion}
VersionInfoProductVersion={#NumericVersion}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename={#AppName}-{#AppVersion}-win-x64-setup
SetupIconFile=..\src\Video2Subtitle.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; 升级时请正在运行的 App 先退出
CloseApplications=yes
RestartApplications=no
ShowLanguageDialog=auto

[Languages]
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

; 设置和项目数据在 %LOCALAPPDATA%\Video2Subtitle，卸载时保留。
