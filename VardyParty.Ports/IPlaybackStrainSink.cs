namespace VardyParty.Ports;

/// <summary>
/// Hears that the stream on screen is loading or stalling, so stream testing can give it room
/// (docs/PROBE_SCHEDULING_RULES.md rule 16). Called about once a second while that lasts.
/// </summary>
public interface IPlaybackStrainSink
{
    /// <param name="backupReady">There is another stream in the pool that could be switched to now.</param>
    void NotePlaybackStrain(bool backupReady);

    /// <summary>The stream on screen is not loading or stalling and has not in the last 30s. Also about once a second.</summary>
    void NotePlaybackHealthy() { }
}
