using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AutoFixture;
using VardyParty.Linux.Services;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>Client#387: real presses in a headless window, with the app's menu state.</summary>
public class LinuxMenuClickAwayTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private sealed class Screen
    {
        public PlaybackChromePresenter Chrome { get; } = new();
        public int Underneath { get; private set; }
        public int MenuItem { get; private set; }
        public int FullscreenToggles { get; private set; }
        private readonly LinuxMenuClickAway _clickAway = new();
        private readonly Window _window;
        private readonly Button _under, _item, _menuButton;

        public Screen(string title)
        {
            _under = new Button { Content = title, Width = 100, Height = 40 };
            _item = new Button { Content = title, Width = 100, Height = 40 };
            _menuButton = new Button { Content = "M", Width = 40, Height = 40 };
            var menu = new Border { Child = _item, Padding = new Thickness(10) };
            _under.Click += (_, _) => Underneath++;
            _item.Click += (_, _) => MenuItem++;
            _menuButton.Click += (_, _) => Chrome.ToggleMenu();
            var canvas = new Canvas();
            Place(canvas, _under, 10, 200);
            Place(canvas, _menuButton, 340, 10);
            Place(canvas, menu, 260, 60);
            _window = new Window { Width = 400, Height = 300, Content = canvas };
            // As the page wires it: a double tap on the picture toggles full screen.
            _under.AddHandler(
                InputElement.DoubleTappedEvent,
                (_, _) =>
                {
                    if (!_clickAway.IsTailOfClickAway())
                    {
                        FullscreenToggles++;
                    }
                },
                RoutingStrategies.Bubble,
                handledEventsToo: true);
            _window.AddHandler(
                InputElement.PointerPressedEvent,
                (_, e) => _clickAway.Handle(e, Chrome.IsMenuVisible, menu, _menuButton, Chrome.HideMenu),
                RoutingStrategies.Tunnel);
            _window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        private static void Place(Canvas canvas, Control control, double x, double y)
        {
            Canvas.SetLeft(control, x);
            Canvas.SetTop(control, y);
            canvas.Children.Add(control);
        }

        public void ClickUnderneath() => Click(_under);
        public void ClickMenuItem() => Click(_item);
        public void ClickMenuButton() => Click(_menuButton);
        public void Close() => _window.Close();

        private void Click(Control target)
        {
            var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), _window)!.Value;
            _window.MouseDown(at, MouseButton.Left);
            _window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [Fact]
    public Task AClickAway_ClosesTheMenu_AndDoesNothingElse() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var screen = new Screen(_fixture.Create<string>());
        screen.Chrome.ToggleMenu();

        // Act
        screen.ClickUnderneath();

        // Assert
        Assert.False(screen.Chrome.IsMenuVisible);
        Assert.Equal(0, screen.Underneath);
        screen.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task AClickInTheMenu_Acts_AndLeavesItOpen() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var screen = new Screen(_fixture.Create<string>());
        screen.Chrome.ToggleMenu();

        // Act
        screen.ClickMenuItem();

        // Assert
        Assert.True(screen.Chrome.IsMenuVisible);
        Assert.Equal(1, screen.MenuItem);
        screen.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task TheMenuButton_StillClosesTheMenuItself() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var screen = new Screen(_fixture.Create<string>());
        screen.Chrome.ToggleMenu();

        // Act
        screen.ClickMenuButton();

        // Assert
        Assert.False(screen.Chrome.IsMenuVisible);
        screen.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task ADoubleClickAway_ClosesTheMenu_AndDoesNotToggleFullScreen() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var screen = new Screen(_fixture.Create<string>());
        screen.Chrome.ToggleMenu();

        // Act
        screen.ClickUnderneath();
        screen.ClickUnderneath();

        // Assert
        Assert.False(screen.Chrome.IsMenuVisible);
        Assert.Equal(0, screen.FullscreenToggles);
        screen.Close();
        return Task.CompletedTask;
    });

    /// <summary>Client#387, the rule: a press that closes the menu does nothing else, then or as half of a double click.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public Task Client387_TheClickThatClosesTheMenu_NeverCountsTowardsFullScreen(long laterMs, bool stillItsTail) =>
        HeadlessDialogSession.RunAsync(() =>
        {
            // Arrange
            var now = (long)_fixture.Create<int>();
            var clickAway = new LinuxMenuClickAway(() => now);
            var menu = new Border();
            var under = new Border { Background = Avalonia.Media.Brushes.Black };
            var window = new Window { Width = 200, Height = 200, Content = under };
            var closes = 0;
            window.AddHandler(
                InputElement.PointerPressedEvent,
                (_, e) => clickAway.Handle(e, menuOpen: true, menu, menuButton: null, () => closes++),
                RoutingStrategies.Tunnel);
            window.Show();
            var before = clickAway.IsTailOfClickAway();
            window.MouseDown(new Avalonia.Point(100, 100), MouseButton.Left);

            // Act
            now += laterMs;
            var tail = clickAway.IsTailOfClickAway();

            // Assert
            Assert.False(before);
            Assert.Equal(1, closes);
            Assert.Equal(stillItsTail, tail);
            window.Close();
            return Task.CompletedTask;
        });

    [Fact]
    public Task WithNoMenuOpen_ClicksWorkAsBefore() => HeadlessDialogSession.RunAsync(() =>
    {
        // Arrange
        var screen = new Screen(_fixture.Create<string>());

        // Act
        screen.ClickUnderneath();

        // Assert
        Assert.Equal(1, screen.Underneath);
        screen.Close();
        return Task.CompletedTask;
    });
}
