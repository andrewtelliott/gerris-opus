using System.Diagnostics;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Platform.Processes;
using static Gerris.Debugging.Tests.SessionTesting;

namespace Gerris.Debugging.Tests;

/// <summary>
/// Protocol-level smoke against a real adapter: Xcode's lldb-dap over stdio. Only <c>initialize</c> and
/// <c>disconnect</c> are exchanged, so no debuggee is launched and no debugging authorization is involved.
/// </summary>
[TestClass]
public sealed class LldbDapSmokeTests
{
    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX)]
    public async Task InitializeAndDisconnect_RealLldbDap_NegotiatesCapabilitiesOverStdio()
    {
        if (await FindLldbDapAsync() is not { } lldbDap)
        {
            Assert.Inconclusive("lldb-dap was not found through `xcrun --find lldb-dap`; the Xcode toolchain is not installed.");
            return;
        }

        var started = ProcessLauncher.Start(new ProcessSpec(lldbDap, []));
        Assert.IsTrue(started.IsSuccess, started.ToString());
        using var process = started.Value;
        try
        {
            var configuration = DebugConfiguration.Parse("""{"name":"Smoke","type":"lldb-dap","request":"launch"}""", Catalog).Value;
            await using var session = new DebugSession(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, configuration);

            var initialized = await session.InitializeAsync().WaitAsync(Patience);
            var stepBack = await session.RequestAsync("stepBack", Json("""{"threadId":1}""")).WaitAsync(Patience);
            var disconnected = await session.RequestAsync("disconnect").WaitAsync(Patience);
            await process.WaitForExitAsync().WaitAsync(Patience);

            Assert.IsTrue(initialized.IsSuccess, initialized.ToString());
            // As recorded in Spec/lldb-dap-initialize-response.json for this toolchain.
            Assert.IsTrue(session.Capabilities.Supports(DapCapability.SupportsConfigurationDoneRequest));
            Assert.IsTrue(session.Capabilities.Supports(DapCapability.SupportsSetVariable));
            Assert.IsFalse(session.Capabilities.Supports(DapCapability.SupportsStepBack));
            Assert.IsNotEmpty(session.Capabilities.ExceptionBreakpointFilters);
            Assert.AreEqual(ErrorCodes.Unsupported, stepBack.Error!.Code);
            Assert.IsTrue(disconnected.IsSuccess, disconnected.ToString());
            Assert.AreEqual(0, process.ExitCode);
        }
        finally
        {
            await process.TerminateTreeAsync();
        }
    }

    private static async Task<string?> FindLldbDapAsync()
    {
        try
        {
            using var xcrun = Process.Start(new ProcessStartInfo("/usr/bin/xcrun", ["--find", "lldb-dap"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var path = (await xcrun.StandardOutput.ReadToEndAsync()).Trim();
            await xcrun.WaitForExitAsync().WaitAsync(Patience);
            return xcrun.ExitCode == 0 && File.Exists(path) ? path : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
