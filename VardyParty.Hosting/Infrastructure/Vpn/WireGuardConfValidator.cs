using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>The shared profile check, as a port the view layer can use without referencing Hosting.</summary>
public sealed class WireGuardConfValidator : IVpnProfileValidator
{
    public string? Validate(string? conf) => WireGuardConfDiagnostics.Validate(conf);
}
