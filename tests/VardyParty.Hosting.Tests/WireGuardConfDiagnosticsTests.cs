using System;
using System.Linq;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class WireGuardConfDiagnosticsTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Validate_WhenFullMullvadConf_ReturnsNull()
    {
        // Arrange
        var privateKey = Convert.ToBase64String(new byte[32]);
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        var conf = $"""
            [Interface]
            # Device: Blue Heron
            PrivateKey = {privateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {publicKey}
            Endpoint = 192.0.2.10:51820
            """;
        _ = _fixture.Create<string>();

        // Act
        var error = WireGuardConfDiagnostics.Validate(conf);
        var endpoint = WireGuardConfDiagnostics.DescribeEndpoint(conf);

        // Assert
        Assert.Null(error);
        Assert.Equal("192.0.2.10:51820", endpoint);
    }

    [Fact]
    public void Validate_WhenPrivateKeyMissing_NamesTheField()
    {
        // Arrange
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        var conf = $"""
            [Interface]
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {publicKey}
            Endpoint = 192.0.2.10:51820
            """;

        // Act
        var error = WireGuardConfDiagnostics.Validate(conf);

        // Assert
        Assert.Equal("WireGuard profile is missing Interface PrivateKey", error);
    }

    [Fact]
    public void Validate_NeverEchoesKeyMaterialInTheError()
    {
        // Arrange
        var privateKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
        var conf = "[Interface]\nPrivateKey = " + privateKey + "\nAddress = 10.64.0.2/32\n";

        // Act
        var error = WireGuardConfDiagnostics.Validate(conf);

        // Assert
        Assert.NotNull(error);
        Assert.DoesNotContain(privateKey, error, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateKey = ", error, StringComparison.Ordinal);
    }
}
