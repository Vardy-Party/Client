using System.Text;

namespace VardyParty.Ports;

public enum VpnProfileInputKind
{
    /// <summary>The user closed the chooser without supplying anything.</summary>
    Cancelled,

    /// <summary>The user supplied profile text (from a file, a QR image or a paste).</summary>
    Text,

    /// <summary>The chooser could not run or the input could not be read; <see cref="VpnProfileInputResult.Error"/> says why.</summary>
    Failed,
}

/// <summary>
/// What a head's chooser produced. The profile text is a secret (it holds a
/// PrivateKey): <see cref="ToString"/> never prints it.
/// </summary>
public sealed record VpnProfileInputResult(VpnProfileInputKind Kind, string? Conf = null, string? Error = null)
{
    /// <summary>The chosen file's name, when there was one. Used to label a saved profile.</summary>
    public string? FileName { get; init; }

    public static VpnProfileInputResult Cancelled { get; } = new(VpnProfileInputKind.Cancelled);

    public static VpnProfileInputResult FromText(string conf) => new(VpnProfileInputKind.Text, conf);

    public static VpnProfileInputResult Failure(string error) => new(VpnProfileInputKind.Failed, Error: error);

    /// <summary>A dialog answer: null is Cancel, blank is an explicit error, anything else is the profile text.</summary>
    public static VpnProfileInputResult FromEntered(string? text) =>
        text is null
            ? Cancelled
            : string.IsNullOrWhiteSpace(text)
                ? Failure("Nothing was entered.")
                : FromText(text);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind);
        return true;
    }
}

/// <summary>
/// Asks the user for a WireGuard profile. Each head decides how (system file
/// picker, or a dialog that also takes pasted text where there is no picker).
/// </summary>
public interface IVpnProfileInput
{
    Task<VpnProfileInputResult> RequestAsync(CancellationToken cancellationToken = default);
}

/// <summary>Checks a profile before it is sent. Returns null when valid, else a reason that never contains key material.</summary>
public interface IVpnProfileValidator
{
    string? Validate(string? conf);
}
