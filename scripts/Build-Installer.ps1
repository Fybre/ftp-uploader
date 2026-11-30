[CmdletBinding()]
param(
    [ValidateSet('win-x64','win-arm64')][string]$Runtime = 'win-arm64',
    [string]$Version = '1.0.1',
    [string]$Dotnet = 'dotnet',
    [string]$Compiler,
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Version must contain three or four numeric components.' }
if (!$Compiler) {
    $candidates = @((Join-Path $projectRoot '.tools\inno\ISCC.exe'), "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe")
    $Compiler = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (!$Compiler -or !(Test-Path -LiteralPath $Compiler)) { throw 'Install Inno Setup 6.3 or later, or pass -Compiler with the ISCC.exe path.' }
$publishPath = Join-Path $projectRoot "artifacts\publish\$Runtime"
if (!$SkipPublish) {
    & $Dotnet publish (Join-Path $projectRoot 'src\FtpUploader\FtpUploader.csproj') -c Release -r $Runtime --self-contained true -p:UseSharedCompilation=false -o $publishPath
    if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
}
if (!(Test-Path -LiteralPath (Join-Path $publishPath 'ftp-uploader.exe'))) { throw 'Published application is missing.' }
foreach ($legacyFile in @('FolderRelay.exe','FolderRelay.dll','FolderRelay.deps.json','FolderRelay.runtimeconfig.json')) {
    $legacyPath = Join-Path $publishPath $legacyFile
    if (Test-Path -LiteralPath $legacyPath -PathType Leaf) { Remove-Item -LiteralPath $legacyPath }
}
foreach ($file in @('README.md','THIRD-PARTY-NOTICES.md')) { Copy-Item -LiteralPath (Join-Path $projectRoot $file) -Destination $publishPath -Force }
& $Compiler "/DRuntime=$Runtime" "/DAppVersion=$Version" "/DPublishDir=$publishPath" (Join-Path $projectRoot 'installer\ftp-uploader.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
Write-Output (Join-Path $projectRoot "artifacts\installers\ftp-uploader-Setup-$Version-$Runtime.exe")
