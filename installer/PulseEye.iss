; Inno Setup 6 — установщик PulseEye для Windows 10/11 x64.
; Сборка: ISCC.exe /DMyAppVersion=4.0.0 installer\PulseEye.iss (публикация должна уже лежать в publish\)
#ifndef MyAppVersion
#define MyAppVersion "4.0.0"
#endif
#define MyAppName "PulseEye"
#define MyAppExeName "PulseEye.exe"
#define MyAppPublisher "PulseEye"
#define MyAppURL "https://github.com/Volmemarus362/PulseEye"

[Setup]
AppId={{4F8E1D42-7B19-4C0D-9A5E-2E6B8F31C7D4}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=PulseEye — системный монитор и центр управления
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCopyright=MIT License
; {autopf} — Program Files при установке для всех и %LOCALAPPDATA%\Programs при установке только для себя.
DefaultDirName={autopf}\PulseEye
DefaultGroupName=PulseEye
DisableProgramGroupPage=yes
DisableWelcomePage=no
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=PulseEye-Setup-{#MyAppVersion}
SetupIconFile=..\Resources\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
LicenseFile=..\LICENSE
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=auto
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
UsePreviousTasks=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.AutostartTask=Запускать PulseEye вместе с Windows
english.AutostartTask=Start PulseEye with Windows
russian.AutostartGroup=Автозапуск:
english.AutostartGroup=Startup:
russian.CloseToUninstall=PulseEye сейчас работает. Закрыть его и продолжить удаление?
english.CloseToUninstall=PulseEye is running. Close it and continue uninstalling?
russian.StillRunning=PulseEye не закрылся. Выйдите из него через значок в области уведомлений и нажмите «Повтор».
english.StillRunning=PulseEye is still running. Exit it from the notification area icon, then click Retry.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce
Name: "autostart"; Description: "{cm:AutostartTask}"; GroupDescription: "{cm:AutostartGroup}"; Flags: checkedonce

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\PulseEye"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,PulseEye}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\PulseEye"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--enable-autostart"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,PulseEye}"; Tasks: autostart; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,PulseEye}"; Tasks: not autostart; Flags: nowait postinstall skipifsilent
; Обновление из самой программы: вернуть её на экран, не меняя выбранный пользователем автозапуск.
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser; Check: IsSilentUpdate

[UninstallRun]
; Задача тихого запуска бывает только у копии в Program Files, поэтому прав удаления хватает.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""PulseEyeSensorHelper"""; Flags: runhidden; RunOnceId: "RemovePulseEyeHelperTask"; Check: IsAdminInstallMode

[Code]
const
  AppMutexName = 'Local\PulseEye.SingleInstance';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  ApprovedKey = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\';

{ /UPDATE=1 передаёт PulseEye 3.0 и новее, /RUN — версия 2.4.0. }
function IsSilentUpdate: Boolean;
var
  I: Integer;
begin
  Result := False;
  if not WizardSilent then
    Exit;
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/RUN') = 0 then
      Result := True;
end;

function WaitForAppExit(Seconds: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Seconds * 4 do
  begin
    if not CheckForMutexes(AppMutexName) then
      Break;
    Sleep(250);
  end;
  Result := not CheckForMutexes(AppMutexName);
end;

{ Помощник датчиков работает из того же файла и закрывается на пару секунд позже программы: пока он открыт, файлы не удалить. }
procedure WaitForExeRelease(Seconds: Integer);
var
  I: Integer;
  F: TFileStream;
begin
  for I := 1 to Seconds * 2 do
  begin
    if not FileExists(ExpandConstant('{app}\{#MyAppExeName}')) then
      Exit;
    try
      F := TFileStream.Create(ExpandConstant('{app}\{#MyAppExeName}'), fmOpenReadWrite or fmShareExclusive);
      F.Free;
      Exit;
    except
      Sleep(500);
    end;
  end;
end;

function InitializeUninstall: Boolean;
var
  Code, I: Integer;
begin
  Result := True;
  if not CheckForMutexes(AppMutexName) then
    Exit;
  if SuppressibleMsgBox(CustomMessage('CloseToUninstall'), mbConfirmation, MB_OKCANCEL, IDOK) <> IDOK then
  begin
    Result := False;
    Exit;
  end;
  { Программа выходит сама и успевает вернуть вентиляторы прошивке. }
  Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--exit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  while not WaitForAppExit(10) do
  begin
    { Запасной путь — обычная просьба закрыться, без /F. За один раз taskkill закрывает только одно окно. }
    for I := 1 to 10 do
      if not WaitForAppExit(1) then
        Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, Code);
    if WaitForAppExit(2) then
      Break;
    if SuppressibleMsgBox(CustomMessage('StillRunning'), mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := False;
      Exit;
    end;
  end;
  WaitForExeRelease(15);
end;

function IsOurPath(Value: String): Boolean;
begin
  Result := Pos(Lowercase(ExpandConstant('{app}\{#MyAppExeName}')), Lowercase(Value)) > 0;
end;

procedure RemoveOurShortcut(Path: String);
var
  Shell: Variant;
begin
  if not FileExists(Path) then
    Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    if IsOurPath(Shell.CreateShortcut(Path).TargetPath) then
      DeleteFile(Path);
  except
    Log('Shortcut was not checked: ' + Path);
  end;
end;

{ Автозапуск и ярлык создаёт сама программа, поэтому установщик о них не знает. Чужую копию (портативную) не трогаем. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Value: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  if RegQueryStringValue(HKEY_CURRENT_USER, RunKey, 'PulseEye', Value) and IsOurPath(Value) then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'PulseEye');
    RegDeleteValue(HKEY_CURRENT_USER, ApprovedKey + 'Run', 'PulseEye');
  end;
  RemoveOurShortcut(ExpandConstant('{userstartup}\PulseEye.lnk'));
  RemoveOurShortcut(ExpandConstant('{userdesktop}\PulseEye.lnk'));
end;
