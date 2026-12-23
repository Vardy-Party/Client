using System;
using System.Linq;
using AutoFixture;
using Moq;
using VardyParty.Linux.Services;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Tests;

public class LinuxVpnProfileSummaryTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Summary_NamesTheDeviceAndServer_AndNoKey()
    {
        // Arrange
        var conf = $"[Interface]\r\n# Device: Blue Heron\r\nPrivateKey = {Key}\r\n[Peer]\r\nPublicKey = {Key}\r\nEndpoint = 192.0.2.10:51820\r\n";

        _fixture.GetMock<IVpnProfileValidator>().Setup(v => v.Validate(conf)).Returns((string?)null);

        // Act
        var summary = LinuxVpnProfileDialogPolicy.Summary(conf, _fixture.GetMock<IVpnProfileValidator>().Object);

        // Assert
        Assert.Equal("Profile entered: device Blue Heron, server 192.0.2.10:51820.", summary);
    }

    [Theory]
    [InlineData("# Device: {0}")]
    [InlineData("Endpoint = {0}")]
    [InlineData("PrivateKey = {0}")]
    [InlineData("{0}")]
    public void Summary_NeverRepeatsAKey_WhereverItWasPut(string line)
    {
        // Arrange
        var text = string.Format(line, Key);

        // Act
        var summary = LinuxVpnProfileDialogPolicy.Summary(text, null);

        // Assert
        Assert.DoesNotContain(Key, summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Summary_OfARefusedProfile_IsTheValidatorsReason()
    {
        // Arrange
        var text = _fixture.Create<string>();
        _fixture.GetMock<IVpnProfileValidator>().Setup(v => v.Validate(text)).Returns("WireGuard profile has no [Peer] section");

        // Act
        var summary = LinuxVpnProfileDialogPolicy.Summary(text, _fixture.GetMock<IVpnProfileValidator>().Object);

        // Assert
        Assert.Equal("WireGuard profile has no [Peer] section.", summary);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Summary_OfAnEmptyBox_SaysNothing(string? text)
    {
        // Arrange
        var validator = _fixture.GetMock<IVpnProfileValidator>();

        // Act
        var summary = LinuxVpnProfileDialogPolicy.Summary(text, validator.Object);

        // Assert
        Assert.Empty(summary);
        validator.Verify(v => v.Validate(It.IsAny<string?>()), Times.Never);
    }
}
