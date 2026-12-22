using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Client#210: the stream, playback and probe clients must never leave on this device's own network while the
/// viewer wants VPN. The VPN transport only blocks once a route (or its block) is installed; a device that wants
/// VPN and has none would connect directly, so the request is refused here instead, failing as a blocked dial does.
/// </summary>
internal sealed class VpnWantedGuardHandler(Func<IVpnCoordinator?> vpn, IVpnClientTransport transport) : DelegatingHandler
{
    public const string BlockedMessage = "VPN is on but no exit is up; the request was not sent.";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (PlaybackSourcePolicy.MustRefuseDirect(vpn()?.WantsVpn == true, transport.IsActive))
        {
            throw new HttpRequestException(
                HttpRequestError.ConnectionError,
                BlockedMessage,
                new IOException(BlockedMessage));
        }

        return base.SendAsync(request, cancellationToken);
    }
}
