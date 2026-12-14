using System.Text;
using Gerris.Platform.Processes;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Processes;

/// <summary>G-026: stdout and stderr are captured independently, without deadlock under high output.</summary>
[TestClass]
public sealed class ProcessOutputCaptureTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task CaptureOutputAsync_InterleavedWrites_RoutesEachChunkToItsStream()
    {
        using var process = Start("out:alpha", "err:beta", "out:gamma ✓", "err:delta");

        var (stdout, stderr) = await CaptureAsync(process);

        Assert.AreEqual("alpha\ngamma ✓\n", stdout);
        Assert.AreEqual("beta\ndelta\n", stderr);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow("err", "out")]
    [DataRow("out", "err")]
    public async Task CaptureOutputAsync_MegabytesOnBothStreams_CompletesWithExactByteCounts(string first, string second)
    {
        // Writing megabytes to one stream while the other is unread fills the OS pipe (64 KiB); a sequential
        // "read stdout to end, then stderr" reader deadlocks on the stderr-first ordering. Concurrent capture must not.
        const int stdoutBytes = 6_000_000;
        const int stderrBytes = 4_000_000;
        using var process = Start($"flood:{(first == "out" ? stdoutBytes : stderrBytes)}:{first}", $"flood:{(second == "out" ? stdoutBytes : stderrBytes)}:{second}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        long outCount = 0, errCount = 0, outX = 0, errX = 0;
        await process.CaptureOutputAsync(chunk =>
        {
            var x = chunk.Text.Count(c => c == 'x');
            if (chunk.Stream == OutputStream.Stdout)
            {
                outCount += chunk.Text.Length;
                outX += x;
            }
            else
            {
                errCount += chunk.Text.Length;
                errX += x;
            }
        }, timeout.Token);
        await process.WaitForExitAsync(timeout.Token);

        Assert.AreEqual(0, process.ExitCode);
        Assert.AreEqual(stdoutBytes, outCount);
        Assert.AreEqual(stderrBytes, errCount);
        Assert.AreEqual(stdoutBytes * 99 / 100, outX, "Stdout content must not mix with stderr.");
        Assert.AreEqual(stderrBytes * 99 / 100, errX);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task CaptureOutputAsync_CalledTwice_IsRejected()
    {
        using var process = Start("out:once");
        var capture = process.CaptureOutputAsync(_ => { });

        Assert.ThrowsExactly<InvalidOperationException>(() => process.CaptureOutputAsync(_ => { }));
        await capture;
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task CaptureOutputAsync_MultibyteCharactersSplitAcrossReads_DecodeIntact()
    {
        var text = string.Concat(Enumerable.Repeat("ünïcødé 😀 水黽 ", 2000));
        using var process = Start($"out:{text}");

        var (stdout, _) = await CaptureAsync(process);

        Assert.AreEqual(text + "\n", stdout);
    }

    private static OwnedProcess Start(params string[] operations)
    {
        var process = ProcessLauncher.Start(new ProcessSpec(FakeProcess.ExecutablePath, operations)).Value;
        process.StandardInput.Close();
        return process;
    }

    private static async Task<(string Stdout, string Stderr)> CaptureAsync(OwnedProcess process)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        await process.CaptureOutputAsync(chunk => (chunk.Stream == OutputStream.Stdout ? stdout : stderr).Append(chunk.Text));
        await process.WaitForExitAsync();
        return (stdout.ToString(), stderr.ToString());
    }
}
