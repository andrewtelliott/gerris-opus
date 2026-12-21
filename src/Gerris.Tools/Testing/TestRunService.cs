using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Testing;

/// <summary>
/// Starts and lists the test runs of one workspace. The MCP tools and the desktop panel both start runs here, so a run
/// started by either one is listed by both. Each run owns a fresh results directory until its owner calls
/// <see cref="TestRunHandle.Release"/>; disposing the service releases the runs it still holds.
/// </summary>
public sealed class TestRunService(ExecutionService execution, WorkspaceRoot? workspace = null) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<TestRunHandle> _runs = [];
    private bool _disposed;

    /// <summary>
    /// Raised once per started run, after <see cref="List"/> includes it and outside the lock. Subscribers that need the
    /// runs already going call <see cref="List"/> after subscribing; a run may then appear in both, so match by
    /// <see cref="ExecutionOperation.Id"/>. A throwing subscriber does not fail the start.
    /// </summary>
    public event Action<TestRun>? Started;

    /// <summary>Starts the declared test profile <paramref name="profileId"/> of the workspace (see <see cref="TestRunner.StartRun"/>).</summary>
    /// <returns>The discovery and selection errors, or the errors of <see cref="Start(TestRunnerProfile, string?, bool, bool)"/>.</returns>
    public OperationResult<TestRunHandle> Start(WorkspaceRoot root, IgnoreRules exclusions, string profileId, string? filter, bool fullyQualified, bool noBuild)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(exclusions);
        ArgumentNullException.ThrowIfNull(profileId);
        var discovered = TestProfileDiscovery.Discover(root, exclusions);
        if (!discovered.IsSuccess)
        {
            return OperationResult<TestRunHandle>.Failure(discovered.Error!);
        }

        var profile = TestProfileDiscovery.Select(discovered.Value.Profiles, profileId);
        return profile.IsSuccess
            ? Start(profile.Value, filter, fullyQualified, noBuild)
            : OperationResult<TestRunHandle>.Failure(profile.Error!);
    }

    /// <summary>Starts a run of <paramref name="profile"/> in a fresh results directory.</summary>
    /// <returns>The errors of <see cref="TestRunner.StartRun"/>, or <c>invalid_state</c> once the service is disposed.</returns>
    public OperationResult<TestRunHandle> Start(TestRunnerProfile profile, string? filter, bool fullyQualified, bool noBuild)
    {
        ArgumentNullException.ThrowIfNull(profile);
        // A fresh directory per run keeps each TRX separate; the run is read back from it when it ends.
        var resultsDirectory = Path.Combine(Path.GetTempPath(), "gerris-tests", Path.GetRandomFileName());
        Directory.CreateDirectory(resultsDirectory);
        var run = TestRunner.StartRun(execution, profile, resultsDirectory, filter, noBuild, fullyQualified, workspace);
        if (!run.IsSuccess)
        {
            Directory.Delete(resultsDirectory, recursive: true);
            return OperationResult<TestRunHandle>.Failure(run.Error!);
        }

        var handle = new TestRunHandle(run.Value, execution, resultsDirectory, this);
        bool disposed;
        lock (_gate)
        {
            disposed = _disposed;
            if (!disposed)
            {
                _runs.Add(handle);
            }
        }

        if (disposed)
        {
            // Disposed while starting: nothing keeps this run, so it is stopped and its directory released.
            handle.Release();
            return OperationResult<TestRunHandle>.Failure(ErrorCodes.InvalidState, "The test run service is shut down.");
        }

        RaiseStarted(handle.Run);
        return OperationResult.Success(handle);
    }

    /// <summary>The runs this service holds, in start order: running ones and the finished ones their owners have not released.</summary>
    public IReadOnlyList<TestRun> List()
    {
        lock (_gate)
        {
            return [.. _runs.Select(handle => handle.Run)];
        }
    }

    /// <summary>Stops and releases every run still held. Later starts fail with <c>invalid_state</c>.</summary>
    public void Dispose()
    {
        TestRunHandle[] held;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            held = [.. _runs];
        }

        foreach (var handle in held)
        {
            handle.Release();
        }
    }

    /// <summary>Releases the held run started as <paramref name="executionId"/>, as its owner's <see cref="TestRunHandle.Release"/> would; an id not held is ignored.</summary>
    public void Release(string executionId)
    {
        TestRunHandle? handle;
        lock (_gate)
        {
            handle = _runs.Find(candidate => candidate.Run.Execution.Id == executionId);
        }

        handle?.Release();
    }

    internal void Forget(TestRunHandle handle)
    {
        lock (_gate)
        {
            _runs.Remove(handle);
        }
    }

    private void RaiseStarted(TestRun run)
    {
        var handlers = Started;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action<TestRun>>())
        {
            try
            {
                handler(run);
            }
            catch (Exception)
            {
                // A subscriber's failure is its own; the run has started and must not be reported as failed.
            }
        }
    }
}

/// <summary>
/// A started run and its owner's hold on it. <see cref="Release"/> stops the run if it still goes, then deletes its
/// results directory once the runner has exited (at once when it already has). Release is idempotent.
/// </summary>
public sealed class TestRunHandle
{
    private readonly ExecutionService _execution;
    private readonly TestRunService _owner;
    private int _released;

    internal TestRunHandle(TestRun run, ExecutionService execution, string resultsDirectory, TestRunService owner)
    {
        Run = run;
        _execution = execution;
        ResultsDirectory = resultsDirectory;
        _owner = owner;
    }

    /// <summary>The run itself.</summary>
    public TestRun Run { get; }

    /// <summary>The directory holding this run's TRX; removed by <see cref="Release"/>.</summary>
    public string ResultsDirectory { get; }

    /// <summary>Requests the run to stop; a finished run is left as it is.</summary>
    public OperationResult<Unit> Stop() => _execution.Stop(Run.Execution.Id);

    public void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        _owner.Forget(this);
        if (!Run.IsFinished)
        {
            _ = _execution.Stop(Run.Execution.Id);
        }

        var completion = Run.Execution.Completion;
        if (completion.IsCompleted)
        {
            Delete();
        }
        else
        {
            _ = completion.ContinueWith(_ => Delete(), TaskScheduler.Default);
        }
    }

    private void Delete()
    {
        if (Directory.Exists(ResultsDirectory))
        {
            Directory.Delete(ResultsDirectory, recursive: true);
        }
    }
}
