# Runs setup lifecycle checks using mocked service APIs; it never installs a service.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$helper = Join-Path $projectRoot 'installer\Configure-Installation.ps1'
$testRoot = Join-Path $projectRoot ('artifacts\installer-helper-tests-' + [Guid]::NewGuid().ToString('N'))
$appPath = Join-Path $testRoot 'application'
$dataPath = Join-Path $testRoot 'data'
New-Item -ItemType Directory -Path $appPath,$dataPath -Force | Out-Null
Set-Content -LiteralPath (Join-Path $dataPath 'configuration.json') -Value '{"test":"preserve"}'
$before = (Get-FileHash -LiteralPath (Join-Path $dataPath 'configuration.json')).Hash
$global:installerTestService = $null
$global:installerTestCommand = ''
$global:installerTestStarts = 0
$global:installerTestStops = 0
function Get-Service { [CmdletBinding()]param([string]$Name) if ($global:installerTestService -and $Name -eq $global:installerTestService.ServiceName) { return $global:installerTestService } return $null }
function Get-CimInstance { [CmdletBinding()]param([string]$ClassName,[string]$Filter) return [pscustomobject]@{PathName=$global:installerTestCommand;StartName='NT AUTHORITY\LocalService'} }
function Stop-Service { [CmdletBinding()]param([string]$Name) $global:installerTestStops++; $global:installerTestService.Status='Stopped' }
function Start-Service { [CmdletBinding()]param([string]$Name) $global:installerTestStarts++; $global:installerTestService.Status='Running' }
function Assert([bool]$Condition,[string]$Message) { if (!$Condition) { throw $Message } }
function Invoke-Helper([string]$Mode,[string]$StateName='state.json') {
    & $helper -Mode $Mode -ApplicationDirectory $appPath -DataDirectory $dataPath -StateFile (Join-Path $testRoot $StateName) -ErrorFile (Join-Path $testRoot 'error.txt') 2>$null
    return $LASTEXITCODE
}

Assert ((Invoke-Helper 'Prepare') -eq 0) 'Fresh standalone preparation failed.'
Assert ($global:installerTestStops -eq 0) 'Fresh preparation tried to stop a service.'
Assert ((Invoke-Helper 'Uninstall') -eq 0) 'Standalone uninstall preparation failed.'
Assert ((Get-FileHash -LiteralPath (Join-Path $dataPath 'configuration.json')).Hash -eq $before) 'Uninstall touched user configuration.'
Write-Output 'PASS fresh standalone setup and uninstall preserve user data'

$lock = [IO.File]::Open((Join-Path $dataPath 'engine.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try { Assert ((Invoke-Helper 'Prepare' 'locked.json') -ne 0) 'Active engine was not blocked.' }
finally { $lock.Dispose() }
Write-Output 'PASS active standalone engine blocks setup'

$global:installerTestService = [pscustomobject]@{Status='Running';ServiceName='ftp-uploader'}
$global:installerTestService | Add-Member ScriptMethod WaitForStatus { param($status,$timeout) if ($this.Status -ne $status) { throw 'Unexpected service state' } }
$global:installerTestService | Add-Member ScriptMethod Dispose { }
$global:installerTestCommand = '"' + (Join-Path $appPath 'ftp-uploader.exe') + '" --service --data "' + $dataPath + '"'
Assert ((Invoke-Helper 'Prepare' 'upgrade.json') -eq 0) 'Upgrade preparation failed.'
Assert ($global:installerTestStops -eq 1) 'Upgrade did not stop its service.'
Assert ((Invoke-Helper 'Prepare' 'upgrade.json') -eq 0) 'Repeated preparation failed.'
Assert ((Get-Content -LiteralPath (Join-Path $testRoot 'upgrade.json') -Raw | ConvertFrom-Json).WasRunning) 'Retry lost the original running state.'
Assert ((Invoke-Helper 'Recover' 'upgrade.json') -eq 0) 'Upgrade recovery failed.'
Assert ($global:installerTestStarts -eq 1) 'Canceled/failed upgrade did not restore the previous running state.'
Write-Output 'PASS upgrade stop, retry and canceled-setup recovery'

$global:installerTestCommand = '"' + (Join-Path $appPath 'FolderRelay.exe') + '" --service --data "' + $dataPath + '"'
$global:installerTestService.ServiceName = 'FolderRelay'
Assert ((Invoke-Helper 'Prepare' 'legacy-upgrade.json') -eq 0) 'The original executable name was rejected during upgrade.'
Assert ((Invoke-Helper 'Recover' 'legacy-upgrade.json') -eq 0) 'Legacy upgrade recovery failed.'
Write-Output 'PASS upgrade recognizes the original executable without changing the service account'

$global:installerTestCommand = '"' + (Join-Path $testRoot 'other\ftp-uploader.exe') + '" --service'
Assert ((Invoke-Helper 'Prepare' 'other.json') -ne 0) 'Setup accepted a service owned by another directory.'
Assert ($global:installerTestStops -eq 2) 'Setup stopped a service owned by another directory.'
$global:installerTestCommand = '"' + (Join-Path $appPath 'ftp-uploader.exe') + '" --service --data "' + (Join-Path $testRoot 'other-data') + '"'
Assert ((Invoke-Helper 'Prepare' 'other-data.json') -ne 0) 'Setup accepted an unexpected data directory.'
Write-Output 'PASS foreign installation and custom data directory are protected'
Write-Output 'PASS installer lifecycle checks (service APIs mocked; no system service changes)'
