# FTP Uploader

A Windows desktop application and service for continuous FTP, explicit/implicit FTPS, and SFTP transfers. Built with .NET 10 LTS, WPF, WinSCP, and SQLite.

Open **User guide** in the application, choose **User guide (F1)**, or press **F1** for offline setup instructions and troubleshooting. Search the guide or choose one of its topics. The application, taskbar, shortcuts and installer use the bundled folder-and-transfer-arrow icon.

[Download the Windows installer](https://github.com/Fybre/ftp-uploader/releases/latest)

## Screenshots

These screenshots show the application with demonstration profiles and simulated transfer/log records. Server addresses use reserved example domains; no real credentials or customer files are shown.

### Location profiles

Configure upload and download profiles, local and remote folders, filters, and file-handling policies.

![FTP Uploader location profiles with a demonstration invoice upload](docs/screenshots/profiles.jpg)

<details>
<summary>More screenshots: connections, transfer history, activity log, and user guide</summary>

### Server connections

Reuse server connections across profiles, with FTP, FTPS, and SFTP support.

![FTP Uploader SFTP connection settings using an example server](docs/screenshots/connections.jpg)

### Transfer history

Review transfer outcomes and search records by profile, source, destination, status, or error.

![FTP Uploader transfer history with simulated upload and download records](docs/screenshots/transfer-history.jpg)

### Activity log

Follow queued files, completed transfers, archive operations, duplicate detection, and retry messages in a structured grid.

![FTP Uploader activity log showing simulated file processing](docs/screenshots/activity-log.jpg)

### Built-in user guide

Press F1 for searchable, offline setup instructions and troubleshooting.

![FTP Uploader built-in user guide with quick-start instructions](docs/screenshots/user-guide.jpg)

</details>

## Run

### Installer

Run `ftp-uploader-Setup-1.0.2-win-arm64.exe` on Windows ARM64 or the `win-x64` installer on Windows x64. Setup installs the application and bundled runtime, adds a Start-menu shortcut, and optionally creates a desktop shortcut. Select **Install FTP Uploader as a Windows service** when background operation without signing in is needed. Leave it unchecked for standalone use. Rerun Setup later to add or remove service registration; an existing service is selected by default.

The installed shortcut opens the configuration manager with administrator privileges when needed and uses `%ProgramData%\ftp-uploader`, preserving the configuration and history used by the portable test build on this machine. Setup does not import profiles from other custom data directories. A newly registered service uses LocalService and is left stopped: configure an enabled profile, then choose **Start service**. For network shares, configure a suitable dedicated account using Windows Services or the supplied service-installation script and grant it share and NTFS access.

Updates stop the existing service before replacing files, preserve its account, and restart it if it was previously running and remains selected. Close standalone sessions before upgrading. Setup rejects a service belonging to a different application directory or using an unexpected data directory. Uninstall unregisters the service and removes installed program files; configuration, transfer history, logs, archives, and transferred files are retained.

### Portable / development build

Use the self-contained published folder for your Windows architecture. Keep all files together, including `WinSCP.exe`. No separate .NET installation is required for published packages.

```powershell
# Normal standalone use: choose a private, writable data directory.
.\ftp-uploader.exe --data "$env:LOCALAPPDATA\ftp-uploader"

# Optional headless standalone process (stop with process/service controls).
.\ftp-uploader.exe --run --data "$env:LOCALAPPDATA\ftp-uploader"
```

With no `--data`, new installations use `%ProgramData%\ftp-uploader`. If the original `%ProgramData%\FolderRelay` directory contains configuration or history, the app and installer continue using it in place. This preserves existing profiles, encrypted passwords, and transfer records without moving or deleting them. Explicit `--data` paths are always honored. Use a separate `--data` folder for standalone evaluation.

The application display name is **FTP Uploader**, its executable is `ftp-uploader.exe`, and new services use the identifier `ftp-uploader`. Existing services with the original identifier `FolderRelay` are recognized for compatibility and receive the display name **FTP Uploader file transfers**. Upgrading rebinds an existing service to the renamed executable while retaining its account and permissions. The installer identity is unchanged so Windows recognizes the update.

1. Open **Server connections**, add a connection, and enter protocol, host, port, username, and password. Blank password retains an existing saved password.
2. For SFTP, click **Test connection** to retrieve the server's SHA-256 SSH host-key fingerprint. Review the prompt and choose **Yes** to accept or **No** to cancel. A changed key displays both the previous and presented fingerprints with a warning. Verify the fingerprint with the server administrator, then **Save configuration** to remember acceptance. Starting from the GUI and testing folder access also perform this check. The unattended engine only uses saved keys and never accepts a new or changed key automatically. FTPS validates certificates normally; optionally pin a verified certificate fingerprint for private certificates.
3. Open **Location profiles**, add profiles, and choose each profile's connection, direction, local and remote folders, filters, readiness, collision, and source cleanup policies. **Browse…** beside local folders opens the Windows folder picker (including UNC shares). Remote **Browse…** connects to the selected server: double-click folders to navigate, use **Up** or enter a path and **Go**, then **Select folder**. The archive picker browses locally for uploads and remotely for downloads. Use **New folder…** to create a subfolder in the currently open remote directory; the new folder is selected automatically. Paths can also be entered manually.
4. Save, test access, and choose **Run standalone** or **Start service**. Closing the GUI stops a standalone engine it started. A separate Windows service continues without the GUI.

Connections can be shared by several profiles. Enabled profiles must use separate local folder trees. Local paths may be absolute drive paths or UNC shares; mapped drives should not be used for services. Remote paths use absolute POSIX paths such as `/incoming`.

## Windows service

Publish first and place the entire published directory in a permanent location accessible to the service account. Run these commands in an elevated PowerShell:

```powershell
.\scripts\Install-Service.ps1 -ApplicationDirectory 'C:\Apps\FTP Uploader'
# Configure before starting:
& 'C:\Apps\FTP Uploader\ftp-uploader.exe' --manage
Start-Service ftp-uploader

# Optional dedicated account for UNC shares:
# .\scripts\Install-Service.ps1 -ApplicationDirectory 'C:\Apps\FTP Uploader' -ServiceCredential (Get-Credential)

# Remove the service without deleting application data:
.\scripts\Uninstall-Service.ps1
```

Installation registers the Application Event Log source and service recovery settings, and restricts data-directory access to Administrators, SYSTEM, and the service account. The default account is LocalService. For authenticated network shares, use a dedicated Windows/domain account with service-logon rights and appropriate share and NTFS permissions. Ensure read/execute access to the application and read/modify access to transfer/archive folders. GUI folder tests run as the interactive user; they do not impersonate the service account. Start/stop service buttons require sufficient Windows permissions.

Installation is an explicit administrator action; building or running tests does not install a service or change Event Log registration.

## Transfer behavior

- Local creation/change/rename notifications trigger scans. Startup and periodic polling catch existing files, missed events, share interruptions, and notification overflow. Watchers are recreated after scan failures. Polling may run sooner than the configured interval to complete stability checks.
- Downloads poll the remote folder. Both directions wait for unchanged size and modification time across the stability interval. Uploads optionally require exclusive read access. Flag mode requires a sibling file named `<filename><suffix>`; default suffix is `.ready`. The flag is removed after destructive source cleanup, and retained when the source is left in place.
- Filename includes and excludes are semicolon-separated wildcard patterns applied to the basename, case-insensitively. Default is `*`. Subfolders may be preserved or flattened. Temporary transfer files and flag files are excluded automatically. Local reparse points and remote symbolic links are skipped.
- Each profile processes one transfer at a time; independent profiles run concurrently. Files are staged on disk, so large files do not need to fit in memory. Allow disk space for staging plus destination and archive temporary files.
- A durable SQLite journal tracks Pending → Transferring → Transferred → Cleaning → Complete. Repeated discovery is deduplicated. Changed pending sources are superseded. Restart recovery reconciles completed destination content using SHA-256 before repeating a transfer.
- SHA-256 is calculated for every payload. Remote checksums are used when supported. Otherwise uploads are verified by successful protocol completion and remote size; destructive cleanup additionally reads back and hashes the destination. Downloads are hashed locally and checked against a discovered remote hash when available.
- Download history avoids processing unchanged remote files. Remote path/size/time are the fallback identity when server hashing is unsupported. Enable **Strict download content checks** to redownload and hash during discovery when needed to detect content changes with unchanged size/time. This uses additional bandwidth. Equal content previously completed at the same remote source path is skipped.
- Destination policies are overwrite, skip, rename, or error. Skip always retains the source. Rename adds a stable job identifier before the extension. Files from different subfolders that flatten to the same name follow the same policy.
- Transfers use temporary filenames and then rename to final names. On FTP/FTPS, overwrite removes an existing destination only after the replacement temporary file has been verified; the remove/rename interval is not atomic. Remote servers do not generally offer portable atomic “create if absent”, so an unrelated external writer can still race a remote collision check. Give profiles ownership of their destination filenames.
- Leave/archive/delete applies to the source side. Archive filenames preserve relative paths and add a job identifier. Local archive copies are verified before source removal, including across volumes. Remote archive requires server-side rename support between the source and archive folders.
- Cleanup failure is retried independently of transfer. A changed source or missing/mismatched destination blocks cleanup rather than deleting unverified content. Producer cooperation or flag files remains the strongest guarantee against concurrent source replacement.
- Retry delays double from the configured initial delay to a one-hour maximum. The failure threshold writes an Application Event Log error; recovery writes an information event. JSON activity logs rotate daily and are retained for 30 days. The GUI shows searchable recent transfer history (up to 500 rows). Email is deferred.

## Configuration, credentials, and recovery

The data directory contains `configuration.json`, `state.db`, `logs`, `staging`, and `engine.lock`. Passwords use Windows DPAPI machine protection so both GUI and service can access them on the same machine. Data-directory ACLs are essential: a Windows user who can read a machine-protected secret can potentially decrypt it. New directories are restricted to the creator, SYSTEM, and Administrators. Installation sets the service account's access explicitly. Do not place the data directory inside a monitored folder. Back up configuration and state together with the engine stopped; encrypted passwords cannot simply be moved to another machine.

One engine may use a data directory at a time. Stop the engine before saving configuration. Profiles with unfinished work cannot change transfer locations or cleanup/collision policies until work finishes or is explicitly abandoned. Disabling/enabling, profile names, polling/retry settings, and passwords or verified fingerprints can still be updated while stopped. **Abandon pending** retains sources and leaves existing destination and temporary files untouched; that source revision stays ignored. Changed files can be discovered again. Do not manually edit configuration while unfinished jobs exist. **Retry pending** clears retry delays for unfinished work.

Temporary files left by abandoned work are deliberately retained for operator review. History and staging require periodic disk-capacity monitoring; history retention and email alerts are future work. A source reappearing with the same tracked identity is treated as already handled. For a deliberate full replay, use a new profile identity and review collision/source policies first.

## Activity log

The Activity log tab displays JSON log records as a sortable grid with Time, Level, Profile, and Message columns. It loads the latest log file on startup and refresh, shows up to 1,000 recent records, and appends live activity from a standalone engine started in that window. JSON log files remain available on disk. Malformed records appear as warning rows rather than stopping the log viewer.

When an upload scan encounters a matching completed transfer record, it logs **Already uploaded; unchanged file skipped** once for that file revision per engine run. Repeated filesystem events and polls do not repeat the message. Restarting the engine reports the file once again, confirming that it was checked during the new run. Queued, failed, or collision-skipped files are not described as already uploaded.

## Upload a profile's files again

Stop the engine, select an upload profile under **Location profiles**, and choose **Clear upload records…**. Confirm to remove all database transfer records for that profile, including pending retries and unfinished cleanup. Other profiles, configuration, activity logs, local files, and remote files are retained. The operation is blocked while an engine uses the data directory.

Start the engine again to rediscover matching, ready files still in the source folder. Set the collision policy to **Overwrite** or **Rename** if destination files already exist; **Skip** and **Error** retain their usual behavior. Source files previously archived or deleted must be restored to the monitored folder (with any required flag files) before they can upload again. Clearing history does not restore source files or finish forgotten cleanup.

## Build and verify

Requires Windows and the .NET 10 SDK. `global.json` allows current .NET 10 SDK feature bands.

```powershell
dotnet restore ftp-uploader.sln
dotnet build ftp-uploader.sln -c Release --no-restore
dotnet run --project tests/FtpUploader.Tests -c Release --no-restore
.\scripts\Publish.ps1 -Runtime win-x64
.\scripts\Publish.ps1 -Runtime win-arm64
# Install Inno Setup 6.3+ or pass -Compiler with the ISCC.exe path:
.\scripts\Build-Installer.ps1 -Runtime win-arm64
.\scripts\Build-Installer.ps1 -Runtime win-x64
# Safe setup lifecycle checks use mocked service APIs:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\Test-InstallerHelper.ps1
```

For this workspace, a local SDK is available at `.\.dotnet\dotnet.exe`; pass `-Dotnet .\.dotnet\dotnet.exe` to Publish.ps1 if the system SDK is older. Set `DOTNET_CLI_HOME` and `NUGET_PACKAGES` to writable directories when building in a sandbox.

The editable icon master is `src/FtpUploader/Assets/AppIcon.xaml`. To regenerate its PNG preview and nine-size Windows ICO, run `powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File scripts/Build-AppIcon.ps1`. This uses built-in Windows WPF rendering and has no external graphics dependencies. The generated assets are committed, so normal application builds do not need to regenerate them.

The executable test harness verifies transfer policies, binary 101 MB payloads, cleanup recovery, crash reconciliation, source protection, deduplication, filtering, path validation, password protection, configuration locking, and continuous discovery. It exits nonzero on failure.

Optional real-protocol integration tests use loopback-only test servers:

```powershell
python -m pip install -r tests/protocol-requirements.txt
# First terminal (temporary test data only):
python tests/protocol_servers.py artifacts/protocol-tests
# Second terminal:
dotnet run --project tests/FtpUploader.Tests -- --protocols artifacts/protocol-tests
# Stop the temporary servers:
Set-Content artifacts/protocol-tests/stop stop
```

The live tests cover SFTP, FTP, explicit FTPS, and implicit FTPS, including upload, overwrite, binary download, archive, and filenames containing brackets. Test servers use generated host keys/certificates and local test-only credentials. Remove a stale `stop` file or use a fresh directory before restarting the harness.

Windows service installation and access to real UNC shares require verification under the intended deployment account. See `THIRD-PARTY-NOTICES.md` before redistributing a bundle containing WinSCP.
