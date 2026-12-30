using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// The one routing policy for first-party API-host clients (Auth0 sign-in, the games API,
/// stream-health reports, remote compute, the LocalService update catalogue) and, with
/// <c>requiresToken: false</c>, the token-less BBC fixtures and VPN relay list clients. Decided per
/// request, at send time:
/// <list type="bullet">
/// <item>VPN route verified up and connected (<see cref="VpnConnectionState.Connected"/> with an
/// active transport) and the request carries an access token: through the VPN transport.</item>
/// <item>VPN off, not connected, reconnecting, or the exit down: direct, over the ordinary gateway.
/// First-party calls are never blocked by the fail-closed dialer.</item>
/// <item>Token exception: a device using another device's exit cannot use it without a valid Auth0
/// token, so the token refresh and sign-in requests, and any request sent while no access token is
/// available (no bearer header, the token handler having none to attach), go direct even when the
/// VPN is up. Once a token exists, calls go through the VPN again. Routing these through the exit
/// made the refresh need the very token it was fetching ("Can't reach the games service while VPN
/// is on").</item>
/// </list>
/// <c>requiresToken: false</c> (BBC fixtures, Client#232, and the VPN provider's public relay list, Client#457): there is no token to wait for, so every
/// request goes through the VPN while the route is verified up and direct otherwise, never fail-closed.
/// Stream, candidate, playback and probe traffic does not use this policy and stays
/// fail-closed. Owner decision, 10 Dec 2026; see docs/VPN_PLAN.md. The Client's link to LocalService
/// is on the LAN and never takes the VPN transport (Client#454).
/// </summary>
public sealed class FirstPartyApiRoutingHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker _viaVpn;
    private readonly HttpMessageInvoker _direct;
    private readonly Func<bool> _vpnRouteUp;
    private readonly bool _issuesTokens;
    private readonly bool _requiresToken;

    /// <param name="viaVpn">Handler whose dialer uses the VPN transport.</param>
    /// <param name="direct">Handler with no VPN transport (ordinary gateway).</param>
    /// <param name="vpnRouteUp">True only while the VPN is connected and its route is verified.</param>
    /// <param name="requiresToken">
    /// True (the default) for API-host clients: only a request with a bearer token goes through the VPN.
    /// False for token-less metadata clients (the BBC fixtures): every request goes through the VPN while it
    /// is verified up and direct otherwise, never blocked by the fail-closed dialer.
    /// </param>
    /// <param name="issuesTokens">
    /// True for the Auth0 sign-in client: every request is part of obtaining or refreshing the
    /// token (including a userinfo call that may carry an expired one), so it always goes direct.
    /// </param>
    public FirstPartyApiRoutingHandler(
        HttpMessageHandler viaVpn,
        HttpMessageHandler direct,
        Func<bool> vpnRouteUp,
        bool issuesTokens = false,
        bool requiresToken = true)
    {
        _viaVpn = new HttpMessageInvoker(viaVpn ?? throw new ArgumentNullException(nameof(viaVpn)));
        _direct = new HttpMessageInvoker(direct ?? throw new ArgumentNullException(nameof(direct)));
        _vpnRouteUp = vpnRouteUp ?? throw new ArgumentNullException(nameof(vpnRouteUp));
        _issuesTokens = issuesTokens;
        _requiresToken = requiresToken;
    }

    /// <summary>The route this request takes right now.</summary>
    public bool UsesVpn(HttpRequestMessage request) =>
        !_issuesTokens
        && (!_requiresToken || request.Headers.Authorization is { Parameter.Length: > 0 })
        && _vpnRouteUp();

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        (UsesVpn(request) ? _viaVpn : _direct).SendAsync(request, cancellationToken);

    protected override HttpResponseMessage Send(
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        (UsesVpn(request) ? _viaVpn : _direct).Send(request, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _viaVpn.Dispose();
            _direct.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Builds the policy handler for a registered client. The one place a first-party client gets
    /// its primary handler; <c>FirstPartyHttpClientsRoutingTests</c> lists every client that uses it.
    /// </summary>
    public static HttpMessageHandler Create(
        IServiceProvider services,
        bool ignoreSslCertificateErrors = false,
        bool issuesTokens = false,
        ILocalServiceTrust? localServiceTrust = null,
        bool requiresToken = true)
    {
        var resolver = (IHostNameResolver)services.GetService(typeof(IHostNameResolver))!;
        var transport = (IVpnClientTransport)services.GetService(typeof(IVpnClientTransport))!;
        return new FirstPartyApiRoutingHandler(
            DualStackSocketsHttpHandler.CreateSwitchable(
                ignoreSslCertificateErrors: ignoreSslCertificateErrors,
                hostNameResolver: resolver,
                vpnTransport: transport,
                localServiceTrust: localServiceTrust),
            DualStackSocketsHttpHandler.CreateSwitchable(
                ignoreSslCertificateErrors: ignoreSslCertificateErrors,
                hostNameResolver: resolver,
                vpnTransport: null,
                localServiceTrust: localServiceTrust),
            () => transport.IsActive
                  && (services.GetService(typeof(IVpnCoordinator)) as IVpnCoordinator)?.ConnectionState
                  == VpnConnectionState.Connected,
            issuesTokens,
            requiresToken);
    }
}
