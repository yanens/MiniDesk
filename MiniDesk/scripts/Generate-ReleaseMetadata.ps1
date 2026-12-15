[CmdletBinding()]
param([string]$OutputRoot)
$ErrorActionPreference='Stop'
if (!$OutputRoot) { $OutputRoot=Join-Path $PSScriptRoot '../artifacts/current' }
[xml]$props=Get-Content (Join-Path $PSScriptRoot '../Directory.Build.props')
$appVersion=$props.Project.PropertyGroup.Version
$output=[IO.Path]::GetFullPath($OutputRoot)
$build=Get-Content -Raw -LiteralPath (Join-Path $output 'portable-build.json') | ConvertFrom-Json
$release=Join-Path $output 'release'
$files=Get-ChildItem -LiteralPath $build.staging -Recurse -File | Sort-Object FullName
$components=@()
foreach ($file in $files) {
    $relative=$file.FullName.Substring($build.staging.Length+1).Replace('\','/')
    $components+=@{ type='file'; name=$relative; 'bom-ref'="file:$relative"; hashes=@(@{alg='SHA-256';content=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}) }
}
$deps=Get-Content -Raw -LiteralPath (Join-Path $build.staging 'MiniDesk.App.deps.json') | ConvertFrom-Json
foreach ($library in $deps.libraries.PSObject.Properties) {
    $parts=$library.Name -split '/',2
    $components+=@{ type='library'; name=$parts[0]; version=$parts[1]; 'bom-ref'="library:$($library.Name)"; properties=@(@{name='minidesk:dependency-type';value=$library.Value.type}) }
}
$sbom=[ordered]@{ bomFormat='CycloneDX';specVersion='1.6';serialNumber=('urn:uuid:'+ [Guid]::NewGuid());version=1;metadata=@{timestamp=[DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ');component=@{type='application';name='MiniDesk';version=$appVersion}};components=$components }
$sbom | ConvertTo-Json -Depth 15 | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $release 'MiniDesk-SBOM.cdx.json')
[ordered]@{version=$appVersion;runtime='win-x64';selfContained=$true;authenticode='unsigned';sourceCommit=$env:GITHUB_SHA;sourceLicense='owner decision pending';createdUtc=[DateTime]::UtcNow.ToString('o')} | ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $release 'release-manifest.json')
$hashes=Get-ChildItem -LiteralPath $release -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object Name | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()+'  '+$_.Name }
$hashes | Set-Content -Encoding ASCII -LiteralPath (Join-Path $release 'SHA256SUMS.txt')
Write-Output "Release metadata: $release"
