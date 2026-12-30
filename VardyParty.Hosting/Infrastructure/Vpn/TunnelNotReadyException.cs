namespace VardyParty.Hosting;

/// <summary>The tunnel program kept running without answering on its port in time.</summary>
public sealed class TunnelNotReadyException() : InvalidOperationException("The WireGuard tunnel program did not become ready.");
