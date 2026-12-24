using System;
using System.Linq;
using AutoFixture;
using VardyParty.Linux.Services;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>Client#320: which characters of a profile are drawn as dots. The keys are made up.</summary>
public class LinuxVpnProfileRedactionTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static string Dots(int count) => new(LinuxVpnProfileRedaction.Mask, count);

    [Theory]
    [InlineData("PrivateKey = ")]
    [InlineData("PresharedKey = ")]
    [InlineData("privatekey=")]
    [InlineData("  # PrivateKey = ")]
    [InlineData("Private Key: ")]
    [InlineData("[Interface] PrivateKey = ")]
    public void ASecretKey_IsDots_AndItsNameIsNot(string name)
    {
        // Arrange
        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(name + Key);

        // Assert
        Assert.Equal(name + Dots(Key.Length), drawn);
    }

    [Theory]
    [InlineData("# {0} is my private key")]
    [InlineData("# old {0} (PrivateKey)")]
    [InlineData("{0} # privatekey")]
    [InlineData("{0} PrivateKey")]
    [InlineData("{0} preshared key")]
    public void AKeyWrittenBeforeTheWords_IsDots(string template)
    {
        // Arrange
        var line = string.Format(template, Key);

        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(line);

        // Assert
        Assert.DoesNotContain(Key[..8], drawn);
        Assert.Equal(line.Length, drawn.Length);
    }

    [Theory]
    [InlineData("PrivateKey = a", "PrivateKey = •")]
    [InlineData("PresharedKey = abc", "PresharedKey = •••")]
    [InlineData("PrivateKey abc", "PrivateKey •••")]
    public void AHalfTypedSecretKey_IsDotsFromTheFirstCharacter(string line, string expected)
    {
        // Arrange
        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(line);

        // Assert
        Assert.Equal(expected, drawn);
    }

    [Theory]
    [InlineData("[Interface]")]
    [InlineData("# Device: Blue Heron")]
    [InlineData("Address = 10.64.0.2/32,fc00:bbbb:bbbb:bb01::2:3/128")]
    [InlineData("AllowedIPs=0.0.0.0/0,::0/0")]
    [InlineData("Endpoint = 192.0.2.10:51820")]
    [InlineData("PersistentKeepalive=25")]
    public void OtherLines_AreShownAsWritten(string line)
    {
        // Arrange
        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(line);

        // Assert
        Assert.Equal(line, drawn);
    }

    [Fact]
    public void ThePublicKey_IsShown()
    {
        // Arrange
        var line = "PublicKey = " + Key;

        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(line);

        // Assert
        Assert.Equal(line, drawn);
    }

    [Fact]
    public void AKeyWithNoName_PastedAloneOrWrapped_IsDots()
    {
        // Arrange
        var text = "PrivateKey =\r\n" + Key + "\n";

        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(text);

        // Assert
        Assert.Equal("PrivateKey =\r\n" + Dots(Key.Length) + "\n", drawn);
    }

    [Theory]
    [InlineData("PrivatKy = abcdefgh")]
    [InlineData("Private.Key = abcdefgh")]
    [InlineData("abcdefgh")]
    [InlineData("abcdefgh=")]
    public void AnUnrecognisedLine_IsAllDots(string line)
    {
        // Arrange
        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(line);

        // Assert
        Assert.DoesNotContain("abcdefgh", drawn);
    }

    [Theory]
    [InlineData("[Int")]
    [InlineData("Priv")]
    [InlineData("Address")]
    [InlineData("Endpoint = ")]
    public void ASettingBeingTyped_IsShown(string line)
    {
        // Arrange
        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(line);

        // Assert
        Assert.Equal(line, drawn);
    }

    [Theory]
    [InlineData('\n')]
    [InlineData('\u0085')]
    [InlineData('\u2028')]
    public void APrivateKeyWrappedAnywhere_HasNoPartShown(char lineBreak)
    {
        // Arrange
        var text = "PublicKey = " + Key + lineBreak + "PrivateKey = " + Key[..19] + lineBreak + Key[19..38] + lineBreak + Key[38..];

        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(text);

        // Assert
        Assert.Equal(
            "PublicKey = " + Key + lineBreak + "PrivateKey = " + Dots(19) + lineBreak + Dots(19) + lineBreak + Dots(Key.Length - 38),
            drawn);
    }

    [Fact]
    public void AKeyAfterThePublicKey_IsDots()
    {
        // Arrange
        var line = "PublicKey = " + Key + " # " + Key;

        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(line);

        // Assert
        Assert.Equal("PublicKey = " + Key + " # " + Dots(Key.Length), drawn);
    }

    [Fact]
    public void TheDrawnText_HasTheSameLengthAndLineBreaks()
    {
        // Arrange
        var text = string.Join('\n', _fixture.CreateMany<string>()) + "\nPrivateKey = " + Key + "\r\n\r\n";

        // Act
        var drawn = LinuxVpnProfileRedaction.Redact(text);

        // Assert
        Assert.Equal(text.Length, drawn.Length);
        Assert.Equal(
            text.Select((c, i) => c is '\r' or '\n' ? i : -1),
            drawn.Select((c, i) => c is '\r' or '\n' ? i : -1));
    }
}
