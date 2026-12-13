# Validate the complete unsigned build before any consumer can restore from it.
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Commit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$Directory = (Resolve-Path -LiteralPath $Directory).Path
$core = 'Incursa.OpenAI.Agents'
$ids = @($core, "$core.Extensions", "$core.Storage.Azure", "$core.Storage.S3")
$repo = 'https://github.com/incursa/openai-agents-dotnet'
$iconHash = '285AFD328504CF349935AC7F2F42956DDE3C087E1736058356DF9B1D19D71B11'

function Get-MemberDigest($zip, [string]$name) {
    $stream = $zip.GetEntry($name).Open()
    try { (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
    finally { $stream.Dispose() }
}

$files = @(Get-ChildItem -LiteralPath $Directory -Force)
$expected = foreach ($id in $ids) { "$id.$Version.nupkg"; "$id.$Version.snupkg" }
if (!$files.Count -or (Compare-Object $expected $files.Name -CaseSensitive) -or
    ($files | Where-Object { $_.PSIsContainer -or $_.LinkType })) {
    throw 'Expected exactly the coordinated packages and their separate symbol archives.'
}

foreach ($id in $ids) {
    $path = Join-Path $Directory "$id.$Version.nupkg"
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $lib = "lib/net10.0/$id"
        $names = @($zip.Entries.FullName)
        $properties = @($names -cmatch '^package/services/metadata/core-properties/[a-f0-9]{32}\.psmdcp$')
        $expected = @('_rels/.rels', '[Content_Types].xml', "$id.nuspec", 'README.md', 'icon.png',
            "$lib.dll", "$lib.xml") + $properties
        if ($properties.Count -ne 1 -or (Compare-Object $expected $names -CaseSensitive) -or
            ($zip.Entries | Where-Object { !$_.Length -or $_.Length -gt 32MB })) {
            throw "Unexpected unsigned archive layout for $id."
        }

        $spec = [xml]::new()
        $stream = $zip.GetEntry("$id.nuspec").Open()
        try { $spec.Load($stream) } finally { $stream.Dispose() }
        foreach ($field in 'id', 'version', 'authors', 'repository', 'icon') {
            if (@($spec.package.metadata.$field).Count -ne 1) {
                throw "Expected one $field in $id."
            }
        }
        $metadata = $spec.package.metadata
        if ($metadata.id -cne $id -or $metadata.version -cne $Version -or $metadata.authors -cne 'Samuel McAravey' -or
            $metadata.repository.url -cne $repo -or $metadata.repository.commit -cne $Commit -or
            $metadata.icon -cne 'icon.png' -or (Get-MemberDigest $zip 'icon.png') -cne $iconHash) {
            throw "Unexpected package identity, provenance or artwork for $id."
        }
        $owned = @($metadata.dependencies.group.dependency | Where-Object { $_.id -like "$core*" })
        if (($id -ceq $core -and $owned.Count) -or ($id -cne $core -and
            ($owned.Count -ne 1 -or $owned[0].id -cne $core -or $owned[0].version -cne $Version))) {
            throw "Unexpected coordinated dependency for $id."
        }

        $output = "$root/src/$id/bin/Release/net10.0"
        $assembly = [Reflection.AssemblyName]::GetAssemblyName("$output/$id.dll")
        if ($assembly.Name -cne $id -or $assembly.Version.ToString() -cne "$Version.0") {
            throw "Release assembly name or version differs from $id $Version."
        }
        $dllHash = (Get-FileHash -LiteralPath "$output/$id.dll").Hash
        if ((Get-MemberDigest $zip "$lib.dll") -cne $dllHash) {
            throw "Packed $id.dll differs from the Release output."
        }
        if ((Get-MemberDigest $zip "$lib.xml") -cne (Get-FileHash -LiteralPath "$output/$id.xml").Hash) {
            throw "Packed $id.xml differs from the Release output."
        }
        Write-Host "$id $Version SHA256 $((Get-FileHash -LiteralPath $path).Hash) $lib.dll SHA256 $dllHash"
    } finally { $zip.Dispose() }
}
