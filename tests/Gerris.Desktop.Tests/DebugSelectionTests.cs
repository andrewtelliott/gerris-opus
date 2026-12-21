using Gerris.Debugging;
using Gerris.Desktop.Debugging;

namespace Gerris.Desktop.Tests;

/// <summary>The shared thread and frame selection: a frame never outlives the stop it came from.</summary>
[TestClass]
public sealed class DebugSelectionTests
{
    [TestMethod]
    public async Task Refresh_AfterContinue_DropsTheSelectedFrame()
    {
        var adapter = new FakeDebugAdapter();
        var session = DebugTestHarness.NewSession(adapter);
        await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
        await adapter.StopAsync(session);
        var selection = new DebugSelection();
        selection.SetSession(session);
        var frame = new StackFrameHandle(1, 0, session.StopGeneration);
        Assert.IsTrue(selection.SelectFrame(frame));

        var resuming = session.ContinueAsync(threadId: 1);
        await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), """{"allThreadsContinued":true}""");
        await resuming.WaitAsync(TimeSpan.FromSeconds(30));
        selection.Refresh();

        Assert.IsNull(selection.Frame);
        Assert.IsFalse(selection.SelectFrame(frame), "A frame from the previous stop must be refused.");
    }

    [TestMethod]
    public async Task SelectThread_WithFrameSelected_ClearsTheFrame()
    {
        var adapter = new FakeDebugAdapter();
        var session = DebugTestHarness.NewSession(adapter);
        await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
        await adapter.StopAsync(session);
        var selection = new DebugSelection();
        selection.SetSession(session);
        Assert.IsTrue(selection.SelectFrame(new StackFrameHandle(1, 0, session.StopGeneration)));

        selection.SelectThread(2);

        Assert.AreEqual(2, selection.ThreadId);
        Assert.IsNull(selection.Frame, "A frame belongs to the thread it was taken from.");
    }

    [TestMethod]
    public void SelectFrame_WithoutSession_IsRefused()
    {
        var selection = new DebugSelection();

        Assert.IsFalse(selection.SelectFrame(new StackFrameHandle(1, 0, 1)));
        Assert.IsNull(selection.Frame);
    }
}
