using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.Linux.Services;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>
/// Client#301 and #320: what the profile box really draws, in a headless Avalonia window with the app's validator.
/// The keys are made up and the host is a documentation address.
/// </summary>
public class LinuxVpnProfileBoxTests
{
    private static readonly string PrivateKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private static readonly string SharedKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static string Conf() =>
        $"[Interface]\n# Device: Blue Heron\nPrivateKey = {PrivateKey}\nAddress = 10.64.0.2/32\nDNS = 100.64.0.0\n\n"
        + $"[Peer]\nPublicKey = {PrivateKey}\nPresharedKey = {SharedKey}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";

    private static (Window Window, TextBox Box, TextBlock Note) Show()
    {
        var note = new TextBlock();
        var box = LinuxVpnProfileBox.Create(note, new WireGuardConfValidator());
        var window = new Window { Width = 560, Content = new StackPanel { Children = { box, note } } };
        window.Show();
        box.Focus();
        Dispatcher.UIThread.RunJobs();
        return (window, box, note);
    }

    private static string Drawn(TextBox box)
    {
        Dispatcher.UIThread.RunJobs();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().Single();
        return string.Concat(presenter.TextLayout.TextLines.SelectMany(line => line.TextRuns).Select(run => run.Text.ToString()));
    }

    private static void AssertNoKeyIsDrawn(string drawn)
    {
        // Eight characters is the start of a key: half a key on show would fail too. The public key is shown.
        Assert.DoesNotContain("PrivateKey = " + PrivateKey[..8], drawn);
        Assert.DoesNotContain(SharedKey[..8], drawn);
    }

    private static string Expected() => Conf()
        .Replace("PrivateKey = " + PrivateKey, "PrivateKey = " + new string(LinuxVpnProfileRedaction.Mask, PrivateKey.Length))
        .Replace("PresharedKey = " + SharedKey, "PresharedKey = " + new string(LinuxVpnProfileRedaction.Mask, SharedKey.Length));

    [Fact]
    public Task APastedProfile_IsReadable_WithOnlyItsSecretKeysAsDots() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, note) = Show();

        // Act
        window.KeyTextInput(Conf());
        var drawn = Drawn(box);

        // Assert
        Assert.Equal(Expected(), drawn.TrimEnd(' '));
        AssertNoKeyIsDrawn(drawn);
        Assert.Equal("Profile entered: device Blue Heron, server 192.0.2.10:51820.", note.Text);
        Assert.Equal(Conf(), box.Text);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task TypingAProfile_NeverDrawsASecretKey_AtAnyKeystroke() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        var shownSecretCharacters = 0;

        // Act
        foreach (var character in Conf())
        {
            window.KeyTextInput(character.ToString());
            var drawn = Drawn(box);
            var line = drawn[(drawn.LastIndexOf('\n') + 1)..];
            if (line.StartsWith("PrivateKey = ", StringComparison.Ordinal) || line.StartsWith("PresharedKey = ", StringComparison.Ordinal))
            {
                shownSecretCharacters += line[(line.IndexOf('=') + 2)..].Count(c => c != LinuxVpnProfileRedaction.Mask);
            }
        }

        // Assert
        Assert.Equal(0, shownSecretCharacters);
        Assert.Equal(Conf(), box.Text);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task PlainEnter_StartsANewLineOnScreen() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        window.KeyTextInput("[Interface]");

        // Act
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyTextInput("Address = 10.64.0.2/32");
        var drawn = Drawn(box);
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().Single();

        // Assert
        Assert.IsType<LinuxVpnProfilePresenter>(presenter);
        Assert.Equal(2, presenter.TextLayout.TextLines.Count);
        Assert.Contains("Address = 10.64.0.2/32", drawn);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task EnterInTheMiddleOfAKey_DrawsNeitherHalf() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        box.Text = "PrivateKey = " + PrivateKey;
        box.CaretIndex = box.Text.Length - 12;

        // Act
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        var drawn = Drawn(box);

        // Assert
        Assert.Contains('\n', box.Text);
        Assert.DoesNotContain(PrivateKey[^12..], drawn);
        AssertNoKeyIsDrawn(drawn);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task MoreLinesThanFit_CanBeScrolledTo_AndTheCaretIsFollowed() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().Single();

        // Act
        for (var i = 0; i < 40; i++)
        {
            window.KeyTextInput("Address = 10.64.0." + i);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
        }

        window.KeyTextInput("Endpoint = 192.0.2.10:51820");
        var drawn = Drawn(box);

        // Assert
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
        Assert.True(scroll.Offset.Y > 0);
        Assert.Contains("Endpoint = 192.0.2.10:51820", drawn);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task SelectedText_CannotBeCopiedOrCutOut_AndIsStillDots() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (window, box, _) = Show();
        box.Text = Conf();
        var marker = _fixture.Create<string>();
        await window.Clipboard!.SetTextAsync(marker);
        box.SelectAll();

        // Act
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        window.KeyPressQwerty(PhysicalKey.X, RawInputModifiers.Control);
        var drawn = Drawn(box);

        // Assert
        Assert.Equal(marker, await window.Clipboard!.TryGetTextAsync());
        Assert.Equal(Conf(), box.Text);
        AssertNoKeyIsDrawn(drawn);
        window.Close();
    });

    [Fact]
    public Task AProfileChosenFromAFile_ReachesTheScreenWithItsKeysAsDots() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (window, box, note) = Show();
        using var file = new MemoryStream(Encoding.UTF8.GetBytes(Conf()));

        // Act
        await LinuxVpnProfileChooser.ChooseAsync(
            box,
            note,
            new WireGuardConfValidator(),
            () => Task.FromResult<Func<Task<VpnProfileInputResult>>?>(
                async () => VpnProfileInputResult.FromText(await new StreamReader(file).ReadToEndAsync())));
        var drawn = Drawn(box);

        // Assert
        Assert.Equal(Conf(), box.Text);
        Assert.Equal(Expected(), drawn.TrimEnd(' '));
        window.Close();
    });

    [Fact]
    public Task TheEmptyBoxHint_WrapsInsteadOfBeingCutOff() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();

        // Act
        Dispatcher.UIThread.RunJobs();
        var hint = box.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == box.PlaceholderText);

        // Assert
        Assert.Equal(Avalonia.Media.TextWrapping.Wrap, hint.TextWrapping);
        Assert.True(hint.Bounds.Width <= box.Bounds.Width);
        window.Close();
        return Task.CompletedTask;
    });
}
