using AutoFixture;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Moq;
using VardyParty.Linux.Services;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>Real key events on the real WireGuard profile dialog (Client#277, follow-up to #253).</summary>
public class LinuxVpnProfileDialogKeyTests
{
    private const string Profile = "[Interface]\nAddress = 192.0.2.10/32\n[Peer]\nEndpoint = 192.0.2.20:51820";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(RawInputModifiers.Control)]
    [InlineData(RawInputModifiers.Control | RawInputModifiers.Shift)]
    public async Task SubmitChord_WithAProfileInTheBox_ClosesTheDialogWithTheText(RawInputModifiers modifiers)
    {
        // Arrange
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync();
            sut.Box.Text = Profile;

            // Act
            PressEnter(sut.Dialog, modifiers);

            // Assert
            Assert.Equal(Profile, await Answer(sut));
            Assert.Equal(1, sut.Closed());
        });
    }

    [Fact]
    public async Task PlainEnter_AddsANewLine_AndTheDialogStaysOpen()
    {
        // Arrange
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync();
            sut.Box.Text = Profile;
            sut.Box.CaretIndex = Profile.Length;

            // Act
            PressEnter(sut.Dialog, RawInputModifiers.None);

            // Assert
            Assert.Equal(Profile + sut.Box.NewLine, sut.Box.Text);
            Assert.Equal(0, sut.Closed());
            sut.Dialog.Close(null);
        });
    }

    [Fact]
    public async Task MetaEnter_IsNotSubmit()
    {
        // Arrange
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync();
            sut.Box.Text = Profile;

            // Act
            PressEnter(sut.Dialog, RawInputModifiers.Control | RawInputModifiers.Meta);

            // Assert
            Assert.Equal(0, sut.Closed());
            sut.Dialog.Close(null);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    public async Task Rule_CtrlEnterOnAnEmptyBox_LeavesTheDialogOpen(string text)
    {
        // Arrange
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync();
            sut.Box.Text = text;

            // Act
            PressEnter(sut.Dialog, RawInputModifiers.Control);

            // Assert
            Assert.Equal(0, sut.Closed());
            Assert.False(sut.Result.IsCompleted);
            sut.Dialog.Close(null);
        });
    }

    [Fact]
    public async Task Rule_AHeldCtrlEnter_SubmitsOnce()
    {
        // Arrange
        var validator = _fixture.GetMock<IVpnProfileValidator>();
        validator.Setup(v => v.Validate(It.IsAny<string>())).Returns((string?)null);
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync(validator.Object);
            sut.Box.Text = Profile;
            // The box validates as its text changes (its summary line): count only what the keys ask for.
            validator.Invocations.Clear();

            // Act - auto-repeat: more key events reach the box before the window is gone.
            for (var i = 0; i < 3; i++)
            {
                sut.Box.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Source = sut.Box,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.Control,
                });
            }

            // Assert
            Assert.Equal(Profile, await Answer(sut));
            Assert.Equal(1, sut.Closed());
        });
        validator.Verify(v => v.Validate(Profile), Times.Once);
    }

    [Fact]
    public async Task Rule_AnInvalidPaste_StaysInTheOpenDialogWithTheReason()
    {
        // Arrange
        var reason = _fixture.Create<string>();
        var validator = _fixture.GetMock<IVpnProfileValidator>();
        validator.Setup(v => v.Validate(It.IsAny<string>())).Returns(reason);
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync(validator.Object);
            sut.Box.Text = Profile;

            // Act
            PressEnter(sut.Dialog, RawInputModifiers.Control);

            // Assert
            Assert.Equal(0, sut.Closed());
            Assert.Equal(Profile, sut.Box.Text);
            Assert.Equal(reason + ".", sut.Note.Text);
            sut.Dialog.Close(null);
        });
    }

    [Fact]
    public async Task Escape_Cancels()
    {
        // Arrange
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync();
            sut.Box.Text = Profile;

            // Act
            sut.Dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);

            // Assert
            Assert.Null(await Answer(sut));
            Assert.Equal(1, sut.Closed());
        });
    }

    [Fact]
    public async Task EndToEnd_TypedOverTwoLines_ThenCtrlEnter_AnswersWithBothLines()
    {
        // Arrange
        await HeadlessDialogSession.RunAsync(async () =>
        {
            var sut = await OpenAsync();

            // Act - only the keyboard, as a person would: the box has the focus when the dialog opens.
            sut.Dialog.KeyTextInput("[Interface]");
            PressEnter(sut.Dialog, RawInputModifiers.None);
            sut.Dialog.KeyTextInput("[Peer]");
            PressEnter(sut.Dialog, RawInputModifiers.Control);

            // Assert
            Assert.Equal("[Interface]" + sut.Box.NewLine + "[Peer]", await Answer(sut));
            Assert.Equal(1, sut.Closed());
        });
    }

    private static void PressEnter(Window dialog, RawInputModifiers modifiers)
    {
        dialog.KeyPressQwerty(PhysicalKey.Enter, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<string?> Answer(Opened sut) =>
        await sut.Result.WaitAsync(TimeSpan.FromSeconds(10));

    private static Task<Opened> OpenAsync(IVpnProfileValidator? validator = null)
    {
        var owner = new Window();
        owner.Show();
        var parts = LinuxVpnProfileDialog.Create(validator);
        var closed = 0;
        parts.Dialog.Closed += (_, _) => closed++;
        var result = parts.Dialog.ShowDialog<string?>(owner);
        Dispatcher.UIThread.RunJobs();
        Assert.True(parts.Box.IsFocused, "the box has the focus when the dialog opens");
        return Task.FromResult(new Opened(parts.Dialog, parts.Box, parts.Note, result, () => closed));
    }

    private sealed record Opened(Window Dialog, TextBox Box, TextBlock Note, Task<string?> Result, Func<int> Closed);
}
