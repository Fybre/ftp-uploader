[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64',
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$publishPath = Join-Path $projectRoot "artifacts\publish\$Runtime"
& $Dotnet publish (Join-Path $projectRoot 'src\FtpUploader\FtpUploader.csproj') -c Release -r $Runtime --self-contained true -p:UseSharedCompilation=false -o $publishPath
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
foreach ($legacyFile in @('FolderRelay.exe','FolderRelay.dll','FolderRelay.deps.json','FolderRelay.runtimeconfig.json')) {
    $legacyPath = Join-Path $publishPath $legacyFile
    if (Test-Path -LiteralPath $legacyPath -PathType Leaf) { Remove-Item -LiteralPath $legacyPath }
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $publishPath
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD-PARTY-NOTICES.md') -Destination $publishPath
$scriptPath = Join-Path $publishPath 'scripts'
New-Item -ItemType Directory -Path $scriptPath -Force | Out-Null
foreach ($scriptName in @('Install-Service.ps1', 'Uninstall-Service.ps1')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $scriptName) -Destination $scriptPath -Force
}
$archive = Join-Path $projectRoot "artifacts\ftp-uploader-$Runtime.zip"
Compress-Archive -Path (Join-Path $publishPath '*') -DestinationPath $archive -Force
Write-Output "Published: $publishPath"
Write-Output "Package: $archive"
