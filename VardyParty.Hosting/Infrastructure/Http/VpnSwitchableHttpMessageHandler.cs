namespace VardyParty.Hosting;

/// <summary>
/// Wraps a <see cref="SocketsHttpHandler"/> and rotates to a fresh handler
/// whenever <see cref="IVpnClientTransport.Changed"/> fires, so idle keep-alive
/// sockets opened before a VPN toggle are never reused on the wrong network path.
/// Active requests finish cleanly before their retired handler is disposed.
/// </summary>
public sealed class VpnSwitchableHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<SocketsHttpHandler> _factory;
    private readonly IVpnClientTransport _transport;
    private readonly object _gate = new();
    private HandlerSlot _current;
    private bool _disposed;

    public VpnSwitchableHttpMessageHandler(
        Func<SocketsHttpHandler> factory,
        IVpnClientTransport transport)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _current = new HandlerSlot(_factory());
        _transport.Changed += OnTransportChanged;
    }

    internal SocketsHttpHandler CurrentInner
    {
        get
        {
            lock (_gate)
            {
                return _current.Handler;
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var slot = AcquireSlot();
        try
        {
            return await slot.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Release();
        }
    }

    protected override HttpResponseMessage Send(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var slot = AcquireSlot();
        try
        {
            return slot.Send(request, cancellationToken);
        }
        finally
        {
            slot.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _transport.Changed -= OnTransportChanged;
            HandlerSlot? retiring = null;
            lock (_gate)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    retiring = _current;
                }
            }

            retiring?.Retire();
        }

        base.Dispose(disposing);
    }

    private void OnTransportChanged()
    {
        HandlerSlot? retired = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            retired = _current;
            _current = new HandlerSlot(_factory());
        }

        retired.Retire();
    }

    private HandlerSlot AcquireSlot()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _current.AddRef();
            return _current;
        }
    }

    private sealed class HandlerSlot(SocketsHttpHandler handler)
    {
        private readonly HttpMessageInvoker _invoker = new(handler, disposeHandler: true);
        private int _refs = 1; // 1 = owned as current slot until Retire()

        public SocketsHttpHandler Handler { get; } = handler;

        public void AddRef() => Interlocked.Increment(ref _refs);

        public void Retire() => Release();

        public void Release()
        {
            if (Interlocked.Decrement(ref _refs) == 0)
            {
                _invoker.Dispose();
            }
        }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _invoker.SendAsync(request, cancellationToken);

        public HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _invoker.Send(request, cancellationToken);
    }
}
