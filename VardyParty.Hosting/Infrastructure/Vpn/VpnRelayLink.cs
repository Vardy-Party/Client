using System.Net.Sockets;
using System.Threading.Channels;

namespace VardyParty.Hosting;

/// <summary>
/// One relayed connection's exit side. Data from the websocket is queued here and written by the link's own
/// task, so a stream that is slow to take it cannot hold up the shared receive loop, and every other stream
/// with it (Client#185). The queue is bounded: a link that falls that far behind is dropped by the caller.
/// </summary>
internal sealed class VpnRelayLink : IDisposable
{
    /// <summary>Frames of at most <see cref="VpnRelayFrames.MaxPayload"/> bytes waiting to be written.</summary>
    internal const int QueuedFrames = 256;

    /// <summary>Longest a closed link is given to write what it already had.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(QueuedFrames) { SingleReader = true });

    private readonly CancellationTokenSource _stop = new();
    private readonly Action _writeFailed;

    public VpnRelayLink(Stream stream, Action writeFailed)
    {
        Stream = stream;
        _writeFailed = writeFailed;
        _ = Task.Run(WriteAsync);
    }

    public Stream Stream { get; }

    /// <summary>False when the queue is full or the link is closing.</summary>
    public bool TryQueue(byte[] payload) => _queue.Writer.TryWrite(payload);

    /// <summary>The other end closed: write what is queued, then close the stream.</summary>
    public void Finish()
    {
        _queue.Writer.TryComplete();
        _stop.CancelAfter(DrainTimeout);
    }

    /// <summary>Closes the stream now, dropping anything queued.</summary>
    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _stop.Cancel();
        Stream.Dispose();
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (var payload in _queue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                await Stream.WriteAsync(payload, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // A cancelled or disposed link is already being closed by whoever asked.
            if (!_stop.IsCancellationRequested)
            {
                _writeFailed();
            }
        }
        finally
        {
            Stream.Dispose();
        }
    }
}