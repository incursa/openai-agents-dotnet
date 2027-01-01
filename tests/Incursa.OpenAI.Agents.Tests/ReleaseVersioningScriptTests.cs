using System.Diagnostics;

namespace Incursa.OpenAI.Agents.Tests;

/// <summary>Regression tests for the release versioning script.</summary>
public sealed class ReleaseVersioningScriptTests
{
    /// <summary>The legacy no-write switches select a preview even on a dirty tagged commit.</summary>
    /// <intent>Preserve existing previews without changing props, tags, the index or the working tree.</intent>
    /// <scenario>REPO-RELEASE-001</scenario>
    /// <behavior>When HEAD already has a release tag and tracked changes exist, the preview leaves them intact.</behavior>
    [Fact]
    public async Task InvokeReleaseVersioning_AllowsDirtyTreeOnTaggedHead_WhenTagCreationIsSkipped()
    {
        using TemporaryDirectory temp = new();
        await InitializeReleaseRepoAsync(temp.Path);

        string output = await InvokePowerShellAsync(
            temp.Path,
            """
            & ./scripts/release/Invoke-ReleaseVersioning.ps1 -Version 1.0.15 -NoCommit -NoTag -NoPush
            """);

        Assert.Contains("Prior release tag: v1.0.14", output, StringComparison.Ordinal);
        Assert.Contains("Target release version: 1.0.15", output, StringComparison.Ordinal);
        await AssertPreviewDidNotWriteAsync(temp.Path);
    }

    /// <summary>A hypothetical minor bump cannot weaken the qualification floor.</summary>
    /// <intent>Separate an explicit preview from the producer's version check.</intent>
    /// <scenario>REPO-RELEASE-002</scenario>
    /// <behavior>A minor override can be previewed and qualification still enforces the major increment.</behavior>
    [Fact]
    public async Task InvokeReleaseVersioning_HonorsExplicitMinorBump_WhenApiDiffLooksBreaking()
    {
        using TemporaryDirectory temp = new();
        await InitializeReleaseRepoAsync(temp.Path);

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "src", "Test.Library", "PublicAPI.Shipped.txt"),
            """
            #nullable enable
            namespace Test.Library
            {
                public sealed class Example
                {
                    public void DoWork() { }
                }
            }
            """);

        string output = await InvokePowerShellAsync(
            temp.Path,
            """
            & ./scripts/release/Invoke-ReleaseVersioning.ps1 -Bump Minor -NoCommit -NoTag -NoPush
            """);

        Assert.Contains("Required bump: Major", output, StringComparison.Ordinal);
        Assert.Contains("Preview bump override: Minor", output, StringComparison.Ordinal);
        Assert.Contains("Target release version: 1.1.0", output, StringComparison.Ordinal);
        string error = await InvokePowerShellAsync(temp.Path,
            "& ./scripts/release/validate-public-api-versioning.ps1 -Tag v1.1.0 -Bump Minor", expectFailure: true);
        Assert.Contains("2.0.0", error, StringComparison.Ordinal);
    }

    /// <summary>The release versioning script can preview the computed version without changing the repository.</summary>
    /// <intent>Support a safe check for what the next release would be before committing to any release action.</intent>
    /// <scenario>REPO-RELEASE-003</scenario>
    /// <behavior>When calculate-only mode is used, the script reports the computed bump and exits before validation or repo mutation.</behavior>
    [Fact]
    public async Task InvokeReleaseVersioning_CalculateOnlyReportsTargetVersion_WithoutMutatingFiles()
    {
        using TemporaryDirectory temp = new();
        await InitializeReleaseRepoAsync(temp.Path);

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "src", "Test.Library", "PublicAPI.Shipped.txt"),
            """
            #nullable enable
            namespace Test.Library
            {
                public sealed class Example
                {
                    public void DoWork() { }
                }
            }
            """);

        string output = await InvokePowerShellAsync(
            temp.Path,
            """
            & ./scripts/release/Invoke-ReleaseVersioning.ps1 -CalculateOnly
            """);

        Assert.Contains("Required bump: Major", output, StringComparison.Ordinal);
        Assert.Contains("Target release version: 2.0.0", output, StringComparison.Ordinal);
        Assert.Contains("Calculation only; no files will be modified or release actions performed.", output, StringComparison.Ordinal);
        Assert.Contains("<Version>1.0.14</Version>", await File.ReadAllTextAsync(Path.Combine(temp.Path, "Directory.Build.props")), StringComparison.Ordinal);
    }

    /// <summary>Pre-publication repository mutations are disabled.</summary>
    /// <intent>Keep commits, tags and pushes out of local version planning.</intent>
    /// <scenario>REPO-RELEASE-004</scenario>
    /// <behavior>An invocation that previously wrote to the repository fails before making changes.</behavior>
    [Theory]
    [InlineData("")]
    [InlineData("-Version 1.0.15 -NoCommit -NoPush")]
    [InlineData("-Bump Patch -NoCommit -NoTag")]
    public async Task ReleaseWritesAreDisabled(string options)
    {
        using TemporaryDirectory temp = new();
        await InitializeReleaseRepoAsync(temp.Path);
        string error = await InvokePowerShellAsync(temp.Path,
            $"& ./scripts/release/Invoke-ReleaseVersioning.ps1 {options}", expectFailure: true);
        Assert.Contains("-CalculateOnly", error, StringComparison.Ordinal);
        await AssertPreviewDidNotWriteAsync(temp.Path);
    }

    /// <summary>Stable versions use numeric ordering and the full API surface.</summary>
    /// <intent>Compare unshipped API additions with the latest reachable stable release.</intent>
    /// <scenario>REPO-RELEASE-005</scenario>
    /// <behavior>Patch and stale versions fail. A minor or larger release satisfies the API floor.</behavior>
    [Fact]
    public async Task UnshippedAdditionsRequireMinorRelease()
    {
        using TemporaryDirectory temp = new();
        await InitializeReleaseRepoAsync(temp.Path);
        await RunProcessAsync(temp.Path, "git", "tag v1.0.9");
        await RunProcessAsync(temp.Path, "git", "tag v2.0.0-preview");
        await RunProcessAsync(temp.Path, "git", "tag v03.0.0");
        await RunProcessAsync(temp.Path, "git", "commit --allow-empty -m other");
        await RunProcessAsync(temp.Path, "git", "tag v9.0.0");
        await RunProcessAsync(temp.Path, "git", "switch --detach v1.0.14");
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "src", "Test.Library", "PublicAPI.Unshipped.txt"),
            "#nullable enable\nTest.Library.Example.Added() -> void\n");
        string output = await InvokePowerShellAsync(temp.Path,
            "& ./scripts/release/Invoke-ReleaseVersioning.ps1 -CalculateOnly");
        Assert.Contains("Prior release tag: v1.0.14", output, StringComparison.Ordinal);
        Assert.Contains("Target release version: 1.1.0", output, StringComparison.Ordinal);
        foreach (string version in new[] { "1.0.13", "1.0.14", "1.0.15" })
        {
            string error = await InvokePowerShellAsync(temp.Path,
                $"& ./scripts/release/validate-public-api-versioning.ps1 -Tag v{version}", expectFailure: true);
            Assert.Contains("1.1.0", error, StringComparison.Ordinal);
        }

        await InvokePowerShellAsync(temp.Path, "& ./scripts/release/validate-public-api-versioning.ps1 -Tag v1.1.0");
        await InvokePowerShellAsync(temp.Path, "& ./scripts/release/validate-public-api-versioning.ps1 -Tag v2.0.0");
    }

    /// <summary>Publishing API baseline entries leaves the visible surface unchanged.</summary>
    /// <intent>Compare both API files at each revision, including explicit removals.</intent>
    /// <scenario>REPO-RELEASE-006</scenario>
    /// <behavior>Moving an entry is a patch and removing it is a breaking change.</behavior>
    [Fact]
    public async Task MovingApiEntriesDoesNotCountAsAChange()
    {
        using TemporaryDirectory temp = new();
        await InitializeReleaseRepoAsync(temp.Path);
        string directory = Path.Combine(temp.Path, "src", "Test.Library");
        string pending = Path.Combine(directory, "PublicAPI.Unshipped.txt");
        const string signature = "Test.Library.Example.Added() -> void";
        await File.WriteAllTextAsync(pending, signature + Environment.NewLine);
        await RunProcessAsync(temp.Path, "git", "add src");
        await RunProcessAsync(temp.Path, "git", "commit -m addition");
        await RunProcessAsync(temp.Path, "git", "tag v1.1.0");
        await File.AppendAllTextAsync(Path.Combine(directory, "PublicAPI.Shipped.txt"), Environment.NewLine + signature);
        await File.WriteAllTextAsync(pending, "#nullable enable\n");
        const string preview = "& ./scripts/release/Invoke-ReleaseVersioning.ps1 -CalculateOnly";
        Assert.Contains("Target release version: 1.1.1", await InvokePowerShellAsync(temp.Path, preview), StringComparison.Ordinal);
        await File.WriteAllTextAsync(pending, "*REMOVED*" + signature);
        Assert.Contains("Target release version: 2.0.0", await InvokePowerShellAsync(temp.Path, preview), StringComparison.Ordinal);
    }

    private static async Task AssertPreviewDidNotWriteAsync(string path)
    {
        string status = await InvokePowerShellAsync(path, "git diff --cached --exit-code; if ($LASTEXITCODE) { throw 'Staged changes' }; git status --porcelain; git tag --list; git rev-list --count HEAD");
        Assert.Equal(["M README.md", "v1.0.14", "1"], status.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static async Task InitializeReleaseRepoAsync(string path)
    {
        Directory.CreateDirectory(Path.Combine(path, "scripts", "release"));
        Directory.CreateDirectory(Path.Combine(path, "src", "Test.Library"));

        await File.WriteAllTextAsync(
            Path.Combine(path, "Directory.Build.props"),
            """
            <Project>
              <PropertyGroup>
                <Version>1.0.14</Version>
              </PropertyGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(
            Path.Combine(path, "src", "Test.Library", "Test.Library.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(
            Path.Combine(path, "src", "Test.Library", "PublicAPI.Shipped.txt"),
            """
            #nullable enable
            namespace Test.Library
            {
                public sealed class Example
                {
                    public Example() { }
                }
            }
            """);

        await File.WriteAllTextAsync(
            Path.Combine(path, "README.md"),
            "initial" + Environment.NewLine);

        string releaseScripts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "scripts", "release"));
        foreach (string script in new[] { "Invoke-ReleaseVersioning.ps1", "validate-public-api-versioning.ps1", "ReleasePolicy.ps1" })
        {
            File.Copy(Path.Combine(releaseScripts, script), Path.Combine(path, "scripts", "release", script));
        }

        await RunProcessAsync(path, "git", "init");
        await RunProcessAsync(path, "git", "config user.email \"chatkit-tests@example.com\"");
        await RunProcessAsync(path, "git", "config user.name \"ChatKit Tests\"");
        await RunProcessAsync(path, "git", "add -A");
        await RunProcessAsync(path, "git", "commit -m \"initial release\"");
        await RunProcessAsync(path, "git", "tag v1.0.14");

        await File.AppendAllTextAsync(Path.Combine(path, "README.md"), "dirty" + Environment.NewLine);
    }

    private static async Task<string> InvokePowerShellAsync(string workingDirectory, string script, bool expectFailure = false)
    {
        using TemporaryDirectory temp = new();
        string scriptPath = Path.Combine(temp.Path, "test.ps1");
        await File.WriteAllTextAsync(
            scriptPath,
            """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest
            """ + Environment.NewLine + script);

        ProcessStartInfo startInfo = new()
        {
            FileName = "pwsh",
            Arguments = $"-NoProfile -File \"{scriptPath}\"",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start pwsh.");

        string stdout = await process.StandardOutput.ReadToEndAsync();
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (expectFailure)
        {
            Assert.NotEqual(0, process.ExitCode);
            return stderr;
        }

        if (process.ExitCode != 0)
        {
            throw new Xunit.Sdk.XunitException($"pwsh exited with code {process.ExitCode}.{Environment.NewLine}STDOUT:{Environment.NewLine}{stdout}{Environment.NewLine}STDERR:{Environment.NewLine}{stderr}");
        }

        return stdout.Trim();
    }

    private static async Task RunProcessAsync(string workingDirectory, string fileName, string arguments)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start {fileName}.");

        string stdout = await process.StandardOutput.ReadToEndAsync();
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            throw new Xunit.Sdk.XunitException($"{fileName} {arguments} exited with code {process.ExitCode}.{Environment.NewLine}STDOUT:{Environment.NewLine}{stdout}{Environment.NewLine}STDERR:{Environment.NewLine}{stderr}");
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "chatkit-dotnet-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                ResetAttributes(Path);

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        Directory.Delete(Path, recursive: true);
                        return;
                    }
                    catch (UnauthorizedAccessException) when (attempt < 4)
                    {
                        global::System.Threading.Thread.Sleep(100);
                    }
                    catch (IOException) when (attempt < 4)
                    {
                        global::System.Threading.Thread.Sleep(100);
                    }
                }
            }
        }

        private static void ResetAttributes(string root)
        {
            foreach (string filePath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(filePath, FileAttributes.Normal);
            }
        }
    }
}
