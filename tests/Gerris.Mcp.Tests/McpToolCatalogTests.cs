using System.Text.RegularExpressions;

namespace Gerris.Mcp.Tests;

[TestClass]
public sealed class McpToolCatalogTests
{
    /// <summary>
    /// Tool names as listed by backlog lines G-245..G-278 (docs/Gerris-V1-TODO.md). G-279..G-281 name no tools in the
    /// backlog; their names were assigned by G-234.
    /// </summary>
    private static readonly (string Task, string[] Names)[] Backlog =
    [
        ("G-245", ["get_workspace", "open_workspace", "close_workspace"]),
        ("G-246", ["get_workspace_tree", "list_files", "get_file_info"]),
        ("G-247", ["create_file", "create_directory"]),
        ("G-248", ["rename_path", "move_path", "copy_path", "delete_path"]),
        ("G-249", ["open_document", "close_document", "list_open_documents", "get_document_info"]),
        ("G-250", ["read_document", "read_document_range", "get_document_version"]),
        ("G-251", ["apply_edits", "replace_document", "undo_edit", "redo_edit"]),
        ("G-252", ["save_document", "save_all_documents", "reload_document"]),
        ("G-253", ["get_unsaved_changes", "get_document_diff"]),
        ("G-254", ["search_document", "search_workspace", "find_files"]),
        ("G-255", ["preview_replacement", "replace_in_document", "replace_in_workspace"]),
        ("G-256", ["get_syntax_tree", "get_syntax_node", "get_enclosing_node", "get_parent_node", "get_child_nodes"]),
        ("G-257", ["query_syntax_tree", "get_syntax_errors", "get_comments", "get_syntax_tokens", "get_supported_languages"]),
        ("G-258", ["get_completions", "get_hover_information", "get_signature_help"]),
        ("G-259", ["find_definition", "find_declaration", "find_implementation", "find_references", "get_type_definition"]),
        ("G-260", ["get_document_symbols", "search_workspace_symbols", "get_diagnostics", "get_language_server_status"]),
        ("G-261", ["list_debug_configurations", "get_debugger_capabilities", "list_debug_sessions", "get_debug_status"]),
        ("G-262", ["start_debugging", "attach_debugger", "stop_debugging", "restart_debugging"]),
        ("G-263", ["list_debug_threads", "pause_execution", "continue_execution", "step_into", "step_over", "step_out"]),
        ("G-264", ["wait_for_debug_event", "get_debug_output"]),
        ("G-265",
        [
            "set_breakpoint", "remove_breakpoint", "list_breakpoints", "clear_breakpoints", "enable_breakpoint", "disable_breakpoint",
            "set_breakpoint_condition", "set_exception_breakpoints", "get_breakpoint_status",
        ]),
        ("G-266", ["get_call_stack", "get_stack_frame", "get_scopes"]),
        ("G-267", ["get_local_variables", "get_global_variables", "get_variable_children", "get_variable_value"]),
        ("G-268", ["set_variable_value", "set_expression_value"]),
        ("G-269", ["evaluate_expression", "add_watch", "remove_watch", "get_watch_values"]),
        ("G-270", ["list_build_configurations", "build_project", "clean_project", "get_build_diagnostics", "get_build_status", "cancel_build"]),
        ("G-271", ["run_project", "stop_process", "get_process_status", "get_process_output"]),
        ("G-272",
        [
            "list_test_configurations", "discover_tests", "run_tests", "run_test", "debug_test", "get_test_status", "get_test_results",
            "get_test_output", "cancel_test_run",
        ]),
        ("G-273",
        [
            "get_git_status", "get_git_diff", "get_file_diff", "get_changed_files", "get_current_branch", "list_branches", "get_commit",
            "get_commit_history", "get_commit_diff",
        ]),
        ("G-274", ["create_branch", "switch_branch", "stage_files", "unstage_files", "commit_changes"]),
        ("G-275",
        [
            "create_terminal", "list_terminals", "write_terminal", "read_terminal_output", "interrupt_terminal", "close_terminal",
            "get_terminal_status",
        ]),
        ("G-276",
        [
            "list_commands", "get_command_info", "execute_command", "get_settings", "get_setting", "set_setting",
            "list_language_configurations", "get_language_configuration",
        ]),
        ("G-277", ["begin_transaction", "preview_transaction", "commit_transaction", "rollback_transaction", "get_transaction_status"]),
        ("G-278",
        [
            "get_editor_status", "get_capabilities", "get_memory_usage", "get_active_services", "get_operation_status", "cancel_operation",
            "get_events", "get_service_diagnostics",
        ]),
        ("G-279", ["restart_language_provider", "get_language_provider_setup_guidance"]),
        ("G-280", ["list_projects", "list_run_configurations", "select_startup_project"]),
        ("G-281", ["list_resources", "read_resource"]),
    ];

    private static readonly string[] EditOnly =
    [
        "create_file", "create_directory", "rename_path", "move_path", "copy_path", "delete_path",
        "apply_edits", "replace_document", "undo_edit", "redo_edit", "save_document", "save_all_documents", "reload_document",
        "replace_in_document", "replace_in_workspace",
        "create_branch", "switch_branch", "stage_files", "unstage_files", "commit_changes",
        "begin_transaction", "commit_transaction", "rollback_transaction",
    ];

    private static readonly string[] DebugOnly =
    [
        "stop_debugging", "pause_execution", "continue_execution", "step_into", "step_over", "step_out",
        "set_breakpoint", "remove_breakpoint", "clear_breakpoints", "enable_breakpoint", "disable_breakpoint", "set_exception_breakpoints",
        "remove_watch",
    ];

    private static readonly string[] ExecuteOnly =
    [
        "build_project", "clean_project", "cancel_build", "run_project", "stop_process",
        "discover_tests", "run_tests", "run_test", "cancel_test_run",
        "create_terminal", "write_terminal", "interrupt_terminal", "close_terminal", "execute_command",
    ];

    private static readonly string[] ConfigureOnly =
    [
        "open_workspace", "close_workspace", "set_setting", "restart_language_provider", "select_startup_project",
    ];

    /// <summary>Starting a debuggee or making the debugger evaluate something needs both scopes.</summary>
    private static readonly string[] DebugAndExecute =
    [
        "start_debugging", "attach_debugger", "restart_debugging", "debug_test", "set_breakpoint_condition",
        "set_variable_value", "set_expression_value", "evaluate_expression", "add_watch", "get_watch_values",
    ];

    private static readonly string[] ReadAndExecute = ["read_terminal_output"];

    private static List<string> BacklogNames() => [.. Backlog.SelectMany(entry => entry.Names)];

    private static List<string> Granted(McpScopes scopes) =>
        [.. McpToolCatalog.All.Select(tool => tool.Name).Where(name => McpToolCatalog.IsAllowed(name, scopes))];

    [TestMethod]
    public void All_NamesAndOwningTasks_MatchBacklog()
    {
        var expected = Backlog.SelectMany(entry => entry.Names.Select(name => $"{entry.Task} {name}")).ToList();
        var actual = McpToolCatalog.All.Select(tool => $"{tool.BacklogTask} {tool.Name}").ToList();

        Assert.HasCount(162, expected);
        CollectionAssert.AreEquivalent(expected, actual);
    }

    [TestMethod]
    public void All_Names_AreUniqueSnakeCase()
    {
        var names = McpToolCatalog.All.Select(tool => tool.Name).ToList();

        var duplicates = names.GroupBy(name => name, StringComparer.Ordinal).Where(entry => entry.Count() > 1).Select(entry => entry.Key).ToList();
        Assert.IsEmpty(duplicates, $"Duplicate tool names: {string.Join(", ", duplicates)}");

        var malformed = names.Where(name => !Regex.IsMatch(name, "^[a-z]+(?:_[a-z]+)*$")).ToList();
        Assert.IsEmpty(malformed, $"Tool names that are not snake_case: {string.Join(", ", malformed)}");
    }

    [TestMethod]
    public void All_Entries_RequireAKnownScopeAndDescribeThemselvesOnOneLine()
    {
        var unscoped = McpToolCatalog.All
            .Where(tool => tool.RequiredScopes == McpScopes.None || (tool.RequiredScopes & ~McpScopes.All) != 0)
            .Select(tool => tool.Name)
            .ToList();
        Assert.IsEmpty(unscoped, $"Tools without a valid required scope: {string.Join(", ", unscoped)}");

        var undescribed = McpToolCatalog.All
            .Where(tool => string.IsNullOrWhiteSpace(tool.Description) || tool.Description.AsSpan().IndexOfAny('\r', '\n') >= 0)
            .Select(tool => tool.Name)
            .ToList();
        Assert.IsEmpty(undescribed, $"Tools without a one-line description: {string.Join(", ", undescribed)}");
    }

    [TestMethod]
    public void All_ResourceEntries_AreExactlyTheResourceMethods()
    {
        var resources = McpToolCatalog.All.Where(tool => tool.Kind == McpEntryKind.Resource).Select(tool => tool.Name).ToList();

        CollectionAssert.AreEquivalent(new[] { "list_resources", "read_resource" }, resources);
    }

    [TestMethod]
    public void IsAllowed_ReadAlone_GrantsExactlyTheInspectionTools()
    {
        var expected = BacklogNames()
            .Except(EditOnly).Except(DebugOnly).Except(ExecuteOnly).Except(ConfigureOnly).Except(DebugAndExecute).Except(ReadAndExecute)
            .ToList();

        var granted = Granted(McpScopes.Read);

        Assert.HasCount(96, granted);
        CollectionAssert.AreEquivalent(expected, granted);
        foreach (var name in (string[])["read_document", "search_workspace", "get_syntax_tree", "get_call_stack", "get_local_variables", "get_git_diff", "read_resource"])
        {
            Assert.Contains(name, granted);
        }

        foreach (var name in (string[])["apply_edits", "continue_execution", "run_project", "set_setting", "evaluate_expression", "get_watch_values", "read_terminal_output"])
        {
            Assert.DoesNotContain(name, granted);
        }
    }

    [TestMethod]
    public void IsAllowed_EditAlone_GrantsExactlyFileDocumentAndGitMutations()
    {
        var granted = Granted(McpScopes.Edit);

        Assert.HasCount(23, granted);
        CollectionAssert.AreEquivalent(EditOnly, granted);
    }

    [TestMethod]
    public void IsAllowed_DebugAlone_GrantsExactlySessionControlWithoutEvaluation()
    {
        var granted = Granted(McpScopes.Debug);

        Assert.HasCount(13, granted);
        CollectionAssert.AreEquivalent(DebugOnly, granted);
    }

    [TestMethod]
    public void IsAllowed_ExecuteAlone_GrantsExactlyBuildRunTestTerminalAndCommandTools()
    {
        var granted = Granted(McpScopes.Execute);

        Assert.HasCount(14, granted);
        CollectionAssert.AreEquivalent(ExecuteOnly, granted);
    }

    [TestMethod]
    public void IsAllowed_ConfigureAlone_GrantsExactlyRootSettingsAndProviderChanges()
    {
        var granted = Granted(McpScopes.Configure);

        Assert.HasCount(5, granted);
        CollectionAssert.AreEquivalent(ConfigureOnly, granted);
    }

    [TestMethod]
    public void IsAllowed_ToolNeedingTwoScopes_IsDeniedUntilBothAreGranted()
    {
        foreach (var name in DebugAndExecute)
        {
            Assert.IsFalse(McpToolCatalog.IsAllowed(name, McpScopes.All & ~McpScopes.Execute), $"{name} without Execute");
            Assert.IsFalse(McpToolCatalog.IsAllowed(name, McpScopes.All & ~McpScopes.Debug), $"{name} without Debug");
            Assert.IsTrue(McpToolCatalog.IsAllowed(name, McpScopes.Debug | McpScopes.Execute), $"{name} with Debug and Execute");
        }

        Assert.IsFalse(McpToolCatalog.IsAllowed("read_terminal_output", McpScopes.All & ~McpScopes.Execute));
        Assert.IsFalse(McpToolCatalog.IsAllowed("read_terminal_output", McpScopes.All & ~McpScopes.Read));
        Assert.IsTrue(McpToolCatalog.IsAllowed("read_terminal_output", McpScopes.Read | McpScopes.Execute));
    }

    [TestMethod]
    public void IsAllowed_ScopeCombinations_GrantTheSingleScopeSetsPlusToolsNeedingBoth()
    {
        Assert.IsEmpty(Granted(McpScopes.None));
        CollectionAssert.AreEquivalent(Granted(McpScopes.Read).Concat(EditOnly).ToList(), Granted(McpScopes.Read | McpScopes.Edit));
        CollectionAssert.AreEquivalent(DebugOnly.Concat(ExecuteOnly).Concat(DebugAndExecute).ToList(), Granted(McpScopes.Debug | McpScopes.Execute));
        CollectionAssert.AreEquivalent(
            Granted(McpScopes.Read).Concat(ExecuteOnly).Concat(ReadAndExecute).ToList(),
            Granted(McpScopes.Read | McpScopes.Execute));
        CollectionAssert.AreEquivalent(BacklogNames(), Granted(McpScopes.All));
    }

    [TestMethod]
    public void IsAllowed_LargerGrant_NeverRevokesWhatASmallerGrantAllows()
    {
        const int all = (int)McpScopes.All;
        var granted = Enumerable.Range(0, all + 1).Select(mask => Granted((McpScopes)mask)).ToList();

        for (var smaller = 0; smaller <= all; smaller++)
        {
            for (var larger = smaller; larger <= all; larger++)
            {
                if ((smaller & larger) != smaller)
                {
                    continue;
                }

                var revoked = granted[smaller].Except(granted[larger]).ToList();
                Assert.IsEmpty(revoked, $"{(McpScopes)larger} revokes tools allowed by {(McpScopes)smaller}: {string.Join(", ", revoked)}");
            }
        }
    }

    [TestMethod]
    [DataRow("no_such_tool")]
    [DataRow("")]
    [DataRow("READ_DOCUMENT")]
    [DataRow("read_document ")]
    [DataRow("resources/read")]
    public void IsAllowed_UnknownName_IsDeniedEvenWithEveryScope(string name)
    {
        Assert.IsFalse(McpToolCatalog.IsAllowed(name, McpScopes.All));
        Assert.IsNull(McpToolCatalog.Find(name));
    }

    [TestMethod]
    [DataRow("read_document", true, false, true, false)]
    [DataRow("rename_path", false, false, false, false)]
    [DataRow("delete_path", false, true, true, false)]
    [DataRow("apply_edits", false, true, false, false)]
    [DataRow("run_project", false, true, false, true)]
    [DataRow("evaluate_expression", false, true, false, true)]
    public void ToAnnotations_Tool_SendsAllFourHintsExplicitly(string name, bool readOnly, bool destructive, bool idempotent, bool openWorld)
    {
        var tool = McpToolCatalog.Find(name);
        Assert.IsNotNull(tool);

        var annotations = tool.ToAnnotations();

        Assert.AreEqual<bool?>(readOnly, annotations.ReadOnlyHint);
        Assert.AreEqual<bool?>(destructive, annotations.DestructiveHint);
        Assert.AreEqual<bool?>(idempotent, annotations.IdempotentHint);
        Assert.AreEqual<bool?>(openWorld, annotations.OpenWorldHint);
    }

    [TestMethod]
    public void Hints_AllEntries_NeverAdvertiseAMutatingOrRunningToolAsSafe()
    {
        const McpScopes mutating = McpScopes.Edit | McpScopes.Debug | McpScopes.Configure;
        const McpToolHints unsafeHints = McpToolHints.Destructive | McpToolHints.OpenWorld;

        var readOnlyButMutating = McpToolCatalog.All
            .Where(tool => tool.Hints.HasFlag(McpToolHints.ReadOnly) && ((tool.RequiredScopes & mutating) != 0 || (tool.Hints & unsafeHints) != 0))
            .Select(tool => tool.Name)
            .ToList();
        Assert.IsEmpty(readOnlyButMutating, $"Read-only hint on tools that change state: {string.Join(", ", readOnlyButMutating)}");

        var openWorldWithoutExecute = McpToolCatalog.All
            .Where(tool => tool.Hints.HasFlag(McpToolHints.OpenWorld) && !tool.RequiredScopes.HasFlag(McpScopes.Execute))
            .Select(tool => tool.Name)
            .ToList();
        Assert.IsEmpty(openWorldWithoutExecute, $"Tools that run code without requiring Execute: {string.Join(", ", openWorldWithoutExecute)}");
    }
}
