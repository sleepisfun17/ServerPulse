; Inno Setup script for the ServerPulse Hub and Agent setup wizards.
; Build one wizard per component:
;   ISCC /DComponent=Hub   /DVersion=2.0.2 /DSourceDir=..\artifacts\publish\Hub   /DOutputDir=..\dist ServerPulse.iss
;   ISCC /DComponent=Agent /DVersion=2.0.2 /DSourceDir=..\artifacts\publish\Agent /DOutputDir=..\dist ServerPulse.iss
; The wizard only collects a few values and then runs Install-ServerPulse.ps1, which does the real work
; (service registration, settings protection, health check and rollback).

#ifndef Component
  #error Pass /DComponent=Hub or /DComponent=Agent
#endif
#ifndef Version
  #error Pass /DVersion=x.y.z
#endif
#ifndef SourceDir
  #error Pass /DSourceDir=<publish directory of the component>
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#if Component == "Hub"
  #define AppGuid "{{6D1B7A52-3C0E-4B7B-9F55-2A1C8E4D0B01}"
  #define ServiceAccount "NetworkService"
#else
  #define AppGuid "{{6D1B7A52-3C0E-4B7B-9F55-2A1C8E4D0B02}"
  #define ServiceAccount "LocalSystem"
#endif

[Setup]
AppId={#AppGuid}
AppName=ServerPulse {#Component}
AppVersion={#Version}
AppPublisher=ServerPulse
DefaultDirName={autopf}\ServerPulse\{#Component}
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=ServerPulse-{#Component}-Setup-{#Version}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=ServerPulse {#Component}
CloseApplications=no

[Files]
; Staged in a temporary folder: Install-ServerPulse.ps1 copies the executable into the install folder itself.
Source: "{#SourceDir}\*"; DestDir: "{tmp}\stage"; Flags: recursesubdirs ignoreversion
Source: "..\Install-ServerPulse.ps1"; DestDir: "{tmp}\stage"; Flags: ignoreversion

#if Component == "Hub"
[Run]
Filename: "notepad.exe"; Parameters: """{app}\data\install-code.txt"""; Description: "Show the Agent install code (paste it into each Agent setup; it contains the API key, keep it private)"; Flags: postinstall nowait skipifsilent unchecked runascurrentuser
#endif

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Stop-Service -Name 'ServerPulse.{#Component}' -ErrorAction SilentlyContinue; & sc.exe delete 'ServerPulse.{#Component}'"""; Flags: runhidden; RunOnceId: "RemoveService"

[UninstallDelete]
Type: files; Name: "{app}\ServerPulse.{#Component}.exe"
Type: files; Name: "{app}\Install-ServerPulse.ps1"

[Code]
var
  InputPage: TInputQueryWizardPage;

function ExistingSettingsPath: String;
begin
  Result := ExpandConstant('{autopf}\ServerPulse\{#Component}\appsettings.json');
end;

function IsUpdate: Boolean;
begin
  Result := FileExists(ExistingSettingsPath);
end;

function SafeToken(const Value: String; const Allowed: String): Boolean;
var
  I: Integer;
begin
  Result := Value <> '';
  for I := 1 to Length(Value) do
    if Pos(Value[I], Allowed) = 0 then
    begin
      Result := False;
      Exit;
    end;
end;

procedure InitializeWizard;
begin
#if Component == "Hub"
  InputPage := CreateInputQueryPage(wpWelcome, 'Computers to monitor',
    'Which Windows computers will report to this Hub?',
    'Enter the computer names, separated by commas. Each one needs the ServerPulse Agent installed. Windows shortens names to 15 characters; that is handled for you. ' +
    'You can change this list later in the Hub''s appsettings.json (Hub:Nodes). A secret API key is created for you.');
  InputPage.Add('Computer names (run "hostname" on each machine):', False);
  InputPage.Values[0] := GetComputerNameString;
  InputPage.Add('Address Agents use to reach this Hub (computer name, or an IP address like 192.168.1.20 if names do not resolve):', False);
  InputPage.Values[1] := GetComputerNameString;
#else
  InputPage := CreateInputQueryPage(wpWelcome, 'Connect to the Hub',
    'Paste the install code from your Hub.',
    'On the Hub computer, open the file data\install-code.txt in its ServerPulse install folder ' +
    '(the Hub setup can show it when it finishes) and paste its text here. It starts with SP1.');
  InputPage.Add('Install code:', False);
#endif
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // An update keeps the settings already on this computer.
  Result := (PageID = InputPage.ID) and IsUpdate;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID <> InputPage.ID then
    Exit;
#if Component == "Hub"
  if not SafeToken(Trim(InputPage.Values[0]), 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_., ;') then
  begin
    MsgBox('Enter one or more Windows computer names, separated by commas.', mbError, MB_OK);
    Result := False;
  end
  else if not SafeToken(Trim(InputPage.Values[1]), 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-.') then
  begin
    MsgBox('Enter the Hub computer name or IP address (letters, digits, dots and hyphens only).', mbError, MB_OK);
    Result := False;
  end;
#else
  if (Copy(Trim(InputPage.Values[0]), 1, 4) <> 'SP1.') or
     not SafeToken(Trim(InputPage.Values[0]), 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.') then
  begin
    MsgBox('That is not an install code. It starts with SP1. and contains no spaces.', mbError, MB_OK);
    Result := False;
  end;
#endif
end;

function RunInstaller: Integer;
var
  Stage, Log, Arguments: String;
  ResultCode: Integer;
begin
  Stage := ExpandConstant('{tmp}\stage');
  Log := ExpandConstant('{tmp}\serverpulse-install.log');
  Arguments := '-NoProfile -ExecutionPolicy Bypass -File "' + Stage + '\Install-ServerPulse.ps1"' +
    ' -Component {#Component} -PublishDirectory "' + Stage + '" -ServiceAccount {#ServiceAccount}';
  if not IsUpdate then
#if Component == "Hub"
    Arguments := Arguments + ' -Nodes "' + Trim(InputPage.Values[0]) + '" -HubHost ' + Trim(InputPage.Values[1]);
#else
    Arguments := Arguments + ' -InstallCode ' + Trim(InputPage.Values[0]);
#endif
  if not Exec(ExpandConstant('{cmd}'),
      '/C ""' + ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe') + '" ' + Arguments + ' > "' + Log + '" 2>&1"',
      Stage, SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := -1;
  Result := ResultCode;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  Output: AnsiString;
begin
  if CurStep <> ssPostInstall then
    Exit;
  WizardForm.StatusLabel.Caption := 'Installing and starting the ServerPulse {#Component} service...';
  ResultCode := RunInstaller;
  if ResultCode <> 0 then
  begin
    if not LoadStringFromFile(ExpandConstant('{tmp}\serverpulse-install.log'), Output) then
      Output := 'No installer output was captured.';
    if Length(Output) > 1500 then
      Output := '...' + Copy(Output, Length(Output) - 1499, 1500);
    MsgBox('ServerPulse {#Component} could not be installed (exit code ' + IntToStr(ResultCode) + ').' + #13#10#13#10 +
      String(Output), mbCriticalError, MB_OK);
    RaiseException('ServerPulse {#Component} installation failed.');
  end;
end;
