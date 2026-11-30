#ifndef Runtime
  #define Runtime "win-arm64"
#endif
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\" + Runtime
#endif

[Setup]
AppId={{76D2CF11-20E3-4732-B6B7-D3E27D2EE4DB}
AppName=FolderRelay
AppVersion={#AppVersion}
AppPublisher=FolderRelay
DefaultDirName={autopf}\FolderRelay
DefaultGroupName=FolderRelay
DisableProgramGroupPage=yes
OutputDir=..\artifacts\installers
OutputBaseFilename=FolderRelay-Setup-{#AppVersion}-{#Runtime}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
MinVersion=10.0.19041
#if Runtime == "win-arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
UninstallDisplayIcon={app}\FolderRelay.exe
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
VersionInfoDescription=FolderRelay installer
VersionInfoVersion={#AppVersion}

[Tasks]
Name: "service"; Description: "Install FolderRelay as a Windows service (run without signing in)"; GroupDescription: "Background operation:"; Flags: unchecked
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,scripts\*"
Source: "..\scripts\Install-Service.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "..\scripts\Uninstall-Service.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "Configure-Installation.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{group}\FolderRelay"; Filename: "{app}\FolderRelay.exe"; Parameters: "--manage --data ""{commonappdata}\FolderRelay"""; WorkingDir: "{app}"
Name: "{group}\Setup guide"; Filename: "{app}\README.md"
Name: "{autodesktop}\FolderRelay"; Filename: "{app}\FolderRelay.exe"; Parameters: "--manage --data ""{commonappdata}\FolderRelay"""; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\FolderRelay.exe"; Parameters: "--manage --data ""{commonappdata}\FolderRelay"""; Description: "Open FolderRelay configuration"; Flags: nowait postinstall skipifsilent runascurrentuser

[Code]
var
  Prepared, Configured: Boolean;

function HelperPath(Temporary: Boolean): String;
begin
  if Temporary then Result := ExpandConstant('{tmp}\Configure-Installation.ps1')
  else Result := ExpandConstant('{app}\scripts\Configure-Installation.ps1');
end;

function RunHelper(Mode: String; Temporary: Boolean; var Error: String): Boolean;
var
  ExitCode: Integer;
  Params, Enabled, ErrorPath, Detail: String;
  DetailText: AnsiString;
begin
  Enabled := 'No';
  if not IsUninstaller then
    if WizardIsTaskSelected('service') then Enabled := 'Yes';
  ErrorPath := ExpandConstant('{tmp}\folderrelay-setup-error.txt');
  DeleteFile(ErrorPath);
  Params := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + HelperPath(Temporary) +
    '" -Mode ' + Mode + ' -ApplicationDirectory "' + ExpandConstant('{app}') +
    '" -DataDirectory "' + ExpandConstant('{commonappdata}\FolderRelay') +
    '" -EnableService ' + Enabled + ' -StateFile "' + ExpandConstant('{tmp}\folderrelay-service-state.json') +
    '" -ErrorFile "' + ErrorPath + '"';
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
  if Result then Result := ExitCode = 0;
  if not Result then begin
    Detail := 'Setup could not configure FolderRelay. Exit code: ' + IntToStr(ExitCode) + '.';
    if LoadStringFromFile(ErrorPath, DetailText) then Detail := String(DetailText);
    Error := Detail;
    Log(Detail);
  end;
end;

procedure InitializeWizard;
begin
  Prepared := False;
  Configured := False;
  if RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\FolderRelay') then
    WizardSelectTasks('service');
  WizardForm.TasksList.Hint := 'A newly installed service is registered but left stopped. Configure enabled profiles before starting it. Rerun Setup to change this option.';
  WizardForm.TasksList.ShowHint := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  ExtractTemporaryFile('Configure-Installation.ps1');
  Prepared := True;
  RunHelper('Prepare', True, Result);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Error: String;
begin
  if CurStep = ssPostInstall then begin
    if not RunHelper('Configure', False, Error) then RaiseException(Error);
    Configured := True;
    if WizardIsTaskSelected('service') then
      WizardForm.FinishedLabel.Caption := 'FolderRelay has been installed. The Windows service is available. A new service is left stopped until you configure an enabled location profile and choose Start service. Network shares may require a dedicated service account in Windows Services.';
  end;
end;

procedure DeinitializeSetup;
var
  Error: String;
begin
  if Prepared and (not Configured) then RunHelper('Recover', True, Error);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Error: String;
begin
  if CurUninstallStep = usUninstall then begin
    if not RunHelper('Uninstall', False, Error) then RaiseException(Error);
  end;
end;
