using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.Ports;
using VardyParty.Linux.Services;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>
/// Client#301: what the dialog says while the file chooser and the file are slow, with the real box and
/// validator. The chooser and the file are scripted.
/// </summary>
public class LinuxVpnProfileChooserTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static string Conf()
    {
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
        return $"[Interface]\n# Device: Blue Heron\nPrivateKey = {key}\nAddress = 10.64.0.2/32\nDNS = 100.64.0.0\n\n"
            + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";
    }

    private const string Loaded = "Profile entered: device Blue Heron, server 192.0.2.10:51820.";

    private static (TextBox Box, TextBlock Note, WireGuardConfValidator Validator) Controls()
    {
        var note = new TextBlock();
        var validator = new WireGuardConfValidator();
        return (LinuxVpnProfileBox.Create(note, validator), note, validator);
    }

    private static Task<Func<Task<VpnProfileInputResult>>?> Picked(VpnProfileInputResult result) =>
        Task.FromResult<Func<Task<VpnProfileInputResult>>?>(() => Task.FromResult(result));

    private static Task<Func<Task<VpnProfileInputResult>>?> NothingPicked() =>
        Task.FromResult<Func<Task<VpnProfileInputResult>>?>(null);

    [Fact]
    public Task WhileTheChooserHasNotAnswered_TheNoteSaysSo() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (box, note, validator) = Controls();
        var picked = new TaskCompletionSource<Func<Task<VpnProfileInputResult>>?>();

        // Act
        var choosing = LinuxVpnProfileChooser.ChooseAsync(box, note, validator, () => picked.Task);
        var whileWaiting = note.Text;
        picked.SetResult(null);
        await choosing;

        // Assert
        Assert.Equal(LinuxVpnProfileChooser.WaitingForChooser, whileWaiting);
    });

    [Fact]
    public Task WhileThePickedFileIsBeingRead_TheNoteSaysSo_ThenWhichProfileItIs() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (box, note, validator) = Controls();
        var fileRead = new TaskCompletionSource<VpnProfileInputResult>();

        // Act
        var choosing = LinuxVpnProfileChooser.ChooseAsync(
            box, note, validator, () => Task.FromResult<Func<Task<VpnProfileInputResult>>?>(() => fileRead.Task));
        Dispatcher.UIThread.RunJobs();
        var whileReading = note.Text;
        fileRead.SetResult(VpnProfileInputResult.FromText(Conf()));
        await choosing;

        // Assert
        Assert.Equal(LinuxVpnProfileChooser.ReadingFile, whileReading);
        Assert.Equal(Conf(), box.Text);
        Assert.Equal(Loaded, note.Text);
    });

    [Fact]
    public Task CancellingTheChooser_PutsTheNoteBack() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (box, note, validator) = Controls();
        box.Text = Conf();

        // Act
        await LinuxVpnProfileChooser.ChooseAsync(box, note, validator, NothingPicked);

        // Assert
        Assert.Equal(Loaded, note.Text);
        Assert.Equal(Conf(), box.Text);
    });

    [Fact]
    public Task ChoosingTheSameFileAgain_DoesNotLeaveTheNoteReading() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (box, note, validator) = Controls();
        box.Text = Conf();

        // Act
        await LinuxVpnProfileChooser.ChooseAsync(box, note, validator, () => Picked(VpnProfileInputResult.FromText(Conf())));

        // Assert
        Assert.Equal(Loaded, note.Text);
    });

    [Fact]
    public Task AFileThatIsNotAProfile_KeepsTheBoxAndSaysWhy() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (box, note, validator) = Controls();
        var why = _fixture.Create<string>();

        // Act
        await LinuxVpnProfileChooser.ChooseAsync(box, note, validator, () => Picked(VpnProfileInputResult.Failure(why)));

        // Assert
        Assert.True(string.IsNullOrEmpty(box.Text));
        Assert.Equal(why, note.Text);
    });

    [Fact]
    public Task AFailingChooser_IsNamedByTypeOnly() => HeadlessDialogSession.RunAsync(async () =>
    {
        // Arrange
        var (box, note, validator) = Controls();
        var detail = _fixture.Create<string>();

        // Act
        await LinuxVpnProfileChooser.ChooseAsync(box, note, validator, () => throw new IOException(detail));

        // Assert
        Assert.Contains(nameof(IOException), note.Text);
        Assert.DoesNotContain(detail, note.Text);
    });
}
