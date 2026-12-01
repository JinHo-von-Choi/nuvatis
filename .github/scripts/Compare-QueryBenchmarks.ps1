param(
    [Parameter(Mandatory)][string] $Current,
    [string] $Baseline
)

$ErrorActionPreference = 'Stop'
function Test-CacheHits($queryReport) {
    $cachedPaths = @($queryReport.Measurements | Where-Object CacheEnabled)
    return ($cachedPaths.Count -gt 0) -and
        (@($cachedPaths | Where-Object { $_.CacheHits -ne $queryReport.Iterations }).Count -eq 0)
}

$report = Get-Content -LiteralPath $Current -Raw | ConvertFrom-Json
if ($report.Schema -ne 2 -or !$report.ResultsEqual -or $report.Iterations -lt 1 -or !(Test-CacheHits $report)) {
    throw 'The current report lacks validated query results or measured cache hits.'
}

if (!$Baseline -or !(Test-Path -LiteralPath $Baseline -PathType Leaf)) {
    Write-Output 'No previous query report is available as a baseline.'
    return
}

$previous = Get-Content -LiteralPath $Baseline -Raw | ConvertFrom-Json
$previousEnvironment = $previous.Environment | ConvertTo-Json -Depth 4 -Compress
$currentEnvironment = $report.Environment | ConvertTo-Json -Depth 4 -Compress
$previousDataset = $previous.Dataset | ConvertTo-Json -Depth 4 -Compress
$currentDataset = $report.Dataset | ConvertTo-Json -Depth 4 -Compress
if ($previous.Schema -ne $report.Schema -or !$previous.ResultsEqual -or !(Test-CacheHits $previous) -or
    $previousEnvironment -ne $currentEnvironment -or $previousDataset -ne $currentDataset -or
    $previous.Iterations -ne $report.Iterations) {
    Write-Output 'The baseline does not match the current results, environment, dataset, or iteration count.'
    return
}

$matched = 0
foreach ($measurement in $report.Measurements) {
    $matches = @($previous.Measurements | Where-Object {
        $_.Workload -eq $measurement.Workload -and $_.Path -eq $measurement.Path -and
        $_.CacheEnabled -eq $measurement.CacheEnabled
    })
    if ($matches.Count -ne 1) { continue }

    $base = $matches[0]
    $p50Delta = $measurement.P50Milliseconds - $base.P50Milliseconds
    $p95Delta = $measurement.P95Milliseconds - $base.P95Milliseconds
    $byteDelta = $measurement.MedianBytes - $base.MedianBytes
    Write-Output ('{0} / {1}: p50 {2:+0.000;-0.000;0.000} ms, p95 {3:+0.000;-0.000;0.000} ms, allocation {4:+0;-0;0} B' -f
        $measurement.Workload, $measurement.Path, $p50Delta, $p95Delta, $byteDelta)
    $matched++
}
if ($matched -eq 0) { Write-Output 'The reports have no matching measurement paths.' }
