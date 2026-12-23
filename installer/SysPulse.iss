; Inno Setup 6 — установщик SysPulse для Windows 10/11 x64.
; Сборка: ISCC.exe /DMyAppVersion=2.4.0 installer\SysPulse.iss
#ifndef MyAppVersion
  #define MyAppVersion "2.4.0"
#endif
#define MyAppName "SysPulse"
#define MyAppExeName "SysPulse.exe"
#define MyAppPublisher "SysPulse"
#define MyAppURL "https://github.com/Volmemarus362/SysPulse"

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
VersionInfoDescription=SysPulse — системный монитор и центр управления
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCopyright=MIT License
DefaultDirName={localappdata}\Programs\SysPulse
DefaultGroupName=SysPulse
DisableProgramGroupPage=yes
DisableWelcomePage=no
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=SysPulse-Setup-{#MyAppVersion}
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
UsePreviousTasks=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce
Name: "autostart"; Description: "Запускать SysPulse вместе с Windows"; GroupDescription: "Автозапуск:"; Flags: checkedonce

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\SysPulse"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\Удалить SysPulse"; Filename: "{uninstallexe}"
Name: "{autodesktop}\SysPulse"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--enable-autostart"; WorkingDir: "{app}"; Description: "Запустить SysPulse"; Tasks: autostart; Flags: nowait postinstall
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Description: "Запустить SysPulse"; Tasks: not autostart; Flags: nowait postinstall
