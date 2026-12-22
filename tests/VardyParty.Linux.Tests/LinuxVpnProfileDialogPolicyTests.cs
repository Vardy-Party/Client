using AutoFixture;
using Moq;
using VardyParty.Linux.Services;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Tests;

public class LinuxVpnProfileDialogPolicyTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true, true, false, false, false, true)]    // Ctrl+Enter (Return and keypad Enter both arrive as the Enter key)
    [InlineData(true, true, true, false, false, true)]     // Ctrl+Shift+Enter
    [InlineData(true, true, false, true, false, true)]     // Ctrl+Alt+Enter
    [InlineData(true, true, false, false, true, false)]    // Ctrl+Meta+Enter: Super chords are not ours
    [InlineData(true, false, false, false, false, false)]  // plain Enter stays a new line
    [InlineData(true, false, true, false, false, false)]   // Shift+Enter
    [InlineData(true, false, false, false, true, false)]   // Meta+Enter
    [InlineData(false, true, false, false, false, false)]  // Ctrl+another key
    public void IsSubmitKey_IsCtrlEnter_NotPlainEnterAndNotMetaChords(
        bool isEnterKey, bool control, bool shift, bool alt, bool meta, bool expected)
    {
        // Arrange
        // Act
        var submit = LinuxVpnProfileDialogPolicy.IsSubmitKey(isEnterKey, control, shift, alt, meta);

        // Assert
        Assert.Equal(expected, submit);
    }

    [Fact]
    public void Hint_IsBuiltFromTheSameShortcutLabelTheKeyRuleIsNamedAfter()
    {
        // Arrange
        // Act
        var hint = LinuxVpnProfileDialogPolicy.Hint;

        // Assert — the label is the one constant both the text and the documented rule use.
        Assert.EndsWith(LinuxVpnProfileDialogPolicy.SubmitShortcutLabel + " uses it.", hint, StringComparison.Ordinal);
        Assert.Equal("Ctrl+Enter", LinuxVpnProfileDialogPolicy.SubmitShortcutLabel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \r\n ")]
    public void DecideFromShortcut_EmptyText_IsIgnoredSoTheDialogStaysOpen(string? text)
    {
        // Arrange
        // Act
        var decision = LinuxVpnProfileDialogPolicy.DecideFromShortcut(text, _fixture.GetMock<IVpnProfileValidator>().Object);

        // Assert
        Assert.False(decision.Accept);
        Assert.Equal(string.Empty, decision.Note);
        _fixture.GetMock<IVpnProfileValidator>().Verify(v => v.Validate(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void DecideFromShortcut_ValidText_IsAcceptedAndInvalidTextIsRefusedWithTheReason()
    {
        // Arrange
        var good = _fixture.Create<string>();
        var bad = _fixture.Create<string>();
        var validator = _fixture.GetMock<IVpnProfileValidator>();
        validator.Setup(v => v.Validate(good)).Returns((string?)null);
        validator.Setup(v => v.Validate(bad)).Returns("WireGuard profile has no [Peer] section");

        // Act
        var accepted = LinuxVpnProfileDialogPolicy.DecideFromShortcut(good, validator.Object);
        var refused = LinuxVpnProfileDialogPolicy.DecideFromShortcut(bad, validator.Object);

        // Assert
        Assert.True(accepted.Accept);
        Assert.False(refused.Accept);
        Assert.Equal("WireGuard profile has no [Peer] section.", refused.Note);
    }

    [Fact]
    public void Decide_ValidText_IsAccepted()
    {
        // Arrange
        var text = _fixture.Create<string>();
        _fixture.GetMock<IVpnProfileValidator>().Setup(v => v.Validate(text)).Returns((string?)null);

        // Act
        var decision = LinuxVpnProfileDialogPolicy.Decide(text, _fixture.GetMock<IVpnProfileValidator>().Object);

        // Assert
        Assert.True(decision.Accept);
        Assert.Equal(string.Empty, decision.Note);
    }

    [Fact]
    public void Decide_InvalidText_IsRefusedWithTheReasonAndNoClose()
    {
        // Arrange
        var text = _fixture.Create<string>();
        _fixture.GetMock<IVpnProfileValidator>()
            .Setup(v => v.Validate(text))
            .Returns("WireGuard profile has no [Peer] section");

        // Act
        var decision = LinuxVpnProfileDialogPolicy.Decide(text, _fixture.GetMock<IVpnProfileValidator>().Object);

        // Assert
        Assert.False(decision.Accept);
        Assert.Equal("WireGuard profile has no [Peer] section.", decision.Note);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \r\n ")]
    public void Decide_EmptyText_IsAcceptedWithoutAskingTheValidator(string? text)
    {
        // Arrange
        // Act
        var decision = LinuxVpnProfileDialogPolicy.Decide(text, _fixture.GetMock<IVpnProfileValidator>().Object);

        // Assert
        Assert.True(decision.Accept);
        _fixture.GetMock<IVpnProfileValidator>().Verify(v => v.Validate(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void Decide_WithoutAValidator_AcceptsAnyText()
    {
        // Arrange
        var text = _fixture.Create<string>();

        // Act
        var decision = LinuxVpnProfileDialogPolicy.Decide(text, null);

        // Assert
        Assert.True(decision.Accept);
    }
}
