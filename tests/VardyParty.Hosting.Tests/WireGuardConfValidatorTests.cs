using System;
using System.Linq;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.Hosting;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class WireGuardConfValidatorTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static string Key() => Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray());

    [Fact]
    public void Validate_WhenAFullFakeProfile_ReturnsNull()
    {
        // Arrange
        var sut = new WireGuardConfValidator();
        var conf = $"[Interface]\nPrivateKey = {Key()}\nAddress = 10.99.0.7/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {Key()}\nEndpoint = 192.0.2.1:51820\n";
        _ = _fixture.Create<string>();

        // Act
        var reason = sut.Validate(conf);

        // Assert
        Assert.Null(reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a profile")]
    public void Validate_WhenNotAProfile_ReturnsAReason(string conf)
    {
        // Arrange
        var sut = new WireGuardConfValidator();

        // Act
        var reason = sut.Validate(conf);

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void Validate_WhenPrivateKeyMissing_NamesTheFieldNotTheKey()
    {
        // Arrange
        var sut = new WireGuardConfValidator();
        var conf = $"[Interface]\nAddress = 10.99.0.7/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {Key()}\nEndpoint = 192.0.2.1:51820\n";

        // Act
        var reason = sut.Validate(conf);

        // Assert
        Assert.Equal("WireGuard profile is missing Interface PrivateKey", reason);
        Assert.DoesNotContain(Key(), reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AddVpnPlatform_RegistersTheValidatorForTheViewLayer()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddVpnPlatform(() => VpnPlatformProfile.Linux);

        // Act
        using var provider = services.BuildServiceProvider();
        var validator = provider.GetRequiredService<IVpnProfileValidator>();

        // Assert
        Assert.IsType<WireGuardConfValidator>(validator);
    }
}
