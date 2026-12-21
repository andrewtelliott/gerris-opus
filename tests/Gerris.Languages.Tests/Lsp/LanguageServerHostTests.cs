using System.Diagnostics;
using System.Globalization;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Microsoft.Extensions.Time.Testing;

namespace Gerris.Languages.Tests.Lsp;

/// <summary>
/// G-111: language servers start on demand, are shared per command and workspace, stop when idle or when their
/// workspace closes, and are restarted after a crash a bounded number of times. Servers are real child processes
/// (<c>tests/Gerris.FakeProcess</c>); the idle timer and the restart window run on a fake clock.
/// </summary>
[TestClass]
public sealed class LanguageServerHostTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task AcquireAsync_AcquiresRacingTheFirstStart_ShareOneProcess()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        launcher.Gate.Reset();
        await using var host = new LanguageServerHost(start: launcher.Start);
        var root = Trusted(workspace);
        Assert.AreEqual(0, launcher.Starts, "A server was started before anyone asked for it.");

        // Each call reserves its place synchronously, then waits on the start the closed gate is holding back.
        var pending = Enumerable.Range(0, 8)
            .Select(_ => host.AcquireAsync(Server("sleep-forever"), DefinitionOrigin.User, root))
            .ToArray();
        await launcher.Entered.Task.WaitAsync(Patience);
        Assert.IsFalse(pending.Any(acquire => acquire.IsCompleted), "An acquire completed before the server had started.");
        launcher.Gate.Set();
        var leases = await Task.WhenAll(pending).WaitAsync(Patience);

        Assert.AreEqual(1, launcher.Starts);
        foreach (var lease in leases)
        {
            Assert.IsTrue(lease.IsSuccess, lease.ToString());
            Assert.AreSame(leases[0].Value.Process, lease.Value.Process);
        }

        Assert.IsFalse(leases[0].Value.Process.HasExited);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task AcquireAsync_SameCommandAndWorkspace_SharesTheProcess_OtherWorkspaceOrCommandDoesNot()
    {
        using var first = TempWorkspace.Create();
        using var second = TempWorkspace.Create();
        var launcher = new Launcher();
        await using var host = new LanguageServerHost(start: launcher.Start);

        // Two languages naming the same server arrive as two equal commands, never as the same object.
        var one = await AcquireAsync(host, Trusted(first), "pwd", "sleep-forever");
        var sameAgain = await AcquireAsync(host, Trusted(first), "pwd", "sleep-forever");
        var otherWorkspace = await AcquireAsync(host, Trusted(second), "pwd", "sleep-forever");
        var otherCommand = await AcquireAsync(host, Trusted(first), "out:other", "sleep-forever");

        Assert.AreSame(one.Process, sameAgain.Process);
        Assert.AreNotSame(one.Process, otherWorkspace.Process);
        Assert.AreNotSame(one.Process, otherCommand.Process);
        Assert.AreNotEqual(one.Process.Id, otherWorkspace.Process.Id);
        Assert.AreEqual(3, launcher.Starts);
        // Each server runs in its own workspace root, and its standard output reaches the lease holder.
        Assert.AreEqual(Trusted(first).Root.Path.Value, WorkspaceRoot.Open(await ReadLineAsync(one.Process)).Value.Path.Value);
        Assert.AreEqual(Trusted(second).Root.Path.Value, WorkspaceRoot.Open(await ReadLineAsync(otherWorkspace.Process)).Value.Path.Value);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Release_LastLease_StopsTheProcessOnlyAfterAFullIdlePeriod()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        var time = new FakeTimeProvider();
        await using var host = new LanguageServerHost(new LanguageServerHostOptions { IdleTimeout = Idle }, time, launcher.Start);
        var root = Trusted(workspace);
        var a = await AcquireAsync(host, root, "sleep-forever");
        var b = await AcquireAsync(host, root, "sleep-forever");
        var process = a.Process;

        // One lease is one hold, however often it is disposed: b still keeps the server alive.
        a.Dispose();
        a.Dispose();
        time.Advance(Idle * 2);
        var c = await AcquireAsync(host, root, "sleep-forever");
        Assert.AreSame(process, c.Process, "The server was stopped while a lease was held.");

        b.Dispose();
        c.Dispose();
        time.Advance(Idle - TimeSpan.FromSeconds(1));
        var d = await AcquireAsync(host, root, "sleep-forever");
        Assert.AreSame(process, d.Process, "The server was stopped before the idle period had passed.");

        // The idle period starts over with the next last release.
        d.Dispose();
        time.Advance(Idle - TimeSpan.FromSeconds(1));
        var e = await AcquireAsync(host, root, "sleep-forever");
        Assert.AreSame(process, e.Process, "An idle period cancelled by an acquire still counted.");

        e.Dispose();
        time.Advance(Idle);
        await process.Exited.WaitAsync(Patience);
        Assert.AreEqual(1, launcher.Starts);

        // An idle stop is not a failure: the next use starts a fresh server.
        var f = await AcquireAsync(host, root, "sleep-forever");
        Assert.AreNotSame(process, f.Process);
        Assert.IsFalse(f.Process.HasExited);
        Assert.AreEqual(2, launcher.Starts);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task AcquireAsync_CancelledWhileStarting_LeavesNoProcessBehindOnceIdle()
    {
        using var workspace = TempWorkspace.Create();
        var launched = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = new Launcher { Launched = launched };
        launcher.Gate.Reset();
        var time = new FakeTimeProvider();
        await using var host = new LanguageServerHost(new LanguageServerHostOptions { IdleTimeout = Idle }, time, launcher.Start);
        var root = Trusted(workspace);
        using var cancellation = new CancellationTokenSource();

        var pending = host.AcquireAsync(Server("sleep-forever"), DefinitionOrigin.User, root, cancellation.Token);
        await launcher.Entered.Task.WaitAsync(Patience);
        await cancellation.CancelAsync();
        var abandoned = await pending.WaitAsync(Patience);
        // The only interested caller is gone, and the idle period runs out while the process is still being launched.
        time.Advance(Idle);
        launcher.Gate.Set();

        Assert.AreEqual(ErrorCodes.Cancelled, ErrorOf(abandoned).Code);
        using var orphan = await launched.Task.WaitAsync(Patience);
        using var timeout = new CancellationTokenSource(Patience);
        await orphan.WaitForExitAsync(timeout.Token);
        Assert.IsTrue(orphan.HasExited, "The process whose start nobody waited for was left running.");

        var fresh = await AcquireAsync(host, root, "sleep-forever");
        Assert.IsFalse(fresh.Process.HasExited);
        Assert.AreEqual(2, launcher.Starts);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task CloseWorkspaceAsync_StopsThatWorkspacesServers_AndLeavesOtherWorkspacesRunning()
    {
        using var closing = TempWorkspace.Create();
        using var staying = TempWorkspace.Create();
        var launcher = new Launcher();
        var time = new FakeTimeProvider();
        await using var host = new LanguageServerHost(new LanguageServerHostOptions { IdleTimeout = Idle }, time, launcher.Start);
        var leased = await AcquireAsync(host, Trusted(closing), "sleep-forever");
        var released = await AcquireAsync(host, Trusted(closing), "out:second", "sleep-forever");
        var unleased = released.Process;
        released.Dispose();
        var kept = await AcquireAsync(host, Trusted(staying), "sleep-forever");

        // The root is opened anew: a workspace is identified by its path, not by the object describing it.
        await host.CloseWorkspaceAsync(Trusted(closing).Root).WaitAsync(Patience);

        Assert.IsTrue(leased.Process.HasExited, "A leased server of the closed workspace is still running.");
        Assert.IsTrue(unleased.HasExited, "An unleased server of the closed workspace is still running.");
        var keptAgain = await AcquireAsync(host, Trusted(staying), "sleep-forever");
        Assert.AreSame(kept.Process, keptAgain.Process);
        Assert.IsFalse(kept.Process.HasExited);
        Assert.AreEqual(3, launcher.Starts);

        // Closing is not a failure: reopening starts a fresh server, which the stale lease no longer affects.
        var reopened = await AcquireAsync(host, Trusted(closing), "sleep-forever");
        Assert.AreEqual(4, launcher.Starts);
        leased.Dispose();
        time.Advance(Idle * 2);
        var reopenedAgain = await AcquireAsync(host, Trusted(closing), "sleep-forever");
        Assert.AreSame(reopened.Process, reopenedAgain.Process);
        Assert.IsFalse(reopened.Process.HasExited);
        Assert.AreEqual(4, launcher.Starts);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task AcquireAsync_AfterTheServerCrashedWhileLeased_StartsANewProcess()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        var time = new FakeTimeProvider();
        await using var host = new LanguageServerHost(new LanguageServerHostOptions { IdleTimeout = Idle }, time, launcher.Start);
        var root = Trusted(workspace);
        var crashing = await AcquireAsync(host, root, "readline", "exit:3");
        var crashed = crashing.Process;

        // The server answers one line written to its standard input, then dies with exit code 3.
        await crashed.StandardInput.WriteAsync("die\n"u8.ToArray()).AsTask().WaitAsync(Patience);
        await crashed.StandardInput.FlushAsync().WaitAsync(Patience);
        var answer = await ReadLineAsync(crashed);
        var exitCode = await crashed.Exited.WaitAsync(Patience);
        var restarted = await AcquireAsync(host, root, "readline", "exit:3");

        Assert.AreEqual("got:die", answer);
        Assert.AreEqual(3, exitCode);
        Assert.AreNotSame(crashed, restarted.Process);
        Assert.IsFalse(restarted.Process.HasExited);
        Assert.AreEqual(2, launcher.Starts);

        // The lease on the dead process holds nothing: releasing it must not start the new server's idle countdown.
        crashing.Dispose();
        time.Advance(Idle * 2);
        var again = await AcquireAsync(host, root, "readline", "exit:3");
        Assert.AreSame(restarted.Process, again.Process);
        Assert.AreEqual(2, launcher.Starts);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task AcquireAsync_ServerThatKeepsCrashing_IsRefusedAsProviderFailureUntilTheWindowHasPassed()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        var time = new FakeTimeProvider();
        var window = TimeSpan.FromMinutes(2);
        var options = new LanguageServerHostOptions { MaxRestarts = 2, RestartWindow = window };
        await using var host = new LanguageServerHost(options, time, launcher.Start);
        var root = Trusted(workspace);

        // The first start and both allowed restarts all die at once.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var lease = await AcquireAsync(host, root, "err:boom", "exit:9");
            Assert.AreEqual(9, await lease.Process.Exited.WaitAsync(Patience));
            StringAssert.Contains(lease.Process.ErrorOutput, "boom");
        }

        var refused = ErrorOf(await host.AcquireAsync(Server("err:boom", "exit:9"), DefinitionOrigin.User, root).WaitAsync(Patience));

        Assert.AreEqual(ErrorCodes.ProviderFailure, refused.Code);
        Assert.AreEqual(LanguageServerHost.CrashLoop, refused.Details!["reason"]);
        Assert.AreEqual("9", refused.Details["exitCode"]);
        Assert.AreEqual(3, launcher.Starts, "A server in a crash loop was started again.");

        time.Advance(window);
        using var later = await AcquireAsync(host, root, "err:boom", "exit:9");
        Assert.AreEqual(4, launcher.Starts);
    }

    [TestMethod]
    public async Task AcquireAsync_CommandTheResolverRefuses_FailsWithItsErrorAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        await using var host = new LanguageServerHost(start: launcher.Start);
        var untrusted = new ProviderWorkspace(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: false);

        var denied = ErrorOf(await host.AcquireAsync(Server("sleep-forever"), DefinitionOrigin.Workspace, untrusted));
        var missing = ErrorOf(await host.AcquireAsync(new ProviderCommand(workspace.PathOf("no-such-server")), DefinitionOrigin.User, Trusted(workspace)));

        Assert.AreEqual(ErrorCodes.PermissionDenied, denied.Code);
        Assert.AreEqual(ProviderExecutableResolver.WorkspaceUntrusted, denied.Details!["reason"]);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, missing.Code);
        Assert.AreEqual(0, launcher.Starts);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task AcquireAsync_FileThatCannotBeExecuted_IsProviderUnavailableEveryTime_NotACrashLoop()
    {
        using var workspace = TempWorkspace.Create();
        var notAProgram = new ProviderCommand(workspace.WriteText("server", "not a program"));
        var launcher = new Launcher();
        await using var host = new LanguageServerHost(new LanguageServerHostOptions { MaxRestarts = 1 }, start: launcher.Start);

        // Nothing ran, so nothing crashed: every attempt is made, and fails the same way, beyond the restart limit.
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var failed = ErrorOf(await host.AcquireAsync(notAProgram, DefinitionOrigin.User, Trusted(workspace)).WaitAsync(Patience));

            Assert.AreEqual(ErrorCodes.ProviderUnavailable, failed.Code);
            Assert.AreEqual(LanguageServerHost.StartFailed, failed.Details!["reason"]);
            Assert.AreEqual(attempt, launcher.Starts);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task DisposeAsync_KillsLeasedAndIdleProcessTrees_AndRefusesLaterAcquires()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        var time = new FakeTimeProvider();
        await using var host = new LanguageServerHost(new LanguageServerHostOptions { IdleTimeout = Idle }, time, launcher.Start);
        var root = Trusted(workspace);
        var leased = await AcquireAsync(host, root, "spawn-child", "sleep-forever");
        var childLine = await ReadLineAsync(leased.Process);
        StringAssert.StartsWith(childLine, "child:");
        using var grandchild = Process.GetProcessById(int.Parse(childLine["child:".Length..], CultureInfo.InvariantCulture));
        var released = await AcquireAsync(host, root, "sleep-forever");
        var idle = released.Process;
        released.Dispose(); // Its idle timer is now pending.

        await host.DisposeAsync().AsTask().WaitAsync(Patience);

        Assert.IsTrue(leased.Process.HasExited, "Dispose returned while a leased server was running.");
        Assert.IsTrue(idle.HasExited, "Dispose returned while an idle server was running.");
        using var timeout = new CancellationTokenSource(Patience);
        await grandchild.WaitForExitAsync(timeout.Token);
        Assert.IsTrue(grandchild.HasExited, "A process the server had started survived.");

        // The cancelled idle timer and the stale lease do nothing, and nothing can be started any more.
        time.Advance(Idle * 2);
        leased.Dispose();
        var afterDispose = ErrorOf(await host.AcquireAsync(Server("sleep-forever"), DefinitionOrigin.User, root).WaitAsync(Patience));
        Assert.AreEqual(ErrorCodes.InvalidState, afterDispose.Code);
        Assert.AreEqual(2, launcher.Starts);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Retire_FiftyTimesInARow_NeverHandsOutTheRetiredProcessAndNeverCountsACrash()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        var time = new FakeTimeProvider();
        await using var host = new LanguageServerHost(new LanguageServerHostOptions { IdleTimeout = Idle }, time, launcher.Start);
        var root = Trusted(workspace);

        for (var round = 1; round <= 50; round++)
        {
            var lease = await AcquireAsync(host, root, "sleep-forever");

            // Each acquire after a retire starts a fresh process: the retired one is never handed out again.
            Assert.AreEqual(round, launcher.Starts);
            Assert.IsFalse(lease.Process.HasExited);
            lease.Retire();
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task RestartAsync_ServerRefusedAsCrashLoop_ClearsRefusalAndNextAcquireStarts()
    {
        using var workspace = TempWorkspace.Create();
        var launcher = new Launcher();
        var time = new FakeTimeProvider();
        var options = new LanguageServerHostOptions { MaxRestarts = 2, RestartWindow = TimeSpan.FromMinutes(2) };
        await using var host = new LanguageServerHost(options, time, launcher.Start);
        var root = Trusted(workspace);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var lease = await AcquireAsync(host, root, "err:boom", "exit:9");
            Assert.AreEqual(9, await lease.Process.Exited.WaitAsync(Patience));
        }

        var refused = await host.AcquireAsync(Server("err:boom", "exit:9"), DefinitionOrigin.User, root).WaitAsync(Patience);
        Assert.IsFalse(refused.IsSuccess);

        Assert.IsTrue((await host.RestartAsync(Server("err:boom", "exit:9"), DefinitionOrigin.User, root)).IsSuccess);
        using var started = await AcquireAsync(host, root, "err:boom", "exit:9");
        Assert.AreEqual(4, launcher.Starts);
    }

    private static ProviderCommand Server(params string[] operations) => new(FakeProcess.ExecutablePath, operations);

    private static ProviderWorkspace Trusted(TempWorkspace workspace) => new(WorkspaceRoot.Open(workspace.Root).Value, IsTrusted: true);

    private static async Task<LanguageServerLease> AcquireAsync(LanguageServerHost host, ProviderWorkspace workspace, params string[] operations)
    {
        var acquired = await host.AcquireAsync(Server(operations), DefinitionOrigin.User, workspace).WaitAsync(Patience);
        Assert.IsTrue(acquired.IsSuccess, acquired.ToString());
        return acquired.Value;
    }

    private static OperationError ErrorOf(OperationResult<LanguageServerLease> result)
    {
        if (result.IsSuccess)
        {
            result.Value.Dispose();
            Assert.Fail("A lease was granted where a refusal was expected.");
        }

        return result.Error!;
    }

    /// <summary>Reads the next line of the server's standard output. Call at most once per process (the reader buffers).</summary>
    private static async Task<string> ReadLineAsync(LanguageServerProcess process)
    {
        var reader = new StreamReader(process.StandardOutput, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 256, leaveOpen: true);
        var line = await reader.ReadLineAsync().WaitAsync(Patience);
        return line ?? throw new InvalidOperationException("The server closed its standard output without writing a line.");
    }

    /// <summary>The real launcher, counted, and optionally held back until the test opens the gate.</summary>
    private sealed class Launcher
    {
        private int _starts;

        public int Starts => Volatile.Read(ref _starts);

        /// <summary>Reset to hold every start inside the launcher until it is set again.</summary>
        public ManualResetEventSlim Gate { get; } = new(initialState: true);

        /// <summary>Completes when the first start has reached the launcher.</summary>
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, receives an independent handle on the first process started, to watch it from outside the host.</summary>
        public TaskCompletionSource<Process>? Launched { get; init; }

        public OperationResult<OwnedProcess> Start(ProcessSpec spec)
        {
            Interlocked.Increment(ref _starts);
            Entered.TrySetResult();
            if (!Gate.Wait(Patience))
            {
                throw new TimeoutException("The test never opened the launcher gate.");
            }

            var started = ProcessLauncher.Start(spec);
            if (started.IsSuccess && Launched is { Task.IsCompleted: false } launched)
            {
                launched.SetResult(Process.GetProcessById(started.Value.Id));
            }

            return started;
        }
    }
}
