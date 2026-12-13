using System.Net;
using VardyParty.Auth;
using VardyParty.Hosting;
using VardyParty.Ports;

namespace VardyParty.ProtocolAgent;

/// <summary>Identity Provider stand-in on the Client side: hands out whatever bearer the harness set.</summary>
public sealed class HarnessTokenProvider : IAuthTokenProvider
{
    private volatile string? _token;

    public int Requests;

    public void Set(string? token) => _token = token;

    public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        Interlocked.Increment(ref Requests);
        return Task.FromResult(_token);
    }

    public Task<bool> IsAuthenticatedAsync() => Task.FromResult(!string.IsNullOrWhiteSpace(_token));

    public Task LogoutAsync()
    {
        _token = null;
        return Task.CompletedTask;
    }
}

/// <summary>Relay-list lookup stand-in: a fixed placeholder exit, no network.</summary>
public sealed class FakeExitDescriber : IVpnExitDescriber
{
    public VpnExitDescription? Current { get; } = new("Exit Device", "192.0.2.10", "exit-01.example.invalid", "Placeholder City", "Placeholder Country");

    public event Action? Updated { add { } remove { } }

    public Task EnsureFreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>DNS-over-HTTPS stand-in: never reaches a public resolver.</summary>
public sealed class RefusingDohClient : IDnsOverHttpsClient
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default) =>
        Task.FromException<IPAddress[]>(new HttpRequestException("DoH disabled in the protocol agent"));
}
