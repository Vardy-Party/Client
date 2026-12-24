using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Threading;
using VardyParty.Hosting;
using VardyParty.Linux.Services;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>
/// Client#323: what the profile box hands to screen readers and input methods. The keys are made up and the host is
/// a documentation address.
/// </summary>
public class LinuxVpnProfilePrivacyTests
{
    private static readonly string PrivateKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private static readonly string SharedKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());

    private static string Conf() =>
        $"[Interface]\n# Device: Blue Heron\nPrivateKey = {PrivateKey}\nAddress = 10.64.0.2/32\n\n"
        + $"[Peer]\nPresharedKey = {SharedKey}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";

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

    private static void AssertNoKey(string said)
    {
        // Eight characters is the start of a key: half a key would fail too.
        Assert.DoesNotContain(PrivateKey[..8], said);
        Assert.DoesNotContain(SharedKey[..8], said);
    }

    /// <summary>Everything a screen reader can read from the peer and what is under it.</summary>
    private static IEnumerable<string> Read(AutomationPeer peer)
    {
        yield return peer.GetName() ?? string.Empty;
        yield return peer.GetHelpText() ?? string.Empty;
        yield return peer.GetProvider<IValueProvider>()?.Value ?? string.Empty;
        foreach (var said in peer.GetChildren().SelectMany(Read))
        {
            yield return said;
        }
    }

    [Fact]
    public Task TheAccessibleValue_IsTheProfileWithItsKeysAsDots() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        window.KeyTextInput(Conf());
        Dispatcher.UIThread.RunJobs();
        var peer = ControlAutomationPeer.CreatePeerForElement(box);

        // Act
        var value = peer.GetProvider<IValueProvider>()!.Value;

        // Assert
        Assert.Equal(LinuxVpnProfileRedaction.Redact(Conf()), value);
        Assert.Equal(AutomationControlType.Edit, peer.GetAutomationControlType());
        AssertNoKey(value!);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task TypingAProfile_NeverTellsAScreenReaderAKey_AtAnyKeystroke() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        var peer = ControlAutomationPeer.CreatePeerForElement(box);
        var notices = new List<string>();
        peer.PropertyChanged += (_, e) => notices.Add($"{e.OldValue}\n{e.NewValue}");

        // Act
        foreach (var character in Conf())
        {
            window.KeyTextInput(character.ToString());
        }

        Dispatcher.UIThread.RunJobs();

        // Assert
        Assert.Equal(Conf(), box.Text);
        Assert.NotEmpty(notices);
        Assert.All(notices, AssertNoKey);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task AnInputMethod_IsNotConnectedToTheBox() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var (window, box, _) = Show();
        window.KeyTextInput(Conf());
        var request = new TextInputMethodClientRequestedEventArgs
        {
            RoutedEvent = InputElement.TextInputMethodClientRequestedEvent,
        };

        // Act
        box.RaiseEvent(request);

        // Assert
        Assert.Null(request.Client);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task AProfileChosenFromAFile_IsSavedWhole_AndNoKeyCanBeReadFromTheWindow() => HeadlessDialogSession.RunAsync(async () =>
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
        Dispatcher.UIThread.RunJobs();
        var said = string.Join("\n", Read(ControlAutomationPeer.CreatePeerForElement(window)));

        // Assert
        Assert.Equal(Conf(), box.Text);
        Assert.Contains("Endpoint = 192.0.2.10:51820", said);
        AssertNoKey(said);
        window.Close();
    });
}
