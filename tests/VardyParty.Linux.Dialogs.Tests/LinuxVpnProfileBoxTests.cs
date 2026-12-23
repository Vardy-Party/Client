using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.Linux.Services;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>
/// Client#301: what the profile box really draws, in a headless Avalonia window with the app's validator.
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

    [Fact]
    public Task AProfileFromAFile_IsDrawnOnlyAsDots_AndTheNoteSaysWhichItIs() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, note) = Show();

        // Act
        box.Text = Conf();
        var drawn = Drawn(box);

        // Assert
        Assert.NotEmpty(drawn);
        Assert.All(drawn.Where(c => !char.IsControl(c)), c => Assert.Equal(LinuxVpnProfileBox.Mask, c));
        Assert.Equal("Profile entered: device Blue Heron, server 192.0.2.10:51820.", note.Text);
        Assert.Equal(Conf(), box.Text);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task TypedText_IsDrawnOnlyAsDots_AndCannotBeCopiedOut() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        var typed = _fixture.Create<string>();

        // Act
        window.KeyTextInput(typed);
        var drawn = Drawn(box);
        box.SelectAll();
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);

        // Assert
        Assert.Equal(typed, box.Text);
        Assert.Equal(new string(LinuxVpnProfileBox.Mask, typed.Length), drawn);
        Assert.False(box.CanCopy);
        window.Close();
        return Task.CompletedTask;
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
