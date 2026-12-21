using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Tests;

/// <summary>
/// The one headless Avalonia session of this test assembly. Every UI test body runs on its dispatcher thread through
/// <see cref="Run(Action)"/>, each with a fresh <see cref="App"/> (styles and engine included), so tests stay isolated
/// while MSTest schedules them in parallel.
/// </summary>
[TestClass]
public static class UiSession
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(UiSession)));

    /// <summary>The real application class on the headless platform (found by <see cref="HeadlessUnitTestSession"/> by name).</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    public static void Run(Action body) => Wait(Session.Value.Dispatch(body, CancellationToken.None));

    /// <summary>Like <see cref="Run"/> for a body that awaits; the session keeps the UI thread running until the task ends.</summary>
    public static void RunAsync(Func<Task> body) =>
        Wait(Session.Value.Dispatch<bool>(
            async () =>
            {
                await body();
                return true;
            },
            CancellationToken.None));

    private static void Wait(Task run)
    {
        if (!run.Wait(Limit))
        {
            Assert.Fail($"The UI test body did not finish within {Limit.TotalSeconds:F0} s.");
        }
    }

    /// <summary>Runs everything queued on the UI thread (posted replays, layout, deferred validation).</summary>
    public static void Pump() => Dispatcher.UIThread.RunJobs();

    /// <summary>
    /// Pumps the UI until <paramref name="condition"/> holds. Replies from the fake adapter are handled off the UI
    /// thread, so one pump can run before the result is posted; the bound keeps a missing result a failure.
    /// </summary>
    internal static async Task WaitUntilAsync(ShellWindow shell, Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            ShellTesting.Settle(shell);
            await Task.Delay(10);
        }
    }

    /// <summary>Pumps the UI until <paramref name="condition"/> holds, bounded as <see cref="WaitUntilAsync(ShellWindow, Func{bool})"/>.</summary>
    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            Pump();
            await Task.Delay(10);
        }
    }

    [AssemblyCleanup]
    public static void Stop()
    {
        if (Session.IsValueCreated)
        {
            Session.Value.Dispose();
        }
    }
}
