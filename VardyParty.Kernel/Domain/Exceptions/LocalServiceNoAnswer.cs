using System.Net.Sockets;
using System.Security.Authentication;

namespace VardyParty.Kernel;

/// <summary>
/// The one rule for "the local-service did not answer" (Client#286), used by the play calls and the VPN calls
/// before counting a failure towards forgetting the endpoint. A refusal of any kind is an answer: an HTTP status,
/// sign-in, TLS or a certificate pin.
/// </summary>
public static class LocalServiceNoAnswer
{
    /// <summary>
    /// True when nothing answered: connection refused or reset, no route, a name that does not resolve, or a timeout.
    /// </summary>
    /// <param name="exception">The failure to classify.</param>
    /// <param name="callerCancellation">The caller's own token: leaving is not a failure of the service.</param>
    public static bool IsNoAnswer(Exception exception, CancellationToken callerCancellation = default)
    {
        if (callerCancellation.IsCancellationRequested)
        {
            return false;
        }

        var noAnswer = false;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                // Anywhere in the chain, these mean something was there to refuse.
                case AuthenticationException:
                case HttpRequestException { StatusCode: not null }:
                case HttpRequestException
                {
                    HttpRequestError: HttpRequestError.SecureConnectionError or HttpRequestError.InvalidResponse
                        or HttpRequestError.UserAuthenticationError or HttpRequestError.ProxyTunnelError
                        or HttpRequestError.ExtendedConnectNotSupported or HttpRequestError.VersionNegotiationError
                        or HttpRequestError.HttpProtocolError
                }:
                    return false;
                case HttpRequestException
                {
                    HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                }:
                case SocketException:
                case TimeoutException:
                case OperationCanceledException:
                    noAnswer = true;
                    break;
            }
        }

        return noAnswer;
    }
}
