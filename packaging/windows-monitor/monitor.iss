[Setup]
AppId={{6FA92506-0EC8-4BBE-BC28-8BAB28D5AD19}
AppName=CUSTOS Monitor
AppVersion={#MonitorVersion}
VersionInfoVersion={#MonitorVersion}
AppPublisher=CUSTOS
DefaultDirName={autopf}\CUSTOS Monitor
DisableDirPage=yes
DefaultGroupName=CUSTOS Monitor
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
Compression=lzma2/fast
SolidCompression=yes
OutputBaseFilename=CUSTOS-Monitor-Setup-{#MonitorVersion}-x64
UninstallDisplayName=CUSTOS Monitor
SetupIconFile=monitor.ico
UninstallDisplayIcon={app}\monitor.ico
CloseApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
en.Account=Monitor administrator
ru.Account=Администратор Monitor
en.AccountHint=Choose a password for the admin account.
ru.AccountHint=Задайте пароль учётной записи admin.
en.Password=Password (at least 8 characters)
ru.Password=Пароль (не менее 8 символов)
en.Repeat=Confirm password
ru.Repeat=Подтверждение пароля
en.BadPassword=Enter the same password of at least eight characters in both fields.
ru.BadPassword=Введите одинаковый пароль длиной не менее восьми символов в оба поля.
en.Failed=Monitor setup could not finish. See the monitor-setup.log file in the application folder.
ru.Failed=Установку Monitor завершить не удалось. Подробности в файле monitor-setup.log в папке программы.

en.Lan=Allow computers on the local network to connect over HTTP
ru.Lan=Разрешить подключение по HTTP из локальной сети

[Tasks]
Name: "lan"; Description: "{cm:Lan}"; Flags: unchecked; Check: FirstInstall

[Files]
Source: "{#Stage}\VC_redist.x64.exe"; Flags: dontcopy
Source: "{#Stage}\apache\*"; DestDir: "{app}\apache"; Flags: ignoreversion recursesubdirs
Source: "{#Stage}\php\*"; DestDir: "{app}\php"; Flags: ignoreversion recursesubdirs
Source: "{#Stage}\mariadb\*"; DestDir: "{app}\mariadb"; Flags: ignoreversion recursesubdirs
Source: "{#Stage}\site\*"; DestDir: "{app}\site"; Flags: ignoreversion recursesubdirs
Source: "monitor.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "manage.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "provision.php"; DestDir: "{app}"; Flags: ignoreversion
Source: "config.php"; DestDir: "{app}\site\config"; Flags: ignoreversion
Source: "README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\CUSTOS Monitor"; Filename: "{app}\Monitor.url"; IconFilename: "{app}\monitor.ico"

[Code]
var
  Account: TInputQueryWizardPage;
  SetupFailed: Boolean;
  WasInstalled: Boolean;

function SetEnvironmentVariable(Name, Value: String): Boolean;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

function Installed: Boolean;
begin
  // The account page can open before Inno Setup initializes {app}.
  Result := FileExists(AddBackslash(WizardDirValue) + 'data\installed');
end;

function FirstInstall: Boolean;
begin
  Result := not Installed;
end;

procedure InitializeWizard;
begin
  Account := CreateInputQueryPage(wpWelcome, CustomMessage('Account'), CustomMessage('AccountHint'), '');
  Account.Add(CustomMessage('Password'), True);
  Account.Add(CustomMessage('Repeat'), True);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = Account.ID then Result := Installed;
end;

function Manage(Action: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ExpandConstant('{app}\manage.ps1') + '" -Action ' + Action + ' -Language ' +
    ActiveLanguage, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Password: String;
begin
  Result := '';
  WasInstalled := Installed;
  if not WasInstalled then begin
    if WizardSilent then Password := GetEnv('CUSTOS_ADMIN_PASSWORD') else Password := Account.Values[0];
    if (Length(Password) < 8) or ((not WizardSilent) and (Password <> Account.Values[1])) then begin
      Result := CustomMessage('BadPassword');
      Exit;
    end;
  end;
  ExtractTemporaryFile('VC_redist.x64.exe');
  if not Exec(ExpandConstant('{tmp}\VC_redist.x64.exe'), '/install /quiet /norestart', '',
       SW_HIDE, ewWaitUntilTerminated, Code) or ((Code <> 0) and (Code <> 1638) and (Code <> 3010)) then begin
    Result := 'Visual C++ runtime: ' + IntToStr(Code);
    Exit;
  end;
  if FileExists(ExpandConstant('{app}\manage.ps1')) and not Manage('Stop') then Result := CustomMessage('Failed');
end;

procedure CurStepChanged(Step: TSetupStep);
var
  Ok: Boolean;
begin
  if Step = ssPostInstall then begin
    if (not WizardSilent) and (not Installed) then SetEnvironmentVariable('CUSTOS_ADMIN_PASSWORD', Account.Values[0]);
    if WizardIsTaskSelected('lan') then SetEnvironmentVariable('CUSTOS_MONITOR_LAN', '1')
    else SetEnvironmentVariable('CUSTOS_MONITOR_LAN', '0');
    Ok := Manage('Install');
    SetEnvironmentVariable('CUSTOS_ADMIN_PASSWORD', '');
    if not Ok then begin
      SetupFailed := True;
      if not WasInstalled then Manage('Remove');
      RaiseException(CustomMessage('Failed'));
    end;
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if SetupFailed then Result := 1 else Result := 0;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  if Step = usUninstall then
    if not Manage('Remove') then RaiseException(CustomMessage('Failed'));
end;

[UninstallDelete]
Type: files; Name: "{app}\Monitor.url"
