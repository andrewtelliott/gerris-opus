using Gerris.Core.Commands;
using Gerris.Core.Events;
using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.Languages.Definitions;
using Gerris.Tools.Terminals;

namespace Gerris.Engine;

/// <summary>Which host owns the engine. Hosts differ only in what they put in front of it, never in services.</summary>
public enum EngineHost
{
    Desktop,
    Headless,
}

public sealed record EngineOptions(EngineHost Host, int EventCapacity = 4096, TimeProvider? Time = null);

/// <summary>An engine-level event delivered through <see cref="GerrisEngine.Events"/>.</summary>
public sealed record EngineEvent(string Kind, string? Subject = null);

/// <summary>Name and concrete implementation of one shared service (diagnostics and host-parity checks).</summary>
public sealed record ServiceDescription(string Name, string Implementation);

/// <summary>
/// The single authoritative engine. Desktop and headless construct exactly one through <see cref="Create"/>
/// and consume the same service instances; UI and MCP are adapters in front of it.
/// </summary>
public sealed class GerrisEngine : IDisposable
{
    private int _disposed;

    private GerrisEngine(EngineOptions options)
    {
        Options = options;
        Time = options.Time ?? TimeProvider.System;
        PathRules = PathRules.Default;
        Commands = new CommandRegistry();
        Events = new EventStream<EngineEvent>(options.EventCapacity, Time);
        Workspaces = new WorkspaceService();
        Languages = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);
        Terminals = new TerminalService(defaultWorkingDirectory: () => Workspaces.Current?.Root.Path.Value);
    }

    public EngineOptions Options { get; }

    public TimeProvider Time { get; }

    public PathRules PathRules { get; }

    public CommandRegistry Commands { get; }

    public EventStream<EngineEvent> Events { get; }

    /// <summary>The engine's single open workspace (UI, MCP and headless all act on this one).</summary>
    public WorkspaceService Workspaces { get; }

    /// <summary>Known languages (definition files shipped in <c>languages/</c>): detection and editing settings for every host.</summary>
    public LanguageRegistry Languages { get; }

    /// <summary>Terminal sessions (no shell runs until one is created); new terminals start in the workspace root.</summary>
    public TerminalService Terminals { get; }

    public static GerrisEngine Create(EngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new GerrisEngine(options);
    }

    /// <summary>
    /// Shuts the engine down: every terminal session closes (no shell outlives the engine), the open workspace
    /// closes, unsaved changes are discarded (hosts prompt before this),
    /// and everything the workspace owns (watchers, providers) is released. Safe to call repeatedly.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Terminals.Dispose();
            Workspaces.Close(Core.Documents.DirtyClosePolicy.Discard);
        }
    }

    public IReadOnlyList<ServiceDescription> DescribeServices() =>
    [
        Describe(nameof(Commands), Commands),
        Describe(nameof(Events), Events),
        Describe(nameof(Languages), Languages),
        Describe(nameof(PathRules), PathRules),
        Describe(nameof(Terminals), Terminals),
        Describe(nameof(Time), Time),
        Describe(nameof(Workspaces), Workspaces),
    ];

    private static ServiceDescription Describe(string name, object service) => new(name, service.GetType().FullName!);
}
