#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ApplicationDirectory,
    [string]$DataDirectory,
    [PSCredential]$ServiceCredential
)
$ErrorActionPreference = 'Stop'
if (!$DataDirectory) {
    $legacyData = Join-Path $env:ProgramData 'FolderRelay'
    $DataDirectory = if ((Test-Path -LiteralPath (Join-Path $legacyData 'configuration.json')) -or (Test-Path -LiteralPath (Join-Path $legacyData 'state.db'))) { $legacyData } else { Join-Path $env:ProgramData 'ftp-uploader' }
}
$applicationPath = (Resolve-Path -LiteralPath $ApplicationDirectory).Path
$dataPath = [IO.Path]::GetFullPath($DataDirectory)
$executablePath = Join-Path $applicationPath 'ftp-uploader.exe'
if (!(Test-Path -LiteralPath $executablePath -PathType Leaf) -or !(Test-Path -LiteralPath (Join-Path $applicationPath 'WinSCP.exe'))) {
    throw 'Select a published application directory containing ftp-uploader.exe and WinSCP.exe.'
}
if ($executablePath.Contains('"') -or $dataPath.Contains('"')) { throw 'Paths cannot contain quotes.' }
if ((Get-Service -Name ftp-uploader -ErrorAction SilentlyContinue) -or (Get-Service -Name FolderRelay -ErrorAction SilentlyContinue)) { throw 'FTP Uploader is already installed. Use the installer to upgrade the service. Data is preserved.' }
New-Item -ItemType Directory -Path $dataPath -Force | Out-Null
$serviceAccount = if ($ServiceCredential) { $ServiceCredential.UserName } else { 'NT AUTHORITY\LocalService' }
$accountSid = (New-Object Security.Principal.NTAccount($serviceAccount)).Translate([Security.Principal.SecurityIdentifier])
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
foreach ($sid in @([Security.Principal.SecurityIdentifier]'S-1-5-18', [Security.Principal.SecurityIdentifier]'S-1-5-32-544', $accountSid)) {
    $rule = New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
}
Set-Acl -LiteralPath $dataPath -AclObject $acl
if (![Diagnostics.EventLog]::SourceExists('FTP Uploader')) { New-EventLog -LogName Application -Source 'FTP Uploader' }
$parameters = @{
    Name = 'ftp-uploader'; DisplayName = 'FTP Uploader file transfers'; StartupType = 'Automatic'
    BinaryPathName = ('"{0}" --service --data "{1}"' -f $executablePath, $dataPath)
    Description = 'Monitors local and remote folders for FTP, FTPS and SFTP transfers.'
}
if ($ServiceCredential) { $parameters.Credential = $ServiceCredential }
else { $parameters.Credential = New-Object PSCredential('NT AUTHORITY\LocalService', (New-Object Security.SecureString)) }
New-Service @parameters | Out-Null
& sc.exe failure ftp-uploader reset= 86400 actions= restart/60000/restart/120000/restart/300000
if ($LASTEXITCODE -ne 0) { throw 'Service installed, but recovery settings could not be configured.' }
& sc.exe failureflag ftp-uploader 1
if ($LASTEXITCODE -ne 0) { throw 'Service installed, but failure handling could not be configured.' }
Write-Output "Service installed, not started. Account: $serviceAccount"
Write-Output "Grant this account read/modify rights to its local folders and UNC shares as needed, plus read/execute rights to $applicationPath. Configure the data directory in the GUI, then start the service."
Write-Output "Configuration GUI: & '$executablePath' --data '$dataPath'"
