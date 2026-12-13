# Run from a Release build. Consume the archives without any project references.
param(
    [string]$Version,
    [string]$OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$root = (Resolve-Path "$PSScriptRoot/../..").Path
$repo = 'https://github.com/incursa/openai-agents-dotnet'
$ids = @('Incursa.OpenAI.Agents', 'Incursa.OpenAI.Agents.Extensions',
    'Incursa.OpenAI.Agents.Storage.Azure', 'Incursa.OpenAI.Agents.Storage.S3')
$commit = git -C $root rev-parse HEAD
if (!$Version) { $Version = ([xml](Get-Content "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.Version }
if ($Version -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') {
    throw 'Expected a stable three-part package version.'
}

function Read-PackageText($zip, [string]$name) {
    $reader = [IO.StreamReader]::new($zip.GetEntry($name).Open())
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

$temp = [IO.Directory]::CreateTempSubdirectory('agent-package-check-')
try {
    $feed = if ($OutputDirectory) {
        (New-Item -ItemType Directory -Path $OutputDirectory).FullName
    } else {
        Join-Path $temp.FullName 'packages'
    }
    foreach ($id in $ids) {
        dotnet pack "$root/src/$id/$id.csproj" -c Release --no-build -o $feed --include-symbols --include-source `
            -p:ContinuousIntegrationBuild=true "-p:Version=$Version" "-p:RepositoryCommit=$commit"
    }
    & "$PSScriptRoot/verify-package-inputs.ps1" -Directory $feed -Version $Version -Commit $commit

    # A fresh cache and source mapping prevent released packages masking broken local ones.
    @"
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$([Security.SecurityElement]::Escape($feed))" />
    <add key="nuget" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Incursa.OpenAI.Agents*" /></packageSource>
    <packageSource key="nuget"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content "$temp/NuGet.Config"

    $packages = @(Get-ChildItem $feed -Filter '*.nupkg')
    if ($packages.Count -ne $ids.Count) { throw 'Unexpected package count.' }
    foreach ($package in $packages) {
        $zip = [IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            $spec = $zip.Entries | Where-Object FullName -like '*.nuspec'
            $metadata = ([xml](Read-PackageText $zip $spec.FullName)).package.metadata
            $id = $metadata.id
            if ($id -cnotin $ids -or $metadata.projectUrl -cne $repo -or $metadata.repository.url -cne $repo -or
                $metadata.license.InnerText -cne 'MIT' -or $metadata.readme -cne 'README.md' -or
                $metadata.icon -cne 'icon.png') { throw "Unexpected NuGet metadata for $id." }

            $readme = Read-PackageText $zip $metadata.readme
            if ($readme -cnotmatch "(?m)^dotnet add package $([regex]::Escape($id))\r?$") {
                throw "Missing install command for $id."
            }
            foreach ($link in [regex]::Matches($readme, '\]\(([^)]+)\)')) {
                $url = $link.Groups[1].Value
                if (!$url.StartsWith('https://')) { throw "Expected an HTTPS link for $url." }
                $prefix = "$repo/blob/main/"
                if ($url.StartsWith($prefix) -and !(Test-Path -LiteralPath (Join-Path $root $url.Substring($prefix.Length)))) {
                    throw "Missing link target $url."
                }
            }
            $example = [regex]::Match($readme, '(?ms)^```csharp\r?\n(.+?)^```')
            if (!$example.Success) { throw "Missing C# example for $id." }
        } finally { $zip.Dispose() }

        $symbols = [IO.Compression.ZipFile]::OpenRead([IO.Path]::ChangeExtension($package.FullName, '.snupkg'))
        try {
            if (!$symbols.GetEntry("lib/net10.0/$id.pdb")) { throw "Missing symbols for $id." }
        } finally { $symbols.Dispose() }

        $project = New-Item -ItemType Directory -Path "$temp/$id"
        $example.Groups[1].Value | Set-Content "$project/Program.cs"
        @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="$id" Version="[$($metadata.version)]" />
  </ItemGroup>
</Project>
"@ | Set-Content "$project/Consumer.csproj"
        dotnet restore "$project/Consumer.csproj" --configfile "$temp/NuGet.Config" --packages "$temp/cache"
        dotnet build "$project/Consumer.csproj" -c Release --no-restore
        # Storage examples need provisioned cloud resources. Compile those without issuing requests.
        if ($id -notlike '*.Storage.*') {
            $expected = if ($id -like '*.Extensions') { 'InMemoryAgentSessionStore' } else { 'Hello' }
            $actual = dotnet "$project/bin/Release/net10.0/Consumer.dll"
            if (($actual -join "`n") -cne $expected) { throw "Unexpected output for $id." }
        }
        Write-Host "Verified $id $($metadata.version) and its packaged example."
    }
} finally {
    $temp.Delete($true)
}
