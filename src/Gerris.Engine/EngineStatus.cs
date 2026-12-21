using System.Collections;
using Gerris.Core.Security;

namespace Gerris.Engine;

/// <summary>
/// Read-only views of the engine for the status tools (G-278). They carry counts, flags and file names only: no
/// absolute paths, no document text, and no secret values.
/// </summary>
public static class EngineStatus
{
    /// <summary>The engine's current state: host, the open workspace (if any), and the counts of live services.</summary>
    public static EditorStatus Editor(GerrisEngine engine)
    {
        var workspace = engine.Workspaces.Current;
        return new EditorStatus(
            engine.Options.Host.ToString(),
            workspace is not null,
            workspace is not null && engine.IsTrusted(workspace.Root),
            workspace?.Documents.OpenDocuments.Count ?? 0,
            engine.Terminals.List().Count,
            engine.Debugging.Active is not null,
            engine.Events.Latest);
    }

    /// <summary>Managed heap, process working set and collection counts since process start.</summary>
    public static MemoryUsage Memory() =>
        new(GC.GetTotalMemory(forceFullCollection: false), Environment.WorkingSet, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));

    /// <summary>
    /// The engine's diagnostics: problems loading language definitions. Each message is redacted for secret values from the
    /// environment, and each source is reduced to its file name.
    /// </summary>
    public static IReadOnlyList<DiagnosticEntry> Diagnostics(GerrisEngine engine)
    {
        var redactor = new SecretRedactor([], Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, entry.Value as string)));
        return engine.Languages.Diagnostics
            .Select(diagnostic => new DiagnosticEntry(Path.GetFileName(diagnostic.Source), diagnostic.Property, redactor.Redact(diagnostic.Message) ?? string.Empty))
            .ToList();
    }
}

/// <summary>What the editor is doing right now. <c>latestEvent</c> is the newest event sequence (0 when none yet).</summary>
/// <param name="Host">The host kind: <c>Desktop</c> or <c>Headless</c>.</param>
/// <param name="WorkspaceOpen">Whether a workspace is open.</param>
/// <param name="WorkspaceTrusted">Whether the open workspace is trusted; false when none is open.</param>
/// <param name="OpenDocuments">Documents open in the current workspace.</param>
/// <param name="Terminals">Terminal sessions.</param>
/// <param name="DebugSessionActive">Whether a debug session is active.</param>
/// <param name="LatestEvent">The newest event sequence.</param>
public sealed record EditorStatus(string Host, bool WorkspaceOpen, bool WorkspaceTrusted, int OpenDocuments, int Terminals, bool DebugSessionActive, long LatestEvent);

/// <summary>Process memory: managed heap, working set, and garbage-collection counts by generation.</summary>
public sealed record MemoryUsage(long ManagedHeapBytes, long WorkingSetBytes, int Gen0Collections, int Gen1Collections, int Gen2Collections);

/// <summary>One engine diagnostic: the file it came from, the property at fault, and the redacted message.</summary>
public sealed record DiagnosticEntry(string Source, string Property, string Message);
