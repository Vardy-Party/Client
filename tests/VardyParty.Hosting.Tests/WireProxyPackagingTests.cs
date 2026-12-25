using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The wireproxy build as it is packaged and cached: the licence notice travels with
/// every package that carries the program, and CI/CD reuse the built binaries.
/// </summary>
public class WireProxyPackagingTests
{
    private const string Targets = "Directory.WireProxy.targets";
    private const string Notices = "THIRD_PARTY_NOTICES.md";

    private static readonly string Root = FindRoot();

    [Fact]
    public void Notice_NamesTheBundledVersionAndCarriesTheIscText()
    {
        // Arrange
        var version = XDocument.Load(Path.Combine(Root, Targets))
            .Descendants("WireProxyVersion").Single().Value;

        // Act
        var notice = File.ReadAllText(Path.Combine(Root, Notices));

        // Assert
        Assert.Contains($"wireproxy {version}", notice);
        Assert.Contains($"tag `v{version}`", notice);
        Assert.Contains("Copyright (c)", notice);
        Assert.Contains("copyright notice and this permission notice appear in all copies", notice);
    }

    [Fact]
    public void Notice_WasCopiedForThePinnedSourceAndGoToolchain()
    {
        // Arrange
        var sourceSha = XDocument.Load(Path.Combine(Root, Targets))
            .Descendants("WireProxySourceSha256").Single().Value;
        var build = File.ReadAllText(Path.Combine(Root, "Tools", "wireproxy-android", "build.ps1"));
        var toolchain = Regex.Match(build, @"\$GoToolchain = ""go(?<version>[0-9.]+)""").Groups["version"].Value;

        // Act
        var notice = File.ReadAllText(Path.Combine(Root, Notices));

        // Assert
        Assert.NotEmpty(toolchain);
        Assert.Contains($"## Go {toolchain} runtime and standard library", notice);
        Assert.Contains(sourceSha, notice);
    }

    [Fact]
    public void EveryCompiledInSection_CarriesItsLicenceText()
    {
        // Arrange
        var notice = File.ReadAllText(Path.Combine(Root, Notices)).Replace("\r\n", "\n");
        var sections = Regex.Split(notice, @"\n(?=## )")
            .Where(section => Regex.IsMatch(section, @"^## (Go [0-9.]+ |\S+\.\S+/\S+ v)"))
            .ToList();

        // Act
        var bare = sections
            .Where(section => !section.Contains("````text\n") || !section.Contains("Copyright", StringComparison.OrdinalIgnoreCase))
            .Select(section => section.Split('\n')[0])
            .ToList();

        // Assert
        Assert.True(sections.Count > 1);
        Assert.Empty(bare);
    }

    [Theory]
    [InlineData("ci.yml")]
    [InlineData("cd.yml")]
    public void EveryJobThatBundlesWireproxy_CachesTheBuild(string workflow)
    {
        // Arrange
        var text = File.ReadAllText(Path.Combine(Root, ".github", "workflows", workflow)).Replace("\r\n", "\n");
        // The pins job proves a from-scratch build still matches the pins, so it must not be cached.
        var jobs = Regex.Split(text, @"\n(?=  [a-z0-9-]+:\n)")
            .Where(job => job.Contains("name: Setup Go") && !job.StartsWith("  wireproxy-android:", StringComparison.Ordinal))
            .ToList();

        // Act
        var uncached = jobs
            .Where(job => !job.Contains("uses: actions/cache@") || !job.Contains("vardyparty-wireproxy-v*"))
            .Select(job => job.Split('\n')[0])
            .ToList();

        // Assert
        Assert.NotEmpty(jobs);
        Assert.Empty(uncached);
    }

    [Theory]
    [InlineData("None", "VardyPartyLinux", "net11.0", "true", true)]
    [InlineData("MauiAsset", "VardyParty", "net11.0-android", "true", true)]
    [InlineData("MauiAsset", "VardyParty", "net11.0-windows10.0.19041.0", "true", true)]
    [InlineData("MauiAsset", "VardyParty", "net11.0-android", "false", false)]
    [InlineData("None", "VardyPartyLinux", "net11.0", "false", false)]
    [InlineData("MauiAsset", "VardyParty", "net11.0-ios", "true", false)]
    public async Task MsBuild_PackagesTheNoticeExactlyWhereWireproxyIsBundled(
        string itemType, string assemblyName, string framework, string bundle, bool expected)
    {
        // Arrange
        var folder = Directory.CreateTempSubdirectory("wireproxy-notice-");
        var project = Path.Combine(folder.FullName, "stub.proj");
        File.WriteAllText(project, $"<Project><Import Project=\"{Path.Combine(Root, Targets)}\" /></Project>");

        try
        {
            // Act
            var items = await EvaluateAsync(
                project, itemType,
                $"-p:AssemblyName={assemblyName}", $"-p:TargetFramework={framework}", $"-p:BundleWireProxy={bundle}");

            // Assert
            Assert.Equal(expected, items.Any(item => item.EndsWith(Notices, StringComparison.Ordinal)));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static async Task<List<string>> EvaluateAsync(string project, string itemType, params string[] properties)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "msbuild", project, $"-getItem:{itemType}" }.Concat(properties))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, output + await errors);

        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("Items").GetProperty(itemType)
            .EnumerateArray()
            .Select(item => item.GetProperty("Identity").GetString()!)
            .ToList();
    }

    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, Targets)))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException($"{Targets} not found above {AppContext.BaseDirectory}");
    }
}
