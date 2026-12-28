#define AppName "Windows System Monitor"
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#define AppExe "WindowsSystemMonitor.exe"

[Setup]
AppId={{A4B18C4D-5E9A-4F3B-9B4B-9A9D3C9E51A7}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Windows System Monitor
DefaultDirName={localappdata}\Programs\Windows System Monitor
DefaultGroupName=Windows System Monitor
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=WindowsSystemMonitor-Setup-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=Windows System Monitor
UninstallDisplayIcon={app}\{#AppExe}
CloseApplications=yes
RestartApplications=no
ArchitecturesInstallIn64BitMode=x64
SetupLogging=yes
; User settings under %APPDATA% are intentionally preserved on uninstall.

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные значки:"; Flags: unchecked
Name: "webview2prototype"; Description: "Создать ярлык экспериментального интерфейса WebView2"; GroupDescription: "Экспериментальные функции:"; Flags: unchecked

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Windows System Monitor"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\Windows System Monitor"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[UninstallRun]
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v ""WindowsSystemMonitor"" /f"; Flags: runhidden; RunOnceId: "RemoveWindowsSystemMonitorStartup"

[Run]
Filename: "{app}\{#AppExe}"; Description: "Запустить Windows System Monitor"; Flags: postinstall nowait skipifsilent
