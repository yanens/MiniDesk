[CmdletBinding()]
param([string]$OutputRoot)
$ErrorActionPreference = 'Stop'
if (!$OutputRoot) { $OutputRoot=Join-Path $PSScriptRoot '../artifacts/current' }
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$output = [IO.Path]::GetFullPath($OutputRoot)
$stage = Join-Path $output ('staging-' + [Guid]::NewGuid().ToString('N'))
$release = Join-Path $output 'release'
New-Item -ItemType Directory -Force -Path $stage,$release | Out-Null
foreach ($project in @('MiniDesk.App')) {
    & dotnet publish (Join-Path $projectRoot "src/$project/$project.csproj") -c Release -r win-x64 --self-contained true -o $stage -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $project" }
}
foreach ($name in @('README.md','CHANGELOG.md','THIRD-PARTY-NOTICES.md')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot $name) -Destination $stage
}
$brandAssets=Join-Path $stage 'assets/icons'
New-Item -ItemType Directory -Force -Path $brandAssets | Out-Null
Copy-Item -Path (Join-Path $projectRoot 'assets/icons/*') -Destination $brandAssets
$documentation=Join-Path $stage 'docs'
New-Item -ItemType Directory -Force -Path $documentation | Out-Null
Get-ChildItem -LiteralPath (Join-Path $projectRoot 'docs') -Filter '*.md' -File -ErrorAction SilentlyContinue | Copy-Item -Destination $documentation
$assets=Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'src/MiniDesk.App/obj/project.assets.json') | ConvertFrom-Json
$licenses=Join-Path $stage 'licenses'
New-Item -ItemType Directory -Force -Path $licenses | Out-Null
$runtime=Get-Content -Raw -LiteralPath (Join-Path $stage 'MiniDesk.App.runtimeconfig.json') | ConvertFrom-Json
foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
    $library=[pscustomobject]@{Name=($framework.name+'.Runtime.win-x64/'+$framework.version);Value=@{path=($framework.name+'.Runtime.win-x64/'+$framework.version).ToLowerInvariant()}}
    $found=$false
    foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
        $package=Join-Path $folder $library.Value.path
        if (Test-Path -LiteralPath $package) {
            $destination=Join-Path $licenses ($library.Name.Replace('/','-'))
            New-Item -ItemType Directory -Force -Path $destination | Out-Null
            Get-ChildItem -LiteralPath $package -File | Where-Object Name -match 'LICENSE|THIRD.PARTY.NOTICES' | Copy-Item -Destination $destination
            $found=$true; break
        }
    }
    if (!$found) { throw ('Runtime license package not found: '+$library.Name) }
}
if ((Get-ChildItem -LiteralPath $licenses -Recurse -File).Count -lt 3) { throw 'Runtime license notices incomplete.' }
foreach ($file in @('MiniDesk.App.exe','coreclr.dll','hostfxr.dll','PresentationFramework.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $stage $file))) { throw "Missing required payload: $file" }
}
$appHost=[Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Join-Path $stage 'MiniDesk.App.exe')))
if (!$appHost.Contains('PerMonitorV2') -or !$appHost.Contains('asInvoker')) { throw 'Expected DPI/asInvoker application manifest is missing from apphost.' }
foreach ($name in @('MiniDesk.App')) {
    $runtime = Get-Content -Raw -LiteralPath (Join-Path $stage "$name.runtimeconfig.json") | ConvertFrom-Json
    if (!$runtime.runtimeOptions.includedFrameworks) { throw "$name is not self-contained" }
}
$forbidden = Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object { $_.Extension -in '.pdb','.pfx','.key','.pem' -or $_.Name -match 'MiniDesk\.Agent|MiniDesk\.Contracts|\.Tests?\.|testhost|xunit|^profiles\.json$|^settings\.json$' }
if ($forbidden) { throw ('Forbidden payload: ' + ($forbidden.Name -join ', ')) }
$zip = Join-Path $release 'MiniDesk-Portable-win-x64.zip'
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force -CompressionLevel Optimal
[ordered]@{ staging=$stage; zip=$zip; createdUtc=[DateTime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $output 'portable-build.json')
Write-Output "Portable: $zip"
Write-Output "Installer source: $stage"
