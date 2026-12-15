using System.Collections.Frozen;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Behavior hints of a tool, one flag per MCP tool annotation (<c>readOnlyHint</c>, <c>destructiveHint</c>,
/// <c>idempotentHint</c>, <c>openWorldHint</c>). Hints inform clients; permissions come from <see cref="McpScopes"/> only.
/// </summary>
/// <remarks>
/// Semantics follow <c>ToolAnnotations</c> in ModelContextProtocol.Core 2.4.1 (XML documentation shipped in the package):
/// read-only = "only performs read operations without changing state"; destructive = "can perform destructive
/// updates" as opposed to "only additive updates"; idempotent = "calling the tool repeatedly with the same arguments
/// has no additional effect"; open world = "can interact with an unpredictable or dynamic set of entities".
/// Clients assume destructive and open-world when a hint is absent, so Gerris always sends all four.
/// </remarks>
[Flags]
public enum McpToolHints
{
    None = 0,

    /// <summary>Changes nothing: no files, documents, sessions, processes or editor state.</summary>
    ReadOnly = 1 << 0,

    /// <summary>
    /// Can delete, overwrite or discard something that existed before the call (files, text, repository state,
    /// debuggee state, breakpoints, staged work) or end running work. Unset on a mutating tool means it only
    /// creates, opens, starts, moves without overwriting, or switches a value that can be switched back.
    /// </summary>
    Destructive = 1 << 1,

    /// <summary>Repeating the call with the same arguments leaves the state the first call left.</summary>
    Idempotent = 1 << 2,

    /// <summary>Runs a program, shell input or expression whose effects Gerris cannot bound to the workspace.</summary>
    OpenWorld = 1 << 3,
}

/// <summary>How a catalog entry is reached over MCP.</summary>
public enum McpEntryKind
{
    /// <summary>Listed by <c>tools/list</c> and invoked by <c>tools/call</c>.</summary>
    Tool,

    /// <summary>Permission entry for the MCP resource methods (<c>resources/*</c>); never listed as a tool.</summary>
    Resource,
}

/// <summary>Static metadata of one MCP tool: its name, the scopes a session needs to call it, hints and the backlog task that implements it.</summary>
public sealed record McpToolInfo(
    string Name,
    McpScopes RequiredScopes,
    McpToolHints Hints,
    string BacklogTask,
    string Description,
    McpEntryKind Kind = McpEntryKind.Tool)
{
    /// <summary>The hints as MCP tool annotations, all four set explicitly.</summary>
    public ToolAnnotations ToAnnotations() => new()
    {
        ReadOnlyHint = Hints.HasFlag(McpToolHints.ReadOnly),
        DestructiveHint = Hints.HasFlag(McpToolHints.Destructive),
        IdempotentHint = Hints.HasFlag(McpToolHints.Idempotent),
        OpenWorldHint = Hints.HasFlag(McpToolHints.OpenWorld),
    };
}

/// <summary>
/// Every MCP tool Gerris V1 exposes, as data: one row per tool, no per-tool classes. Handlers are bound to these
/// names by the tool registration; this catalog is the single place that says which scopes a tool needs.
/// </summary>
/// <remarks>
/// <para>Scope rules are documented on <see cref="McpScopes"/>. Rules a single scope set cannot express, which the
/// owning handler enforces with <see cref="IsAllowed"/> on top of the catalog check:</para>
/// <list type="bullet">
/// <item><c>close_document</c> needs only Read for a document without unsaved changes; closing one with unsaved
/// changes (discarding or saving them) also needs Edit.</item>
/// <item><c>cancel_operation</c> cancels only operations whose starting tool the caller may call.</item>
/// <item><c>execute_command</c> also checks the scope the invoked command declares.</item>
/// <item><c>set_breakpoint</c> sets unconditional breakpoints; conditions go through <c>set_breakpoint_condition</c>,
/// which needs Execute because the debugger evaluates the condition in the debuggee.</item>
/// </list>
/// </remarks>
public static class McpToolCatalog
{
    private const McpScopes Read = McpScopes.Read;
    private const McpScopes Edit = McpScopes.Edit;
    private const McpScopes Debug = McpScopes.Debug;
    private const McpScopes Execute = McpScopes.Execute;
    private const McpScopes Configure = McpScopes.Configure;
    private const McpScopes DebugExecute = McpScopes.Debug | McpScopes.Execute;

    /// <summary>Pure inspection.</summary>
    private const McpToolHints Reads = McpToolHints.ReadOnly | McpToolHints.Idempotent;

    /// <summary>Adds or advances something on every call.</summary>
    private const McpToolHints Adds = McpToolHints.None;

    /// <summary>Establishes a state without losing anything; repeating changes nothing more.</summary>
    private const McpToolHints Sets = McpToolHints.Idempotent;

    /// <summary>Overwrites or ends something, differently on every call.</summary>
    private const McpToolHints Changes = McpToolHints.Destructive;

    /// <summary>Removes, overwrites or ends something; repeating changes nothing more.</summary>
    private const McpToolHints Ends = McpToolHints.Destructive | McpToolHints.Idempotent;

    /// <summary>Runs code chosen by the caller or the workspace.</summary>
    private const McpToolHints Runs = McpToolHints.Destructive | McpToolHints.OpenWorld;

    /// <summary>All entries, grouped by owning backlog task.</summary>
    public static IReadOnlyList<McpToolInfo> All { get; } =
    [
        // Workspace lifecycle. Changing the root changes what every other tool can reach: Configure.
        new("get_workspace", Read, Reads, "G-245", "Describe the open workspace: root, exclusions and state."),
        new("open_workspace", Configure, Sets, "G-245", "Open a folder as the workspace root."),
        new("close_workspace", Configure, Ends, "G-245", "Close the workspace and release its documents, watchers and providers."),

        // Workspace tree and metadata.
        new("get_workspace_tree", Read, Reads, "G-246", "List the workspace directory tree, paged, honoring exclusions."),
        new("list_files", Read, Reads, "G-246", "List the entries of one workspace directory, paged."),
        new("get_file_info", Read, Reads, "G-246", "Return metadata for one workspace path: kind, size and timestamps."),

        // File creation.
        new("create_file", Edit, Sets, "G-247", "Create a new file; an existing path is rejected."),
        new("create_directory", Edit, Sets, "G-247", "Create a new directory; an existing path is rejected."),

        // File mutation.
        new("rename_path", Edit, Adds, "G-248", "Rename a file or directory in place."),
        new("move_path", Edit, Adds, "G-248", "Move a file or directory to another workspace location."),
        new("copy_path", Edit, Adds, "G-248", "Copy a file or directory to another workspace location."),
        new("delete_path", Edit, Ends, "G-248", "Delete a file or directory."),

        // Document lifecycle. Opening loads a live buffer but changes no file or text: Read.
        new("open_document", Read, Sets, "G-249", "Open a file as a live document shared with the editor."),
        new("close_document", Read, Ends, "G-249", "Close an open document; closing one with unsaved changes also requires the edit scope."),
        new("list_open_documents", Read, Reads, "G-249", "List open documents with their versions and unsaved state."),
        new("get_document_info", Read, Reads, "G-249", "Return one document's language, encoding, line endings, version and unsaved state."),

        // Document reads.
        new("read_document", Read, Reads, "G-250", "Read a document's current text, including unsaved changes, paged."),
        new("read_document_range", Read, Reads, "G-250", "Read the text of one range of a document."),
        new("get_document_version", Read, Reads, "G-250", "Return a document's current version."),

        // Document edits.
        new("apply_edits", Edit, Changes, "G-251", "Apply text edits to a document at an expected version."),
        new("replace_document", Edit, Ends, "G-251", "Replace a document's whole text."),
        new("undo_edit", Edit, Changes, "G-251", "Undo the last edit in a document's shared history."),
        new("redo_edit", Edit, Changes, "G-251", "Redo the last undone edit in a document's shared history."),

        // Document persistence.
        new("save_document", Edit, Ends, "G-252", "Write a document's text to its file."),
        new("save_all_documents", Edit, Ends, "G-252", "Save every document that has unsaved changes."),
        new("reload_document", Edit, Ends, "G-252", "Reload a document from disk, replacing its text."),

        // Document diffs.
        new("get_unsaved_changes", Read, Reads, "G-253", "Summarize the unsaved changes in open documents."),
        new("get_document_diff", Read, Reads, "G-253", "Return the bounded diff between a document's saved and current text."),

        // Search.
        new("search_document", Read, Reads, "G-254", "Search one document's text with a literal or regex pattern."),
        new("search_workspace", Read, Reads, "G-254", "Search workspace files with a literal or regex pattern, paged."),
        new("find_files", Read, Reads, "G-254", "Find workspace files by name pattern."),

        // Replace.
        new("preview_replacement", Read, Reads, "G-255", "Preview the changes a replacement would make without applying them."),
        new("replace_in_document", Edit, Changes, "G-255", "Replace search matches in one document."),
        new("replace_in_workspace", Edit, Changes, "G-255", "Replace search matches across workspace files from a preview."),

        // Syntax tree.
        new("get_syntax_tree", Read, Reads, "G-256", "Return a document's syntax tree, bounded, with its version."),
        new("get_syntax_node", Read, Reads, "G-256", "Return one syntax node by ID."),
        new("get_enclosing_node", Read, Reads, "G-256", "Return the smallest syntax node enclosing a position or range."),
        new("get_parent_node", Read, Reads, "G-256", "Return a syntax node's parent."),
        new("get_child_nodes", Read, Reads, "G-256", "Return a syntax node's children, paged."),

        // Syntax queries.
        new("query_syntax_tree", Read, Reads, "G-257", "Run a Tree-sitter query against a document and return its captures."),
        new("get_syntax_errors", Read, Reads, "G-257", "List the error and missing nodes in a document's syntax tree."),
        new("get_comments", Read, Reads, "G-257", "List the comment ranges in a document."),
        new("get_syntax_tokens", Read, Reads, "G-257", "Return highlighting tokens for a range of a document."),
        new("get_supported_languages", Read, Reads, "G-257", "List known languages and whether a grammar is available for each."),

        // Language-server answers. Starting the provider is governed by workspace trust, not by a scope.
        new("get_completions", Read, Reads, "G-258", "Request completions at a position from the language server."),
        new("get_hover_information", Read, Reads, "G-258", "Request hover information at a position from the language server."),
        new("get_signature_help", Read, Reads, "G-258", "Request signature help at a position from the language server."),

        // Navigation.
        new("find_definition", Read, Reads, "G-259", "Locate the definition of the symbol at a position."),
        new("find_declaration", Read, Reads, "G-259", "Locate the declaration of the symbol at a position."),
        new("find_implementation", Read, Reads, "G-259", "Locate implementations of the symbol at a position."),
        new("find_references", Read, Reads, "G-259", "Locate references to the symbol at a position, paged."),
        new("get_type_definition", Read, Reads, "G-259", "Locate the type definition of the symbol at a position."),

        // Symbols and diagnostics.
        new("get_document_symbols", Read, Reads, "G-260", "List the symbols declared in a document."),
        new("search_workspace_symbols", Read, Reads, "G-260", "Search workspace symbols by name, paged."),
        new("get_diagnostics", Read, Reads, "G-260", "Return current diagnostics for a document or the workspace, paged."),
        new("get_language_server_status", Read, Reads, "G-260", "Report each language server's state and capabilities."),

        // Debugger configuration and sessions (inspection only; nothing is launched).
        new("list_debug_configurations", Read, Reads, "G-261", "List the available debug configurations."),
        new("get_debugger_capabilities", Read, Reads, "G-261", "Report what a debug adapter or session supports."),
        new("list_debug_sessions", Read, Reads, "G-261", "List debug sessions."),
        new("get_debug_status", Read, Reads, "G-261", "Report one debug session's state."),

        // Debug lifecycle. Starting a program under a debugger runs code: Debug and Execute. Ending a session only needs Debug.
        new("start_debugging", DebugExecute, Runs, "G-262", "Launch a program under the debugger from a debug configuration."),
        new("attach_debugger", DebugExecute, Runs, "G-262", "Attach the debugger to a running process."),
        new("stop_debugging", Debug, Ends, "G-262", "End a debug session."),
        new("restart_debugging", DebugExecute, Runs, "G-262", "Restart a debug session."),

        // Debug control.
        new("list_debug_threads", Read, Reads, "G-263", "List the threads of a debug session."),
        new("pause_execution", Debug, Sets, "G-263", "Pause a running thread or session."),
        new("continue_execution", Debug, Adds, "G-263", "Resume a stopped thread or session."),
        new("step_into", Debug, Adds, "G-263", "Step into the next call on a stopped thread."),
        new("step_over", Debug, Adds, "G-263", "Step over the next statement on a stopped thread."),
        new("step_out", Debug, Adds, "G-263", "Step out of the current function on a stopped thread."),

        // Debug events and output.
        new("wait_for_debug_event", Read, Reads, "G-264", "Wait, up to a timeout, for the next debug event after a cursor."),
        new("get_debug_output", Read, Reads, "G-264", "Read a debug session's captured output, paged."),

        // Breakpoints. A condition is an expression the debugger evaluates in the debuggee: Debug and Execute.
        new("set_breakpoint", Debug, Sets, "G-265", "Set an unconditional breakpoint at a source location."),
        new("remove_breakpoint", Debug, Ends, "G-265", "Remove one breakpoint."),
        new("list_breakpoints", Read, Reads, "G-265", "List breakpoints with their state."),
        new("clear_breakpoints", Debug, Ends, "G-265", "Remove all breakpoints, or all in one file."),
        new("enable_breakpoint", Debug, Sets, "G-265", "Enable a breakpoint."),
        new("disable_breakpoint", Debug, Sets, "G-265", "Disable a breakpoint without removing it."),
        new("set_breakpoint_condition", DebugExecute, Runs, "G-265", "Set or clear a breakpoint's condition, hit count or log message."),
        new("set_exception_breakpoints", Debug, Sets, "G-265", "Choose which exception filters stop execution."),
        new("get_breakpoint_status", Read, Reads, "G-265", "Report whether the debug adapter verified a breakpoint."),

        // Stack and scopes.
        new("get_call_stack", Read, Reads, "G-266", "Return the call stack of a stopped thread, paged."),
        new("get_stack_frame", Read, Reads, "G-266", "Return one stack frame."),
        new("get_scopes", Read, Reads, "G-266", "Return the variable scopes of a stack frame."),

        // Variable reads.
        new("get_local_variables", Read, Reads, "G-267", "List the local variables of a stack frame, paged."),
        new("get_global_variables", Read, Reads, "G-267", "List the global variables visible from a stack frame, paged."),
        new("get_variable_children", Read, Reads, "G-267", "List the children of a structured variable, paged."),
        new("get_variable_value", Read, Reads, "G-267", "Return one variable's value."),

        // Variable writes. An adapter may evaluate the new value as an expression, so writing is treated like evaluating.
        new("set_variable_value", DebugExecute, Runs, "G-268", "Assign a new value to a variable in the debuggee."),
        new("set_expression_value", DebugExecute, Runs, "G-268", "Evaluate a value and assign it to an assignable expression in the debuggee."),

        // Expressions and watches. A watch is an expression evaluated on every stop, so adding or reading one is evaluation.
        new("evaluate_expression", DebugExecute, Runs, "G-269", "Evaluate an expression in a stack frame; the expression can have side effects."),
        new("add_watch", DebugExecute, Runs, "G-269", "Add a watch expression that is evaluated whenever execution stops."),
        new("remove_watch", Debug, Ends, "G-269", "Remove a watch expression."),
        new("get_watch_values", DebugExecute, Runs, "G-269", "Evaluate the watch expressions and return their values."),

        // Build.
        new("list_build_configurations", Read, Reads, "G-270", "List the available build configurations."),
        new("build_project", Execute, Runs, "G-270", "Start a build and return its operation ID."),
        new("clean_project", Execute, Runs, "G-270", "Start a clean of build outputs and return its operation ID."),
        new("get_build_diagnostics", Read, Reads, "G-270", "Return the diagnostics a build produced, paged."),
        new("get_build_status", Read, Reads, "G-270", "Report a build's state and result."),
        new("cancel_build", Execute, Ends, "G-270", "Cancel a running build."),

        // Run.
        new("run_project", Execute, Runs, "G-271", "Start a program from a run configuration."),
        new("stop_process", Execute, Ends, "G-271", "Terminate a started program and its child processes."),
        new("get_process_status", Read, Reads, "G-271", "Report a started program's state and exit code."),
        new("get_process_output", Read, Reads, "G-271", "Read a started program's captured stdout and stderr, paged."),

        // Tests. Discovery loads and runs test assemblies: Execute.
        new("list_test_configurations", Read, Reads, "G-272", "List the available test configurations."),
        new("discover_tests", Execute, Runs, "G-272", "Discover the tests of a project."),
        new("run_tests", Execute, Runs, "G-272", "Start a test run, optionally filtered, and return its operation ID."),
        new("run_test", Execute, Runs, "G-272", "Start a run of one test and return its operation ID."),
        new("debug_test", DebugExecute, Runs, "G-272", "Run one test under the debugger."),
        new("get_test_status", Read, Reads, "G-272", "Report a test run's state."),
        new("get_test_results", Read, Reads, "G-272", "Return structured results of a test run, paged."),
        new("get_test_output", Read, Reads, "G-272", "Read the captured output of a test run, paged."),
        new("cancel_test_run", Execute, Ends, "G-272", "Cancel a running test run."),

        // Git queries.
        new("get_git_status", Read, Reads, "G-273", "Return the repository status: branch, staged, unstaged and untracked paths."),
        new("get_git_diff", Read, Reads, "G-273", "Return the staged or unstaged diff of the working tree, bounded."),
        new("get_file_diff", Read, Reads, "G-273", "Return the diff of one file, bounded."),
        new("get_changed_files", Read, Reads, "G-273", "List the changed files with their change kinds."),
        new("get_current_branch", Read, Reads, "G-273", "Return the current branch or detached commit."),
        new("list_branches", Read, Reads, "G-273", "List the local branches."),
        new("get_commit", Read, Reads, "G-273", "Return one commit's metadata."),
        new("get_commit_history", Read, Reads, "G-273", "Return commit history, paged."),
        new("get_commit_diff", Read, Reads, "G-273", "Return the diff a commit introduced, bounded."),

        // Git mutations write the repository (refs, index, working tree) the way file tools write the workspace: Edit.
        new("create_branch", Edit, Sets, "G-274", "Create a branch; an existing name is rejected."),
        new("switch_branch", Edit, Ends, "G-274", "Switch the working tree to another branch; refused when changes would be lost."),
        new("stage_files", Edit, Sets, "G-274", "Stage the selected paths."),
        new("unstage_files", Edit, Ends, "G-274", "Unstage the selected paths."),
        new("commit_changes", Edit, Adds, "G-274", "Create a commit from the staged changes."),

        // Terminals. A terminal's scrollback is the transcript of a shell, not workspace content: reading it needs Execute too.
        new("create_terminal", Execute, Runs, "G-275", "Start a terminal running a shell."),
        new("list_terminals", Read, Reads, "G-275", "List terminals."),
        new("write_terminal", Execute, Runs, "G-275", "Send input to a terminal."),
        new("read_terminal_output", Read | Execute, Reads, "G-275", "Read a terminal's bounded scrollback, paged."),
        new("interrupt_terminal", Execute, Changes, "G-275", "Send an interrupt to a terminal's foreground process."),
        new("close_terminal", Execute, Ends, "G-275", "Close a terminal and terminate its processes."),
        new("get_terminal_status", Read, Reads, "G-275", "Report a terminal's state, size and exit code."),

        // Commands and configuration.
        new("list_commands", Read, Reads, "G-276", "List the registered non-visual commands."),
        new("get_command_info", Read, Reads, "G-276", "Describe one registered command."),
        new("execute_command", Execute, Runs, "G-276", "Invoke a registered non-visual command; the command's own scope is also required."),
        new("get_settings", Read, Reads, "G-276", "Return the settings, with secrets omitted."),
        new("get_setting", Read, Reads, "G-276", "Return one setting, with secrets omitted."),
        new("set_setting", Configure, Sets, "G-276", "Change one setting."),
        new("list_language_configurations", Read, Reads, "G-276", "List the language definitions."),
        new("get_language_configuration", Read, Reads, "G-276", "Return one language definition."),

        // Transactions stage multi-document edits; staging, committing and discarding them is editing.
        new("begin_transaction", Edit, Adds, "G-277", "Begin a multi-document edit transaction."),
        new("preview_transaction", Read, Reads, "G-277", "Preview the changes a transaction would make."),
        new("commit_transaction", Edit, Changes, "G-277", "Apply a transaction's edits atomically; a version conflict rejects all of them."),
        new("rollback_transaction", Edit, Ends, "G-277", "Discard a transaction without changing any text."),
        new("get_transaction_status", Read, Reads, "G-277", "Report a transaction's state."),

        // System and operations.
        new("get_editor_status", Read, Reads, "G-278", "Report the editor's host, workspace and session state."),
        new("get_capabilities", Read, Reads, "G-278", "Report which features and providers are available."),
        new("get_memory_usage", Read, Reads, "G-278", "Report process memory metrics."),
        new("get_active_services", Read, Reads, "G-278", "List the active shared services and providers."),
        new("get_operation_status", Read, Reads, "G-278", "Report an asynchronous operation's state and result."),
        new("cancel_operation", Read, Ends, "G-278", "Cancel an asynchronous operation; the caller must be allowed to call the tool that started it."),
        new("get_events", Read, Reads, "G-278", "Return events after a sequence cursor, bounded."),
        new("get_service_diagnostics", Read, Reads, "G-278", "Return bounded diagnostic logs of the shared services, with secrets redacted."),

        // Language-provider management. Restarting changes what Gerris runs with; launching stays subject to workspace trust.
        new("restart_language_provider", Configure, Changes, "G-279", "Restart a language provider, keeping open documents."),
        new("get_language_provider_setup_guidance", Read, Reads, "G-279", "Report a language provider's prerequisites and how to set it up."),

        // Build/test/run configuration discovery and project selection.
        new("list_projects", Read, Reads, "G-280", "List the discovered projects and the startup project."),
        new("list_run_configurations", Read, Reads, "G-280", "List the available run configurations."),
        new("select_startup_project", Configure, Sets, "G-280", "Select the startup project used by build, run and debug."),

        // Read-only resources (workspace files and open documents by URI).
        new("list_resources", Read, Reads, "G-281", "List the readable workspace and document resources and resource templates.", McpEntryKind.Resource),
        new("read_resource", Read, Reads, "G-281", "Read one workspace or document resource by URI.", McpEntryKind.Resource),
    ];

    private static readonly FrozenDictionary<string, McpToolInfo> ByName = All.ToFrozenDictionary(tool => tool.Name, StringComparer.Ordinal);

    /// <summary>The entry named <paramref name="name"/> (exact, case-sensitive), or null.</summary>
    public static McpToolInfo? Find(string name) => ByName.TryGetValue(name, out var tool) ? tool : null;

    /// <summary>
    /// True when <paramref name="granted"/> contains every scope the tool requires. An unknown name is never allowed.
    /// </summary>
    public static bool IsAllowed(string name, McpScopes granted) =>
        ByName.TryGetValue(name, out var tool) && (granted & tool.RequiredScopes) == tool.RequiredScopes;
}
