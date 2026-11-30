#Requires -RunAsAdministrator
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$service = Get-Service -Name ftp-uploader -ErrorAction SilentlyContinue
if (!$service) { $service = Get-Service -Name FolderRelay -ErrorAction SilentlyContinue }
if ($service) {
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $service.ServiceName
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(120))
    }
    & sc.exe delete $service.ServiceName
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the service.' }
}
Write-Output 'Service removed. Application files, configuration, history, logs, and the Event Log source are preserved.'
