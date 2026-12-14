using System.Diagnostics;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-015: the scriptable fake process honours stream, stdin and exit-code instructions.</summary>
[TestClass]
public sealed class FakeProcessTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Run_OutAndErrOperations_EmitExpectedStreamsSeparately()
    {
        var result = await RunAsync(FakeProcess.StartInfo("out:hello", "err:oops", "out:wörld 😀"), stdin: null);

        Assert.AreEqual("hello\nwörld 😀\n", result.Stdout);
        Assert.AreEqual("oops\n", result.Stderr);
        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Run_ReadlineThenEcho_ConsumesStdinUntilEof()
    {
        var result = await RunAsync(FakeProcess.StartInfo("readline", "echo"), stdin: "first\nsecond\nthird\n");

        Assert.AreEqual("got:first\necho:second\necho:third\n", result.Stdout);
        Assert.AreEqual(string.Empty, result.Stderr);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow(0)]
    [DataRow(3)]
    [DataRow(255)]
    public async Task Run_ExitOperation_ExitsWithRequestedCodeAndStopsProcessing(int code)
    {
        var result = await RunAsync(FakeProcess.StartInfo("out:before", $"exit:{code}", "out:after"), stdin: null);

        Assert.AreEqual(code, result.ExitCode);
        Assert.AreEqual("before\n", result.Stdout);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Run_UnknownOperation_ReportsOnStderrWithUsageExitCode()
    {
        var result = await RunAsync(FakeProcess.StartInfo("bogus"), stdin: null);

        Assert.AreEqual(64, result.ExitCode);
        StringAssert.Contains(result.Stderr, "unknown operation 'bogus'");
    }

    private static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(ProcessStartInfo psi, string? stdin)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
        }

        process.StandardInput.Close();
        await process.WaitForExitAsync(timeout.Token);
        return (await stdout, await stderr, process.ExitCode);
    }
}
