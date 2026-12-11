using AutoFixture;
using VardyParty.TestSupport;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Hosting;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class LocalServiceTrustTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static readonly string PinA = new('a', 64);
    private static readonly string PinB = new('b', 64);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vardy-trust-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Trust_IsLearnedOnce_AndSurvivesARestart()
    {
        // Arrange
        var store = new InMemoryLocalServiceTrustStore();
        var trust = new LocalServiceTrust(store);

        // Act
        var firstAccepted = trust.Trust(PinA, "box");
        var secondAccepted = trust.Trust(PinB, "other");

        // Assert
        Assert.True(firstAccepted);
        Assert.False(secondAccepted);

        Assert.Equal(PinA, trust.Pin?.Sha256);
        Assert.Equal(PinA, new LocalServiceTrust(store).Pin?.Sha256);
    }

    [Fact]
    public void Trust_RejectsAValueThatIsNotAFingerprint()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());

        // Act
        // Assert
        Assert.Throws<ArgumentException>(() => trust.Trust("not-a-fingerprint", null));
    }

    [Fact]
    public void Reset_IsTheOnlyWayThePinChanges()
    {
        // Arrange
        var store = new InMemoryLocalServiceTrustStore();
        var trust = new LocalServiceTrust(store);
        trust.Trust(PinA, null);

        // Act
        trust.Reset();

        // Assert
        Assert.False(trust.IsPinned);
        Assert.Null(store.Load());
        Assert.True(trust.Trust(PinB, null));
        Assert.Equal(PinB, trust.Pin?.Sha256);
    }

    [Fact]
    public void ResetCount_CountsResetsOnly()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());

        // Act
        trust.Trust(PinA, null);
        var countBeforeReset = trust.ResetCount;
        trust.Reset();
        trust.Reset();

        // Assert
        Assert.Equal(0, countBeforeReset);
        Assert.Equal(2, trust.ResetCount);
    }

    [Fact]
    public void FileStore_RoundTrips_AndForgets()
    {
        // Arrange
        var path = Path.Combine(_directory, "pin.json");
        var store = new FileLocalServiceTrustStore(path);
        Assert.Null(store.Load());

        // Act
        store.Save(new LocalServicePin(PinA, "box", DateTimeOffset.UnixEpoch));
        var loaded = new FileLocalServiceTrustStore(path).Load();

        // Assert
        Assert.Equal(PinA, loaded?.Sha256);
        Assert.Equal("box", loaded?.InstanceId);
        store.Save(null);
        Assert.Null(store.Load());
    }

    [Fact]
    public void FileStore_WhenTheFileIsCorrupt_StaysPinnedToNothing_SoEverythingIsRefused()
    {
        // Arrange
        var path = Path.Combine(_directory, "pin.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, "{ not json");
        var trust = new LocalServiceTrust(new FileLocalServiceTrustStore(path));
        using var cert = VpnExitTls.CreateSessionCertificate();

        // Act
        var pinned = trust.IsPinned;
        var matches = trust.Matches(cert);
        var accepted = trust.Trust(PinA, null);

        // Assert
        Assert.True(pinned);
        Assert.False(matches);
        Assert.False(accepted);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.1", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("100.64.0.5", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2001:db8::20", false)]
    [InlineData("api.example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsLanHost_OnlyAcceptsPrivateAddressLiterals(string? host, bool expected)
    {
        // Arrange
        // Act
        var isLan = LocalServiceTls.IsLanHost(host);

        // Assert
        Assert.Equal(expected, isLan);
    }

    [Fact]
    public void IsLocalService_UsesTheRememberedHost_NotJustTheAddressRange()
    {
        // Arrange
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        const string global = "2001:db8::20";
        const string cgnat = "100.64.0.5";

        // Act
        var globalBeforeRemember = LocalServiceTls.IsLocalService(trust, global);
        var cgnatBeforeRemember = LocalServiceTls.IsLocalService(trust, cgnat);

        trust.RememberHost(global);
        trust.RememberHost($"[{global}]");

        // Assert
        Assert.False(globalBeforeRemember);
        Assert.True(cgnatBeforeRemember);

        Assert.True(LocalServiceTls.IsLocalService(trust, global));
        Assert.True(LocalServiceTls.IsLocalService(trust, $"[{global}]"));
        Assert.True(trust.Remembers(global));
        trust.Reset();
        Assert.False(trust.Remembers(global));
        Assert.False(LocalServiceTls.IsLocalService(trust, global));
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Https_WithTheRightPin_ReachesTheService_AndCarriesTheBearer()
    {
        // Arrange
        await using var server = TestServer.Start(tls: true);
        var trust = TrustFor(server.Sha256);
        using var client = new HttpClient(LocalServiceHttp.CreateHandler(trust));

        // Act
        using var response = await Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Authorization: Bearer secret-bearer", Assert.Single(server.Requests), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Https_WithTheWrongPin_IsRefused_AndNoCredentialReachesTheService()
    {
        // Arrange
        await using var server = TestServer.Start(tls: true);
        var trust = TrustFor(PinB);
        using var client = new HttpClient(LocalServiceHttp.CreateHandler(trust));

        // Act
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer"));

        // Assert
        Assert.Empty(server.Requests);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Https_WithNoPinYet_IsRefused_ByChain_SoNothingIsSent()
    {
        // Arrange
        await using var server = TestServer.Start(tls: true);
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        using var client = new HttpClient(LocalServiceHttp.CreateHandler(trust));

        // Act
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer"));

        // Assert
        Assert.Empty(server.Requests);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Http_OnceAPinExists_IsRefusedBeforeAnythingIsSent()
    {
        // Arrange
        await using var server = TestServer.Start(tls: false);
        var trust = TrustFor(PinA);
        using var client = new HttpClient(LocalServiceHttp.CreateHandler(trust));

        // Act
        await Assert.ThrowsAsync<LocalServiceDowngradeException>(() =>
            Get(client, $"http://127.0.0.1:{server.Port}/vpn", "secret-bearer"));

        await Task.Delay(100);

        // Assert
        Assert.Equal(0, server.Connections);
        Assert.Empty(server.Requests);
        Assert.Equal(LocalServiceTls.DowngradeMessage, trust.LastRefusal);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Http_BeforeAnyPin_IsRefusedAndSendsNoBearer()
    {
        // Arrange
        await using var server = TestServer.Start(tls: false);
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        using var client = new HttpClient(LocalServiceHttp.CreateHandler(trust));

        // Act
        await Assert.ThrowsAsync<LocalServiceDowngradeException>(() =>
            Get(client, $"http://127.0.0.1:{server.Port}/vpn", "secret-bearer"));

        await Task.Delay(100);

        // Assert
        Assert.Equal(0, server.Connections);
        Assert.Empty(server.Requests);
        Assert.False(trust.IsPinned);
        Assert.Equal(LocalServiceTls.DowngradeMessage, trust.LastRefusal);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Http_OnceAPinExists_IsRefusedForCgNatAndARememberedGlobalIpv6()
    {
        // Arrange
        var trust = TrustFor(PinA);
        var reached = 0;
        var inner = new StubHandler(_ =>
        {
            Interlocked.Increment(ref reached);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var client = new HttpClient(LocalServiceHttp.Guard(trust, inner));

        // Act
        await Assert.ThrowsAsync<LocalServiceDowngradeException>(() =>
            Get(client, "http://100.64.0.5:5019/vpn", "secret-bearer"));

        trust.RememberHost("2001:db8::20");
        await Assert.ThrowsAsync<LocalServiceDowngradeException>(() =>
            Get(client, "http://[2001:db8::20]:5019/vpn", "secret-bearer"));

        // Assert
        Assert.Equal(0, reached);
        Assert.Equal(LocalServiceTls.DowngradeMessage, trust.LastRefusal);
    }

    [Fact]
    public async Task Http_ToAPublicHost_IsNotTheGuardsBusiness_EvenWhenPinned()
    {
        // Arrange
        var trust = TrustFor(PinA);
        var reached = false;
        var inner = new StubHandler(_ =>
        {
            reached = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var client = new HttpClient(LocalServiceHttp.Guard(trust, inner));

        // Act
        using var response = await client.GetAsync("http://example.com/x");

        // Assert
        Assert.True(reached);
    }

    [Fact]
    public async Task DualStackHandler_WithTrust_RefusesAWrongCertificate_EvenWhenSslErrorsAreIgnored()
    {
        // Arrange
        await using var server = TestServer.Start(tls: true);
        var trust = TrustFor(PinB);
        using var client = new HttpClient(DualStackSocketsHttpHandler.Create(
            ignoreSslCertificateErrors: true, localServiceTrust: trust));

        // Act
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer"));

        // Assert
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task DualStackHandler_WithTrust_AcceptsThePinnedCertificate()
    {
        // Arrange
        await using var server = TestServer.Start(tls: true);
        var trust = TrustFor(server.Sha256);
        using var client = new HttpClient(DualStackSocketsHttpHandler.Create(localServiceTrust: trust));

        // Act
        using var response = await Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ProbeCertificate_ReturnsTheFingerprint_WithoutSendingAnyApplicationBytes()
    {
        // Arrange
        await using var server = TestServer.Start(tls: true);

        // Act
        var presented = await LocalServiceTls.ProbeCertificateAsync("127.0.0.1", server.Port, CancellationToken.None);
        await Task.Delay(100);

        // Assert
        Assert.Equal(server.Sha256, presented);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task CallbackFreeHandler_ReachesLocalServiceOverTlsWithThePinAsTheOnlyRoot()
    {
        // Arrange
        // Android 8.1/9 path (dotnet/runtime#136456): no validation callback anywhere.
        using var certificate = LocalServiceCertificate();
        await using var server = TestServer.Start(certificate);
        var fetches = 0;
        LocalServiceTls.PlatformCertificateFetcher = (_, _, _) =>
        {
            Interlocked.Increment(ref fetches);
            return Task.FromResult<byte[]?>(certificate.RawData);
        };
        try
        {
            var trust = TrustFor(server.Sha256);
            using var client = new HttpClient(LocalServiceHttp.CreateHandler(trust, callbackFree: true));

            // Act
            using var first = await Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer");
            using var second = await Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer");

            // Assert
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal(new Uri($"https://127.0.0.1:{server.Port}/vpn"), first.RequestMessage?.RequestUri);
            Assert.All(server.Requests, header => Assert.Contains($"Host: 127.0.0.1:{server.Port}", header, StringComparison.Ordinal));
            Assert.Equal(2, server.Requests.Count);
            // The certificate is read once and then reused from memory.
            Assert.InRange(Volatile.Read(ref fetches), 0, 1);
        }
        finally
        {
            LocalServiceTls.PlatformCertificateFetcher = null;
        }
    }

    [Fact]
    public async Task CallbackFreeHandler_WhenTheCertificateIsNotThePin_SendsNothing()
    {
        // Arrange
        using var certificate = LocalServiceCertificate();
        await using var server = TestServer.Start(certificate);
        LocalServiceTls.PlatformCertificateFetcher = (_, _, _) => Task.FromResult<byte[]?>(certificate.RawData);
        try
        {
            using var client = new HttpClient(LocalServiceHttp.CreateHandler(TrustFor(PinB), callbackFree: true));

            // Act
            await Assert.ThrowsAnyAsync<Exception>(() =>
                Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer"));

            // Assert
            Assert.Empty(server.Requests);
        }
        finally
        {
            LocalServiceTls.PlatformCertificateFetcher = null;
        }
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-02")]
    public async Task CallbackFreeCarrier_SecuresTheWebSocketUpgradeWithThePin()
    {
        // Arrange
        using var certificate = LocalServiceCertificate();
        await using var server = TestServer.Start(certificate);
        LocalServiceTls.PlatformCertificateFetcher = (_, _, _) => Task.FromResult<byte[]?>(certificate.RawData);
        try
        {
            using var invoker = new HttpMessageInvoker(
                new LocalServiceCallbackFreeTlsHandler(_ => true, () => server.Sha256)
                {
                    InnerHandler = LocalServiceCallbackFreeTlsHandler.CreateInner()
                });
            using var socket = new ClientWebSocket();

            // Act
            // The test server answers 200, not 101: the upgrade is refused, but only after the
            // request crossed TLS (it is recorded), never as plain ws.
            await Assert.ThrowsAsync<WebSocketException>(() =>
                socket.ConnectAsync(new Uri($"wss://127.0.0.1:{server.Port}/vpn/tunnel"), invoker, CancellationToken.None));

            // Assert
            Assert.Single(server.Requests);
            Assert.StartsWith("GET /vpn/tunnel HTTP/1.1", server.Requests.Single(), StringComparison.Ordinal);
        }
        finally
        {
            LocalServiceTls.PlatformCertificateFetcher = null;
        }
    }

    [Fact]
    public async Task CallbackFreeHandler_WithoutAPin_NeverConnects()
    {
        // Arrange
        await using var server = TestServer.Start(tls: false);
        var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
        using var client = new HttpClient(LocalServiceHttp.CreateHandler(trust, callbackFree: true));

        // Act
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Get(client, $"https://127.0.0.1:{server.Port}/vpn", "secret-bearer"));

        // Assert
        Assert.Equal(0, server.Connections);
    }

    private static X509Certificate2 LocalServiceCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={LocalServiceTls.CertificateDnsName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(LocalServiceTls.CertificateDnsName);
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }

    [Fact]
    public async Task ProbeCertificate_WhenThePeerNeverAnswersTheHandshake_GivesUpAndReturnsNull()
    {
        // Arrange
        await using var server = TestServer.Start(tls: false);

        // Act
        var presented = await LocalServiceTls.ProbeCertificateAsync("127.0.0.1", server.Port, CancellationToken.None)
            .WaitAsync(LocalServiceTls.ProbeTimeout + TimeSpan.FromSeconds(10));

        // Assert
        Assert.Null(presented);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-03")]
    public async Task ProxyAuthenticator_OverHttps_UsesThePin()
    {
        // Arrange
        await using var server = TestServer.Start(tls: true);
        var good = NewAuthenticator(server.Port, TrustFor(server.Sha256));
        var bad = NewAuthenticator(server.Port, TrustFor(PinB));

        // Act
        var goodAccepted = await good.AcceptAsync("bearer-1", CancellationToken.None);
        var requestsAfterGood = server.Requests.Count;
        var badAccepted = await bad.AcceptAsync("bearer-2", CancellationToken.None);

        // Assert
        Assert.True(goodAccepted);
        Assert.False(badAccepted);

        Assert.Equal(1, requestsAfterGood);
        Assert.Single(server.Requests);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-02")]
    public async Task Carrier_WhenPinned_RefusesAClearTextTunnel_BeforeConnecting()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var carrier = new VpnTunnelCarrier();

        // Act
        // Assert
        await Assert.ThrowsAsync<LocalServiceDowngradeException>(() => carrier.StartAsync(
            new VpnCarrierRequest(
                new Uri($"ws://127.0.0.1:{port}/vpn/tunnel"),
                "access-token",
                "conn",
                "127.0.0.1",
                1234,
                "",
                LocalServicePinSha256: PinA),
            CancellationToken.None));

        await Task.Delay(100);
        Assert.False(listener.Pending());
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-02")]
    public void Carrier_OverWss_AcceptsExactlyThePinnedCertificate()
    {
        // Arrange
        using var pinned = VpnExitTls.CreateSessionCertificate();
        using var other = VpnExitTls.CreateSessionCertificate();
        using var socket = new ClientWebSocket();

        VpnTunnelCarrier.ConfigureSocket(
            socket,
            new VpnCarrierRequest(
                new Uri("wss://127.0.0.1:5020/vpn/tunnel"),
                "access-token",
                "conn",
                "127.0.0.1",
                1234,
                "",
                LocalServicePinSha256: VpnExitTls.Fingerprint(pinned)));
        var validate = socket.Options.RemoteCertificateValidationCallback;

        // Act
        // Assert
        Assert.NotNull(validate);
        Assert.True(validate!(this, pinned, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(validate(this, other, null, SslPolicyErrors.None));
        Assert.False(validate(this, null, null, SslPolicyErrors.None));
    }

    private static LocalServiceTrust TrustFor(string sha256)
    {
        var store = new InMemoryLocalServiceTrustStore();
        store.Save(new LocalServicePin(sha256, "box", DateTimeOffset.UnixEpoch));
        return new LocalServiceTrust(store);
    }

    private static Task<HttpResponseMessage> Get(HttpClient client, string url, string? bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (bearer is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        }

        return client.SendAsync(request);
    }

    private static LocalServiceVpnProxyAuthenticator NewAuthenticator(int port, ILocalServiceTrust trust)
    {
        var fixture = AutoMoqFixture.Create();
        var factory = fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(LocalServiceHttp.CreateHandler(trust)));
        var directory = fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ServiceBaseUrl).Returns($"https://127.0.0.1:{port}");
        return new LocalServiceVpnProxyAuthenticator(factory.Object, directory.Object, new FakeTimeProvider());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    /// <summary>A tiny HTTP/1.1 server, with TLS or without, that records what reaches it.</summary>
    private sealed class TestServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2? _certificate;
        private readonly CancellationTokenSource _stop = new();
        private int _connections;
        private readonly bool _ownsCertificate = true;

        private TestServer(bool tls, X509Certificate2? certificate = null)
        {
            if (certificate is not null)
            {
                _certificate = certificate;
                _ownsCertificate = false;
                Sha256 = VpnExitTls.Fingerprint(certificate);
            }
            else if (tls)
            {
                _certificate = VpnExitTls.CreateSessionCertificate();
                Sha256 = VpnExitTls.Fingerprint(_certificate);
            }

            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        public string Sha256 { get; } = "";

        public int Connections => Volatile.Read(ref _connections);

        public ConcurrentQueue<string> Requests { get; } = new();

        public static TestServer Start(bool tls) => new(tls);

        public static TestServer Start(X509Certificate2 certificate) => new(tls: true, certificate);

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                    _ = Task.Run(() => HandleAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    Stream stream = client.GetStream();
                    if (_certificate is not null)
                    {
                        var ssl = new SslStream(stream);
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                        });
                        stream = ssl;
                    }

                    var header = new StringBuilder();
                    var one = new byte[1];
                    while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        if (await stream.ReadAsync(one) == 0)
                        {
                            return;
                        }

                        header.Append((char)one[0]);
                    }

                    Requests.Enqueue(header.ToString());
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
                    await stream.FlushAsync();
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException or SocketException)
                {
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            if (_ownsCertificate)
            {
                _certificate?.Dispose();
            }

            return ValueTask.CompletedTask;
        }
    }
}
