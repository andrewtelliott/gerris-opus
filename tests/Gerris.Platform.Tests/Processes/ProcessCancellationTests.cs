using System.Diagnostics;
using System.Text;
using Gerris.Platform.Processes;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Processes;

/// <summary>G-027: cancellation terminates the owned process tree and closes its streams.</summary>
[TestClass]
public sealed class ProcessCancellationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task RunAsync_CancelledWhileTreeRuns_KillsParentAndGrandchildAndClosesStreams()
    {
        using var cts = new CancellationTokenSource();
        var childPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new StringBuilder();
        var spec = new ProcessSpec(FakeProcess.ExecutablePath, ["spawn-child", "out:parent-ready", "sleep-forever"]);

        var run = ProcessRunner.RunAsync(spec, chunk =>
        {
            output.Append(chunk.Text);
            var text = output.ToString();
            var marker = text.IndexOf("child:", StringComparison.Ordinal);
            if (marker >= 0 && text.Contains("parent-ready", StringComparison.Ordinal))
            {
                childPid.TrySetResult(int.Parse(text[(marker + 6)..text.IndexOf('\n', marker)], System.Globalization.CultureInfo.InvariantCulture));
            }
        }, cancellationToken: cts.Token);

        var pid = await childPid.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using var child = Process.GetProcessById(pid);
        await cts.CancelAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.IsTrue(result.IsSuccess);
        Assert.IsTrue(result.Value.Cancelled);
        await child.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        Assert.IsTrue(child.HasExited, "The grandchild survived cancellation.");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task RunAsync_NotCancelled_ReturnsExitCodeAndFullOutput()
    {
        var output = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec(FakeProcess.ExecutablePath, ["readline", "err:warn", "exit:7"]),
            chunk => output.Append(chunk.Stream).Append(':').Append(chunk.Text),
            writeInput: stdin => stdin.WriteLine("typed"));

        Assert.AreEqual(new ProcessExit(7, Cancelled: false), result.Value);
        StringAssert.Contains(output.ToString(), "Stdout:got:typed");
        StringAssert.Contains(output.ToString(), "Stderr:warn");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task TerminateTreeAsync_RepeatedAndAfterExit_IsSafe()
    {
        using var process = ProcessLauncher.Start(new ProcessSpec(FakeProcess.ExecutablePath, ["exit:0"])).Value;
        process.StandardInput.Close();
        await process.WaitForExitAsync();

        await process.TerminateTreeAsync();
        await process.TerminateTreeAsync();

        Assert.IsTrue(process.HasExited);
    }

    [TestMethod]
    public async Task RunAsync_MissingExecutable_ReturnsErrorWithoutStarting()
    {
        var result = await ProcessRunner.RunAsync(ProcessSpec.Create("gerris-missing-tool-xyz"), _ => { });

        Assert.AreEqual(Gerris.Core.Results.ErrorCodes.NotFound, result.Error!.Code);
    }
}
