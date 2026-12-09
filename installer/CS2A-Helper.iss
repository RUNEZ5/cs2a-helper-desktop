#define MyAppName "CS2A Helper"
#define MyAppExeName "CS2A.Helper.Desktop.exe"
#ifndef AppVersion
  #define AppVersion "0.3.0"
#endif
[Setup]
AppId={{A8D9A4E8-9D52-4F91-9B9A-2F47E4E2A11D}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppPublisher=RUNEZ5
DefaultDirName={autopf}\CS2A Helper
DefaultGroupName=CS2A Helper
OutputDir=..\Output
OutputBaseFilename=CS2A-Helper-Setup
ArchitecturesInstallIn64BitMode=x64
ArchitecturesAllowed=x64
PrivilegesRequired=admin
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupLogging=yes
[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные задачи:"; Flags: unchecked
[Files]
Source: "..\installer-input\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
[Icons]
Name: "{group}\CS2A Helper"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\CS2A Helper"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
[Run]
Filename: "{app}\WebView2Bootstrapper.exe"; Parameters: "/silent /install"; StatusMsg: "Установка Microsoft Edge WebView2 Runtime..."; Flags: waituntilterminated
Filename: "{app}\{#MyAppExeName}"; Description: "Запустить CS2A Helper"; Flags: postinstall nowait skipifsilent
