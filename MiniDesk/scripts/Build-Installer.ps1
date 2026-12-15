[CmdletBinding()]
param([string]$Iscc=$env:ISCC, [string]$OutputRoot)
$ErrorActionPreference='Stop'
if (!$OutputRoot) { $OutputRoot=Join-Path $PSScriptRoot '../artifacts/current' }
if (!$Iscc) {
    $command=Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($command) { $Iscc=$command.Source }
    else {
        foreach ($candidate in @(
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'),
            (Join-Path $env:ProgramFiles 'Inno Setup 6/ISCC.exe'),
            (Join-Path $env:LOCALAPPDATA 'Programs/Inno Setup 6/ISCC.exe')
        )) {
            if (Test-Path -LiteralPath $candidate) { $Iscc=$candidate; break }
        }
    }
}
if (!$Iscc -or !(Test-Path -LiteralPath $Iscc)) { throw 'Inno Setup compiler unavailable. Supply -Iscc with an existing licensed ISCC.exe. This script does not install build tools.' }
$output=[IO.Path]::GetFullPath($OutputRoot)
$metadata=Get-Content -Raw -LiteralPath (Join-Path $output 'portable-build.json') | ConvertFrom-Json
if (!(Test-Path -LiteralPath (Join-Path $metadata.staging 'MiniDesk.App.exe'))) { throw 'Build the portable payload first.' }
[xml]$props=Get-Content (Join-Path $PSScriptRoot '../Directory.Build.props')
$appVersion=$props.Project.PropertyGroup.Version
$fileVersion=$props.Project.PropertyGroup.FileVersion
& $Iscc ("/DSourceDir="+$metadata.staging) ("/DReleaseDir="+(Join-Path $output 'release')) ("/DAppVersion="+$appVersion) ("/DFileVersion="+$fileVersion) (Join-Path $PSScriptRoot '../installer/MiniDesk.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
