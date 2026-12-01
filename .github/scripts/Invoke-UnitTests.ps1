param(
    [Parameter(Mandatory)][string] $Framework,
    [switch] $Coverage
)

$ErrorActionPreference = 'Stop'
$suites = @(
    @{ name = 'NuVatis.Generators.Tests'; minimum = 165 }
    @{ name = 'NuVatis.Tests'; minimum = 415; filter = 'Category!=E2E&Category!=Testcontainers' }
    @{ name = 'NuVatis.QueryBuilder.Tests'; minimum = 72; filter = 'Category!=Integration' }
)
if ($Framework -eq 'net8.0') {
    $suites += @{ name = 'NuVatis.QueryBuilder.Tools.Tests'; minimum = 14 }
}

foreach ($suite in $suites) {
    $directory = "./TestResults/$Framework/$($suite.name)"
    $options = @('--logger', 'trx;LogFileName=results.trx', '--results-directory', $directory)
    if ($suite.filter) { $options += @('--filter', $suite.filter) }
    if ($Coverage) { $options += @('--collect', 'XPlat Code Coverage') }

    dotnet test "tests/$($suite.name)/" -c Release --no-build -f $Framework @options
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & "$PSScriptRoot/Test-Trx.ps1" -Path "$directory/results.trx" -Framework $Framework -Assembly $suite.name -MinimumPassed $suite.minimum
}
