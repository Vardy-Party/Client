using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;

namespace VardyParty.ProtocolAgent;

/// <summary>
/// One headless Client: the shared composition every head uses (<c>AddVardyParty</c>,
/// <c>AddVardyPartyHttpClients</c>, <c>AddVpnPlatform</c>), file stores under a data
/// directory (as the Linux head), and only the edges mocked: the tunnel program (mock
/// Exit), the Identity Provider token, the relay-list describer, geolocation and DoH, and
/// UDP discovery (announcements are handed in). Commands are JSON objects; see
/// <see cref="HandleAsync"/>.
/// </summary>
public sealed class ProtocolClientHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly AppForegroundTracker? _foreground;
    private readonly VpnStageDisplay _chip = new();
    private readonly List<string> _chipLog = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Timer _chipTimer;
    private string _chipShown = "";

    public ProtocolClientHost(VpnPlatformProfile profile, string dataDirectory, ILoggerProvider? log = null)
    {
        Profile = profile;
        Directory.CreateDirectory(dataDirectory);
        Exit = new MockExit();
        Tunnel = new FakeTunnelProgram(Exit);
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.SetMinimumLevel(LogLevel.Information);
            b.AddFilter("System.Net.Http", LogLevel.Warning);
            if (log is not null)
            {
                b.AddProvider(log);
            }
        });
        services.AddOptions();
        services.Configure<Auth0Settings>(_ => { });
        services.Configure<APISettings>(_ => { });
        services.Configure<GamesApiSettings>(_ => { });
        services.AddSingleton<ILeagueFilterPreferencesStore, InMemoryLeagueFilterPreferencesStore>();
        services.AddVardyParty();
        services.AddSingleton(Tokens);
        services.AddSingleton<IAuthTokenProvider>(Tokens);
        services.AddSingleton<IVpnProfileStore>(_ => new FileVpnProfileStore(Path.Combine(dataDirectory, "vpn-profile.conf")));
        services.AddSingleton<IVpnUsePreferencesStore>(_ => new FileVpnUsePreferencesStore(Path.Combine(dataDirectory, "vpn-use-preferences.json")));
        services.AddSingleton<ILocalServiceTrustStore>(_ => new FileLocalServiceTrustStore(Path.Combine(dataDirectory, "local-service-pin.json")));
        services.AddSingleton<IVpnTunnelProgram>(Tunnel);
        services.AddSingleton<IVpnExitDescriber, FakeExitDescriber>();
        services.AddSingleton<IGeoLocationProbe, NullGeoLocationProbe>();
        services.AddSingleton<IDnsOverHttpsClient, RefusingDohClient>();
        services.AddSingleton<ILocalServiceAnnouncementSource>(Announcements);
        services.AddVardyPartyHttpClients();
        services.AddVpnPlatform(() => profile);
        // Mocks win over anything the shared composition TryAdds.
        services.Replace(ServiceDescriptor.Singleton<IVpnTunnelProgram>(Tunnel));
        services.Replace(ServiceDescriptor.Singleton<IVpnExitDescriber, FakeExitDescriber>());
        services.Replace(ServiceDescriptor.Singleton<IGeoLocationProbe, NullGeoLocationProbe>());
        // The best server is no part of the protocol, and choosing it would read the real provider's relay list.
        services.RemoveAll<IVpnStartServer>();
        services.RemoveAll<IDnsOverHttpsClient>();
        services.AddSingleton<IDnsOverHttpsClient, RefusingDohClient>();
        _services = services.BuildServiceProvider();
        Coordinator = _services.GetRequiredService<IVpnCoordinator>();
        Lan = _services.GetRequiredService<ILocalLanPlayService>();
        Trust = _services.GetRequiredService<ILocalServiceTrust>();
        Connection = _services.GetRequiredService<LocalServiceConnection>();
        if (profile.KeepsKeyWhileFocused)
        {
            // Focus-keyed heads drive the coordinator from activity start/stop (Android).
            _foreground = new AppForegroundTracker(f => _ = Coordinator.SetForegroundAsync(f));
            _foreground.ActivityStarted();
        }

        // The homepage chip, driven as the home page drives it (redraw on change and when the
        // next paced stage is due); every stage it shows is logged with its time.
        Coordinator.Changed += DrawChip;
        _chipTimer = new Timer(_ => DrawChip(), null, 0, 25);
    }

    private void DrawChip()
    {
        lock (_chipLog)
        {
            _chip.Update(Coordinator.ConnectionState, Coordinator.PhaseStatus);
            var shown = VpnStageWire.ToWire(_chip.Shown.Phase);
            if (shown != _chipShown)
            {
                _chipShown = shown;
                _chipLog.Add(shown + "@" + _clock.ElapsedMilliseconds);
            }
        }
    }

    public VpnPlatformProfile Profile { get; }

    public MockExit Exit { get; }

    public FakeTunnelProgram Tunnel { get; }

    public HarnessTokenProvider Tokens { get; } = new();

    public StaticLocalServiceAnnouncementSource Announcements { get; } = new();

    public IVpnCoordinator Coordinator { get; }

    public ILocalLanPlayService Lan { get; }

    public ILocalServiceTrust Trust { get; }

    public LocalServiceConnection Connection { get; }

    public async Task<JsonObject> HandleAsync(JsonObject command, CancellationToken cancellationToken)
    {
        var op = command["op"]?.GetValue<string>() ?? "";
        switch (op)
        {
            case "token":
                Tokens.Set(command["value"]?.GetValue<string>());
                return Ok();
            case "announce":
                Announcements.Set(new LocalServiceAnnouncement(
                    command["host"]!.GetValue<string>(),
                    command["json"]!.GetValue<string>()));
                Lan.InvalidateHealthCache();
                return Ok();
            case "start":
                Coordinator.Start();
                return Ok();
            case "discover":
                {
                    var url = await Lan.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
                    return Ok(new JsonObject { ["url"] = url, ["refusal"] = Trust.LastRefusal, ["pinned"] = Trust.Pin?.Sha256 });
                }
            case "supply":
                await Coordinator.SupplyProfileAsync(command["conf"]!.GetValue<string>(), cancellationToken).ConfigureAwait(false);
                return Ok();
            case "vpn":
                await Coordinator.SetEnabledAsync(command["on"]!.GetValue<bool>(), cancellationToken).ConfigureAwait(false);
                return Ok();
            case "foreground":
                {
                    var foreground = command["value"]!.GetValue<bool>();
                    if (_foreground is null)
                    {
                        // Desktop heads report no focus; the coordinator never hears about it.
                        return Ok(new JsonObject { ["applied"] = false });
                    }

                    if (foreground)
                    {
                        _foreground.ActivityStarted();
                    }
                    else
                    {
                        _foreground.ActivityStopped(isChangingConfigurations: false);
                    }

                    return Ok(new JsonObject { ["applied"] = true });
                }
            case "exit":
                ApplyExitRules(command);
                return Ok();
            case "tunnel":
                if (command["crash"]?.GetValue<bool>() == true)
                {
                    Tunnel.Crash();
                }

                if (command["flap"]?.GetValue<bool>() == true)
                {
                    Exit.Flap();
                }

                if (command["neverHandshake"] is { } never)
                {
                    Tunnel.NeverHandshake = never.GetValue<bool>();
                }

                if (command["refuseStart"] is { } refuse)
                {
                    Tunnel.RefuseStart = refuse.GetValue<bool>();
                }

                return Ok();
            case "request":
                return await RequestAsync(command, cancellationToken).ConfigureAwait(false);
            case "fetch":
                return await FetchAsync(command["url"]!.GetValue<string>(), cancellationToken).ConfigureAwait(false);
            case "play":
                {
                    var m3u8 = await Lan.ResolveM3U8UrlAsync(command["url"]!.GetValue<string>(), cancellationToken).ConfigureAwait(false);
                    return Ok(new JsonObject { ["resolved"] = m3u8 is not null });
                }
            case "state":
                return State();
            case "chipReset":
                lock (_chipLog)
                {
                    _chipLog.Clear();
                    _chipShown = "";
                }

                return Ok();
            case "wait":
                return await WaitAsync(command, cancellationToken).ConfigureAwait(false);
            default:
                return new JsonObject { ["ok"] = false, ["error"] = "unknown op " + op };
        }
    }

    public JsonObject State()
    {
        var phase = Coordinator.PhaseStatus;
        return Ok(new JsonObject
        {
            ["platform"] = Profile.Name,
            ["enabled"] = Coordinator.Enabled,
            ["canSupply"] = Coordinator.CanSupply,
            ["connection"] = Coordinator.ConnectionState.ToString(),
            ["phase"] = VpnStageWire.ToWire(phase.Phase),
            ["failedAt"] = VpnStageWire.ToWire(phase.FailedAt),
            ["reason"] = phase.Reason,
            ["exitDevice"] = phase.ExitDevice,
            ["status"] = Coordinator.Status,
            ["tunnelRunning"] = Tunnel.IsRunning,
            ["tunnelStarts"] = Tunnel.Starts,
            ["tunnelStops"] = Tunnel.Stops,
            ["exitOpens"] = new JsonArray(Exit.Opens.Select(o => (JsonNode)o).ToArray()),
            ["pinned"] = Trust.Pin?.Sha256,
            ["refusal"] = Trust.LastRefusal,
            ["connectionId"] = Connection.Id,
            ["tokenRequests"] = Tokens.Requests,
            ["chip"] = ChipLog(),
            ["transportActive"] = _services.GetRequiredService<VpnClientTransport>().IsActive,
            ["route"] = _services.GetRequiredService<IVpnClientRoute>().CurrentDialer?.GetType().Name,
        });
    }

    private JsonArray ChipLog()
    {
        lock (_chipLog)
        {
            return new JsonArray(_chipLog.Select(c => (JsonNode)c).ToArray());
        }
    }

    private void ApplyExitRules(JsonObject command)
    {
        if (command["clear"]?.GetValue<bool>() == true)
        {
            Exit.ClearRules();
        }

        if (command["rules"] is JsonArray rules)
        {
            foreach (var node in rules.OfType<JsonObject>())
            {
                var target = node["target"]!.GetValue<string>();
                var kind = Enum.Parse<ExitRuleKind>(node["kind"]!.GetValue<string>(), ignoreCase: true);
                var to = node["to"]?.GetValue<string>() is { } t ? IPEndPoint.Parse(t) : null;
                var delay = node["delayMs"]?.GetValue<int>() ?? 0;
                Exit.SetRule(target, new ExitRule(kind, to, delay));
            }
        }
    }

    private async Task<JsonObject> RequestAsync(JsonObject command, CancellationToken cancellationToken)
    {
        var baseUrl = await Lan.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new JsonObject { ["ok"] = false, ["error"] = "no local-service endpoint", ["refusal"] = Trust.LastRefusal };
        }

        var http = _services.GetRequiredService<IHttpClientFactory>().CreateClient(LocalLanPlayHttpClient.Name);
        http.Timeout = TimeSpan.FromSeconds(30);
        using var request = new HttpRequestMessage(
            new HttpMethod(command["method"]?.GetValue<string>() ?? "GET"),
            baseUrl.TrimEnd('/') + command["path"]!.GetValue<string>());
        request.Headers.TryAddWithoutValidation(LocalServiceConnection.HeaderName, Connection.Id);
        if (!Connection.WantsVpn)
        {
            request.Headers.TryAddWithoutValidation(LocalServiceConnection.VpnHeaderName, "0");
        }

        if (command["body"] is JsonNode body)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new JsonObject { ["status"] = (int)response.StatusCode, ["body"] = text, ["url"] = baseUrl });
        }
        catch (HttpRequestException ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message, ["refusal"] = Trust.LastRefusal };
        }
    }

    /// <summary>
    /// A fetch through the Client's own VPN-routed transport (the playback probe client), so
    /// the route under test is the one the app's media traffic takes.
    /// </summary>
    private async Task<JsonObject> FetchAsync(string url, CancellationToken cancellationToken)
    {
        var http = _services.GetRequiredService<IHttpClientFactory>().CreateClient(PlaybackHttpClients.Probe);
        try
        {
            using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new JsonObject { ["status"] = (int)response.StatusCode, ["body"] = text });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.GetType().Name + ": " + ex.Message };
        }
    }

    private async Task<JsonObject> WaitAsync(JsonObject command, CancellationToken cancellationToken)
    {
        var field = command["field"]!.GetValue<string>();
        var value = command["equals"]!.ToJsonString();
        var timeout = TimeSpan.FromMilliseconds(command["timeoutMs"]?.GetValue<int>() ?? 30000);
        var deadline = DateTimeOffset.UtcNow + timeout;
        JsonObject state;
        do
        {
            state = State();
            if (state[field]?.ToJsonString() == value)
            {
                return state;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        while (DateTimeOffset.UtcNow < deadline);

        state["ok"] = false;
        state["error"] = $"timed out waiting for {field}={value}";
        return state;
    }

    private static JsonObject Ok(JsonObject? extra = null)
    {
        var result = extra ?? new JsonObject();
        result["ok"] = true;
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        await _chipTimer.DisposeAsync().ConfigureAwait(false);
        Coordinator.Changed -= DrawChip;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Coordinator.SetEnabledAsync(false, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort.
        }

        await _services.DisposeAsync().ConfigureAwait(false);
        await Exit.DisposeAsync().ConfigureAwait(false);
    }
}
