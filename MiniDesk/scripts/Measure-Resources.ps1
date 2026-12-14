[CmdletBinding()]
param([Parameter(Mandatory)][int[]]$ProcessIds,[int]$DurationSeconds=60,[int]$IntervalSeconds=3,[string]$State='unspecified',[string]$Output)
$ErrorActionPreference='Stop'
if (!$Output) { $Output=Join-Path $PSScriptRoot '../artifacts/P4.1/performance.csv' }
if ($DurationSeconds -lt 6 -or $IntervalSeconds -lt 2 -or $IntervalSeconds -gt 5) { throw 'Duration >= 6 seconds, interval 2..5 seconds required.' }
$previous=@{}; $rows=@(); $clock=[Diagnostics.Stopwatch]::StartNew()
foreach ($processId in $ProcessIds) { $p=Get-Process -Id $processId; $previous[$processId]=@{ start=$p.StartTime.ToUniversalTime().Ticks; cpu=$p.TotalProcessorTime.TotalSeconds; elapsed=0.0 } }
while ($clock.Elapsed.TotalSeconds -lt $DurationSeconds) {
    Start-Sleep -Seconds $IntervalSeconds
    foreach ($processId in $ProcessIds) {
        $p=Get-Process -Id $processId -ErrorAction SilentlyContinue
        if (!$p) { continue }
        $old=$previous[$processId]; if ($p.StartTime.ToUniversalTime().Ticks -ne $old.start) { throw 'PID reuse detected. Stop this measurement.' }
        $elapsed=$clock.Elapsed.TotalSeconds; $cpu=$p.TotalProcessorTime.TotalSeconds
        $rows += [pscustomobject]@{utc=[DateTime]::UtcNow.ToString('o');state=$State;pid=$processId;cpuPercent=[Math]::Round(100*($cpu-$old.cpu)/($elapsed-$old.elapsed)/[Environment]::ProcessorCount,3);workingSetMiB=[Math]::Round($p.WorkingSet64/1MB,2);privateMiB=[Math]::Round($p.PrivateMemorySize64/1MB,2);handles=$p.HandleCount}
        $old.cpu=$cpu; $old.elapsed=$elapsed
    }
}
New-Item -ItemType Directory -Force -Path (Split-Path ([IO.Path]::GetFullPath($Output))) | Out-Null
$rows | Export-Csv -NoTypeInformation -Encoding UTF8 -LiteralPath $Output
$rows | Group-Object pid | ForEach-Object { $_.Group | Measure-Object cpuPercent,workingSetMiB,privateMiB,handles -Average -Maximum }
