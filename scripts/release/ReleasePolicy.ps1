# Both qualification and local previews use the API surface at the latest reachable stable release.
function Get-LatestReleaseTag {
    param([string]$RepoRoot)

    $shallow = git -C $RepoRoot rev-parse --is-shallow-repository
    if ($LASTEXITCODE -or $shallow -ne 'false') { throw 'Fetch full history and release tags before comparing versions.' }
    $tags = git -C $RepoRoot tag --list 'v*' --merged HEAD
    if ($LASTEXITCODE) { throw 'Could not read merged release tags.' }
    $versions = foreach ($tag in $tags) {
        if ($tag -cmatch '\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') {
            [pscustomobject]@{ Name = $tag; Version = [version]$tag.Substring(1) }
        }
    }
    $versions | Sort-Object Version | Select-Object -Last 1
}

function Get-ReleaseApi {
    param([string]$RepoRoot, [string]$Directory, [string]$Tag, [string[]]$TrackedPaths)

    $api = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in 'PublicAPI.Shipped.txt', 'PublicAPI.Unshipped.txt') {
        $path = "$Directory/$file"
        if ($Tag) {
            if ($path -cnotin $TrackedPaths) { continue }
            $lines = git -C $RepoRoot show "${Tag}:$path"
            if ($LASTEXITCODE) { throw "Could not read $path at $Tag." }
        }
        else {
            $local = Join-Path $RepoRoot $path
            if (-not (Test-Path -LiteralPath $local)) { continue }
            $lines = Get-Content -LiteralPath $local -Encoding utf8
        }

        foreach ($entry in $lines) {
            $line = $entry.Trim()
            if (!$line -or $line.StartsWith('#')) { continue }
            if ($line.StartsWith('*REMOVED*')) {
                [void]$api.Remove($line.Substring('*REMOVED*'.Length).Trim())
            }
            else {
                [void]$api.Add($line)
            }
        }
    }
    return ,$api
}

function Get-ReleasePolicy {
    param([string]$RepoRoot, [string]$ProjectsRoot, $PriorTag)

    $projects = Get-ChildItem -LiteralPath (Join-Path $RepoRoot $ProjectsRoot) -Recurse -Filter '*.csproj' -File |
        Where-Object { $_.FullName -notmatch '[\\/](samples|tests)[\\/]' }
    if (!$projects) { throw "No projects found under $ProjectsRoot." }

    $directories = foreach ($project in $projects) {
        if (-not (Test-Path -LiteralPath (Join-Path $project.DirectoryName 'PublicAPI.Shipped.txt'))) {
            throw "Missing shipped API baseline for $($project.Name)."
        }
        [IO.Path]::GetRelativePath($RepoRoot, $project.DirectoryName).Replace('\', '/')
    }
    $priorPaths = @()
    $priorDirectories = @()
    if ($PriorTag) {
        $priorPaths = @(git -C $RepoRoot ls-tree --name-only -r $PriorTag.Name -- $ProjectsRoot)
        if ($LASTEXITCODE) { throw "Could not read the source tree at $($PriorTag.Name)." }
        $priorDirectories = @($priorPaths -cmatch '/PublicAPI\.Shipped\.txt$' -creplace '/PublicAPI\.Shipped\.txt$', '')
        if (!$priorDirectories.Count) { throw "No API baseline at $($PriorTag.Name)." }
    }

    $required = 'Patch'
    $details = foreach ($directory in (@($directories) + $priorDirectories | Sort-Object -Unique -CaseSensitive)) {
        if ($directory -cnotin $directories) {
            $delta = 'Breaking'
        }
        elseif (!$PriorTag) {
            $delta = 'InitialRelease'
        }
        elseif ($directory -cnotin $priorDirectories) {
            $delta = 'Additive'
        }
        else {
            $prior = Get-ReleaseApi -RepoRoot $RepoRoot -Directory $directory -Tag $PriorTag.Name -TrackedPaths $priorPaths
            $current = Get-ReleaseApi -RepoRoot $RepoRoot -Directory $directory
            $delta = if (!$prior.IsSubsetOf($current)) { 'Breaking' }
                elseif ($current.Count -gt $prior.Count) { 'Additive' }
                else { 'NoChange' }
        }
        if ($delta -eq 'Breaking') { $required = 'Major' }
        if ($delta -eq 'Additive' -and $required -ne 'Major') { $required = 'Minor' }
        "$directory => $delta"
    }

    [pscustomobject]@{ Bump = $required; Details = @($details) }
}

function Get-NextReleaseVersion {
    param([version]$BaseVersion, [string]$Bump)
    switch ($Bump) {
        'Major' { [version]::new($BaseVersion.Major + 1, 0, 0) }
        'Minor' { [version]::new($BaseVersion.Major, $BaseVersion.Minor + 1, 0) }
        'Patch' { [version]::new($BaseVersion.Major, $BaseVersion.Minor, $BaseVersion.Build + 1) }
        default { throw "Unexpected version bump '$Bump'." }
    }
}
