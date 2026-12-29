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
SetupIconFile=ServerPulse.ico
UninstallDisplayName=ServerPulse {#Component}
UninstallDisplayIcon={app}\ServerPulse.{#Component}.exe
CloseApplications=no

[Files]
; Not installed by Setup itself: extracted to the temporary folder on demand, because the values on the settings page
; are checked with the Agent before anything is installed. Install-ServerPulse.ps1 copies the executable into place.
Source: "{#SourceDir}\ServerPulse.{#Component}.exe"; DestDir: "{tmp}"; Flags: dontcopy
Source: "{#SourceDir}\appsettings.json"; DestDir: "{tmp}"; Flags: dontcopy
Source: "..\Install-ServerPulse.ps1"; DestDir: "{tmp}"; Flags: dontcopy
#if Component == "Hub"
Source: "..\Apply-HubUpdate.ps1"; DestDir: "{tmp}"; Flags: dontcopy
#endif

#if Component == "Hub"
[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut to the ServerPulse Dashboard"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Icons]
Name: "{commonprograms}\ServerPulse Dashboard"; Filename: "{code:HubDashboardUrl}"; IconFilename: "{app}\ServerPulse.Hub.exe"
Name: "{commondesktop}\ServerPulse Dashboard"; Filename: "{code:HubDashboardUrl}"; IconFilename: "{app}\ServerPulse.Hub.exe"; Tasks: desktopicon

[Run]
Filename: "notepad.exe"; Parameters: """{app}\data\setup-code.txt"""; Description: "Show the setup code (needed once, to create the administrator on the dashboard)"; Flags: postinstall nowait skipifsilent; Check: SetupCodeExists
Filename: "{code:HubDashboardUrl}"; Description: "Open the dashboard (the browser warns about the Hub's own certificate: continue to the page)"; Flags: postinstall shellexec skipifsilent
Filename: "notepad.exe"; Parameters: """{app}\data\install-code.txt"""; Description: "Show the Agent install code (paste it into each Agent setup; it contains the API key, keep it private)"; Flags: postinstall nowait skipifsilent unchecked
#endif

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Stop-Service -Name 'ServerPulse.{#Component}' -ErrorAction SilentlyContinue; & sc.exe delete 'ServerPulse.{#Component}'"""; Flags: runhidden; RunOnceId: "RemoveService"

#if Component == "Hub"
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Unregister-ScheduledTask -TaskName 'ServerPulse Hub Updater' -Confirm:$false -ErrorAction SilentlyContinue"""; Flags: runhidden;
#endif

[UninstallDelete]
Type: files; Name: "{app}\ServerPulse.{#Component}.exe"
Type: files; Name: "{app}\Install-ServerPulse.ps1"
#if Component == "Hub"
Type: files; Name: "{app}\Apply-HubUpdate.ps1"
Type: files; Name: "{app}\hub-updater.txt"
Type: files; Name: "{app}\hub-update.result.json"
Type: filesandordirs; Name: "{app}\runtime"
#endif

[Code]
var
  ChangePage: TInputOptionWizardPage;
  InputPage: TInputQueryWizardPage;
  ProgressPage: TOutputProgressWizardPage;
#if Component == "Hub"
  TailscaleCheck: TNewCheckBox;
#else
  PawnPage: TInputOptionWizardPage;
  UpdatesPage: TInputOptionWizardPage;
  UpdatesAllowed: Boolean;
#endif
  Staged: Boolean;
  LogFolder: String;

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

// Reads "Key": 7043 from a settings file; returns DefaultValue when not found or invalid.
function ReadIntSetting(const Key: String; DefaultValue: Integer): Integer;
var
  Text: AnsiString;
  Body, Digits: String;
  P, I: Integer;
begin
  Result := DefaultValue;
  if not LoadStringFromFile(ExistingSettingsPath, Text) then Exit;
  Body := String(Text);
  P := Pos('"' + Key + '"', Body);
  if P = 0 then Exit;
  Body := Copy(Body, P + Length(Key) + 2, Length(Body));
  P := Pos(':', Body);
  if P = 0 then Exit;
  Body := Trim(Copy(Body, P + 1, Length(Body)));
  Digits := '';
  for I := 1 to Length(Body) do
  begin
    if (Body[I] >= '0') and (Body[I] <= '9') then
      Digits := Digits + Body[I]
    else
      Break;
  end;
  if Digits <> '' then
    Result := StrToIntDef(Digits, DefaultValue);
end;

#if Component == "Agent"
// Whether the installed Agent accepts updates from the Hub. Only an explicit false turns them off.
function RemoteUpdatesAllowed: Boolean;
var
  Text: AnsiString;
  Body: String;
  P: Integer;
begin
  Result := True;
  if not LoadStringFromFile(ExistingSettingsPath, Text) then Exit;
  Body := Lowercase(String(Text));
  P := Pos('"allowremoteupdates"', Body);
  if P = 0 then Exit;
  Body := Copy(Body, P + Length('"allowremoteupdates"'), 40);
  P := Pos(':', Body);
  if P = 0 then Exit;
  Body := Trim(Copy(Body, P + 1, Length(Body)));
  Result := (Pos('false', Body) <> 1) and (Pos('"false"', Body) <> 1);
end;
#endif

#if Component == "Hub"
function HubDashboardUrl(Param: String): String;
var
  Port: Integer;
begin
  Port := ReadIntSetting('Port', 7043);
  if (Port < 1) or (Port > 65535) then Port := 7043;
  Result := 'https://localhost:' + IntToStr(Port) + '/';
end;
#endif

procedure EnsureStaged;
begin
  if Staged then Exit;
  ExtractTemporaryFile('ServerPulse.{#Component}.exe');
  ExtractTemporaryFile('appsettings.json');
  ExtractTemporaryFile('Install-ServerPulse.ps1');
#if Component == "Hub"
  ExtractTemporaryFile('Apply-HubUpdate.ps1');
#endif
  Staged := True;
end;

// Parses "Percent|Message" written by Install-ServerPulse.ps1 and updates ProgressPage.
procedure UpdateProgressFromFile(const ProgressFile: String; var LastPercent: Integer; var LastMessage: String);
var
  Raw: AnsiString;
  Line, Msg: String;
  Sep, Pct: Integer;
begin
  if not FileExists(ProgressFile) then Exit;
  if not LoadStringFromFile(ProgressFile, Raw) then Exit;
  // Strip a UTF-8 byte order mark on the raw bytes, before any code page turns it into stray characters.
  if (Length(Raw) >= 3) and (Ord(Raw[1]) = $EF) and (Ord(Raw[2]) = $BB) and (Ord(Raw[3]) = $BF) then
    Delete(Raw, 1, 3);
  Line := Trim(String(Raw));
  Sep := Pos('|', Line);
  if Sep = 0 then Exit;
  Pct := StrToIntDef(Copy(Line, 1, Sep - 1), LastPercent);
  Msg := Trim(Copy(Line, Sep + 1, Length(Line)));
  if (Pct <> LastPercent) or (Msg <> LastMessage) then
  begin
    LastPercent := Pct;
    LastMessage := Msg;
    ProgressPage.SetText(Msg, '');
    if Pct < 0 then Pct := 0;
    if Pct > 100 then Pct := 100;
    ProgressPage.SetProgress(Pct, 100);
  end;
end;

// The folder for the setup logs. The script first makes sure only administrators can open it and removes install codes that older
// versions wrote there. If that fails, the logs stay in Setup's own temporary folder and disappear with it.
function LogPath(const Name: String): String;
var
  ResultCode: Integer;
begin
  if LogFolder = '' then
  begin
    EnsureStaged;
    if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
        ExpandConstant('{tmp}') + '\Install-ServerPulse.ps1" -Component {#Component} -PrepareLogs', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
       and (ResultCode = 0) then
      LogFolder := ExpandConstant('{commonappdata}\ServerPulse\')
    else
      LogFolder := ExpandConstant('{tmp}\');
  end;
  Result := LogFolder + Name;
end;

#if Component == "Agent"
// The install code contains the API key, so it goes to the script in a file only administrators can open, not on a command line.
// The file is restricted while it is still empty; writing the text afterwards keeps those permissions.
function WriteInstallCodeFile(var CodeFile: String): Boolean;
var
  ResultCode: Integer;
begin
  CodeFile := ExpandConstant('{tmp}\install-code.tmp');
  DeleteFile(CodeFile);
  Result := SaveStringToFile(CodeFile, '', False) and
    Exec(ExpandConstant('{sys}\icacls.exe'), '"' + CodeFile + '" /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and
    (ResultCode = 0) and SaveStringToFile(CodeFile, AnsiString(Trim(InputPage.Values[0])), True);
  if not Result then
  begin
    DeleteFile(CodeFile);
    MsgBox('Setup could not write a protected temporary file for the install code. Nothing has been changed.', mbError, MB_OK);
  end;
end;
#endif

// Runs Install-ServerPulse.ps1 asynchronously with a progress page and log file; returns the exit code.
function RunInstallScript(const Extra, Log, InitialMessage: String): Integer;
var
  Folder, ProgressFile, DoneFile, DoneTmp, RunnerCmd, ScriptBody, Arguments: String;
  DoneRaw: AnsiString;
  ExecCode, LastPercent: Integer;
  LastMessage: String;
begin
  EnsureStaged;
  Folder := ExpandConstant('{tmp}');
  ProgressFile := Folder + '\install-progress.txt';
  DoneFile := Folder + '\install-done.txt';
  DoneTmp := Folder + '\install-done.tmp';
  RunnerCmd := Folder + '\run-install.cmd';
  DeleteFile(ProgressFile);
  DeleteFile(DoneFile);
  DeleteFile(DoneTmp);

  Arguments := '-NoProfile -ExecutionPolicy Bypass -File "' + Folder + '\Install-ServerPulse.ps1"' +
    ' -Component {#Component} -PublishDirectory "' + Folder + '" -ProgressFile "' + ProgressFile + '" ' + Extra;

  ScriptBody := '@echo off' + #13#10 +
    '"' + ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe') + '" ' + Arguments + ' > "' + Log + '" 2>&1' + #13#10 +
    'set "RC=%ERRORLEVEL%"' + #13#10 +
    '> "' + DoneTmp + '" echo %RC%' + #13#10 +
    'move /Y "' + DoneTmp + '" "' + DoneFile + '" >nul' + #13#10;
  SaveStringToFile(RunnerCmd, ScriptBody, False);

  LastPercent := 5;
  LastMessage := InitialMessage;
  ProgressPage.SetText(LastMessage, '');
  ProgressPage.SetProgress(LastPercent, 100);
  ProgressPage.Show;
  try
    if not Exec(ExpandConstant('{cmd}'), '/C "' + RunnerCmd + '"', Folder, SW_HIDE, ewNoWait, ExecCode) then
    begin
      Result := -1;
      Exit;
    end;

    while not FileExists(DoneFile) do
    begin
      UpdateProgressFromFile(ProgressFile, LastPercent, LastMessage);
      ProgressPage.SetProgress(LastPercent, 100);
      Sleep(150);
    end;

    UpdateProgressFromFile(ProgressFile, LastPercent, LastMessage);
    if LoadStringFromFile(DoneFile, DoneRaw) then
      Result := StrToIntDef(Trim(String(DoneRaw)), -1)
    else
      Result := -1;

    if Result = 0 then
    begin
      ProgressPage.SetText('Done.', '');
      ProgressPage.SetProgress(100, 100);
    end;
  finally
    ProgressPage.Hide;
    DeleteFile(ProgressFile);
    DeleteFile(DoneFile);
    DeleteFile(DoneTmp);
    DeleteFile(RunnerCmd);
  end;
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

procedure InitializeWizard;
begin
  ChangePage := CreateInputOptionPage(wpWelcome, 'ServerPulse {#Component} is already installed',
    'Your settings are kept unless you choose to change them.', 'What would you like to do?', False, False);
#if Component == "Hub"
  ChangePage.Add('Change Hub address, port, or network access');
#else
  ChangePage.Add('Connect to a different Hub (paste a new install code)');
#endif
  ChangePage.Values[0] := False;
#if Component == "Hub"
  InputPage := CreateInputQueryPage(ChangePage.ID, 'Hub network settings',
    'Choose the address, port, and network access for this Hub.',
    'Use the computer name, or an IP address such as 192.168.1.20 if names do not resolve on your network. ' +
    'Agents are given this address and port in the install code.');
  InputPage.Add('Hub computer name or IP address:', False);
  InputPage.Add('Hub HTTPS port (default 7043):', False);
  InputPage.Values[0] := ReadSetting('Host');
  if InputPage.Values[0] = '' then
    InputPage.Values[0] := GetComputerNameString;
  InputPage.Values[1] := IntToStr(ReadIntSetting('Port', 7043));

  TailscaleCheck := TNewCheckBox.Create(InputPage);
  TailscaleCheck.Parent := InputPage.Surface;
  TailscaleCheck.Left := InputPage.Edits[1].Left;
  TailscaleCheck.Top := InputPage.Edits[1].Top + InputPage.Edits[1].Height + ScaleY(14);
  TailscaleCheck.Width := InputPage.SurfaceWidth - TailscaleCheck.Left;
  TailscaleCheck.Caption := 'Also allow Tailscale access (100.64.0.0/10) in Windows Firewall';
  TailscaleCheck.Checked := False;
#else
  InputPage := CreateInputQueryPage(ChangePage.ID, 'Connect to the Hub',
    'Paste the install code from your Hub.',
    'On the Hub dashboard, sign in as the administrator, open Manage > Computers and click Copy install code. ' +
    'The code is also in data\install-code.txt in the ServerPulse folder on the Hub computer. It starts with SP1.');
  InputPage.Add('Install code:', False);
  PawnPage := CreateInputOptionPage(InputPage.ID, 'CPU temperature',
    'Reading the processor temperature needs a small driver.',
    'ServerPulse reads CPU temperatures with LibreHardwareMonitor, which uses the PawnIO driver. Windows does not include it. ' +
    'Setup can install it from the official PawnIO releases on GitHub (namazso/PawnIO.Setup 2.2.0, checked against a known SHA-256 and signature first). ' +
    'GPU, drive and everything else work without it, and you can install PawnIO yourself later.', False, False);
  PawnPage.Add('Install the PawnIO driver (CPU temperature)');
  PawnPage.Values[0] := False;
  UpdatesPage := CreateInputOptionPage(PawnPage.ID, 'Updates from the Hub',
    'Choose whether the Hub may update this computer.',
    'An administrator can then update this Agent from the dashboard. The Agent only accepts a newer version that is signed with the ServerPulse release key. ' +
    'If you turn this off, run this setup again for each new version; the Hub cannot turn it back on.', False, False);
  UpdatesPage.Add('Let the Hub update the Agent on this computer');
  UpdatesAllowed := RemoteUpdatesAllowed;
  UpdatesPage.Values[0] := UpdatesAllowed;
#endif
  ProgressPage := CreateOutputProgressPage('Installing ServerPulse {#Component}',
    'Please wait while Setup configures ServerPulse {#Component}.');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = ChangePage.ID then
    Result := not IsUpdate
  else if PageID = InputPage.ID then
    // An update keeps the settings already on this computer unless the person asked to change them.
    Result := IsUpdate and not ChangePage.Values[0]
#if Component == "Agent"
  else if PageID = PawnPage.ID then
    // Nothing to offer when the driver is already there.
    Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\PawnIO')
#endif
  ;
end;

function ApplySettings: Boolean;
begin
  Result := (not IsUpdate) or ChangePage.Values[0];
end;

// Checked before anything is installed, so a mistake can be fixed on the same page.
function CheckSettings: Boolean;
var
  ResultCode: Integer;
#if Component == "Hub"
  Port: Integer;
#else
  Log, CodeFile: String;
#endif
begin
  Result := True;
#if Component == "Hub"
  if not SafeToken(Trim(InputPage.Values[0]), 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-.') then
  begin
    MsgBox('Enter the Hub computer name or IP address (letters, digits, dots and hyphens only).', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  Port := StrToIntDef(Trim(InputPage.Values[1]), 0);
  if (Port < 1) or (Port > 65535) then
  begin
    MsgBox('Enter a valid TCP port number between 1 and 65535 (default is 7043).', mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if IsUpdate and (Port <> ReadIntSetting('Port', 7043)) then
    MsgBox('You changed the Hub port to ' + IntToStr(Port) + '.' + #13#10#13#10 +
      'Existing Agents will show as offline until you re-run the Agent setup on each computer with the new install code from data\install-code.txt.',
      mbInformation, MB_OK);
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
  if not WriteInstallCodeFile(CodeFile) then
  begin
    Result := False;
    Exit;
  end;
  WizardForm.NextButton.Enabled := False;
  WizardForm.Repaint;
  try
    ResultCode := RunInstallScript('-CheckOnly -InstallDirectory "' + ExpandConstant('{tmp}') + '\no-install" -InstallCodeFile "' + CodeFile + '"', Log, 'Testing connection to the Hub...');
  finally
    DeleteFile(CodeFile);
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
  Extra, Log, CodeFile: String;
  ResultCode: Integer;
begin
  Result := False;
  CodeFile := '';
  Extra := '-ServiceAccount {#ServiceAccount}';
  if ApplySettings then
#if Component == "Hub"
  begin
    Extra := Extra + ' -HubHost ' + Trim(InputPage.Values[0]) + ' -HubPort ' + Trim(InputPage.Values[1]);
    if TailscaleCheck.Checked then
      Extra := Extra + ' -AllowTailscale';
  end;
#else
  begin
    if not WriteInstallCodeFile(CodeFile) then Exit;
    Extra := Extra + ' -InstallCodeFile "' + CodeFile + '"';
  end;
  if PawnPage.Values[0] and not RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\PawnIO') then
    Extra := Extra + ' -InstallPawnIO';
  // On an installed Agent the setting is only touched when the person changed it here.
  if (not IsUpdate) or (UpdatesPage.Values[0] <> UpdatesAllowed) then
  begin
    if UpdatesPage.Values[0] then
      Extra := Extra + ' -RemoteUpdates Allow'
    else
      Extra := Extra + ' -RemoteUpdates Block';
  end;
#endif
  Log := LogPath('setup-{#Component}.log');
  WizardForm.NextButton.Enabled := False;
  WizardForm.BackButton.Enabled := False;
  WizardForm.NextButton.Caption := 'Installing...';
  WizardForm.Repaint;
  try
    ResultCode := RunInstallScript(Extra, Log, 'Starting ServerPulse {#Component} installation...');
  finally
    if CodeFile <> '' then DeleteFile(CodeFile);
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