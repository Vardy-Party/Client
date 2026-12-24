using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Kernel;
using Xunit;

namespace VardyParty.Kernel.Tests;

/// <summary>Client#286: one rule for "the local-service did not answer".</summary>
public sealed class LocalServiceNoAnswerTests
{
    public static TheoryData<Exception, bool> Failures() => new()
    {
        // refused, no route, unknown name, reset (bare and nested) and timeouts
        { new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused)), true },
        { new HttpRequestException(HttpRequestError.ConnectionError, "no route", new SocketException((int)SocketError.HostUnreachable)), true },
        { new HttpRequestException(HttpRequestError.NameResolutionError, "no host"), true },
        { new HttpRequestException("sending failed", new IOException("reset", new SocketException((int)SocketError.ConnectionReset))), true },
        { new SocketException((int)SocketError.ConnectionReset), true },
        { new TaskCanceledException("timed out", new TimeoutException()), true },
        // an answer of some kind
        { new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"), false },
        { new HttpRequestException("pin", new AuthenticationException("The remote certificate is invalid.")), false },
        { new HttpRequestException(HttpRequestError.ConnectionError, "pin", new AuthenticationException("pin")), false },
        { new IOException("tls", new IOException("alert", new AuthenticationException("pin"))), false },
        { new HttpRequestException("server error", null, HttpStatusCode.InternalServerError), false },
        { new HttpRequestException(HttpRequestError.ResponseEnded, "closed early"), false },
        { new IOException("disk"), false },
        { new InvalidOperationException("local-service returned 503"), false },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void IsNoAnswer_CountsOnlyWhatNothingAnswered(Exception failure, bool expected)
    {
        // Arrange
        var caller = CancellationToken.None;

        // Act
        var actual = LocalServiceNoAnswer.IsNoAnswer(failure, caller);

        // Assert
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void IsNoAnswer_WhenTheCallerCancelled_CountsNothing()
    {
        // Arrange
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var aborted = new HttpRequestException("socket aborted", new SocketException(125));

        // Act
        var actual = LocalServiceNoAnswer.IsNoAnswer(aborted, caller.Token);

        // Assert
        Assert.False(actual);
    }
}
