using System.Net.Sockets;

namespace VardyParty.Kernel;

/// <summary>
/// Classifies an exception from a remote call as a network-level failure:
/// the service could not be reached, as opposed to it answering with an error.
/// Kept in the Kernel so the HTTP client and the catalog agree and neither
/// needs to know about the VPN (a blocked VPN route surfaces here as an
/// <see cref="IOException"/>).
/// </summary>
public static class NetworkFailure
{
    /// <summary>
    /// True for connect / socket failures, an <see cref="HttpRequestException"/>
    /// without an HTTP status, timeouts, and any <see cref="IOException"/>
    /// (including the VPN's fail-closed "tunnel is not connected"). False for
    /// anything that carries an HTTP status, and for a cancellation the caller
    /// asked for.
    /// </summary>
    /// <param name="exception">The failure to classify.</param>
    /// <param name="callerCancellation">
    /// The caller's own token. A cancellation while it is signalled is the
    /// caller leaving, not a failure; any other cancellation is a timeout.
    /// </param>
    public static bool IsUnreachable(Exception? exception, CancellationToken callerCancellation = default)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ApiUnreachableException:
                    return true;
                case ApiUnauthorizedException or ApiForbiddenException or ApiSystemDownException:
                    return false;
                case HttpRequestException { StatusCode: not null }:
                    return false;
                case HttpRequestException:
                case SocketException:
                case IOException:
                case TimeoutException:
                    return true;
                case OperationCanceledException:
                    return !callerCancellation.IsCancellationRequested;
                case AggregateException aggregate:
                    return aggregate.InnerExceptions.Any(inner => IsUnreachable(inner, callerCancellation));
            }
        }

        return false;
    }
}
