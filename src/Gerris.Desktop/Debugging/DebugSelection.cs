using Gerris.Debugging;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// What the DEBUG panels show: the session, thread and stack frame the user selected. Owned by the UI thread: every
/// method is called there. The frame is cleared when the debuggee resumes or stops again, so a frame from an earlier
/// stop is never shown or used (its <see cref="StackFrameHandle.StopGeneration"/> no longer matches the session).
/// </summary>
internal sealed class DebugSelection
{
    /// <summary>The session the panels show; null when no debug session is active.</summary>
    public DebugSession? Session { get; private set; }

    /// <summary>The thread whose frames are listed; null until one is chosen.</summary>
    public int? ThreadId { get; private set; }

    /// <summary>The frame whose scopes and source are shown; null when none is selected or it became stale.</summary>
    public StackFrameHandle? Frame { get; private set; }

    /// <summary>Raised after any selection change, on the UI thread.</summary>
    public event Action? Changed;

    /// <summary>Shows <paramref name="session"/> (null for none). Changing the session clears the thread and frame.</summary>
    public void SetSession(DebugSession? session)
    {
        if (ReferenceEquals(session, Session))
        {
            return;
        }

        Session = session;
        ThreadId = null;
        Frame = null;
        Changed?.Invoke();
    }

    /// <summary>Selects <paramref name="threadId"/> and clears the frame, which belongs to the previous thread.</summary>
    public void SelectThread(int threadId)
    {
        if (ThreadId == threadId && Frame is null)
        {
            return;
        }

        ThreadId = threadId;
        Frame = null;
        Changed?.Invoke();
    }

    /// <summary>Selects <paramref name="frame"/>; a frame from another stop than the session's current one is refused.</summary>
    public bool SelectFrame(StackFrameHandle frame)
    {
        if (Session is null || frame.StopGeneration != Session.StopGeneration)
        {
            return false;
        }

        ThreadId = frame.ThreadId;
        Frame = frame;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Drops the frame when the session has resumed or stopped again since it was selected.</summary>
    public void Refresh()
    {
        if (Frame is { } frame && Session is not null && frame.StopGeneration != Session.StopGeneration)
        {
            Frame = null;
            Changed?.Invoke();
        }
    }
}
