using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;
using Gerris.TestKit;
using Gerris.Tools.Execution;
using Gerris.Tools.Terminals;
using Gerris.Tools.Tests.Terminals;

namespace Gerris.Tools.Tests.Execution;

/// <summary>
/// G-209 and G-213: declared commands run as operations with state, exit code and bounded output; trust gates every
/// start; stop and dispose terminate only the operations' own process trees.
/// </summary>
[TestClass]
public sealed class ExecutionServiceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_BuildFixture_SucceedsWithExitCodeAndBothStreams()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);

        var operation = service.Start(Fixture("build", ["out:built", "err:warning"])).Value;
        await operation.Completion.WaitAsync(Limit);
        var snapshot = operation.Snapshot();

        Assert.AreEqual(ExecutionState.Succeeded, snapshot.State);
        Assert.AreEqual(0, snapshot.ExitCode);
        Assert.IsNull(snapshot.Error);
        Assert.AreEqual("build", snapshot.CommandId);
        Assert.AreEqual("built\n", Text(snapshot, "stdout"));
        Assert.AreEqual("warning\n", Text(snapshot, "stderr"));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_NonZeroExit_FailsWithExitCode()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);

        var operation = service.Start(Fixture("build", ["exit:3"])).Value;
        await operation.Completion.WaitAsync(Limit);

        var snapshot = operation.Snapshot();
        Assert.AreEqual(ExecutionState.Failed, snapshot.State);
        Assert.AreEqual(3, snapshot.ExitCode);
        Assert.IsNull(snapshot.Error);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_MissingProgram_FailsWithNotFoundAndNoExitCode()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);

        var operation = service.Start(Fixture("build", executable: "gerris-no-such-program-7c1f")).Value;
        await operation.Completion.WaitAsync(Limit);

        var snapshot = operation.Snapshot();
        Assert.AreEqual(ExecutionState.Failed, snapshot.State);
        Assert.IsNull(snapshot.ExitCode);
        Assert.AreEqual(ErrorCodes.NotFound, snapshot.Error?.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_ArgumentsWithSpacesAndMetacharacters_ReachProgramVerbatim()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        string[] arguments = ["a b", "$HOME", "q\"uote; rm -rf", "*"];

        var operation = service.Start(Fixture("run", ["argv", .. arguments])).Value;
        await operation.Completion.WaitAsync(Limit);

        var received = JsonSerializer.Deserialize<string[]>(Text(operation.Snapshot(), "stdout"));
        CollectionAssert.AreEqual(arguments, received);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_EnvironmentOverrides_ReachProgram()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var command = Fixture("run", ["env:GERRIS_EXEC_TEST"]) with
        {
            Environment = new Dictionary<string, string> { ["GERRIS_EXEC_TEST"] = "v a l" },
        };

        var operation = service.Start(command).Value;
        await operation.Completion.WaitAsync(Limit);

        Assert.AreEqual("v a l\n", Text(operation.Snapshot(), "stdout"));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_WorkingDirectory_RunsInsideResolvedDirectory()
    {
        using var workspace = TempWorkspace.Create();
        workspace.CreateDirectory("app");
        using var service = NewService(workspace);
        var command = Fixture("run", ["pwd"]) with { WorkingDirectory = "app" };

        var operation = service.Start(command).Value;
        await operation.Completion.WaitAsync(Limit);

        Assert.AreEqual(Path.Combine(WorkspaceRoot.Open(workspace.Root).Value.Path.Value, "app") + "\n", Text(operation.Snapshot(), "stdout"));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Start_WorkingDirectoryLinkedOutsideWorkspace_IsRejectedAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var outside = TempWorkspace.Create();
        File.CreateSymbolicLink(workspace.PathOf("escape"), outside.Root);
        using var service = NewService(workspace);

        var result = service.Start(Fixture("run", ["out:never"]) with { WorkingDirectory = "escape" });

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, result.Error?.Code);
        Assert.AreEqual(0, service.List().Count);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_OutputBeyondCap_RetainsOnlyNewestBytes()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        const int written = ExecutionService.MaxOutputBytes + 44_000;

        var operation = service.Start(Fixture("run", [$"flood:{written}:out"])).Value;
        await operation.Completion.WaitAsync(Limit);
        var output = operation.Snapshot().Output;

        Assert.IsGreaterThan(0L, output.TruncatedBytes);
        Assert.AreEqual((long)written, output.TotalBytesWritten);
        var retained = output.Entries.Sum(e => Encoding.UTF8.GetByteCount(e.Text));
        Assert.IsLessThanOrEqualTo(ExecutionService.MaxOutputBytes, retained);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stop_RunningCommand_TerminatesCommandAndItsChildProcess()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var operation = service.Start(Fixture("run", ["spawn-child", "out:ready", "sleep-forever"])).Value;
        using var child = Process.GetProcessById(await ChildPidAsync(operation));

        Assert.IsTrue(service.Stop(operation.Id).IsSuccess);
        await operation.Completion.WaitAsync(Limit);

        var snapshot = operation.Snapshot();
        Assert.AreEqual(ExecutionState.Cancelled, snapshot.State);
        Assert.IsNull(snapshot.ExitCode);
        await child.WaitForExitAsync(new CancellationTokenSource(Limit).Token);
        Assert.IsTrue(child.HasExited);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Stop_OperationRunning_LeavesUnrelatedProcessRunning()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        using var unrelated = ProcessLauncher.Start(new ProcessSpec(FakeProcess.ExecutablePath, ["sleep-forever"])).Value;
        try
        {
            var operation = service.Start(Fixture("run", ["pid", "sleep-forever"])).Value;
            await ExecutionWait.UntilAsync(operation, s => s.Output.Entries.Count > 0);

            Assert.IsTrue(service.Stop(operation.Id).IsSuccess);
            await operation.Completion.WaitAsync(Limit);

            Assert.AreEqual(ExecutionState.Cancelled, operation.Snapshot().State);
            Assert.IsFalse(unrelated.HasExited);
        }
        finally
        {
            await unrelated.TerminateTreeAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Stop_UnknownId_ReturnsNotFound()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);

        Assert.AreEqual(ErrorCodes.NotFound, service.Stop("exec-404").Error?.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Dispose_RunningOperation_TerminatesTreeAndRejectsLaterStarts()
    {
        using var workspace = TempWorkspace.Create();
        var service = NewService(workspace);
        var operation = service.Start(Fixture("run", ["spawn-child", "out:ready", "sleep-forever"])).Value;
        using var child = Process.GetProcessById(await ChildPidAsync(operation));

        service.Dispose();

        Assert.AreEqual(ExecutionState.Cancelled, operation.Snapshot().State);
        await child.WaitForExitAsync(new CancellationTokenSource(Limit).Token);
        Assert.AreEqual(ErrorCodes.InvalidState, service.Start(Fixture("run", ["out:late"])).Error?.Code);
        service.Dispose();
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Start_AtRunningLimit_ReturnsLimitExceeded()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        for (var i = 0; i < ExecutionService.MaxRunningOperations; i++)
        {
            Assert.IsTrue(service.Start(Fixture("run", ["sleep-forever"])).IsSuccess);
        }

        Assert.AreEqual(ErrorCodes.LimitExceeded, service.Start(Fixture("run", ["out:over"])).Error?.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Start_MoreFinishedThanRetained_DropsOldestFinishedOperations()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var ids = new List<string>();
        for (var i = 0; i <= ExecutionService.MaxRetainedOperations; i++)
        {
            var operation = service.Start(Fixture("quick", ["exit:0"])).Value;
            ids.Add(operation.Id);
            await operation.Completion.WaitAsync(Limit);
        }

        Assert.AreEqual(ExecutionService.MaxRetainedOperations, service.List().Count);
        Assert.AreEqual(ErrorCodes.NotFound, service.Find(ids[0]).Error?.Code);
        Assert.IsTrue(service.Find(ids[^1]).IsSuccess);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartDeclared_ConfiguredCommand_RunsItsArgumentsAndRejectsUnknownId()
    {
        using var workspace = TempWorkspace.Create();
        var executable = JsonSerializer.Serialize(FakeProcess.ExecutablePath);
        workspace.WriteText(ExecutionConfiguration.FilePath,
            $"{{\"version\":1,\"commands\":[{{\"id\":\"app\",\"kind\":\"run\",\"executable\":{executable},\"args\":[\"out:declared\"]}}]}}");
        using var service = NewService(workspace);

        var operation = service.StartDeclared("app").Value;
        await operation.Completion.WaitAsync(Limit);

        Assert.AreEqual("declared\n", Text(operation.Snapshot(), "stdout"));
        Assert.AreEqual(ErrorCodes.NotFound, service.StartDeclared("missing").Error?.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Start_Untrusted_ReturnsPermissionDeniedAndStartsNothing()
    {
        using var workspace = TempWorkspace.Create();
        WorkspaceRoot? seen = null;
        var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, root =>
        {
            seen = root;
            return false;
        });
        using (service)
        {
            Assert.AreEqual(ErrorCodes.PermissionDenied, service.Start(Fixture("run", ["out:never"])).Error?.Code);
            Assert.AreEqual(ErrorCodes.PermissionDenied, service.StartDeclared("app").Error?.Code);
            Assert.AreEqual(0, service.List().Count);
            Assert.IsNotNull(seen);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Start_TrustGrantedAfterDenial_IsDecidedPerStart()
    {
        using var workspace = TempWorkspace.Create();
        var trusted = false;
        using var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => trusted);

        Assert.AreEqual(ErrorCodes.PermissionDenied, service.Start(Fixture("run", ["out:a"])).Error?.Code);
        trusted = true;
        Assert.IsTrue(service.Start(Fixture("run", ["out:b"])).IsSuccess);
    }

    [TestMethod]
    public void StartInTerminal_ArgumentsAndEnvironment_LaunchedAsVectorWithoutShell()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        ProcessSpec? launched = null;
        using var terminals = new TerminalService((spec, _) =>
        {
            launched = spec;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal());
        });
        var command = Fixture("console", ["one two", "$HOME; rm -rf x"]) with
        {
            Console = ExecutionConsole.IntegratedTerminal,
            Environment = new Dictionary<string, string> { ["GERRIS_CONSOLE"] = "1" },
        };

        var session = service.StartInTerminal(command, terminals).Value;

        Assert.IsNotNull(launched);
        Assert.AreEqual(FakeProcess.ExecutablePath, launched.Executable);
        CollectionAssert.AreEqual(new[] { "one two", "$HOME; rm -rf x" }, launched.Arguments.ToArray());
        Assert.AreEqual("1", launched.Environment!["GERRIS_CONSOLE"]);
        Assert.AreEqual(TerminalState.Running, session.State);
    }

    [TestMethod]
    public void StartInTerminal_Untrusted_FailsWithPermissionDeniedAndLaunchesNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var service = new ExecutionService(WorkspaceRoot.Open(workspace.Root).Value, _ => false);
        var launches = 0;
        using var terminals = new TerminalService((_, _) =>
        {
            launches++;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal());
        });
        var command = Fixture("console") with { Console = ExecutionConsole.IntegratedTerminal };

        var result = service.StartInTerminal(command, terminals);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error?.Code);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public void StartInTerminal_CapturedCommand_FailsWithInvalidArgumentAndLaunchesNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var launches = 0;
        using var terminals = new TerminalService((_, _) =>
        {
            launches++;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal());
        });

        var result = service.StartInTerminal(Fixture("console"), terminals);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error?.Code);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public void StartInTerminal_WorkingDirectoryOutsideWorkspace_FailsWithOutsideWorkspace()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        var launches = 0;
        using var terminals = new TerminalService((_, _) =>
        {
            launches++;
            return OperationResult.Success<IPseudoTerminal>(new FakePseudoTerminal());
        });
        var command = Fixture("console") with
        {
            Console = ExecutionConsole.IntegratedTerminal,
            WorkingDirectory = "../outside",
        };

        var result = service.StartInTerminal(command, terminals);

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, result.Error?.Code);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public void Start_IntegratedTerminalCommand_FailsWithInvalidArgumentAndRunsNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);

        var result = service.Start(Fixture("console") with { Console = ExecutionConsole.IntegratedTerminal });

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error?.Code);
        Assert.IsEmpty(service.List());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task StartInTerminal_ReadlineFixture_ReceivesTypedInputAndObservableExitCode()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        using var terminals = new TerminalService();
        var command = Fixture("console", ["readline", "exit:7"]) with { Console = ExecutionConsole.IntegratedTerminal };

        var session = service.StartInTerminal(command, terminals).Value;
        Assert.IsTrue(session.Write("typed\n").IsSuccess);
        await WaitForExitAsync(session);

        Assert.AreEqual(7, session.ExitCode);
        Assert.AreEqual(TerminalState.Exited, session.State);
        var page = session.ReadOutput().Value;
        StringAssert.Contains(string.Concat(page.Lines.Select(line => line.Text)), "got:typed");
    }

    [TestMethod]
    public async Task StartDeclaredInTerminal_ShellExitsZero_MirrorsOutputAndFinishesSucceeded()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        WriteIntegratedCommand(workspace, "app");
        var fake = new FakePseudoTerminal();
        using var terminals = new TerminalService((_, _) => OperationResult.Success<IPseudoTerminal>(fake));

        var operation = service.StartDeclaredInTerminal("app", terminals).Value;
        fake.Emit("hello\n");
        fake.Exit(0);
        await operation.Completion.WaitAsync(Limit);

        var snapshot = operation.Snapshot();
        Assert.AreEqual(ExecutionState.Succeeded, snapshot.State);
        Assert.AreEqual(0, snapshot.ExitCode);
        Assert.AreEqual("hello\n", Text(snapshot, "stdout"));
    }

    [TestMethod]
    public async Task StartDeclaredInTerminal_ShellExitsNonZero_FinishesFailedWithExitCode()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        WriteIntegratedCommand(workspace, "app");
        var fake = new FakePseudoTerminal();
        using var terminals = new TerminalService((_, _) => OperationResult.Success<IPseudoTerminal>(fake));

        var operation = service.StartDeclaredInTerminal("app", terminals).Value;
        fake.Exit(3);
        await operation.Completion.WaitAsync(Limit);

        var snapshot = operation.Snapshot();
        Assert.AreEqual(ExecutionState.Failed, snapshot.State);
        Assert.AreEqual(3, snapshot.ExitCode);
    }

    [TestMethod]
    public async Task Stop_IntegratedTerminalOperation_ClosesSessionAndFinishesCancelled()
    {
        using var workspace = TempWorkspace.Create();
        using var service = NewService(workspace);
        WriteIntegratedCommand(workspace, "app");
        var fake = new FakePseudoTerminal();
        using var terminals = new TerminalService((_, _) => OperationResult.Success<IPseudoTerminal>(fake));

        var operation = service.StartDeclaredInTerminal("app", terminals).Value;
        Assert.IsTrue(service.Stop(operation.Id).IsSuccess);
        await operation.Completion.WaitAsync(Limit);

        Assert.AreEqual(ExecutionState.Cancelled, operation.Snapshot().State);
        Assert.IsTrue(fake.Disposed);
    }

    private static void WriteIntegratedCommand(TempWorkspace workspace, string id)
    {
        var executable = JsonSerializer.Serialize(FakeProcess.ExecutablePath);
        workspace.WriteText(ExecutionConfiguration.FilePath,
            $"{{\"version\":1,\"commands\":[{{\"id\":\"{id}\",\"kind\":\"run\",\"console\":\"integratedTerminal\",\"executable\":{executable},\"args\":[]}}]}}");
    }

    private static async Task WaitForExitAsync(TerminalSession session)
    {
        using var timeout = new CancellationTokenSource(Limit);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(TerminalSession _)
        {
            if (session.ExitCode is not null)
            {
                exited.TrySetResult();
            }
        }

        session.Changed += OnChanged;
        try
        {
            if (session.ExitCode is null)
            {
                await exited.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            session.Changed -= OnChanged;
        }
    }

    private static ExecutionService NewService(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.Root).Value, _ => true);

    private static ExecutionCommand Fixture(string id, string[]? arguments = null, string executable = "") =>
        new()
        {
            Id = id,
            Kind = ExecutionCommandKind.Build,
            Executable = executable.Length == 0 ? FakeProcess.ExecutablePath : executable,
            Arguments = arguments ?? [],
        };

    private static string Text(ExecutionSnapshot snapshot, string channel) =>
        string.Concat(snapshot.Output.Entries.Where(e => e.Channel == channel).Select(e => e.Text));

    /// <summary>Waits for the fake's "child:&lt;pid&gt;" line, followed by the "ready" line that proves it was printed.</summary>
    private static async Task<int> ChildPidAsync(ExecutionOperation operation)
    {
        var snapshot = await ExecutionWait.UntilAsync(operation, s => Text(s, "stdout").Contains("ready\n", StringComparison.Ordinal));
        var line = Text(snapshot, "stdout").Split('\n').First(l => l.StartsWith("child:", StringComparison.Ordinal));
        return int.Parse(line["child:".Length..], CultureInfo.InvariantCulture);
    }
}

/// <summary>Waits, bounded, for an operation's snapshot to satisfy a condition, re-checking on each change signal.</summary>
internal static class ExecutionWait
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static async Task<ExecutionSnapshot> UntilAsync(ExecutionOperation operation, Func<ExecutionSnapshot, bool> condition)
    {
        var met = new TaskCompletionSource<ExecutionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            var snapshot = operation.Snapshot();
            if (condition(snapshot))
            {
                met.TrySetResult(snapshot);
            }
        }

        operation.Changed += Check;
        try
        {
            Check();
            return await met.Task.WaitAsync(Limit).ConfigureAwait(false);
        }
        finally
        {
            operation.Changed -= Check;
        }
    }
}
