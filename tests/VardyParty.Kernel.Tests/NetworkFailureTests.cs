using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Kernel.Tests;

public class NetworkFailureTests
{
    [Theory]
    [InlineData("socket")]
    [InlineData("http-no-status")]
    [InlineData("http-wrapping-socket")]
    [InlineData("io-fail-closed")]
    [InlineData("timeout")]
    [InlineData("task-canceled")]
    [InlineData("unreachable")]
    [InlineData("aggregate")]
    public void IsUnreachable_ForNetworkLevelFailures_IsTrue(string kind)
    {
        // Arrange
        var failure = Build(kind);

        // Act
        var unreachable = NetworkFailure.IsUnreachable(failure);

        // Assert
        Assert.True(unreachable);
    }

    [Theory]
    [InlineData("http-500")]
    [InlineData("http-404")]
    [InlineData("unauthorized")]
    [InlineData("forbidden")]
    [InlineData("system-down")]
    [InlineData("invalid-operation")]
    [InlineData("json")]
    public void IsUnreachable_ForFailuresThatAnswered_IsFalse(string kind)
    {
        // Arrange
        var failure = Build(kind);

        // Act
        var unreachable = NetworkFailure.IsUnreachable(failure);

        // Assert
        Assert.False(unreachable);
    }

    [Fact]
    public void IsUnreachable_WhenTheCallerCancelled_IsFalse()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var failure = new TaskCanceledException("caller left");

        // Act
        var unreachable = NetworkFailure.IsUnreachable(failure, cts.Token);

        // Assert
        Assert.False(unreachable);
    }

    [Fact]
    public void IsUnreachable_WhenNull_IsFalse()
    {
        // Arrange

        // Act
        var unreachable = NetworkFailure.IsUnreachable(null);

        // Assert
        Assert.False(unreachable);
    }

    private static Exception Build(string kind) => kind switch
    {
        "socket" => new SocketException((int)SocketError.ConnectionRefused),
        "http-no-status" => new HttpRequestException("connection failed"),
        "http-wrapping-socket" => new HttpRequestException(
            "connection failed", new SocketException((int)SocketError.HostUnreachable)),
        "io-fail-closed" => new IOException("VPN tunnel is not connected."),
        "timeout" => new TimeoutException("timed out"),
        "task-canceled" => new TaskCanceledException("timed out"),
        "unreachable" => new ApiUnreachableException("gone"),
        "aggregate" => new AggregateException(new IOException("blocked")),
        "http-500" => new HttpRequestException("server error", null, HttpStatusCode.InternalServerError),
        "http-404" => new HttpRequestException("missing", null, HttpStatusCode.NotFound),
        "unauthorized" => new ApiUnauthorizedException("no token"),
        "forbidden" => new ApiForbiddenException("no role"),
        "system-down" => new ApiSystemDownException("down"),
        "invalid-operation" => new InvalidOperationException("bug"),
        "json" => new System.Text.Json.JsonException("bad body"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
