using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

public sealed class LauncherBaselineScriptTests
{
    [Fact]
    public void LockedPackage_ValidatesAndExtractsExactLauncher()
    {
        string repositoryRoot = FindRepositoryRoot();
        using var fixture = new Fixture(repositoryRoot);

        ProcessResult result = fixture.RunValidation();

        Assert.True(result.ExitCode == 0, $"{result.Output}\n{result.Error}");
        Assert.Equal(fixture.LauncherBytes, File.ReadAllBytes(fixture.ExtractedLauncherPath));
    }

    [Fact]
    public void TamperedPackage_IsRejectedWithoutPublishingLauncher()
    {
        string repositoryRoot = FindRepositoryRoot();
        using var fixture = new Fixture(repositoryRoot);
        File.AppendAllText(fixture.PackagePath, "tampered", Encoding.UTF8);

        ProcessResult result = fixture.RunValidation();

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(fixture.ExtractedLauncherPath));
    }

    [Fact]
    public void LogicalFingerprint_IncludesRuntimeUpdateUrlAndTrackedInputs()
    {
        string repositoryRoot = FindRepositoryRoot();
        string commonScript = Path.Combine(repositoryRoot, "tools", "LauncherBaseline.Common.ps1");
        string command = $$"""
            $ErrorActionPreference = 'Stop'
            . '{{EscapePowerShell(commonScript)}}'
            $one = Get-LauncherLogicalFingerprint -RepositoryRoot '{{EscapePowerShell(repositoryRoot)}}' -Runtime 'win-x64' -UpdateCheckUrl 'https://example.test/one'
            $same = Get-LauncherLogicalFingerprint -RepositoryRoot '{{EscapePowerShell(repositoryRoot)}}' -Runtime 'win-x64' -UpdateCheckUrl 'https://example.test/one'
            $otherUrl = Get-LauncherLogicalFingerprint -RepositoryRoot '{{EscapePowerShell(repositoryRoot)}}' -Runtime 'win-x64' -UpdateCheckUrl 'https://example.test/two'
            $otherRuntime = Get-LauncherLogicalFingerprint -RepositoryRoot '{{EscapePowerShell(repositoryRoot)}}' -Runtime 'win-arm64' -UpdateCheckUrl 'https://example.test/one'
            $files = @(Get-LauncherFingerprintFiles)
            # UpdateCore 里每个 .cs 都算启动器逻辑输入：漏一个就可能拿旧基线发新启动器。
            $updateCoreFiles = @(Get-ChildItem -LiteralPath (Join-Path '{{EscapePowerShell(repositoryRoot)}}' 'src\ExpressPackingMonitoring.UpdateCore') -Filter '*.cs' -File |
                ForEach-Object { "ExpressPackingMonitoring.UpdateCore\$($_.Name)" })
            $missing = @($updateCoreFiles | Where-Object { $files -notcontains $_ })
            if ($one -ne $same -or $one -eq $otherUrl -or $one -eq $otherRuntime -or
                $files -notcontains 'Tools\Install-LauncherPatch.cmd' -or
                $files -notcontains 'Tools\Apply-LauncherPatch.ps1' -or
                $files -notcontains 'Branding\Brand.props' -or
                $files -contains 'Branding\profiles\software-template\Brand.props' -or
                $files -notcontains 'ExpressPackingMonitoring.UpdateCore\UpdateMetadataClient.cs' -or
                $files -notcontains 'ExpressPackingMonitoring.UpdateCore\PackageDownloadRoutePolicy.cs' -or
                $missing.Count -gt 0) {
                Write-Error "启动器指纹缺少：$($missing -join ', ')"
                exit 1
            }
            """;

        ProcessResult result = RunPowerShell(command, repositoryRoot);

        Assert.True(result.ExitCode == 0, $"{result.Output}\n{result.Error}");
    }

    [Fact]
    public void LauncherBaselinePublish_UsesProjectIsolatedArtifactsLayout()
    {
        string repositoryRoot = FindRepositoryRoot();
        string script = File.ReadAllText(
            Path.Combine(repositoryRoot, "tools", "Publish-LauncherBaseline.ps1"),
            Encoding.UTF8);

        Assert.Contains("--artifacts-path $buildArtifacts", script, StringComparison.Ordinal);
        Assert.Contains("-o $publishDir", script, StringComparison.Ordinal);
        Assert.Contains("[int]$RequiredAppProtocol = 0", script, StringComparison.Ordinal);
        Assert.Contains("required_app_protocol = $RequiredAppProtocol", script, StringComparison.Ordinal);
        Assert.DoesNotContain("BaseIntermediateOutputPath", script, StringComparison.Ordinal);
    }

    [Fact]
    public void LauncherComponentTag_PointsAtTheCurrentScopedBaseline()
    {
        string repositoryRoot = FindRepositoryRoot();
        string manifestPath = Path.Combine(repositoryRoot, "tools", "launcher-baseline.json");
        string manifest = File.ReadAllText(manifestPath, Encoding.UTF8);
        var baseline = JsonDocument.Parse(manifest).RootElement;
        string tag = baseline.GetProperty("tag").GetString()!;
        Assert.Equal(1, baseline.GetProperty("schema_version").GetInt32());
        Assert.Equal("0.0.111", baseline.GetProperty("version").GetString());
        Assert.Equal("launcher-v0.0.111", tag);
        Assert.Equal("v0.0.111", baseline.GetProperty("release_tag").GetString());
        string sourceFingerprint = baseline.GetProperty("source_fingerprint").GetString()!;
        string packageSha256 = baseline.GetProperty("package").GetProperty("sha256").GetString()!;
        Assert.DoesNotContain(
            baseline.GetProperty("fingerprint_files").EnumerateArray().Select(item => item.GetString()),
            path => path?.Contains("Branding/profiles/", StringComparison.OrdinalIgnoreCase) == true);

        string command = $$"""
            $ErrorActionPreference = 'Stop'
            $manifest = git -C '{{EscapePowerShell(repositoryRoot)}}' show '{{EscapePowerShell(tag)}}:tools/launcher-baseline.json' | ConvertFrom-Json
            if ($manifest.source_fingerprint -ne '{{EscapePowerShell(sourceFingerprint)}}' -or
                $manifest.package.sha256 -ne '{{EscapePowerShell(packageSha256)}}' -or
                @($manifest.fingerprint_files | Where-Object {
                    $_ -like 'Branding/profiles/*'
                }).Count -gt 0) {
                exit 1
            }
            """;

        ProcessResult result = RunPowerShell(command, repositoryRoot);

        Assert.True(result.ExitCode == 0, $"{result.Output}\n{result.Error}");
    }

    [Fact]
    public void CommandNormalizer_WritesAsciiCrLfRegardlessOfSourceLineEndings()
    {
        string repositoryRoot = FindRepositoryRoot();
        string commonScript = Path.Combine(repositoryRoot, "tools", "LauncherBaseline.Common.ps1");
        string root = Path.Combine(Path.GetTempPath(), $"packingproof-command-normalize-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string source = Path.Combine(root, "source.cmd");
            string destination = Path.Combine(root, "destination.cmd");
            File.WriteAllText(source, "@echo off\nsetlocal\necho ok\n", new UTF8Encoding(false));
            string command = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{EscapePowerShell(commonScript)}}'
                Copy-NormalizedCommandFile -SourcePath '{{EscapePowerShell(source)}}' -DestinationPath '{{EscapePowerShell(destination)}}'
                """;

            ProcessResult result = RunPowerShell(command, repositoryRoot);

            Assert.True(result.ExitCode == 0, $"{result.Output}\n{result.Error}");
            byte[] bytes = File.ReadAllBytes(destination);
            Assert.All(bytes, value => Assert.InRange(value, (byte)0, (byte)127));
            for (int index = 0; index < bytes.Length; index++)
            {
                if (bytes[index] == (byte)'\n')
                    Assert.True(index > 0 && bytes[index - 1] == (byte)'\r');
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LogicalFingerprint_ChangesWhenManualLauncherInstallerChanges()
    {
        string repositoryRoot = FindRepositoryRoot();
        string commonScript = Path.Combine(repositoryRoot, "tools", "LauncherBaseline.Common.ps1");
        string root = Path.Combine(Path.GetTempPath(), $"packingproof-launcher-inputs-{Guid.NewGuid():N}");
        try
        {
            foreach (string relativePath in new[]
            {
                @"src\ExpressPackingMonitoring.Launcher\Program.cs",
                @"src\ExpressPackingMonitoring.Launcher\ExpressPackingMonitoring.Launcher.csproj",
                @"src\ExpressPackingMonitoring.UpdateCore\ExpressPackingMonitoring.UpdateCore.csproj",
                @"tools\Install-LauncherPatch.cmd",
                @"tools\Apply-LauncherPatch.ps1"
            }.Concat(Directory
                .EnumerateFiles(
                    Path.Combine(repositoryRoot, "branding"),
                    "*",
                    SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(repositoryRoot, path)))
                .Concat(Directory
                .EnumerateFiles(
                    Path.Combine(repositoryRoot, "src", "ExpressPackingMonitoring.UpdateCore"),
                    "*.cs")
                .Select(Path.GetFileName)
                .Select(name => @"src\ExpressPackingMonitoring.UpdateCore\" + name)))
            {
                string path = Path.Combine(root, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, relativePath, new UTF8Encoding(false));
            }

            string installer = Path.Combine(root, "tools", "Install-LauncherPatch.cmd");
            string command = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{EscapePowerShell(commonScript)}}'
                $before = Get-LauncherLogicalFingerprint -RepositoryRoot '{{EscapePowerShell(root)}}' -Runtime 'win-x64' -UpdateCheckUrl 'https://example.test/releases/latest'
                Add-Content -LiteralPath '{{EscapePowerShell(installer)}}' -Value 'echo changed' -Encoding ASCII
                $after = Get-LauncherLogicalFingerprint -RepositoryRoot '{{EscapePowerShell(root)}}' -Runtime 'win-x64' -UpdateCheckUrl 'https://example.test/releases/latest'
                if ($before -eq $after) { exit 1 }
                """;

            ProcessResult result = RunPowerShell(command, repositoryRoot);

            Assert.True(result.ExitCode == 0, $"{result.Output}\n{result.Error}");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;
        private readonly string _repositoryRoot;

        public Fixture(string repositoryRoot)
        {
            _repositoryRoot = repositoryRoot;
            _root = Path.Combine(Path.GetTempPath(), $"packingproof-launcher-baseline-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            LauncherBytes = Encoding.UTF8.GetBytes("locked-launcher-binary");
            PackagePath = Path.Combine(_root, "PackingProof_LauncherPatch_v1.2.3.zip");
            ExtractedLauncherPath = Path.Combine(_root, "extracted", "ExpressPackingMonitoring.exe");
            CreatePackage();
            CreateManifest();
        }

        public byte[] LauncherBytes { get; }
        public string PackagePath { get; }
        public string ExtractedLauncherPath { get; }
        private string ManifestPath => Path.Combine(_root, "launcher-baseline.json");

        public ProcessResult RunValidation()
        {
            string commonScript = Path.Combine(_repositoryRoot, "tools", "LauncherBaseline.Common.ps1");
            string command = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{EscapePowerShell(commonScript)}}'
                $baseline = Read-LauncherBaselineManifest -ManifestPath '{{EscapePowerShell(ManifestPath)}}'
                Expand-LauncherBaselinePackage -PackagePath '{{EscapePowerShell(PackagePath)}}' -DestinationPath '{{EscapePowerShell(ExtractedLauncherPath)}}' -Baseline $baseline
                """;
            return RunPowerShell(command, _repositoryRoot);
        }

        private void CreatePackage()
        {
            using ZipArchive archive = ZipFile.Open(PackagePath, ZipArchiveMode.Create);
            WriteEntry(archive, "ExpressPackingMonitoring.exe", LauncherBytes);
            WriteEntry(archive, "双击更新启动器.cmd", "cmd"u8.ToArray());
            WriteEntry(archive, "apply_launcher_patch.ps1", "script"u8.ToArray());
            WriteEntry(archive, "launcher_patch_manifest.json", "{}"u8.ToArray());
            WriteEntry(archive, "启动器更新说明.txt", "notice"u8.ToArray());
        }

        private void CreateManifest()
        {
            var manifest = new
            {
                schema_version = 1,
                protocol_version = 1,
                version = "1.2.3",
                tag = "launcher-v1.2.3",
                release_tag = "v1.2.3",
                runtime = "win-x64",
                update_check_url = "https://example.test/releases/latest",
                source_fingerprint = new string('a', 64),
                brand_profile_sha256 = new string('b', 64),
                package = new
                {
                    file = Path.GetFileName(PackagePath),
                    size = new FileInfo(PackagePath).Length,
                    sha256 = ComputeSha256(PackagePath),
                    executable_size = LauncherBytes.Length,
                    executable_sha256 = Convert.ToHexString(SHA256.HashData(LauncherBytes)).ToLowerInvariant()
                }
            };
            File.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest), Encoding.UTF8);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
            }
        }

        private static void WriteEntry(ZipArchive archive, string name, byte[] content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream stream = entry.Open();
            stream.Write(content);
        }
    }

    private static ProcessResult RunPowerShell(string command, string workingDirectory)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        for (int attempt = 1; ; attempt++)
        {
            var startInfo = new ProcessStartInfo("pwsh.exe")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(encoded);

            try
            {
                using Process process = Process.Start(startInfo)!;
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                process.WaitForExit();
                return new ProcessResult(process.ExitCode, output, error);
            }
            catch (Win32Exception exception) when (exception.NativeErrorCode == 87 && attempt < 3)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(100));
            }
        }
    }

    private static string ComputeSha256(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string EscapePowerShell(string path) => path.Replace("'", "''", StringComparison.Ordinal);

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ExpressPackingMonitoring.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private sealed record ProcessResult(int ExitCode, string Output, string Error);
}
