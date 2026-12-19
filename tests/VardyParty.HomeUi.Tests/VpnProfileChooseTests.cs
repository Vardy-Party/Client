using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.HomeUi.Views;
using VardyParty.Hosting;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;
using Stream = System.IO.Stream;

namespace VardyParty.HomeUi.Tests;

/// <summary>Choose WireGuard profile: file picker or paste, validated, explained, never logged.</summary>
public sealed class VpnProfileChooseTests
{
    private const string FakeAddress = "10.99.0.7/32";

    private static readonly string FakeKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly CapturingLogger _log = new();

    private static string FakeConf() => $"[Interface]\nPrivateKey = {FakeKey}\nAddress = {FakeAddress}\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {FakeKey}\nEndpoint = 192.0.2.1:51820\n";

    private HomeViewModel NewSut(IVpnProfileInput? input, IVpnProfileValidator? validator, IVpnCoordinator vpn)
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
            vpnProfileValidator: validator);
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

    private Mock<IVpnProfileInput> InputReturning(VpnProfileInputResult result)
    {
        var input = _fixture.GetMock<IVpnProfileInput>();
        input.Setup(i => i.RequestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(result);
        return input;
    }

    private Mock<IVpnProfileValidator> ValidatorReturning(string? reason)
    {
        var validator = _fixture.GetMock<IVpnProfileValidator>();
        validator.Setup(v => v.Validate(It.IsAny<string?>())).Returns(reason);
        return validator;
    }

    // ---- unit: result handling ----

    [Fact]
    public async Task Choose_WhenTheChooserIsCancelled_ChangesNothing()
    {
        // Arrange
        var vpn = NewVpn();
        var sut = NewSut(InputReturning(VpnProfileInputResult.Cancelled).Object, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(sut.HasVpnStatus);
    }

    [Fact]
    public async Task Choose_WhenTheChooserFails_ShowsItsExplicitReason()
    {
        // Arrange
        var vpn = NewVpn();
        var input = InputReturning(VpnProfileInputResult.Failure(MauiVpnProfileInput.PickerUnavailable));
        var sut = NewSut(input.Object, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal(MauiVpnProfileInput.PickerUnavailable, sut.VpnStatus);
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Choose_WhenTheChooserThrows_IsNotSwallowedSilently()
    {
        // Arrange
        var input = _fixture.GetMock<IVpnProfileInput>();
        input.Setup(i => i.RequestAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException(FakeKey));
        var sut = NewSut(input.Object, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal("The WireGuard profile chooser failed unexpectedly.", sut.VpnStatus);
        Assert.Contains(_log.Lines, l => l.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, l => l.Contains(FakeKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Choose_WithNoChooserRegistered_SaysSo()
    {
        // Arrange
        var sut = NewSut(null, null, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal("Choosing a WireGuard profile is not available on this device.", sut.VpnStatus);
    }

    // ---- business rules: validate before sending, reasons carry no key material ----

    [Fact]
    public async Task Choose_WithAValidPaste_SuppliesExactlyThatText()
    {
        // Arrange
        var conf = FakeConf();
        var vpn = NewVpn();
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(conf)).Object, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(conf, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(sut.HasVpnStatus);
    }

    [Fact]
    public async Task Choose_WithAnInvalidProfile_IsNeverSentAndTheReasonHasNoKey()
    {
        // Arrange
        var vpn = NewVpn();
        var validator = ValidatorReturning("WireGuard profile has no [Peer] section");
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(FakeConf())).Object, validator.Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("WireGuard profile has no [Peer] section.", sut.VpnStatus);
        Assert.DoesNotContain(FakeKey, sut.VpnStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Choose_WithAnEmptyPaste_ExplainsAndSendsNothing()
    {
        // Arrange
        var vpn = NewVpn();
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromEntered("   \n ")).Object, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal("Nothing was entered.", sut.VpnStatus);
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Choose_WhenSupplyingThrows_ExplainsInsteadOfDoingNothing()
    {
        // Arrange
        var vpn = NewVpn();
        vpn.Setup(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException(FakeAddress));
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(FakeConf())).Object, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal("The WireGuard profile could not be applied.", sut.VpnStatus);
        Assert.DoesNotContain(_log.Lines, l => l.Contains(FakeAddress, StringComparison.Ordinal));
    }

    [Fact]
    public void Result_ToString_NeverPrintsTheProfile()
    {
        // Arrange
        var result = VpnProfileInputResult.FromText(FakeConf());

        // Act
        var text = result.ToString();

        // Assert
        Assert.DoesNotContain(FakeKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeAddress, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, VpnProfileInputKind.Cancelled)]
    [InlineData("", VpnProfileInputKind.Failed)]
    [InlineData("  ", VpnProfileInputKind.Failed)]
    [InlineData("[Interface]", VpnProfileInputKind.Text)]
    public void FromEntered_MapsDialogAnswers(string? entered, VpnProfileInputKind expected)
    {
        // Arrange
        var text = entered;

        // Act
        var result = VpnProfileInputResult.FromEntered(text);

        // Assert
        Assert.Equal(expected, result.Kind);
    }

    [Fact]
    public async Task Choose_WithNoValidatorRegistered_RefusesVisiblyAndSendsNothing()
    {
        // Arrange
        var vpn = NewVpn();
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(FakeConf())).Object, null, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal("Checking a WireGuard profile is not available on this device.", sut.VpnStatus);
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Choose_WhenTheRequestIsCancelled_SaysNothing()
    {
        // Arrange
        var input = _fixture.GetMock<IVpnProfileInput>();
        input.Setup(i => i.RequestAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
        var sut = NewSut(input.Object, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.False(sut.HasVpnStatus);
    }

    [Fact]
    public async Task Choose_WhenFailedWithoutText_StillSaysSomething()
    {
        // Arrange
        var sut = NewSut(InputReturning(new VpnProfileInputResult(VpnProfileInputKind.Failed)).Object, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal("The WireGuard profile chooser failed.", sut.VpnStatus);
    }

    [Fact]
    public async Task Choose_WhenSupplyingIsCancelled_SaysNothing()
    {
        // Arrange
        var vpn = NewVpn();
        vpn.Setup(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(FakeConf())).Object, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.False(sut.HasVpnStatus);
    }

    [Fact]
    public async Task Choose_WithTheRealValidator_AcceptsAFullProfile()
    {
        // Arrange
        var good = FakeConf();
        var vpn = NewVpn();
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(good)).Object, new WireGuardConfValidator(), vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(good, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(sut.HasVpnStatus);
    }

    [Fact]
    public async Task Choose_WithTheRealValidator_RejectsAProfileWithoutAPeer()
    {
        // Arrange
        var noPeer = $"[Interface]\nPrivateKey = {FakeKey}\nAddress = {FakeAddress}\nDNS = 100.64.0.0\n";
        var vpn = NewVpn();
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(noPeer)).Object, new WireGuardConfValidator(), vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("WireGuard profile has no [Peer] section.", sut.VpnStatus);
        Assert.DoesNotContain(FakeKey, sut.VpnStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EndToEnd_PickerThrowsPermissionDenied_SaysPermissionNotUnreadable()
    {
        // Arrange
        var input = new MauiVpnProfileInput(_ => throw new UnauthorizedAccessException(FakeKey));
        var sut = NewSut(input, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal(MauiVpnProfileInput.PermissionDenied, sut.VpnStatus);
    }

    [Fact]
    public async Task EndToEnd_PickerThrowsIo_SaysTheFileCouldNotBeOpened()
    {
        // Arrange
        var input = new MauiVpnProfileInput(_ => throw new FileNotFoundException(FakeKey));
        var sut = NewSut(input, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal(MauiVpnProfileInput.FileNotReadable, sut.VpnStatus);
    }

    [Fact]
    public async Task EndToEnd_PickedFileIsHuge_IsRefusedWithoutReadingItAll()
    {
        // Arrange
        var huge = new MemoryStream(new byte[MauiVpnProfileInput.MaxFileBytes + 1]);
        var input = new MauiVpnProfileInput(_ => Task.FromResult<Stream?>(huge));
        var sut = NewSut(input, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal(MauiVpnProfileInput.TooLarge, sut.VpnStatus);
    }

    // ---- e2e-style through the file chooser (MauiVpnProfileInput) and the view model ----

    [Fact]
    public async Task EndToEnd_PickerReturnsAFile_ProfileIsSupplied()
    {
        // Arrange
        var conf = FakeConf();
        var vpn = NewVpn();
        var input = new MauiVpnProfileInput(_ => Task.FromResult<Stream?>(new MemoryStream(Encoding.UTF8.GetBytes(conf))));
        var sut = NewSut(input, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(conf, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EndToEnd_PickerCancels_NothingHappens()
    {
        // Arrange
        var vpn = NewVpn();
        var input = new MauiVpnProfileInput(_ => Task.FromResult<Stream?>(null));
        var sut = NewSut(input, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(sut.HasVpnStatus);
    }

    [Fact]
    public async Task EndToEnd_PickerIsNotImplemented_SaysThePickerIsUnavailableNotTheFileUnreadable()
    {
        // Arrange (the Linux head today: FilePicker.Default throws NotImplementedException)
        var vpn = NewVpn();
        var input = new MauiVpnProfileInput(_ => throw new NotImplementedException());
        var sut = NewSut(input, ValidatorReturning(null).Object, vpn.Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal(MauiVpnProfileInput.PickerUnavailable, sut.VpnStatus);
        vpn.Verify(v => v.SupplyProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EndToEnd_PickedFileIsNotAProfile_IsExplained()
    {
        // Arrange
        var input = new MauiVpnProfileInput(_ => Task.FromResult<Stream?>(new MemoryStream(Encoding.UTF8.GetBytes("hello"))));
        var sut = NewSut(input, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.Equal(MauiVpnProfileInput.NotAProfile, sut.VpnStatus);
    }

    [Fact]
    public async Task EndToEnd_WholeFlow_NeverLogsTheProfile()
    {
        // Arrange
        var sut = NewSut(InputReturning(VpnProfileInputResult.FromText(FakeConf())).Object, ValidatorReturning(null).Object, NewVpn().Object);

        // Act
        await sut.ChooseVpnProfileAsync();

        // Assert
        Assert.NotEmpty(_log.Lines);
        Assert.DoesNotContain(_log.Lines, l => l.Contains(FakeKey, StringComparison.Ordinal) || l.Contains(FakeAddress, StringComparison.Ordinal) || l.Contains("192.0.2.1", StringComparison.Ordinal));
    }

    [Fact]
    public void TvNeverShowsTheChooser()
    {
        // Arrange
        var sut = NewSut(InputReturning(VpnProfileInputResult.Cancelled).Object, null, NewVpn().Object);

        // Act
        sut.SetViewport(1920, 1080, true);

        // Assert
        Assert.False(sut.ShowVpnProfilePicker);
    }

    private sealed class CapturingLogger : ILogger<HomeViewModel>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception));
        }
    }
}
