namespace VardyParty.Ports;

/// <summary>One saved profile as the viewer sees it: a name, never its contents.</summary>
public sealed record SavedVpnProfile(string Id, string Name, bool InUse)
{
    public const int MaxNameLength = 40;

    /// <summary>The tunnel runs this profile on the recommended server, not the one written in it.</summary>
    public bool OnRecommendedServer { get; init; }

    public string Label => InUse ? Name + " (in use)" : Name;
}

/// <summary>Secure storage for the saved profiles. The text holds private keys.</summary>
public interface IVpnProfileVault
{
    Task<string?> ReadAsync(CancellationToken cancellationToken = default);

    Task WriteAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>Asks the viewer to name a profile that carries no name; null or blank keeps the suggestion.</summary>
public interface IVpnProfileNamePrompt
{
    Task<string?> AskAsync(string suggestion, CancellationToken cancellationToken);
}

/// <summary>Every profile added by scan or file, to pick from.</summary>
public interface IVpnProfileLibrary
{
    /// <summary>The saved profiles, including the one this device was already using.</summary>
    Task<IReadOnlyList<SavedVpnProfile>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Saves a profile once; adding the same one again keeps the first entry and its name.</summary>
    Task AddAsync(
        string conf,
        string? fileName = null,
        IVpnProfileNamePrompt? prompt = null,
        CancellationToken cancellationToken = default);

    Task<string?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task RemoveAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that <paramref name="moved"/> is the saved profile <paramref name="running"/> on another
    /// server, so it is not listed as a new profile. Does nothing when <paramref name="running"/> is not saved.
    /// </summary>
    Task KeepServerVariantAsync(string running, string moved, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>Every form of one saved profile: as added, and on the servers it was moved to.</summary>
    async Task<IReadOnlyList<string>> GetAllFormsAsync(string id, CancellationToken cancellationToken = default) =>
        await GetAsync(id, cancellationToken).ConfigureAwait(false) is { } conf ? [conf] : [];
}
