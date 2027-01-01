using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// The server to start this device's tunnel on instead of the saved one. <see cref="Hold"/> keeps a Find
/// waiting until the new route is settled; <see cref="NotJudged"/> says the server was never tried after all.
/// </summary>
public sealed record VpnStartServerPick(string Conf, IDisposable Hold, Action NotJudged);

/// <summary>
/// Chooses the server for the first tunnel this process starts, and names a profile's server (Client#457).
/// </summary>
public interface IVpnStartServer
{
    /// <summary>Null: start on <paramref name="conf"/> as it is.</summary>
    Task<VpnStartServerPick?> PickAsync(string conf, CancellationToken cancellationToken);

    /// <summary>
    /// The server and place behind a relay key or address, for the diagnostics line; null when the provider's
    /// list does not say.
    /// </summary>
    Task<string?> DescribeAsync(string? publicKey, string? endpointHost, CancellationToken cancellationToken);
}

/// <summary>
/// The server last tried for a recommendation, shared by the start and <see cref="VpnServerFollower"/> so
/// that one that carried nothing is not tried again for <see cref="VpnServerFollower.RetryAfter"/>.
/// </summary>
public sealed class VpnServerMemory
{
    private readonly object _gate = new();
    private string? _tried;
    private DateTimeOffset _triedAt = DateTimeOffset.MinValue;

    public bool TriedRecently(string server, DateTimeOffset now)
    {
        lock (_gate)
        {
            return string.Equals(server, _tried, StringComparison.OrdinalIgnoreCase)
                && now - _triedAt < VpnServerFollower.RetryAfter;
        }
    }

    /// <summary>Records <paramref name="server"/> as tried. Run the result when it turns out not to have been.</summary>
    public Action Note(string server, DateTimeOffset now)
    {
        lock (_gate)
        {
            var before = (_tried, _triedAt);
            _tried = server;
            _triedAt = now;
            return () =>
            {
                lock (_gate)
                {
                    (_tried, _triedAt) = before;
                }
            };
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _tried = null;
        }
    }
}

/// <summary>
/// Client#457: at start the recommendation and the provider's relay list are read without waiting for the VPN,
/// for at most <see cref="AnswerBudget"/>, so that the tunnel connects once: to the recommended server, else to
/// the saved one. A profile picked by hand is never replaced. The relay list comes through a factory because
/// the reader watches the coordinator that asks here.
/// </summary>
public sealed class VpnStartServer(
    IBestVpnServerApi api,
    Func<IVpnRelayList> relayList,
    IVpnUsePreferencesStore preferences,
    ViewingActivity activity,
    VpnServerMemory tries,
    ChangeVersions versions,
    ILogger<VpnStartServer> logger,
    Func<IVpnProfileLibrary?>? library = null,
    TimeProvider? time = null) : IVpnStartServer
{
    /// <summary>The longest the first tunnel waits for the recommendation and the relay list.</summary>
    public static readonly TimeSpan AnswerBudget = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<VpnStartServerPick?> PickAsync(string conf, CancellationToken cancellationToken)
    {
        // Nothing is asked for when nothing could be changed by the answer.
        if (preferences.LoadServerPickedByHand() || WireGuardConfDiagnostics.DescribePeerPublicKey(conf) is null)
        {
            return null;
        }

        try
        {
            var (answer, relays) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var server = answer.Server;
            if (preferences.LoadServerPickedByHand()
                || versions.IsOlderThanRecent(
                    ChangeVersions.VpnBestServer, answer.Version, VpnServerFollower.OlderAnswerIgnoredFor))
            {
                return null;
            }

            // As VpnServerFollower does: an answer older than this one is not to move away from it.
            if (answer.Version > 0)
            {
                versions.Report(new Dictionary<string, long> { [ChangeVersions.VpnBestServer] = answer.Version });
            }

            if (string.IsNullOrWhiteSpace(server)
                || relays is null
                || WireGuardPeerSwap.Move(conf, relays, server) is not { } moved
                || tries.TriedRecently(server, _time.GetUtcNow())
                || activity.TryBeginSwitch() is not { } hold)
            {
                return null;
            }

            try
            {
                if (library?.Invoke() is { } saved)
                {
                    // The saved entry keeps its name and its own server, and knows this one is it too.
                    await saved.KeepServerVariantAsync(conf, moved, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                hold.Dispose();
                throw;
            }

            logger.LogInformation("Connecting the VPN to the recommended server {Server}", VpnLogText.Clean(server));
            return new VpnStartServerPick(moved, hold, tries.Note(server, _time.GetUtcNow()));
        }
        catch (TimeoutException)
        {
            logger.LogInformation(
                "The recommended VPN server was not known within {Seconds}s; connecting to the saved one",
                (int)AnswerBudget.TotalSeconds);
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The tunnel is never held up by the recommendation.
            logger.LogWarning("Asking for the recommended VPN server failed ({ExceptionType})", ex.GetType().Name);
            return null;
        }
    }

    public async Task<string?> DescribeAsync(string? publicKey, string? endpointHost, CancellationToken cancellationToken)
    {
        try
        {
            var relays = await relayList().GetRelaysAsync(cancellationToken)
                .WaitAsync(AnswerBudget, _time, cancellationToken)
                .ConfigureAwait(false);
            var relay = relays is null ? null : WireGuardRelayList.Find(relays, publicKey, endpointHost);
            return relay is null
                ? null
                : new VpnExitDescription(null, null, relay.Hostname, relay.City, relay.Country).ExitLabel;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Both at once, and neither waits for the VPN. Throws <see cref="TimeoutException"/> past the budget.</summary>
    private async Task<(BestVpnServerAnswer, IReadOnlyList<MullvadRelay>?)> ReadAsync(CancellationToken cancellationToken)
    {
        var abandoned = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Never cancelled, only no longer waited for: the sign-in handler links a token refresh to the
        // request's token, and cancelling a refresh in flight can lose the new refresh token.
        var answer = api.GetAsync(CancellationToken.None);
        var relays = relayList().GetRelaysAsync(abandoned.Token);
        var both = Task.WhenAll(answer, relays);
        // The source is released once both have ended, also when nothing waited for them.
        _ = both.ContinueWith(
            ended =>
            {
                _ = ended.Exception;
                abandoned.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            await both.WaitAsync(AnswerBudget, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await abandoned.CancelAsync().ConfigureAwait(false);
            throw;
        }

        return (await answer.ConfigureAwait(false), await relays.ConfigureAwait(false));
    }
}
