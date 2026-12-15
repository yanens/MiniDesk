[CmdletBinding()]
param([string]$OutputRoot)
$ErrorActionPreference='Stop'
if(!$OutputRoot){$OutputRoot=Join-Path $PSScriptRoot '../artifacts/current'}
$release=Join-Path ([IO.Path]::GetFullPath($OutputRoot)) 'release'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipPath=Join-Path $release 'MiniDesk-Portable-win-x64.zip'
$sbom=Get-Content -LiteralPath (Join-Path $release 'MiniDesk-SBOM.cdx.json') -Raw | ConvertFrom-Json
$archive=[IO.Compression.ZipFile]::OpenRead($zipPath)
$verified=0
try {
 $entries=@{}
 foreach($entry in $archive.Entries){$key=$entry.FullName.Replace('\','/');if($entries.ContainsKey($key)){throw "Duplicate ZIP entry: $key"};$entries[$key]=$entry}
 foreach($file in $sbom.components | Where-Object type -eq 'file'){
  $key=$file.name.Replace('\','/');$entry=$entries[$key];if(!$entry){throw "Missing ZIP entry: $key"}
  $stream=$entry.Open();$sha=[Security.Cryptography.SHA256]::Create()
  try{$actual=([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-','').ToLowerInvariant()}finally{$stream.Dispose();$sha.Dispose()}
  if($actual -ne $file.hashes[0].content){throw "Hash mismatch: $key"};$verified++
 }
 if($entries.Keys -match 'MiniDesk\.(Agent|Contracts)|xunit|testhost|\.pdb$|(^|/)(settings|profiles)\.json$'){throw 'Forbidden payload in ZIP'}
 if(!$entries.ContainsKey('assets/icons/minidesk.ico')){throw 'Brand ICO missing'}
}finally{$archive.Dispose()}
foreach($line in Get-Content -LiteralPath (Join-Path $release 'SHA256SUMS.txt')){
 if($line -match '^([a-fA-F0-9]{64})  (.+)$'){
  $expected=$Matches[1];$name=$Matches[2]
  if($name -ne [IO.Path]::GetFileName($name)){throw 'Invalid checksum filename'}
  if((Get-FileHash -LiteralPath (Join-Path $release $name) -Algorithm SHA256).Hash -ne $expected){throw "Release checksum mismatch: $name"}
 }
}
$result=[ordered]@{version=$sbom.metadata.component.version;verifiedZipFileHashes=$verified;zipBytes=(Get-Item -LiteralPath $zipPath).Length;zipSHA256=(Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash;forbiddenPayloadCount=0;verifiedUtc=[DateTime]::UtcNow.ToString('o')}
$result | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputRoot 'artifact-verification.json') -Encoding UTF8
$result | ConvertTo-Json
