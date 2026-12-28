; Built by build.ps1. Installs the app as a Windows service that only this computer can open.
#ifndef Version
  #define Version "0.1.0"
#endif
#define Service "AIDashboards"
#define Address "http://localhost:5140"

[Setup]
AppId={{6B0E2C4A-5D0B-4C43-9E2F-1C6E7A9B3D51}
AppName=AI Dashboards
AppVersion={#Version}
DefaultDirName={autopf}\AI Dashboards
DefaultGroupName=AI Dashboards
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\artifacts
OutputBaseFilename=AIDashboards-Setup-{#Version}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; build.ps1 -SignTool defines this once there is a certificate.
#ifdef Signed
SignTool=sign
SignedUninstaller=yes
#endif

[Tasks]
Name: desktopicon; Description: "Put a shortcut on the desktop"

[Files]
Source: "..\artifacts\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "appsettings.Development.json,*.pdb"

[INI]
Filename: "{app}\AI Dashboards.url"; Section: "InternetShortcut"; Key: "URL"; String: "{#Address}"

[Icons]
Name: "{group}\AI Dashboards"; Filename: "{app}\AI Dashboards.url"
Name: "{autodesktop}\AI Dashboards"; Filename: "{app}\AI Dashboards.url"; Tasks: desktopicon

[Run]
Filename: "{#Address}"; Description: "Open AI Dashboards"; Flags: postinstall shellexec skipifsilent nowait

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop {#Service}"; Flags: runhidden; RunOnceId: "StopService"
Filename: "{sys}\sc.exe"; Parameters: "delete {#Service}"; Flags: runhidden; RunOnceId: "DeleteService"

[UninstallDelete]
Type: files; Name: "{app}\AI Dashboards.url"

[Code]
function Run(Program_, Parameters: String): Integer;
begin
  if not Exec(ExpandConstant('{sys}\') + Program_, Parameters, '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

function ServiceExists: Boolean;
begin
  Result := Run('sc.exe', 'query {#Service}') = 0;
end;

procedure Require(Program_, Parameters, What: String);
begin
  if Run(Program_, Parameters) <> 0 then
    RaiseException('Setup could not ' + What + '.');
end;

{ An upgrade must not replace files the running service holds open. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if ServiceExists then
  begin
    { net stop waits until the service has stopped. It fails if it was not running, which is fine. }
    Run('net.exe', 'stop {#Service}');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Data, Settings, Command: String;
begin
  if CurStep <> ssPostInstall then exit;

  Command := 'binPath= "\"' + ExpandConstant('{app}') + '\AIDashboards.Web.exe\""';
  { Its own low-rights account, not the system account. }
  if not ServiceExists then
    Require('sc.exe', 'create {#Service} ' + Command + ' start= auto obj= "NT SERVICE\{#Service}" DisplayName= "AI Dashboards"',
      'create the Windows service')
  else
    Require('sc.exe', 'config {#Service} ' + Command, 'update the Windows service');
  Run('sc.exe', 'failure {#Service} reset= 86400 actions= restart/60000/restart/60000//');

  { Only the service and administrators may read the app's data. }
  Data := ExpandConstant('{commonappdata}\AIDashboards');
  ForceDirectories(Data);
  { The address is kept with the data, so an upgrade does not undo what was set there. }
  Settings := Data + '\settings.json';
  if not FileExists(Settings) then
    if not SaveStringToFile(Settings, '{' + #13#10 + '  "Urls": "{#Address}"' + #13#10 + '}' + #13#10, False) then
      RaiseException('Setup could not write ' + Settings + '.');
  Require('icacls.exe', '"' + Data + '" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F "NT SERVICE\{#Service}:(OI)(CI)M"',
    'protect the data folder');

  Require('sc.exe', 'start {#Service}', 'start the service');
end;
