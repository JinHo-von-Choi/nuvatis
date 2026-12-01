param(
    [Parameter(Mandatory)][string] $Path,
    [Parameter(Mandatory)][string] $Framework,
    [Parameter(Mandatory)][string] $Assembly,
    [ValidateRange(1, [int]::MaxValue)][int] $MinimumPassed = 1
)

$ErrorActionPreference = 'Stop'

if (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
    throw "Missing test results at $Path."
}

[xml] $report = Get-Content -LiteralPath $Path -Raw
$counters = $report.SelectSingleNode("/*[local-name()='TestRun']/*[local-name()='ResultSummary']/*[local-name()='Counters']")
if ($null -eq $counters -or !$counters.HasAttribute('passed') -or !$counters.HasAttribute('failed')) {
    throw "Test counters are missing from $Path."
}

$passed = [int] $counters.GetAttribute('passed')
$failed = [int] $counters.GetAttribute('failed')
if ($failed -ne 0 -or $passed -lt $MinimumPassed) {
    throw "$Path has $passed passed and $failed failed tests. Expected at least $MinimumPassed passed and zero failed."
}

$methods = $report.SelectNodes("/*[local-name()='TestRun']/*[local-name()='TestDefinitions']/*[local-name()='UnitTest']/*[local-name()='TestMethod']")
$frameworkPattern = '[\\/]' + [regex]::Escape($Framework) + '[\\/]'
$assemblyPattern = '[\\/]' + [regex]::Escape("$Assembly.dll") + '$'
if ($methods.Count -eq 0) {
    throw "No test definitions were found in $Path."
}
foreach ($method in $methods) {
    $source = $method.GetAttribute('codeBase')
    if ($source -notmatch $frameworkPattern -or $source -notmatch $assemblyPattern) {
        throw "$Path contains tests outside $Framework / $Assembly."
    }
}

Write-Output "$Path passed with $passed tests on $Framework."
