[CmdletBinding()]
param(
    [string]$Version,
    [ValidateSet('Major', 'Minor', 'Patch')]
    [string]$Bump,
    [Alias('DryRun')]
    [switch]$CalculateOnly,
    [string]$ProjectsRoot = 'src',
    [string]$PropsPath = 'Directory.Build.props',
    [string]$FirstReleaseVersion = '1.0.12',
    [switch]$NoCommit,
    [switch]$NoTag,
    [switch]$NoPush
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (!$CalculateOnly -and !($NoCommit -and $NoTag -and $NoPush)) {
    throw 'Local release writes are disabled. Use -CalculateOnly. The release workflow tags verified publications.'
}
if ($Bump -and $Version) { throw 'Choose either -Version or -Bump for a preview.' }
if ($Version -and $Version -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') {
    throw 'Expected a stable three-part version.'
}

. "$PSScriptRoot/ReleasePolicy.ps1"
$repoRoot = (Resolve-Path "$PSScriptRoot/../..").Path
$prior = Get-LatestReleaseTag -RepoRoot $repoRoot
$policy = Get-ReleasePolicy -RepoRoot $repoRoot -ProjectsRoot $ProjectsRoot -PriorTag $prior
$minimum = [version]$FirstReleaseVersion
if ($prior) {
    $baseVersion = $prior.Version
    $floor = Get-NextReleaseVersion -BaseVersion $baseVersion -Bump $policy.Bump
    if ($floor -gt $minimum) { $minimum = $floor }
}
else {
    $baseVersion = [version]([xml](Get-Content (Join-Path $repoRoot $PropsPath) -Raw)).Project.PropertyGroup.Version
}

$target = if ($Version) { [version]$Version }
    elseif ($Bump) { Get-NextReleaseVersion -BaseVersion $baseVersion -Bump $Bump }
    else { $minimum }

Write-Host "Prior release tag: $(if ($prior) { $prior.Name } else { 'none' })"
Write-Host "Required bump: $($policy.Bump)"
Write-Host "Minimum release version: $minimum"
if ($Bump) { Write-Host "Preview bump override: $Bump" }
Write-Host "Target release version: $target"
if ($target -lt $minimum) { Write-Warning 'This preview is below the qualification minimum.' }
Write-Host 'Calculation only; no files will be modified or release actions performed.'
