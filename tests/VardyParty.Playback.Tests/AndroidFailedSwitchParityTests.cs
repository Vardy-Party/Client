using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// The Android head cannot run under test, so its player source is read: a fresh resolve that returns
/// no URL goes to the shared failed-switch method whether or not a pool row holds the playing address,
/// as on Windows and Linux (Client#471).
/// </summary>
public class AndroidFailedSwitchParityTests
{
    [Fact]
    public void EveryEmptyFreshResolveWithAPool_UsesTheSharedFailedSwitch()
    {
        // Arrange
        var source = File.ReadAllText(Path.Combine(
            RepoRoot(), "VardyParty", "Platforms", "Android", "NativeVideoActivity.cs"));
        var method = source[source.IndexOf("Task AttachOneShotFreshAsync(", StringComparison.Ordinal)..];

        // Act
        var emptyUrlChecks = Regex.Matches(method, @"if \(string\.IsNullOrWhiteSpace\(url\)[^\r\n]*");
        var shared = Regex.IsMatch(
            method,
            @"if \(string\.IsNullOrWhiteSpace\(url\)\)\s*\{(?:(?!string\.Equals\(_m3u8Url).)*?if \(_pool is \{ \} pool\)\s*\{\s*pool\.SkipFailedSwitchTarget\(",
            RegexOptions.Singleline);

        // Assert
        var check = Assert.Single(emptyUrlChecks);
        Assert.Equal("if (string.IsNullOrWhiteSpace(url))", check.Value);
        Assert.True(shared, "Android does not hand an empty fresh resolve to SkipFailedSwitchTarget");
    }

    [Fact]
    public void ARowWithNoCachedAddress_UsesTheSharedFailedSwitchToo()
    {
        // Arrange
        var source = File.ReadAllText(Path.Combine(
            RepoRoot(), "VardyParty", "Platforms", "Android", "NativeVideoActivity.cs"));
        var cachedPath = source[..source.IndexOf("Task AttachOneShotFreshAsync(", StringComparison.Ordinal)];

        // Act
        var shared = Regex.IsMatch(
            cachedPath,
            @"var url = current\.ResolvedM3U8Url;\s*if \(string\.IsNullOrWhiteSpace\(url\)\)\s*\{(?:(?!string\.Equals\(_m3u8Url).)*?if \(_pool is \{ \} pool\)\s*pool\.SkipFailedSwitchTarget\(",
            RegexOptions.Singleline);

        // Assert
        Assert.True(shared, "Android reverts a row with no cached address by address only");
    }

    [Fact]
    public void WhetherAnAddressIsAlreadyInThePlayer_IsTheSharedDecision()
    {
        // Arrange
        var source = File.ReadAllText(Path.Combine(
            RepoRoot(), "VardyParty", "Platforms", "Android", "NativeVideoActivity.cs"));
        var start = source.IndexOf("private void TrySwitchToCurrentStream()", StringComparison.Ordinal);
        var end = source.IndexOf("Task AttachOneShotFreshAsync(", StringComparison.Ordinal);
        var switching = source[start..];

        // Act
        var ownComparisons = Regex.Matches(switching, @"string\.Equals\(_m3u8Url,");
        var shared = Regex.Matches(source[start..end], @"_session\.IsInPlayer\(_m3u8Url,").Count;
        var sharedFresh = Regex.Matches(source[end..], @"_session\.IsInPlayer\(_m3u8Url,").Count;

        // Assert
        Assert.Empty(ownComparisons);
        Assert.Equal(2, shared);
        Assert.Equal(1, sharedFresh);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VardyParty.slnx")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("VardyParty.slnx not found above the test output folder");
    }
}
