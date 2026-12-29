namespace VardyParty.Kernel;

public class StreamResolutionOutcome
{
    public bool UserClosed { get; set; }
    public bool NoWorkingStreams { get; set; }

    /// <summary>
    /// The orchestrator could not begin because the previous resolution
    /// session was still holding the start gate when the bounded wait ran
    /// out. Nothing was resolved; hosts must surface this instead of
    /// treating it as a silent no-op.
    /// </summary>
    public bool StartRefused { get; set; }

    /// <summary>
    /// Local LAN play service is not running or unreachable on the network.
    /// Surfaced explicitly so hosts do not confuse it with catalog stream failures.
    /// </summary>
    public bool LocalServiceUnavailable { get; set; }

    /// <summary>
    /// The local service is up but has not answered yet. Not "unavailable", and no verdict on any stream.
    /// </summary>
    public bool LocalServiceSlow { get; set; }

    /// <summary>
    /// Why <see cref="LocalServiceUnavailable"/>, when the service is there but its certificate (or plain HTTP)
    /// was refused; null when nothing was refused.
    /// </summary>
    public string? LocalServiceRefusal { get; set; }

    /// <summary>
    /// This Client wants VPN, but LocalService has no live exit for it and refused every ask. The service is
    /// healthy and no row was tested, failed or dropped; the viewer should try again once the exit is up.
    /// </summary>
    public bool VpnRefused { get; set; }

    /// <summary>Viewer wording for the refusal behind <see cref="VpnRefused"/>; null means the generic text.</summary>
    public string? VpnRefusalText { get; set; }

    /// <summary>
    /// The video engine cannot run on this machine (<see cref="PlaybackResult.IsPlayerUnavailable"/>).
    /// No row was reported or dropped and candidate testing was stopped; the viewer-facing text
    /// is on <see cref="PlaybackResult"/>.
    /// </summary>
    public bool PlayerUnavailable { get; set; }

    /// <summary>
    /// Set when a paired remote compute host was used and failed. The text
    /// already names the component, the reason, and the correlation id.
    /// </summary>
    public string? RemoteComputeError { get; set; }

    /// <summary>
    /// Rows still unresolved after the re-queue passes because the local
    /// service never answered. They were not reported or marked failed.
    /// </summary>
    public int DeferredStreamCount { get; set; }

    /// <summary>
    /// Rows whose CDN could not be reached and were still unreachable when the
    /// session ended (or the game stopped being live). Never reported or dropped.
    /// </summary>
    public int CdnUnreachableStreamCount { get; set; }

    public PlaybackResult? PlaybackResult { get; set; }
}
