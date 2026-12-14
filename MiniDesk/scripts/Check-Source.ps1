$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$source=Get-ChildItem -LiteralPath (Join-Path $root 'src') -Recurse -File | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]'
if ($source | Where-Object Extension -in '.pfx','.key','.pem') { throw 'Private key/certificate payload in source tree' }
foreach ($file in $source | Where-Object Extension -eq '.xaml') {
    try { [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath $file.FullName) | Out-Null }
    catch { throw ('Invalid XAML XML: '+$file.Name) }
}
foreach ($file in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.ps1') {
    $parseErrors=$null; $tokens=$null
    [Management.Automation.Language.Parser]::ParseFile($file.FullName,[ref]$tokens,[ref]$parseErrors) | Out-Null
    if ($parseErrors.Count) { throw ($file.Name+': '+($parseErrors.Message -join '; ')) }
}
Write-Output 'Source checks passed (XML, PowerShell syntax, private key file exclusion). Not a complete security audit.'
