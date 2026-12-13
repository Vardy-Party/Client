namespace VardyParty.Protocol.Conformance.Tests.Scenarios;

/// <summary>Binary-to-binary scenarios run one at a time: each starts real processes and sockets.</summary>
[CollectionDefinition(nameof(BinaryCollection), DisableParallelization = true)]
public sealed class BinaryCollection;
