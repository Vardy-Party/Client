namespace VardyParty.Kernel;

/// <summary>Which kind of VPN refusal LocalService answered with (its 503 body).</summary>
public enum VpnRefusalKind
{
    /// <summary>No live exit for this Client yet ("vpn exit is offline"): it may be coming up or being taken over.</summary>
    ExitOffline,

    /// <summary>LocalService has never stored a VPN profile ("no vpn profile on this local-service").</summary>
    NoProfile,

    /// <summary>The exit is up, but the egress guard could not verify its network. Use VPN off is not the fix.</summary>
    EgressNotChecked,

    /// <summary>The egress guard compared the exit with the host and refused it (same address, same network, not a provider exit).</summary>
    EgressRefused,
}

/// <summary>One LocalService VPN refusal: its kind, the viewer text, and the raw code for the log.</summary>
/// <param name="Kind">What kind of refusal this is.</param>
/// <param name="Text">Viewer wording: no key material, no provider name, no raw reason code.</param>
/// <param name="Code">The raw service error / reason code, for logs only.</param>
public sealed record VpnRefusal(VpnRefusalKind Kind, string Text, string Code);

/// <summary>
/// The one table that turns every refusal and verification code LocalService can return
/// (<c>VpnPlaybackGate</c> errors, <c>VpnEgressGuard</c> reasons and details) into viewer
/// wording. Shared by the play refusal and the "Run VPN diagnostics" line so the two never
/// disagree. The raw code stays in the log only.
/// </summary>
public static class VpnRefusalText
{
    public const string ExitOfflineError = "vpn exit is offline";
    public const string NoProfileError = "no vpn profile on this local-service";
    public const string EgressNotVerifiedError = "vpn egress not verified";

    /// <summary>The local service would not store the profile; <paramref name="reason"/> is its own sentence.</summary>
    public static string ProfileRefused(string reason) =>
        "This computer's local service refused the VPN profile: " + reason.Trim().TrimEnd('.') + ". Or turn Use VPN off.";

    public const string EgressUnverifiedReason = "egress-unverified";
    public const string EgressBaselineUnavailableReason = "egress-baseline-unavailable";
    public const string EgressNetworkUnknownReason = "egress-network-unknown";
    public const string EgressExitNetworkUnknownReason = "egress-exit-network-unknown";
    public const string EgressProviderUnavailableReason = "egress-provider-unavailable";
    public const string EgressSameAddressReason = "egress-same-address";
    public const string EgressSameNetworkReason = "egress-same-network";
    public const string EgressNotAProviderExitReason = "egress-not-a-provider-exit";

    public const string ExitOfflineText = "Waiting for the VPN exit to come up. Try again in a moment.";
    public const string NoProfileText = "This computer's local service has no VPN profile yet. Choose a WireGuard profile, or turn Use VPN off.";

    public const string EgressUnverifiedText =
        "The VPN exit is up, but its network could not be verified (no usable answer from the IP check). Turning Use VPN off will not fix this; try again shortly.";

    public const string EgressBaselineUnavailableText =
        "The VPN exit is up, but the local service could not read its own real address to compare it with. Check that computer's internet connection, then try again.";

    public const string EgressNetworkUnknownText =
        "The VPN exit is up, but the local service could not work out which networks to compare. Try again shortly.";

    public const string EgressExitNetworkUnknownText =
        "The VPN exit is up, but no network could be identified for the exit or for the local service computer. Try again shortly.";

    public const string EgressProviderUnavailableText =
        "The VPN exit is up, but the VPN provider did not confirm it as one of its exits. Try again shortly.";

    public const string EgressSameAddressText =
        "Refused: the VPN exit address is the same as the local service computer's real address, so traffic is not leaving through the VPN.";

    public const string EgressSameNetworkText =
        "Refused: the VPN exit is on the same network as the local service computer, so it cannot be told apart from the real connection. Pick a profile on another network.";

    public const string EgressNotAnExitText =
        "Refused: the VPN provider says the address traffic leaves from is not one of its exits.";

    public const string EgressGenericText =
        "The VPN exit is up, but local-service refused it because its network could not be verified. Turning Use VPN off will not fix this.";

    /// <summary>
    /// The refusal for a 503 body's <c>error</c>, with its optional <c>reason</c> and <c>detail</c>.
    /// Null when <paramref name="error"/> is not a VPN refusal.
    /// </summary>
    public static VpnRefusal? Describe(string? error, string? reason = null, string? detail = null)
    {
        var text = error?.Trim();
        if (string.Equals(text, ExitOfflineError, StringComparison.OrdinalIgnoreCase))
        {
            return new VpnRefusal(VpnRefusalKind.ExitOffline, ExitOfflineText, ExitOfflineError);
        }

        if (string.Equals(text, NoProfileError, StringComparison.OrdinalIgnoreCase))
        {
            return new VpnRefusal(VpnRefusalKind.NoProfile, NoProfileText, NoProfileError);
        }

        if (!string.Equals(text, EgressNotVerifiedError, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var (kind, viewer) = DescribeEgress(reason, detail);
        var code = string.IsNullOrWhiteSpace(reason) ? EgressNotVerifiedError : EgressNotVerifiedError + " (" + reason.Trim() + ")";
        return new VpnRefusal(kind, viewer, code);
    }

    /// <summary>
    /// Viewer wording for an egress-guard result given its reason code, or, when there is no code it knows (an older
    /// local-service sends none for same address, same network and not a provider exit), its detail line. Also reads a code
    /// written at the start of a detail line (<c>egress-unverified: no IP echo ...</c>), the form the
    /// self-test hop carries.
    /// </summary>
    public static (VpnRefusalKind Kind, string Text) DescribeEgress(string? reason, string? detail)
    {
        var code = reason?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            code = LeadingCode(detail);
        }

        switch (code?.ToLowerInvariant())
        {
            case EgressUnverifiedReason:
                return (VpnRefusalKind.EgressNotChecked, EgressUnverifiedText);
            case EgressBaselineUnavailableReason:
                return (VpnRefusalKind.EgressNotChecked, EgressBaselineUnavailableText);
            case EgressNetworkUnknownReason:
                return (VpnRefusalKind.EgressNotChecked, EgressNetworkUnknownText);
            case EgressExitNetworkUnknownReason:
                return (VpnRefusalKind.EgressNotChecked, EgressExitNetworkUnknownText);
            case EgressProviderUnavailableReason:
                return (VpnRefusalKind.EgressNotChecked, EgressProviderUnavailableText);
            case EgressSameAddressReason:
                return (VpnRefusalKind.EgressRefused, EgressSameAddressText);
            case EgressSameNetworkReason:
                return (VpnRefusalKind.EgressRefused, EgressSameNetworkText);
            case EgressNotAProviderExitReason:
                return (VpnRefusalKind.EgressRefused, EgressNotAnExitText);
        }

        if (detail is not null)
        {
            if (detail.Contains("equals this host's direct IP", StringComparison.OrdinalIgnoreCase))
            {
                return (VpnRefusalKind.EgressRefused, EgressSameAddressText);
            }

            if (detail.Contains("own country and network", StringComparison.OrdinalIgnoreCase))
            {
                return (VpnRefusalKind.EgressRefused, EgressSameNetworkText);
            }

            if (IsNotAnExit(detail))
            {
                return (VpnRefusalKind.EgressRefused, EgressNotAnExitText);
            }
        }

        return (VpnRefusalKind.EgressNotChecked, EgressGenericText);
    }

    /// <summary>
    /// Viewer wording for an <c>egress.probe</c> self-test failure detail, or null when the detail is
    /// not one the egress guard writes (then the caller shows it as it is).
    /// </summary>
    public static string? DescribeEgressDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        var (_, text) = DescribeEgress(null, detail);
        var recognised = LeadingCode(detail) is not null
                         || detail.Contains("equals this host's direct IP", StringComparison.OrdinalIgnoreCase)
                         || detail.Contains("own country and network", StringComparison.OrdinalIgnoreCase)
                         || IsNotAnExit(detail);
        return recognised ? text : null;
    }

    /// <summary>
    /// The provider says the address is not one of its exits. The strings local-service really sends: the self-test probe
    /// writes <c>egress IP &lt;ip&gt; is not leaving through the VPN exit</c>; the guard's own default is
    /// <c>egress IP is not a VPN exit</c>.
    /// </summary>
    private static bool IsNotAnExit(string detail) =>
        detail.Contains("is not leaving through the VPN exit", StringComparison.OrdinalIgnoreCase)
        || detail.Contains("is not a VPN exit", StringComparison.OrdinalIgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex Addresses = new(
        @"(?:[0-9a-fA-F]{0,4}:){2,7}(?:(?:\d{1,3}\.){3}\d{1,3}|[0-9a-fA-F]{0,4})|(?:\d{1,3}\.){3}\d{1,3}",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Replaces every IPv4 / IPv6 address in <paramref name="text"/> with "an address": a refusal line never shows one.</summary>
    public static string RedactAddresses(string text) => Addresses.Replace(text, "an address");

    private static string? LeadingCode(string? detail)
    {
        var text = detail?.TrimStart();
        if (string.IsNullOrEmpty(text) || !text.StartsWith("egress-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var end = text.IndexOf(':');
        return end > 0 ? text[..end].Trim() : null;
    }
}
