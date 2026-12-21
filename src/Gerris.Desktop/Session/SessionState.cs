namespace Gerris.Desktop.Session;

/// <summary>
/// What the window remembers between runs: the workspace folder, the open tabs in strip order with each cursor, and
/// the active file. It holds no trust decision: restoring it opens documents and places cursors, nothing more.
/// </summary>
internal sealed class SessionState
{
    /// <summary>The only format this build reads; any other version is a fresh start.</summary>
    public const int CurrentVersion = 1;

    /// <summary>More tabs than this in a file means it is not one this build wrote; it is ignored.</summary>
    public const int MaxTabs = 200;

    public int Version { get; init; } = CurrentVersion;

    /// <summary>The absolute workspace folder, or null when no workspace was open.</summary>
    public string? Workspace { get; init; }

    /// <summary>The workspace-relative path of the active tab, or null.</summary>
    public string? ActiveFile { get; init; }

    public List<SessionTab> Tabs { get; init; } = [];
}

/// <summary>One open tab: its workspace-relative path and the selection (anchor and caret offsets) in it.</summary>
internal sealed class SessionTab
{
    public string RelativePath { get; init; } = "";

    public int Anchor { get; init; }

    public int Caret { get; init; }
}
