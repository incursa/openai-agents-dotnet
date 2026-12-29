param(
    [string]$Configuration = "Release",
    [string]$ResultsDirectory = "artifacts/test-results/advisory",
    [string]$CoverageDirectory = "artifacts/coverage/advisory",
    [switch]$NoRestore,
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "QualityLane.Common.ps1")

Assert-DotNetAvailable

$repoRoot = Get-QualityRepoRoot
$resultsPath = Resolve-RepoPath -RepoRoot $repoRoot -Path $ResultsDirectory
$coveragePath = Resolve-RepoPath -RepoRoot $repoRoot -Path $CoverageDirectory
$mutationSummaryPath = Join-Path $repoRoot "artifacts\quality\library-mutation-summary.md"
$fuzzSummaryPath = Join-Path $repoRoot "artifacts\quality\fuzz-corpus-summary.md"

Remove-Item -Path $mutationSummaryPath, $fuzzSummaryPath -Force -ErrorAction SilentlyContinue

& (Join-Path $repoRoot "scripts/quality/run-advisory-quality-tests.ps1") -Configuration $Configuration -ResultsDirectory $resultsPath -CoverageDirectory $coveragePath -NoRestore:$NoRestore -NoBuild:$NoBuild
if ($LASTEXITCODE -ne 0) {
    throw "Advisory quality test lane failed with exit code $LASTEXITCODE."
}

Write-Host "Running mutation evidence..." -ForegroundColor Cyan
& (Join-Path $repoRoot "scripts/quality/run-library-mutation.ps1") -FailOnThreshold
if (Test-Path $mutationSummaryPath) {
    Append-GitHubStepSummary -SummaryPath $mutationSummaryPath
}
if ($LASTEXITCODE -ne 0) {
    throw "Library mutation lane failed with exit code $LASTEXITCODE."
}

Write-Host "Running fuzz corpus evidence..." -ForegroundColor Cyan
& (Join-Path $repoRoot "scripts/quality/run-fuzz-corpus.ps1") -NoRestore -NoBuild
if (Test-Path $fuzzSummaryPath) {
    Append-GitHubStepSummary -SummaryPath $fuzzSummaryPath
}
if ($LASTEXITCODE -ne 0) {
    throw "Fuzz corpus lane failed with exit code $LASTEXITCODE."
}

Write-Host "Quality evidence workflow completed." -ForegroundColor Green
