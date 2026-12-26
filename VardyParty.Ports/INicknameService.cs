namespace VardyParty.Ports;

public enum NicknameOutcome
{
    Ok,
    Taken,
    Invalid,
    Failed,
}

/// <summary>
/// <paramref name="Nickname"/> is the stored name (null for none) when
/// <paramref name="Outcome"/> is Ok; <paramref name="Error"/> is the API's
/// reason for an invalid one.
/// </summary>
public sealed record NicknameResult(NicknameOutcome Outcome, string? Nickname = null, string? Error = null);

/// <summary>The signed-in account's nickname (API docs/presence.md). Never throws for an HTTP failure.</summary>
public interface INicknameService
{
    Task<NicknameResult> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>A blank name releases the current one.</summary>
    Task<NicknameResult> SetAsync(string nickname, CancellationToken cancellationToken = default);
}
