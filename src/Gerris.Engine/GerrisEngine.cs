using Gerris.Core.Commands;
using Gerris.Core.Documents;
using Gerris.Core.Events;
using Gerris.Core.Paths;
using Gerris.Core.Recovery;
using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.Core.Settings;
using Gerris.Core.Workspaces;
using Gerris.Debugging;
using Gerris.Debugging.Breakpoints;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;
using Gerris.Platform.Processes;
using Gerris.Tools.Execution;
using Gerris.Tools.Git;
using Gerris.Tools.Terminals;
using Gerris.Tools.Testing;

namespace Gerris.Engine;

/// <summary>Which host owns the engine. Hosts differ only in what they put in front of it, never in services.</summary>
public enum EngineHost
{
    Desktop,
    Headless,
}

/// <summary>
/// Engine construction. <see cref="DataDirectory"/> is host-supplied; null means nothing is persisted, so every
/// workspace is untrusted and startup projects are not remembered. <see cref="DebugAdapters"/> maps a debug adapter
/// type (case-sensitive) to the trusted command that runs it; a type missing from it cannot be debugged.
/// </summary>
public sealed record EngineOptions(
    EngineHost Host,
    int EventCapacity = 4096,
    TimeProvider? Time = null,
    string? DataDirectory = null,
    IReadOnlyDictionary<string, ProviderCommand>? DebugAdapters = null)
{
    /// <summary>
    /// Test seam: replaces only the process start of a debug adapter. The workspace-trust and adapter-configured gates
    /// still run first, so a seam never bypasses them. Null (the default) starts the real process.
    /// </summary>
    internal Func<ProcessSpec, OperationResult<DebugAdapterConnection>>? AdapterProcessStarter { get; init; }
}

/// <summary>An engine-level event delivered through <see cref="GerrisEngine.Events"/>.</summary>
public sealed record EngineEvent(string Kind, string? Subject = null);

/// <summary>Name and concrete implementation of one shared service (diagnostics and host-parity checks).</summary>
public sealed record ServiceDescription(string Name, string Implementation);

/// <summary>
/// The single authoritative engine: a composition root that owns one instance of every shared service. Desktop and
/// headless construct exactly one through <see cref="Create"/> and consume the same service instances; UI and MCP are
/// adapters in front of it. Nothing starts lazily: no process, watcher or grammar is loaded until a caller asks.
/// </summary>
public sealed class GerrisEngine : IDisposable
{
    /// <summary>Longest a workspace close waits for its processes to end; a stuck process must not hang the closing UI thread.</summary>
    private static readonly TimeSpan WorkspaceCloseTimeout = TimeSpan.FromSeconds(5);

    private readonly IReadOnlyDictionary<string, ProviderCommand> _debugAdapters;
    private readonly Func<ProcessSpec, OperationResult<DebugAdapterConnection>> _startAdapterProcess;
    private WorkspaceRoot? _openRoot;
    private int _disposed;

    private GerrisEngine(EngineOptions options)
    {
        Options = options;
        Time = options.Time ?? TimeProvider.System;
        PathRules = PathRules.Default;
        _debugAdapters = options.DebugAdapters ?? new Dictionary<string, ProviderCommand>(StringComparer.Ordinal);
        _startAdapterProcess = options.AdapterProcessStarter ?? DebugAdapterConnection.StartProcess;
        Commands = new CommandRegistry();
        Events = new EventStream<EngineEvent>(options.EventCapacity, Time);
        if (options.DataDirectory is { } dataDirectory)
        {
            Trust = new WorkspaceTrustStore(System.IO.Path.Combine(dataDirectory, "trust.json"));
            StartupProjects = new StartupProjectStore(System.IO.Path.Combine(dataDirectory, "startup-projects.json"));
            Settings = new SettingsStore(System.IO.Path.Combine(dataDirectory, "settings.json"));
            var journal = RecoveryJournal.Open(System.IO.Path.Combine(dataDirectory, "recovery"), time: Time);
            if (journal.IsSuccess)
            {
                Recovery = journal.Value;
            }
            else
            {
                RecoveryError = journal.Error;
            }
        }

        Workspaces = new WorkspaceService();
        Workspaces.CurrentChanged += OnWorkspaceChanged;
        Languages = options.DataDirectory is null
            ? LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory)
            : LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory, LanguageRegistry.UserDirectoryIn(options.DataDirectory));
        Terminals = new TerminalService(defaultWorkingDirectory: () => Workspaces.Current?.Root.Path.Value);
        Syntax = new SyntaxService(Languages, PathOfOpenDocument);
        Debugging = new DebugSessionManager(
            StartDebugAdapterAsync,
            watchPermission: () => Workspaces.Current?.Root is { } root && IsTrusted(root) ? EvaluationPermission.Execute : EvaluationPermission.ReadOnly);
        DebugConfigurations = new DebugConfigurationStore(
            () => Workspaces.Current,
            new DebugAdapterCatalog(_debugAdapters.Keys.Concat(Languages.DebugAdapterTypes).Distinct(StringComparer.Ordinal)
                .Select(type => new DebugAdapterDefinition(type, type, [], []))));
        LanguageServers = new LanguageServerHost();
        // Read once at construction: a changed languageServer.idleTimeoutMinutes applies from the next engine start.
        var idleMinutes = Settings?.Load().Settings.LanguageServerIdleTimeoutMinutes ?? EditorSettings.DefaultLanguageServerIdleTimeoutMinutes;
        LanguageSessions = new LanguageSessions(Languages, LanguageServers, Trust, idleMinutes == 0 ? null : TimeSpan.FromMinutes(idleMinutes), Time);
        LanguageSessions.Faulted += error => Events.Publish(new EngineEvent("language_session_failed", error.Message));
        Git = new GitCli();
        DebugCommands.Register(
            Commands,
            Debugging,
            name => DebugConfigurations.Current.Entries.FirstOrDefault(entry => entry.Name == name)?.Configuration,
            () => Breakpoints);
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

    /// <summary>
    /// Workspace trust grants (<c>trust.json</c> in the data directory); null when no data directory was given, in which
    /// case no workspace is trusted.
    /// </summary>
    public WorkspaceTrustStore? Trust { get; }

    /// <summary>
    /// Startup project selections (<c>startup-projects.json</c> in the data directory); null when no data directory was
    /// given.
    /// </summary>
    public StartupProjectStore? StartupProjects { get; }

    /// <summary>Launch and attach configurations and compounds from the open workspace's <c>.gerris/debug.json</c>.</summary>
    public DebugConfigurationStore DebugConfigurations { get; }

    /// <summary>Persisted user settings, one store per engine. Null without a data directory, like <see cref="Trust"/>.</summary>
    public SettingsStore? Settings { get; }

    /// <summary>
    /// Unsaved text of open documents, kept under the data directory so a crash does not lose it. Null without a data
    /// directory, or when <see cref="RecoveryError"/> says the journal could not be opened.
    /// </summary>
    public RecoveryJournal? Recovery { get; }

    /// <summary>Why <see cref="Recovery"/> is null although a data directory was given; null otherwise.</summary>
    public OperationError? RecoveryError { get; }

    /// <summary>The open workspace's command runner; created when the workspace opens and killed when it closes. Null with no workspace.</summary>
    public ExecutionService? Execution { get; private set; }

    /// <summary>The open workspace's test runs, shared by the MCP tools and the desktop panel; created and disposed with <see cref="Execution"/>. Null with no workspace.</summary>
    public TestRunService? TestRuns { get; private set; }

    /// <summary>The engine's debug sessions, shared by every workspace.</summary>
    public DebugSessionManager Debugging { get; }

    /// <summary>The open workspace's breakpoints; created when the workspace opens. Null with no workspace.</summary>
    public BreakpointStore? Breakpoints { get; private set; }

    /// <summary>Syntax trees, grammars and highlighting shared by the UI and MCP.</summary>
    public SyntaxService Syntax { get; }

    /// <summary>Language server processes, shared by every workspace; nothing starts until a server is acquired.</summary>
    public LanguageServerHost LanguageServers { get; }

    /// <summary>
    /// Language-server sessions shared by UI and MCP: one per workspace root and language, closed with the workspace and
    /// refused for an untrusted root. Built on <see cref="LanguageServers"/>.
    /// </summary>
    public LanguageSessions LanguageSessions { get; }

    /// <summary>Git command runner; no git process runs until one is requested.</summary>
    public GitCli Git { get; }

    /// <summary>Path rules of the engine (the host platform's conventions).</summary>
    public static GerrisEngine Create(EngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new GerrisEngine(options);
    }

    /// <summary>
    /// Trust decision for the workspace root, evaluated on every process start. Always false without a data directory.
    /// </summary>
    public bool IsTrusted(WorkspaceRoot root) => Trust?.IsTrusted(root) ?? false;

    /// <summary>
    /// Shuts the engine down in order: terminal sessions, debug sessions, language servers and syntax sessions (the
    /// processes and the trees they feed), then the open workspace (unsaved changes are discarded; hosts prompt
    /// before this), which releases its execution, watchers and documents. Safe to call repeatedly.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Terminals.Dispose();
            Debugging.DisposeAsync().AsTask().GetAwaiter().GetResult();
            LanguageSessions.DisposeAsync().AsTask().GetAwaiter().GetResult();
            LanguageServers.Dispose();
            Syntax.Dispose();
            // Ends the session before the workspace closes, so the discarded documents are not written to the journal again.
            if (Recovery?.EndSession() is { IsSuccess: false } ended)
            {
                Events.Publish(new EngineEvent("recovery.end_session_failed", ended.Error.Message));
            }

            Recovery?.Dispose();
            Workspaces.Close(DirtyClosePolicy.Discard);
        }
    }

    public IReadOnlyList<ServiceDescription> DescribeServices()
    {
        var services = new List<ServiceDescription>
        {
            Describe(nameof(Commands), Commands),
            Describe(nameof(Debugging), Debugging),
            Describe(nameof(Events), Events),
            Describe(nameof(Git), Git),
            Describe(nameof(Languages), Languages),
            Describe(nameof(LanguageServers), LanguageServers),
            Describe(nameof(PathRules), PathRules),
            Describe(nameof(Syntax), Syntax),
            Describe(nameof(Syntax.Grammars), Syntax.Grammars),
            Describe(nameof(Syntax.Highlighter), Syntax.Highlighter),
            Describe(nameof(Terminals), Terminals),
            Describe(nameof(Time), Time),
            Describe(nameof(Workspaces), Workspaces),
        };
        if (Trust is not null)
        {
            services.Add(Describe(nameof(Trust), Trust));
        }

        if (Settings is not null)
        {
            services.Add(Describe(nameof(Settings), Settings));
        }

        if (StartupProjects is not null)
        {
            services.Add(Describe(nameof(StartupProjects), StartupProjects));
        }

        if (Execution is not null)
        {
            services.Add(Describe(nameof(Execution), Execution));
        }

        if (Breakpoints is not null)
        {
            services.Add(Describe(nameof(Breakpoints), Breakpoints));
        }

        // Always listed: whether a journal is open depends on the data directory and on other sessions, not on the host.
        services.Add(new ServiceDescription(nameof(Recovery), typeof(RecoveryJournal).FullName!));

        return services;
    }

    private void OnWorkspaceChanged(Workspace? workspace)
    {
        if (workspace is null)
        {
            if (_openRoot is { } closed)
            {
                EndWorkspaceProcesses(closed);
            }

            _openRoot = null;
            Execution = null;
            TestRuns = null;
            Breakpoints = null;
            return;
        }

        _openRoot = workspace.Root;
        Execution = workspace.Own(new ExecutionService(workspace.Root, IsTrusted));
        TestRuns = workspace.Own(new TestRunService(Execution, workspace.Root));
        Breakpoints = new BreakpointStore(PathRules);
        workspace.Documents.Closed += closed =>
        {
            Syntax.Release(closed.Document);
            LanguageSessions.DocumentClosed(workspace.Root, closed.Location.Absolute);
        };
        workspace.Documents.Saved += (saved, savePoint) => LanguageSessions.DocumentSaved(workspace.Root, saved.Location.Absolute, savePoint);
        workspace.FilesChanged += batch => LanguageSessions.FilesChanged(workspace.Root, batch);
        if (Recovery is { } journal)
        {
            workspace.Documents.Opened += journal.Track;
            workspace.Documents.Closed += journal.Untrack;
        }
    }

    /// <summary>
    /// Ends the closed workspace's language servers and every debug session, including those still starting, then
    /// returns. Waits at most <see cref="WorkspaceCloseTimeout"/>; a process still stopping then keeps stopping in the
    /// background.
    /// </summary>
    private void EndWorkspaceProcesses(WorkspaceRoot root)
    {
        var pending = new List<Task>
        {
            LanguageSessions.CloseWorkspaceAsync(root),
            LanguageServers.CloseWorkspaceAsync(root),
            Debugging.TerminateAllAsync(),
        };
        Task.WhenAny(Task.WhenAll(pending), Task.Delay(WorkspaceCloseTimeout)).GetAwaiter().GetResult();
    }

    private string? PathOfOpenDocument(Document document) =>
        Workspaces.Current?.Documents.OpenDocuments.FirstOrDefault(open => ReferenceEquals(open.Document, document))?.Location.Absolute.Value;

    /// <summary>
    /// Resolves the adapter command of a debug configuration and starts it. The host's <see cref="EngineOptions.DebugAdapters"/>
    /// entry for the type wins; otherwise the command comes from the <c>debugAdapter</c> of the language definition declaring
    /// that type. Launch needs a trusted workspace; a type with no adapter is <c>provider_unavailable</c> and names how to configure it.
    /// </summary>
    private ValueTask<OperationResult<DebugAdapterConnection>> StartDebugAdapterAsync(DebugConfiguration configuration, CancellationToken cancellationToken)
    {
        var root = Workspaces.Current?.Root;
        if (configuration.Request == DebugRequestKind.Launch && (root is null || !IsTrusted(root)))
        {
            return ValueTask.FromResult(OperationResult<DebugAdapterConnection>.Failure(ErrorCodes.PermissionDenied,
                "Launching a debuggee requires a trusted open workspace.",
                new Dictionary<string, string> { ["reason"] = "workspace_untrusted" }));
        }

        var type = configuration.Type;
        ProviderCommand command;
        DefinitionOrigin origin;
        if (_debugAdapters.TryGetValue(type, out var hostCommand))
        {
            (command, origin) = (hostCommand, DefinitionOrigin.BuiltIn);
        }
        else if (Languages.FindDebugAdapter(type) is { } binding)
        {
            (command, origin) = (binding.Command, binding.Origin);
        }
        else
        {
            return ValueTask.FromResult(OperationResult<DebugAdapterConnection>.Failure(ErrorCodes.ProviderUnavailable,
                $"No debug adapter is configured for type '{type}'. Declare it in a language definition under the data directory's languages folder, "
                + $"as \"debugAdapter\": {{\"type\": \"{type}\", \"command\": \"<program>\"}}, or give EngineOptions.DebugAdapters an entry for it.",
                new Dictionary<string, string> { ["reason"] = "adapter_not_configured", ["type"] = type }));
        }

        var spec = ProviderExecutableResolver.Resolve(command, origin, root is null ? null : new ProviderWorkspace(root, IsTrusted(root)));
        if (!spec.IsSuccess)
        {
            var details = new Dictionary<string, string>(spec.Error.Details ?? new Dictionary<string, string>()) { ["type"] = type };
            return ValueTask.FromResult(OperationResult<DebugAdapterConnection>.Failure(spec.Error.Code,
                $"Debug adapter for type '{type}' cannot start '{command.Command}': {spec.Error.Message} "
                + "Its command is set by \"debugAdapter\" in a language definition (type, command, args).",
                details));
        }

        var adapter = _startAdapterProcess(spec.Value);
        if (!adapter.IsSuccess || root is null)
        {
            return ValueTask.FromResult(adapter);
        }

        // One launcher per session: the connection's release disposes it, which ends the terminals the adapter's
        // runInTerminal requests started, so the debuggee ends with the session.
        var connection = adapter.Value;
        var launcher = new RunInTerminalLauncher(root, IsTrusted, Terminals);
        return ValueTask.FromResult(OperationResult.Success(new DebugAdapterConnection(
            connection.FromAdapter,
            connection.ToAdapter,
            async () =>
            {
                launcher.Dispose();
                await connection.DisposeAsync().ConfigureAwait(false);
            },
            request => launcher.Launch(request.Cwd, request.Arguments, request.Environment, request.Title))));
    }

    private static ServiceDescription Describe(string name, object service) => new(name, service.GetType().FullName!);
}
