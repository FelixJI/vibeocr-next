[CmdletBinding()]
param(
    [string]$Filter,
    [Nullable[int]]$ExpectedPassed
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'tests/dotnet/VibeOCR.App.Tests/VibeOCR.App.Tests.csproj'
$results = Join-Path $root '.test-results/app'

if (Test-Path -LiteralPath $results) {
    Remove-Item -LiteralPath $results -Recurse -Force
}
New-Item -ItemType Directory -Path $results -Force | Out-Null

# .NET 10 dotnet test runs the Microsoft.Testing.Platform (MTP) experience
# (global.json "test" runner); hang protection and TRX reporting use the
# native MTP options without the legacy VSTest argument separator.
$arguments = @(
    'test',
    '--project', $project,
    '-c', 'Release',
    '--no-restore',
    '--results-directory', $results,
    '--hangdump', '--hangdump-timeout', '2m', '--hangdump-type', 'none',
    '--report-trx', '--report-trx-filename', 'app-tests.trx'
)
if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $arguments += @('--filter', $Filter)
}

dotnet @arguments
$testExitCode = $LASTEXITCODE
if ($testExitCode -ne 0) {
    # CI runners discard these local diagnostics when the testhost is stopped.
    Get-ChildItem -LiteralPath $results -Filter '*_hang.log' -File | ForEach-Object {
        Write-Host "App test hang diagnostics: $($_.Name)"
        Get-Content -LiteralPath $_.FullName -TotalCount 60
        Write-Host 'App test hang diagnostics (last 200 lines):'
        Get-Content -LiteralPath $_.FullName -Tail 200
    }
}

$trxPath = Join-Path $results 'app-tests.trx'
if (-not (Test-Path -LiteralPath $trxPath -PathType Leaf)) {
    throw 'App test run did not produce app-tests.trx'
}

[xml]$trx = Get-Content -LiteralPath $trxPath -Raw
$summary = $trx.TestRun.ResultSummary
$counters = $summary.Counters
if ($testExitCode -ne 0) {
    Write-Host "App test outcome=$($summary.outcome), total=$($counters.total), passed=$($counters.passed), failed=$($counters.failed), notExecuted=$($counters.notExecuted)"
    throw "App test command failed with exit code $testExitCode"
}
if ($summary.outcome -ne 'Completed') {
    throw "App test run outcome was $($summary.outcome), expected Completed"
}
if ([int]$counters.total -le 0 -or
    [int]$counters.passed -ne [int]$counters.total -or
    [int]$counters.failed -ne 0 -or
    [int]$counters.notExecuted -ne 0) {
    throw (
        'App test result is incomplete: ' +
        "total=$($counters.total), passed=$($counters.passed), " +
        "failed=$($counters.failed), notExecuted=$($counters.notExecuted); " +
        'expected a nonempty all-passed run'
    )
}

if ($PSBoundParameters.ContainsKey('ExpectedPassed') -and
    [int]$counters.total -ne $ExpectedPassed) {
    throw (
        'App test result count mismatch: ' +
        "total=$($counters.total); expected=$ExpectedPassed"
    )
}

# CI 不保留成功用例的 TRX。仅输出两次真实点击及实测缩放，避免公开完整的桌面诊断。
foreach ($result in $trx.TestRun.Results.UnitTestResult) {
    if ($result.testName -like '*.PinsSelectionCreatesEditableTextPin') {
        $clickPattern = 'pins\.selection-mouse-(?:more|pin) clicked=true, scale=\d+(?:[.,]\d+)?'
        foreach ($stage in [regex]::Matches([string]$result.Output.StdOut, $clickPattern)) {
            Write-Host $stage.Value
        }
    }
}
Write-Host "App test result verified: $($counters.passed)/$($counters.total) passed with Completed outcome."
