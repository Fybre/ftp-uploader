#ifndef Runtime
  #define Runtime "win-arm64"
#endif
#ifndef AppVersion
  #define AppVersion "1.0.2"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\" + Runtime
#endif

[Setup]
AppId={{76D2CF11-20E3-4732-B6B7-D3E27D2EE4DB}
AppName=FTP Uploader
AppVersion={#AppVersion}
SetupIconFile=..\src\FtpUploader\Assets\app-icon.ico
AppPublisher=ftp-uploader
DefaultDirName={autopf}\FTP Uploader
DefaultGroupName=FTP Uploader
UsePreviousGroup=no
DisableProgramGroupPage=yes
OutputDir=..\artifacts\installers
OutputBaseFilename=ftp-uploader-Setup-{#AppVersion}-{#Runtime}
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
UninstallDisplayIcon={app}\ftp-uploader.exe
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
VersionInfoDescription=FTP Uploader installer
VersionInfoVersion={#AppVersion}

[Tasks]
Name: "service"; Description: "Install FTP Uploader as a Windows service (run without signing in)"; GroupDescription: "Background operation:"; Flags: unchecked
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,scripts\*,FolderRelay.*"
Source: "..\scripts\Install-Service.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "..\scripts\Uninstall-Service.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "Configure-Installation.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{group}\FTP Uploader"; Filename: "{app}\ftp-uploader.exe"; Parameters: "--manage --data ""{code:GetDataDirectory}"""; WorkingDir: "{app}"
Name: "{group}\Setup guide"; Filename: "{app}\README.md"
Name: "{autodesktop}\FTP Uploader"; Filename: "{app}\ftp-uploader.exe"; Parameters: "--manage --data ""{code:GetDataDirectory}"""; WorkingDir: "{app}"; Tasks: desktopicon

[InstallDelete]
Type: files; Name: "{app}\FolderRelay.exe"
Type: files; Name: "{app}\FolderRelay.dll"
Type: files; Name: "{app}\FolderRelay.deps.json"
Type: files; Name: "{app}\FolderRelay.runtimeconfig.json"
Type: files; Name: "{commonprograms}\FolderRelay\FolderRelay.lnk"
Type: files; Name: "{commonprograms}\FolderRelay\Setup guide.lnk"
Type: dirifempty; Name: "{commonprograms}\FolderRelay"
Type: files; Name: "{autodesktop}\FolderRelay.lnk"

[Run]
Filename: "{app}\ftp-uploader.exe"; Parameters: "--manage --data ""{code:GetDataDirectory}"""; Description: "Open FTP Uploader configuration"; Flags: nowait postinstall skipifsilent runascurrentuser

[Code]
var
  Prepared, Configured: Boolean;

function GetDataDirectory(Param: String): String;
var
  Legacy: String;
begin
  Legacy := ExpandConstant('{commonappdata}\FolderRelay');
  if FileExists(Legacy + '\configuration.json') or FileExists(Legacy + '\state.db') then Result := Legacy
  else Result := ExpandConstant('{commonappdata}\ftp-uploader');
end;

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
  ErrorPath := ExpandConstant('{tmp}\ftp-uploader-setup-error.txt');
  DeleteFile(ErrorPath);
  Params := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + HelperPath(Temporary) +
    '" -Mode ' + Mode + ' -ApplicationDirectory "' + ExpandConstant('{app}') +
    '" -DataDirectory "' + GetDataDirectory('') +
    '" -EnableService ' + Enabled + ' -StateFile "' + ExpandConstant('{tmp}\ftp-uploader-service-state.json') +
    '" -ErrorFile "' + ErrorPath + '"';
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
  if Result then Result := ExitCode = 0;
  if not Result then begin
    Detail := 'Setup could not configure FTP Uploader. Exit code: ' + IntToStr(ExitCode) + '.';
    if LoadStringFromFile(ErrorPath, DetailText) then Detail := String(DetailText);
    Error := Detail;
    Log(Detail);
  end;
end;

procedure InitializeWizard;
begin
  Prepared := False;
  Configured := False;
  if RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\ftp-uploader') or
     RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\FolderRelay') then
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
      WizardForm.FinishedLabel.Caption := 'FTP Uploader has been installed. The Windows service is available. A new service is left stopped until you configure an enabled location profile and choose Start service. Network shares may require a dedicated service account in Windows Services.';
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
