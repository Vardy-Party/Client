using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// Platform parity for the "VPN reconnecting" toast. The three adapters
/// (Windows, Android / Android TV, Linux) cannot be unit-tested without a
/// device, so — as in PlaybackUniformityParityTests — these scan the adapter
/// source to prove each one uses the SAME shared policy and binding and adds
/// no policy of its own. The shared behaviour itself is covered by
/// VpnReconnectToastPolicyTests, VpnReconnectToastBindingTests and
/// VpnReconnectToastBlockingTests.
///
/// What remains for on-device checking: that each head actually draws the
/// toast, that the Android system Toast is cancelled on the device, and the
/// z-order over the video surface (docs/STREAM_PLAYBACK_RULES.md is not
/// affected: the toast never touches playback).
/// </summary>
public class VpnReconnectToastParityTests
{
    public static TheoryData<string> Platforms => new() { "Android", "Windows", "Linux" };

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Adapter_RunsTheToastThroughTheSharedBinding(string platform)
    {
        // Arrange
        var source = AdapterSource(platform);

        // Act
        var usesBinding = source.Contains("new VpnReconnectToastBinding(", StringComparison.Ordinal);
        var resolvesPolicy = source.Contains("VpnReconnectToastPolicy", StringComparison.Ordinal);

        // Assert
        Assert.True(usesBinding, $"{platform} does not create the shared VpnReconnectToastBinding");
        Assert.True(resolvesPolicy, $"{platform} does not use the shared VpnReconnectToastPolicy");
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Adapter_HandsThePresenterTheSameToastBlock_AndTheBindingThePresenter(string platform)
    {
        // Arrange
        var source = AdapterSource(platform);

        // Act
        var presenterBlocked = Regex.IsMatch(
            source, @"new PlaybackChromePresenter\([^;]*toastBlock:", RegexOptions.Singleline);
        var bindingOwnsChrome = Regex.IsMatch(
            source, @"new VpnReconnectToastBinding\(\s*\w+,\s*(chrome|EnsureChrome\(\))\s*,", RegexOptions.Singleline);

        // Assert
        Assert.True(presenterBlocked, $"{platform} does not pass toastBlock: to PlaybackChromePresenter");
        Assert.True(bindingOwnsChrome, $"{platform} does not give the binding its PlaybackChromePresenter");
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Adapter_RendersTheSharedText_NotItsOwn(string platform)
    {
        // Arrange
        var source = AdapterSource(platform);

        // Act
        var sharedText = source.Contains("VpnReconnectToastPolicy.Text", StringComparison.Ordinal);
        var code = string.Join('\n', source.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        var ownLiteral = Regex.IsMatch(code, "\"\\s*VPN reconnecting", RegexOptions.IgnoreCase);

        // Assert
        Assert.True(sharedText, $"{platform} does not render VpnReconnectToastPolicy.Text");
        Assert.False(ownLiteral, $"{platform} hard-codes its own reconnecting text");
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Adapter_CancelsItsMatchToast_AndDropsEventsThatArriveWhileBlocked(string platform)
    {
        // Arrange
        var source = AdapterSource(platform);

        // Act
        var cancels = source.Contains("cancelMatchToast:", StringComparison.Ordinal);
        var dropsInFlight = source.Contains("BlocksOtherToasts", StringComparison.Ordinal);

        // Assert
        Assert.True(cancels, $"{platform} gives the binding no way to cancel its match toast");
        Assert.True(dropsInFlight, $"{platform} does not drop match events that arrive while blocked");
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Adapter_UnsubscribesTheBinding_WhenItsPlayerGoesAway(string platform)
    {
        // Arrange
        var source = AdapterSource(platform);

        // Act
        var disposes = Regex.IsMatch(source, @"[vV]pn\w*Binding\??\.Dispose\(\)")
            || source.Contains("_chromeSubscriptions.Add(_vpnReconnectBinding)", StringComparison.Ordinal);

        // Assert
        Assert.True(disposes, $"{platform} never disposes the binding, so its policy subscription would leak");
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Adapter_ToastCode_NeverTouchesPlayback(string platform)
    {
        // Arrange
        var toastCode = ToastAdapterSource(platform);
        var forbidden = new[]
        {
            "RequestNext", "RequestPrevious", "ReportCurrentStreamAsBad", "ReportBadStream",
            "SwitchTo", "TrySwitch", "MarkDead", "ConfirmedDead", "Reload", "SeekTo", "SeekToLive",
            "AttachViaSession", "SoftRecover", "Cleanup(",
        };

        // Act
        var touches = forbidden
            .Where(name => toastCode.Contains(name, StringComparison.Ordinal))
            .ToList();

        // Assert
        Assert.Empty(touches);
    }

    [Fact]
    public void Android_SystemToasts_AllGoThroughTheBlockedAwareHelper()
    {
        // Arrange
        var source = AdapterSource("Android");

        // Act
        var directCalls = Regex.Matches(source, @"Toast\.MakeText\(").Count;
        var helperGuards = Regex.IsMatch(
            source,
            @"private void ShowSystemToast\(string message\)\s*\{\s*if \(VpnToastPolicy\?\.BlocksOtherToasts == true\) return;");

        // Assert (MainApplication's crash toast is outside the player activity)
        Assert.True(helperGuards, "Android ShowSystemToast does not honour the reconnecting block");
        Assert.Equal(2, directCalls); // MainApplication crash toast + the guarded helper
    }

    [Fact]
    public void Windows_SwitchStatusToast_IsBlockedWhileReconnecting()
    {
        // Arrange
        var source = File.ReadAllText(Path.Combine(
            RepoRoot(), "VardyParty", "Platforms", "Windows", "WindowsVideoPlayerService.Playback.cs"));

        // Act — one guard wraps paint + visibility + hold/auto-hide for switch status
        var guarded = Regex.IsMatch(
            source,
            @"if\s*\(\s*!chrome\.IsVideoInfoVisible\s*&&\s*!VpnToastBlocksOtherToasts\s*\)\s*\{[^}]*ApplyStreamToastText[^}]*streamInfoPanel\.Visibility",
            RegexOptions.Singleline);

        // Assert
        Assert.True(guarded, "Windows ShowSwitchStatus does not honour the reconnecting block");
    }

    [Fact]
    public void Linux_MatchEventsAreDropped_WhileTheToastIsUp()
    {
        // Arrange
        var source = AdapterSource("Linux");

        // Act
        var gated = Regex.IsMatch(
            source,
            @"!_notifications\.IsPlaybackActive \|\| _vpnReconnectToast\.BlocksOtherToasts");

        // Assert
        Assert.True(gated, "Linux OnMatchEventPublished does not drop events while the toast is up");
    }

    [Fact]
    public void Linux_RendersTheToastInItsPlaybackOverlay()
    {
        // Arrange
        var xaml = File.ReadAllText(Path.Combine(
            RepoRoot(), "VardyParty.Linux", "Pages", "LinuxHomePage.xaml"));

        // Act
        var declared = xaml.Contains("x:Name=\"VpnReconnectToast\"", StringComparison.Ordinal);
        var nonInteractive = Regex.IsMatch(
            xaml, "x:Name=\"VpnReconnectToast\"[^>]*InputTransparent=\"True\"", RegexOptions.Singleline);

        // Assert
        Assert.True(declared);
        Assert.True(nonInteractive);
    }

    private static string AdapterSource(string platform)
    {
        var root = RepoRoot();
        IEnumerable<string> files = platform switch
        {
            "Android" => Directory.EnumerateFiles(Path.Combine(root, "VardyParty", "Platforms", "Android"), "*.cs", SearchOption.AllDirectories),
            "Windows" => Directory.EnumerateFiles(Path.Combine(root, "VardyParty", "Platforms", "Windows"), "*.cs", SearchOption.AllDirectories),
            "Linux" => Directory.EnumerateFiles(Path.Combine(root, "VardyParty.Linux", "Pages"), "*.cs", SearchOption.AllDirectories),
            _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null),
        };
        return string.Join('\n', files.OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllText));
    }

    /// <summary>The code that wires the toast on one head (nothing else).</summary>
    private static string ToastAdapterSource(string platform)
    {
        var root = RepoRoot();
        switch (platform)
        {
            case "Android":
                return File.ReadAllText(Path.Combine(root, "VardyParty", "Platforms", "Android", "NativeVideoActivity.VpnReconnectToast.cs"));
            case "Windows":
                return File.ReadAllText(Path.Combine(root, "VardyParty", "Platforms", "Windows", "WindowsVideoPlayerService.VpnReconnectToast.cs"));
            case "Linux":
                var chrome = File.ReadAllText(Path.Combine(root, "VardyParty.Linux", "Pages", "LinuxHomePage.PlayerChrome.cs"));
                var start = chrome.IndexOf("private void AttachVpnReconnectToast", StringComparison.Ordinal);
                var end = chrome.IndexOf("private void ResetPlayerChrome", StringComparison.Ordinal);
                Assert.True(start >= 0 && end > start, "Linux AttachVpnReconnectToast not found");
                return chrome[start..end];
            default:
                throw new ArgumentOutOfRangeException(nameof(platform), platform, null);
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VardyParty.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("VardyParty.slnx not found above the test output folder");
    }
}
