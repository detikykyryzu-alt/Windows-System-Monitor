#define AppName "Windows System Monitor"
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#define AppExe "WindowsSystemMonitor.exe"
#define WebView2Installer "MicrosoftEdgeWebView2Bootstrapper.exe"

[Setup]
AppId={{A4B18C4D-5E9A-4F3B-9B4B-9A9D3C9E51A7}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Windows System Monitor
DefaultDirName={autopf}\Windows System Monitor
DefaultGroupName=Windows System Monitor
DisableProgramGroupPage=yes
PrivilegesRequired=admin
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
; The app and installer require elevation for full LibreHardwareMonitor sensor access.
; User data is preserved by default. The uninstaller offers an explicit cleanup prompt.

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительные значки:"; Flags: unchecked

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#WebView2Installer}"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Icons]
Name: "{group}\Windows System Monitor"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\Windows System Monitor"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[UninstallRun]
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v ""WindowsSystemMonitor"" /f"; Flags: runhidden; RunOnceId: "RemoveWindowsSystemMonitorStartup"

[Run]
Filename: "{tmp}\{#WebView2Installer}"; Parameters: "/silent /install"; StatusMsg: "Проверка и установка Microsoft Edge WebView2 Runtime..."; Flags: waituntilterminated; Check: not IsWebView2RuntimeInstalled
Filename: "{app}\{#AppExe}"; Description: "Запустить Windows System Monitor"; Flags: postinstall nowait skipifsilent


[Code]
var
  RemoveUserData: Boolean;

function HasWebView2InDirectory(const Root: String): Boolean;
var
  FindRec: TFindRec;
  VersionPath: String;
begin
  Result := False;
  if not DirExists(Root) then
    Exit;
  if FindFirst(Root + '\*', FindRec) then
  begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
           (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          VersionPath := Root + '\' + FindRec.Name;
          if FileExists(VersionPath + '\msedgewebview2.exe') then
          begin
            Result := True;
            Exit;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function IsWebView2RuntimeInstalled: Boolean;
begin
  Result :=
    HasWebView2InDirectory(ExpandConstant('{pf32}\Microsoft\EdgeWebView\Application')) or
    HasWebView2InDirectory(ExpandConstant('{pf}\Microsoft\EdgeWebView\Application')) or
    HasWebView2InDirectory(ExpandConstant('{localappdata}\Microsoft\EdgeWebView\Application'));
end;

function HasPurgeUserDataSwitch: Boolean;
var
  I: Integer;
  Arg: String;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    Arg := Uppercase(ParamStr(I));
    if (Arg = '/PURGEUSERDATA') or (Arg = '-PURGEUSERDATA') then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := True;
  RemoveUserData := False;

  if UninstallSilent then
  begin
    RemoveUserData := HasPurgeUserDataSwitch;
  end
  else
  begin
    RemoveUserData := MsgBox(
      'Удалить пользовательские настройки, сохранённую конфигурацию и журналы Windows System Monitor?' + #13#10 + #13#10 +
      'Если выбрать «Нет», настройки и журналы останутся на этом компьютере.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and RemoveUserData then
  begin
    DelTree(ExpandConstant('{userappdata}\WindowsSystemMonitor'), True, True, True);
    DelTree(ExpandConstant('{localappdata}\WindowsSystemMonitor'), True, True, True);
  end;
end;
