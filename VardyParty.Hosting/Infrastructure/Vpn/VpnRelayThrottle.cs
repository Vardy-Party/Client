namespace VardyParty.Hosting;

/// <summary>
/// One shared byte budget for everything the exit device relays for LocalService's browser.
/// A scraper page that downloads freely (ad scripts, fonts, even video) used the TV's CPU and
/// Wi-Fi while it was playing a stream (12 Dec 2026): relayed downloads wait their turn here,
/// the stream the device plays does not (it never goes through the carrier).
/// Callers that take bytes are delayed in arrival order by the debt they leave.
/// </summary>
public sealed class VpnRelayThrottle(long bytesPerSecond = VpnRelayThrottle.DefaultBytesPerSecond, TimeProvider? time = null)
{
    /// <summary>About 12 Mbit/s for all relays together.</summary>
    public const long DefaultBytesPerSecond = 1_500_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly double _rate = Math.Max(1, bytesPerSecond);
    private readonly double _burst = Math.Max(1, bytesPerSecond) / 4;
    private readonly object _gate = new();
    private double _tokens = Math.Max(1, bytesPerSecond) / 4;
    private long _stamp = (time ?? TimeProvider.System).GetTimestamp();

    /// <summary>Takes <paramref name="bytes"/> from the budget, waiting while it is in debt.</summary>
    public Task WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        TimeSpan wait;
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            var elapsed = _time.GetElapsedTime(_stamp, now).TotalSeconds;
            _stamp = now;
            _tokens = Math.Min(_burst, _tokens + (elapsed * _rate)) - bytes;
            wait = _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _rate);
        }

        return wait == TimeSpan.Zero ? Task.CompletedTask : Task.Delay(wait, _time, cancellationToken);
    }
}
