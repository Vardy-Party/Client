using Avalonia;
using Avalonia.Headless;
using Avalonia.Themes.Fluent;

namespace VardyParty.Linux.Dialogs.Tests;

/// <summary>
/// One headless Avalonia for the whole test process (it cannot be started twice). Every test body runs
/// on its UI thread through <see cref="RunAsync"/>.
/// </summary>
internal static class HeadlessDialogSession
{
    private static readonly Lazy<HeadlessUnitTestSession> Session =
        new(() => HeadlessUnitTestSession.StartNew(typeof(App)));

    public static Task RunAsync(Func<Task> body) =>
        Session.Value.Dispatch(
            async () =>
            {
                await body();
                return true;
            },
            CancellationToken.None);

    public sealed class App : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());

        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
