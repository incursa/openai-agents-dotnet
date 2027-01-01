param(
    [string]$Tag = $env:GITHUB_REF_NAME,
    [ValidateSet('Major', 'Minor', 'Patch')]
    [string]$Bump,
    [string]$ProjectsRoot = 'src',
    [string]$FirstReleaseVersion = '1.0.12',
    [string]$SummaryPath = 'artifacts/release/api-versioning-summary.md'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/ReleasePolicy.ps1"

$repoRoot = (Resolve-Path "$PSScriptRoot/../..").Path
$Tag = $Tag.Trim() -creplace '^refs/tags/', ''
if ($Tag -cnotmatch '\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') {
    throw "Expected a stable three-part tag, received '$Tag'."
}

$releaseVersion = [version]$Tag.Substring(1)
$prior = Get-LatestReleaseTag -RepoRoot $repoRoot
$policy = Get-ReleasePolicy -RepoRoot $repoRoot -ProjectsRoot $ProjectsRoot -PriorTag $prior
$minimum = [version]$FirstReleaseVersion
if ($prior) {
    $floor = Get-NextReleaseVersion -BaseVersion $prior.Version -Bump $policy.Bump
    if ($floor -gt $minimum) { $minimum = $floor }
    if ($Bump) {
        $requested = Get-NextReleaseVersion -BaseVersion $prior.Version -Bump $Bump
        if ($requested -gt $minimum) { $minimum = $requested }
    }
}
if ($releaseVersion -lt $minimum) {
    throw "Release $releaseVersion must be at least $minimum. Required bump: $($policy.Bump)."
}

$summary = @(
    '# Public API versioning check'
    ''
    "Tag: $Tag"
    "Prior tag: $(if ($prior) { $prior.Name } else { 'none' })"
    "Required bump: $($policy.Bump)"
    "Minimum version: $minimum"
    ''
    $policy.Details | ForEach-Object { "- $_" }
)
$summary | Write-Host
$parent = Split-Path -Parent $SummaryPath
if ($parent) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
$summary | Set-Content -LiteralPath $SummaryPath -Encoding utf8
