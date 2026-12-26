using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Moq;
using VardyParty.Catalog;
using VardyParty.HomeUi.Views;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;
using ZXing;
using ZXing.QrCode;

namespace VardyParty.HomeUi.Tests;

/// <summary>Scan a WireGuard profile QR code: permission only on demand, same checks as a file, never shown.</summary>
public sealed class VpnQrScanTests
{
    private const int Side = 400;

    private static readonly string FakeKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly Lines _log = new();

    private static string FakeConf() =>
        $"[Interface]\nPrivateKey = {FakeKey}\nAddress = 10.99.0.7/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {FakeKey}\nEndpoint = 192.0.2.1:51820\n";

    /// <summary>A camera frame's brightness plane showing a QR code, with padding after each row.</summary>
    private static (byte[] Luminance, int Stride) Frame(string text, int padding = 0)
    {
        var matrix = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, Side, Side);
        var stride = Side + padding;
        var luminance = new byte[(stride * (Side - 1)) + Side];
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                luminance[(y * stride) + x] = matrix[x, y] ? (byte)0 : (byte)255;
            }
        }

        return (luminance, stride);
    }

    private Mock<IQrCamera> Camera(string? code, bool permitted = true, bool available = true)
    {
        var camera = _fixture.GetMock<IQrCamera>();
        camera.SetupGet(c => c.IsAvailable).Returns(available);
        camera.Setup(c => c.RequestPermissionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(permitted);
        camera.Setup(c => c.ReadCodeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(code);
        return camera;
    }

    private Mock<IVpnCoordinator> NewVpn()
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ExitClientCount).Returns(0);
        vpn.SetupGet(v => v.CanSupply).Returns(true);
        vpn.SetupGet(v => v.Status).Returns("");
        vpn.Setup(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return vpn;
    }

    private Mock<IVpnProfileValidator> Validator(string? reason = null)
    {
        var validator = _fixture.GetMock<IVpnProfileValidator>();
        validator.Setup(v => v.Validate(It.IsAny<string?>())).Returns(reason);
        return validator;
    }

    private HomeViewModel NewSut(IVpnProfileScanner? scanner, IVpnCoordinator vpn, IVpnProfileInput? input = null,
        IVpnProfileValidator? validator = null)
    {
        var filter = _fixture.GetMock<ILeagueFilterService>();
        var preferences = new InMemorySoundPreferencesStore();
        var sounds = new UiSoundService(new NullUiSoundPlayer(), preferences);
        var notifications = new MatchEventNotificationPolicy(preferences);
        var dns = new DnsOverHttpsPreference(new InMemoryDnsPreferencesStore());
        var health = new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore());
        var menu = new MenuViewModel(filter.Object, sounds, notifications, dns, health);
        return new HomeViewModel(
            filter.Object,
            menu,
            _fixture.GetMock<IBadgeImageLoader>().Object,
            _fixture.GetMock<IHomeAssetLocator>().Object,
            sounds,
            notifications,
            new MatchEventBus(),
            new SelectionState(),
            _log,
            new NullDesktopUpdateService(),
            vpn: vpn,
            vpnProfileInput: input,
            vpnProfileValidator: validator ?? Validator().Object,
            vpnProfileScanner: scanner);
    }

    private sealed class Lines : ILogger<HomeViewModel>
    {
        public List<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Written.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception));
    }

    // ---- unit: reading a frame and the scan itself ----

    [Theory]
    [InlineData(0)]
    [InlineData(48)]
    public void Decode_FindsTheCode_WithOrWithoutRowPadding(int padding)
    {
        // Arrange
        var conf = FakeConf();
        var (luminance, stride) = Frame(conf, padding);

        // Act
        var text = QrFrameDecoder.Decode(luminance, stride, Side, Side);

        // Assert
        Assert.Equal(conf, text);
    }

    [Theory]
    [InlineData(400, 400, 400)]
    [InlineData(400, 399, 400)]
    [InlineData(400, 400, 0)]
    public void Decode_AnEmptyOrShortFrame_IsNothing(int length, int stride, int height)
    {
        // Arrange
        var luminance = new byte[length];

        // Act
        var text = QrFrameDecoder.Decode(luminance, stride, 400, height);

        // Assert
        Assert.Null(text);
    }

    [Fact]
    public async Task Scan_ClosingTheCamera_IsCancelled()
    {
        // Arrange
        var sut = new VpnQrScanner(Camera(code: null).Object);

        // Act
        var result = await sut.ScanAsync();

        // Assert
        Assert.Equal(VpnProfileInputKind.Cancelled, result.Kind);
    }

    [Fact]
    public async Task Scan_ACameraThatFails_SaysSoWithoutDetail()
    {
        // Arrange
        var camera = Camera(code: null);
        camera.Setup(c => c.ReadCodeAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(FakeKey));
        var sut = new VpnQrScanner(camera.Object);

        // Act
        var result = await sut.ScanAsync();

        // Assert
        Assert.Equal(VpnQrScanner.CameraFailed, result.Error);
    }

    // ---- business rules ----

    [Fact]
    public async Task APermissionRefusal_NeverOpensTheCamera_AndLeavesTheFileChoice()
    {
        // Arrange
        var camera = Camera(FakeConf(), permitted: false);
        var sut = NewSut(new VpnQrScanner(camera.Object), NewVpn().Object);

        // Act
        await sut.ScanVpnProfileAsync();

        // Assert
        Assert.Equal(VpnQrScanner.PermissionRefused, sut.VpnStatus);
        camera.Verify(c => c.ReadCodeAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(sut.ShowVpnProfilePicker);
    }

    [Fact]
    public async Task PermissionIsAskedOnlyWhenTheViewerChoosesToScan()
    {
        // Arrange
        var camera = Camera(FakeConf());
        var input = _fixture.GetMock<IVpnProfileInput>();
        input.Setup(i => i.RequestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(VpnProfileInputResult.Cancelled);
        var sut = NewSut(new VpnQrScanner(camera.Object), NewVpn().Object, input.Object);

        // Act
        _ = sut.ShowVpnQrScanner;
        await sut.ChooseVpnProfileAsync();

        // Assert
        camera.Verify(c => c.RequestPermissionAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void TheScanButton_NeedsACamera_AndIsNeverOnTelevision(bool hasCamera, bool tv, bool shown)
    {
        // Arrange
        var sut = NewSut(new VpnQrScanner(Camera(null, available: hasCamera).Object), NewVpn().Object);
        sut.Layout.Apply(HomeLayoutClassifier.ClassifyInitial(tv, 1080, 1920, 3));

        // Act
        var visible = sut.ShowVpnQrScanner;

        // Assert
        Assert.Equal(shown, visible);
    }

    [Fact]
    public void WithoutAScanner_TheButtonIsHidden()
    {
        // Arrange
        var sut = NewSut(null, NewVpn().Object);

        // Act
        var visible = sut.ShowVpnQrScanner;

        // Assert
        Assert.False(visible);
    }

    [Fact]
    public async Task ACodeThatIsNotAProfile_SaysSo_AndSuppliesNothing()
    {
        // Arrange
        var vpn = NewVpn();
        var sut = NewSut(new VpnQrScanner(Camera("https://example.invalid/fixtures").Object), vpn.Object);

        // Act
        await sut.ScanVpnProfileAsync();

        // Assert
        Assert.Equal(VpnQrScanner.NotAProfile, sut.VpnStatus);
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void TheManifest_AsksForTheCamera_WithoutRequiringOne()
    {
        // Arrange
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AGENTS.md")))
        {
            directory = directory.Parent;
        }

        var manifest = XDocument.Load(Path.Combine(
            directory!.FullName, "VardyParty", "Platforms", "Android", "AndroidManifest.xml"));
        XNamespace android = "http://schemas.android.com/apk/res/android";

        // Act
        var features = manifest.Root!.Elements("uses-feature")
            .Where(e => ((string)e.Attribute(android + "name")!).StartsWith("android.hardware.camera", StringComparison.Ordinal))
            .ToList();

        // Assert
        Assert.Contains(manifest.Root.Elements("uses-permission"),
            e => (string?)e.Attribute(android + "name") == "android.permission.CAMERA");
        Assert.Equal(2, features.Count);
        Assert.All(features, e => Assert.Equal("false", (string?)e.Attribute(android + "required")));
    }

    // ---- end to end: a frame showing a code, through the decoder, scanner and view model ----

    [Fact]
    public async Task EndToEnd_AScannedProfileCode_IsSupplied_AndItsKeyIsNeverShownOrLogged()
    {
        // Arrange
        var conf = FakeConf();
        var (luminance, stride) = Frame(conf, 16);
        var camera = Camera(null);
        camera.Setup(c => c.ReadCodeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => QrFrameDecoder.Decode(luminance, stride, Side, Side));
        var vpn = NewVpn();
        var sut = NewSut(
            new VpnQrScanner(camera.Object), vpn.Object, validator: new WireGuardConfValidator());

        // Act
        await sut.ScanVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(conf, It.IsAny<CancellationToken>()), Times.Once);
        Assert.DoesNotContain(FakeKey, sut.VpnStatus);
        Assert.DoesNotContain(_log.Written, m => m.Contains(FakeKey, StringComparison.Ordinal));
    }
}
