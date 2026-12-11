namespace VardyParty.Playback;

/// <summary>
/// Watches the facts an <see cref="IMediaEngine"/> raises, without taking part in playback.
/// <see cref="DelegatingMediaEngine"/> calls it before the engine event reaches the session, and
/// swallows anything it throws: an observer can measure, but it can never change the outcome.
/// </summary>
public interface IMediaEngineObserver
{
    void OnEngineEvent(MediaEngineEvent engineEvent);
}
