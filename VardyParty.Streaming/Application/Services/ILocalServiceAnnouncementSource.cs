namespace VardyParty.Streaming;

/// <summary>
/// A discovery reply as the Client received it: the replying host and the reply JSON
/// (<c>type</c>, <c>httpPort</c>, <c>httpsPort</c>, <c>certSha256</c>, <c>instanceId</c>,
/// <c>capabilities</c>, <c>version</c>). Unauthenticated, like a UDP reply.
/// </summary>
public sealed record LocalServiceAnnouncement(string Host, string Json);

/// <summary>
/// Replaces the UDP broadcast as the way the Client hears from Servers. Announcements still
/// go through the same endpoint and pin policy. The app heads never register one; headless
/// hosts and protocol conformance runs do.
/// </summary>
public interface ILocalServiceAnnouncementSource
{
    Task<IReadOnlyList<LocalServiceAnnouncement>> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>Announcements set by the host (latest wins); empty means no Server answers.</summary>
public sealed class StaticLocalServiceAnnouncementSource : ILocalServiceAnnouncementSource
{
    private volatile IReadOnlyList<LocalServiceAnnouncement> _current = [];

    public void Set(params LocalServiceAnnouncement[] announcements) => _current = announcements;

    public Task<IReadOnlyList<LocalServiceAnnouncement>> ReceiveAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_current);
}
