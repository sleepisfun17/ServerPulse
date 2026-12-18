; Inno Setup script for the ServerPulse Hub and Agent setup wizards.
; Build one wizard per component:
;   ISCC /DComponent=Hub   /DVersion=2.0.2 /DSourceDir=..\artifacts\publish\Hub   /DOutputDir=..\dist ServerPulse.iss
;   ISCC /DComponent=Agent /DVersion=2.0.2 /DSourceDir=..\artifacts\publish\Agent /DOutputDir=..\dist ServerPulse.iss
; The wizard only collects a few values and then runs Install-ServerPulse.ps1, which does the real work
; (service registration, settings protection, health check and rollback). The values are checked before anything is
; installed, and a failed install keeps the wizard open so the settings can be corrected.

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
; Not installed by Setup itself: extracted to the temporary folder on demand, because the values on the settings page
; are checked with the Agent before anything is installed. Install-ServerPulse.ps1 copies the executable into place.
Source: "{#SourceDir}\ServerPulse.{#Component}.exe"; DestDir: "{tmp}"; Flags: dontcopy
Source: "{#SourceDir}\appsettings.json"; DestDir: "{tmp}"; Flags: dontcopy
Source: "..\Install-ServerPulse.ps1"; DestDir: "{tmp}"; Flags: dontcopy

#if Component == "Hub"
[Run]
Filename: "notepad.exe"; Parameters: """{app}\data\setup-code.txt"""; Description: "Show the setup code (needed once, to create the administrator on the dashboard)"; Flags: postinstall nowait skipifsilent runascurrentuser; Check: SetupCodeExists
Filename: "https://localhost:7043/"; Description: "Open the dashboard (the browser warns about the Hub's own certificate: continue to the page)"; Flags: postinstall shellexec skipifsilent
Filename: "notepad.exe"; Parameters: """{app}\data\install-code.txt"""; Description: "Show the Agent install code (paste it into each Agent setup; it contains the API key, keep it private)"; Flags: postinstall nowait skipifsilent unchecked runascurrentuser
#endif

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Stop-Service -Name 'ServerPulse.{#Component}' -ErrorAction SilentlyContinue; & sc.exe delete 'ServerPulse.{#Component}'"""; Flags: runhidden; RunOnceId: "RemoveService"

[UninstallDelete]
Type: files; Name: "{app}\ServerPulse.{#Component}.exe"
Type: files; Name: "{app}\Install-ServerPulse.ps1"

[Code]
var
  ChangePage: TInputOptionWizardPage;
  InputPage: TInputQueryWizardPage;
  Staged: Boolean;

function ExistingSettingsPath: String;
begin
  Result := ExpandConstant('{autopf}\ServerPulse\{#Component}\appsettings.json');
end;

function IsUpdate: Boolean;
begin
  Result := FileExists(ExistingSettingsPath);
end;

function SetupCodeExists: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\data\setup-code.txt'));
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

// Reads "Key": "value" from a settings file; empty when it is not there.
function ReadSetting(const Key: String): String;
var
  Text: AnsiString;
  Body: String;
  P, Q: Integer;
begin
  Result := '';
  if not LoadStringFromFile(ExistingSettingsPath, Text) then Exit;
  Body := String(Text);
  P := Pos('"' + Key + '"', Body);
  if P = 0 then Exit;
  Body := Copy(Body, P + Length(Key) + 2, Length(Body));
  P := Pos('"', Body);
  if P = 0 then Exit;
  Body := Copy(Body, P + 1, Length(Body));
  Q := Pos('"', Body);
  if Q > 0 then Result := Copy(Body, 1, Q - 1);
end;

procedure EnsureStaged;
begin
  if Staged then Exit;
  ExtractTemporaryFile('ServerPulse.{#Component}.exe');
  ExtractTemporaryFile('appsettings.json');
  ExtractTemporaryFile('Install-ServerPulse.ps1');
  Staged := True;
end;

// Runs Install-ServerPulse.ps1 with its output going to a log file; returns the exit code.
function RunInstallScript(const Extra, Log: String): Integer;
var
  Folder, Arguments: String;
  ResultCode: Integer;
begin
  EnsureStaged;
  Folder := ExpandConstant('{tmp}');
  ForceDirectories(ExtractFilePath(Log));
  Arguments := '-NoProfile -ExecutionPolicy Bypass -File "' + Folder + '\Install-ServerPulse.ps1"' +
    ' -Component {#Component} -PublishDirectory "' + Folder + '" ' + Extra;
  if not Exec(ExpandConstant('{cmd}'),
      '/C ""' + ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe') + '" ' + Arguments + ' > "' + Log + '" 2>&1"',
      Folder, SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := -1;
  Result := ResultCode;
end;

// The last few lines of the log: the script ends with one plain sentence about what went wrong.
function LogTail(const Log: String): String;
var
  Output: AnsiString;
begin
  if not LoadStringFromFile(Log, Output) then
    Output := 'No installer output was captured.';
  Result := Trim(String(Output));
  if Length(Result) > 700 then
    Result := '...' + Copy(Result, Length(Result) - 699, 700);
end;

function LogPath(const Name: String): String;
begin
  Result := ExpandConstant('{commonappdata}\ServerPulse\') + Name;
end;

procedure InitializeWizard;
begin
  ChangePage := CreateInputOptionPage(wpWelcome, 'ServerPulse {#Component} is already installed',
    'Your settings are kept unless you choose to change them.', 'What would you like to do?', False, False);
#if Component == "Hub"
  ChangePage.Add('Change the address Agents use to reach this Hub');
#else
  ChangePage.Add('Connect to a different Hub (paste a new install code)');
#endif
  ChangePage.Values[0] := False;
#if Component == "Hub"
  InputPage := CreateInputQueryPage(ChangePage.ID, 'Hub address',
    'What name or address will your other computers use to reach this Hub?',
    'Use the computer name, or an IP address such as 192.168.1.20 if names do not resolve on your network. ' +
    'Agents are given this address in the install code. Computers are added later from the Hub page: ' +
    'an Agent that connects waits there until you approve it.');
  InputPage.Add('Hub computer name or IP address:', False);
  InputPage.Values[0] := ReadSetting('Host');
  if InputPage.Values[0] = '' then
    InputPage.Values[0] := GetComputerNameString;
#else
  InputPage := CreateInputQueryPage(ChangePage.ID, 'Connect to the Hub',
    'Paste the install code from your Hub.',
    'On the Hub computer, open the file data\install-code.txt in its ServerPulse install folder ' +
    '(the Hub setup can show it when it finishes) and paste its text here. It starts with SP1.');
  InputPage.Add('Install code:', False);
#endif
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = ChangePage.ID then
    Result := not IsUpdate
  else if PageID = InputPage.ID then
    // An update keeps the settings already on this computer unless the person asked to change them.
    Result := IsUpdate and not ChangePage.Values[0];
end;

function ApplySettings: Boolean;
begin
  Result := (not IsUpdate) or ChangePage.Values[0];
end;

// Checked before anything is installed, so a mistake can be fixed on the same page.
function CheckSettings: Boolean;
var
  ResultCode: Integer;
  Log: String;
begin
  Result := True;
#if Component == "Hub"
  if not SafeToken(Trim(InputPage.Values[0]), 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-.') then
  begin
    MsgBox('Enter the Hub computer name or IP address (letters, digits, dots and hyphens only).', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -Command "try { [void][Net.Dns]::GetHostAddresses(''' + Trim(InputPage.Values[0]) + ''') } catch { exit 1 }"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := 0;
  if ResultCode <> 0 then
    Result := MsgBox('This computer cannot look up "' + Trim(InputPage.Values[0]) + '" on the network, so Agents might not find the Hub by that name. ' +
      'An IP address such as 192.168.1.20 always works.' + #13#10#13#10 + 'Use it anyway?', mbConfirmation, MB_YESNO) = IDYES;
#else
  if (Copy(Trim(InputPage.Values[0]), 1, 4) <> 'SP1.') or
     not SafeToken(Trim(InputPage.Values[0]), 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.') then
  begin
    MsgBox('That is not an install code. It starts with SP1. and contains no spaces.', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  // Ask the Hub, with the Agent itself, whether it can connect with this code.
  Log := LogPath('check-{#Component}.log');
  WizardForm.NextButton.Enabled := False;
  WizardForm.Repaint;
  try
    ResultCode := RunInstallScript('-CheckOnly -InstallDirectory "' + ExpandConstant('{tmp}') + '\no-install" -InstallCode ' + Trim(InputPage.Values[0]), Log);
  finally
    WizardForm.NextButton.Enabled := True;
  end;
  if ResultCode <> 0 then
  begin
    MsgBox('This install code cannot connect to the Hub yet:' + #13#10#13#10 + LogTail(Log) + #13#10#13#10 +
      'Fix the code or the Hub, then click Next again. Nothing has been installed.', mbError, MB_OK);
    Result := False;
  end;
#endif
end;

function InstallNow: Boolean;
var
  Extra, Log: String;
  ResultCode: Integer;
begin
  Extra := '-ServiceAccount {#ServiceAccount}';
  if ApplySettings then
#if Component == "Hub"
    Extra := Extra + ' -HubHost ' + Trim(InputPage.Values[0]);
#else
    Extra := Extra + ' -InstallCode ' + Trim(InputPage.Values[0]);
#endif
  Log := LogPath('setup-{#Component}.log');
  WizardForm.NextButton.Enabled := False;
  WizardForm.BackButton.Enabled := False;
  WizardForm.NextButton.Caption := 'Installing...';
  WizardForm.Repaint;
  try
    ResultCode := RunInstallScript(Extra, Log);
  finally
    WizardForm.NextButton.Enabled := True;
    WizardForm.BackButton.Enabled := True;
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
  end;
  Result := ResultCode = 0;
  if not Result then
    MsgBox('ServerPulse {#Component} could not be installed.' + #13#10#13#10 + LogTail(Log) + #13#10#13#10 +
      'Click Back to change the settings, or Install to try again. Setup undid what it changed where it could. ' +
      'Details: ' + Log, mbError, MB_OK);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = InputPage.ID then
    Result := CheckSettings
  else if CurPageID = wpReady then
    Result := InstallNow;
end;