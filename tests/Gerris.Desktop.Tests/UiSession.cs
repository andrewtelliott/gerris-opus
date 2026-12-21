using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Gerris.TestKit;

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

    /// <summary>Per-user files (the engine's recovery journal included) go to a temp folder, never the real user folder.</summary>
    private static readonly TempWorkspace UserFolder = TempWorkspace.Create();
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() =>
    {
        UserData.FolderOverride = UserFolder.Root;
        return HeadlessUnitTestSession.StartNew(typeof(UiSession));
    });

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

    [AssemblyCleanup]
    public static void Stop()
    {
        if (Session.IsValueCreated)
        {
            Session.Value.Dispose();
        }
    }
}
