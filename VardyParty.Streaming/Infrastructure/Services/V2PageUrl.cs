using VardyParty.LocalService.V2;
using Stream = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming;

/// <summary>
/// Catalog-driven V2 (= mp) helpers. Strategy comes from
/// <see cref="Stream.ResolutionStrategy"/> / <see cref="Stream.Source"/> — not page hosts.
/// Shared rewrite logic lives in NuGet <c>VardyParty.LocalService.V2</c>.
/// </summary>
public static class V2PageUrl
{
    /// <summary>Capability LocalService 1.2+ advertises for the V2 harvest (<see cref="EndpointV2"/>).</summary>
    public const string CapabilityV2Chrome = "v2.chrome";

    /// <summary>Capability older LocalService versions advertise for the V2 harvest (<see cref="EndpointLegacyMp"/>).</summary>
    public const string CapabilityMpChrome = "mp.chrome";

    /// <summary>V2 harvest route of LocalService 1.2+ (it has no <c>/mp</c>).</summary>
    public const string EndpointV2 = "/v2";

    /// <summary>Legacy V2 harvest route of LocalService before 1.2. Throughout the Client "POST /mp" is the protocol name for either route.</summary>
    public const string EndpointLegacyMp = "/mp";

    public static bool IsV2Stream(Stream stream) =>
        StreamStrategy.IsV2(stream.ResolutionStrategy, stream.Source);

    public static bool IsV2(string? resolutionStrategy, string? source = null) =>
        StreamStrategy.IsV2(resolutionStrategy, source);

    public static bool UseV2Endpoint(
        string? resolutionStrategy,
        string? source,
        IEnumerable<string>? capabilities) =>
        IsV2(resolutionStrategy, source)
        && SupportsV2Chrome(capabilities);

    /// <summary>LocalService 1.2+ advertises <c>v2.chrome</c>; older services advertise <c>mp.chrome</c>.</summary>
    public static bool SupportsV2Chrome(IEnumerable<string>? capabilities) =>
        capabilities?.Any(c =>
            string.Equals(c, CapabilityV2Chrome, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c, CapabilityMpChrome, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// Route of the V2 harvest: <c>/v2</c> when the service advertises <c>v2.chrome</c>
    /// (LocalService 1.2+ has no <c>/mp</c>), else the legacy <c>/mp</c>.
    /// </summary>
    public static string EndpointPath(IEnumerable<string>? capabilities) =>
        capabilities?.Any(c => string.Equals(c, CapabilityV2Chrome, StringComparison.OrdinalIgnoreCase)) == true
            ? EndpointV2
            : EndpointLegacyMp;
}
