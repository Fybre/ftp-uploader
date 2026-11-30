[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Prepare','Configure','Recover','Uninstall')][string]$Mode,
    [Parameter(Mandatory)][string]$ApplicationDirectory,
    [string]$DataDirectory = (Join-Path $env:ProgramData 'FolderRelay'),
    [ValidateSet('Yes','No')][string]$EnableService = 'No',
    [string]$StateFile,
    [string]$ErrorFile
)
$ErrorActionPreference = 'Stop'

function Get-OwnedService {
    $service = Get-Service -Name FolderRelay -ErrorAction SilentlyContinue
    if (!$service) { return $null }
    $details = Get-CimInstance Win32_Service -Filter "Name='FolderRelay'"
    if (!$details) { throw 'The existing FolderRelay service could not be inspected.' }
    $command = $details.PathName
    $executable = if ($command -match '^"([^"]+)"') { $Matches[1] } elseif ($command -match '^(\S+)') { $Matches[1] } else { '' }
    if (![string]::Equals([IO.Path]::GetFullPath($executable), $script:expectedExecutable, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'A FolderRelay service already belongs to another application directory. Select that installation directory or remove the old service first.'
    }
    if ($Mode -ne 'Uninstall' -and $command -match '--data\s+"([^"]+)"') {
        if (![string]::Equals([IO.Path]::GetFullPath($Matches[1]), $script:dataPath, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The existing service uses a different data directory. Keep that service installation and use the manual service setup script to migrate it.'
        }
    }
    return $service
}

function Stop-OwnedService($service) {
    if ($service -and $service.Status -ne 'Stopped') {
        Stop-Service -Name FolderRelay
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(120))
    }
}

function Remove-OwnedService($service) {
    if (!$service) { return }
    Stop-OwnedService $service
    & "$env:SystemRoot\System32\sc.exe" delete FolderRelay | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not unregister FolderRelay (exit $LASTEXITCODE)." }
    $service.Dispose()
}

function Assert-EngineStopped {
    if (!(Test-Path -LiteralPath $script:dataPath)) { return }
    $lockPath = Join-Path $script:dataPath 'engine.lock'
    try {
        $stream = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $stream.Dispose()
    } catch {
        throw 'The transfer engine is still using the data directory. Close FolderRelay and stop its standalone engine before continuing.'
    }
}

try {
    $script:applicationPath = [IO.Path]::GetFullPath($ApplicationDirectory)
    $script:dataPath = [IO.Path]::GetFullPath($DataDirectory)
    $script:expectedExecutable = Join-Path $script:applicationPath 'FolderRelay.exe'
    $service = Get-OwnedService
    switch ($Mode) {
        'Prepare' {
            if (!$StateFile) { throw 'Setup state file was not supplied.' }
            $wasRunning = [bool]($service -and $service.Status -eq 'Running')
            if (Test-Path -LiteralPath $StateFile) {
                $wasRunning = $wasRunning -or (Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json).WasRunning
            }
            @{ WasRunning = $wasRunning; HadService = [bool]$service } |
                ConvertTo-Json | Set-Content -LiteralPath $StateFile
            Stop-OwnedService $service
            Assert-EngineStopped
        }
        'Configure' {
            Assert-EngineStopped
            if (!(Test-Path -LiteralPath $script:expectedExecutable -PathType Leaf)) { throw 'Application files have not been installed.' }
            if ($EnableService -eq 'Yes') {
                if (!$service) {
                    & (Join-Path $script:applicationPath 'scripts\Install-Service.ps1') -ApplicationDirectory $script:applicationPath -DataDirectory $script:dataPath
                    $service = Get-OwnedService
                }
            } else {
                Remove-OwnedService $service
                $service = $null
            }
            New-Item -ItemType Directory -Path $script:dataPath -Force | Out-Null
            $acl = New-Object Security.AccessControl.DirectorySecurity
            $acl.SetAccessRuleProtection($true, $false)
            $identities = @([Security.Principal.SecurityIdentifier]'S-1-5-18', [Security.Principal.SecurityIdentifier]'S-1-5-32-544', [Security.Principal.WindowsIdentity]::GetCurrent().User)
            if ($service) {
                $account = (Get-CimInstance Win32_Service -Filter "Name='FolderRelay'").StartName
                $accountSid = switch ($account) {
                    'LocalSystem' { [Security.Principal.SecurityIdentifier]'S-1-5-18' }
                    'NT AUTHORITY\LocalService' { [Security.Principal.SecurityIdentifier]'S-1-5-19' }
                    'NT AUTHORITY\NetworkService' { [Security.Principal.SecurityIdentifier]'S-1-5-20' }
                    default { (New-Object Security.Principal.NTAccount($account)).Translate([Security.Principal.SecurityIdentifier]) }
                }
                $identities += $accountSid
            }
            foreach ($sid in $identities) {
                $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
            }
            Set-Acl -LiteralPath $script:dataPath -AclObject $acl
            if (![Diagnostics.EventLog]::SourceExists('FolderRelay')) { New-EventLog -LogName Application -Source FolderRelay }
            if ($service -and $StateFile -and (Test-Path -LiteralPath $StateFile)) {
                $previous = Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json
                if ($previous.WasRunning) { Start-Service FolderRelay; $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(45)) }
            }
        }
        'Recover' {
            if ($service -and $StateFile -and (Test-Path -LiteralPath $StateFile)) {
                $previous = Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json
                if ($previous.WasRunning -and $service.Status -eq 'Stopped') { Start-Service FolderRelay }
            }
        }
        'Uninstall' {
            Stop-OwnedService $service
            Assert-EngineStopped
            Remove-OwnedService $service
        }
    }
    if ($service) { $service.Dispose() }
    exit 0
} catch {
    if ($ErrorFile) { $_.Exception.Message | Set-Content -LiteralPath $ErrorFile }
    Write-Error $_.Exception.Message -ErrorAction Continue
    exit 1
}
