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
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void IsSubmitKey_IsCtrlEnterOnly_PlainEnterStaysANewLine(bool isEnter, bool control, bool expected)
    {
        // Arrange
        // Act
        var submit = LinuxVpnProfileDialogPolicy.IsSubmitKey(isEnter, control);

        // Assert
        Assert.Equal(expected, submit);
    }

    [Fact]
    public void Hint_NamesTheKeyThatSubmits()
    {
        // Arrange
        // Act
        var hint = LinuxVpnProfileDialogPolicy.Hint;

        // Assert — the text promises Ctrl+Enter, which is what IsSubmitKey accepts.
        Assert.Contains("Ctrl+Enter", hint, StringComparison.Ordinal);
        Assert.True(LinuxVpnProfileDialogPolicy.IsSubmitKey(isEnter: true, control: true));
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
