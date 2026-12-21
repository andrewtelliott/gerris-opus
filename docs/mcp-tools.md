# MCP tool catalog

Generated from the tool registry and the catalog. Do not edit by hand; see `docs/mcp.md` for setup and profiles.

| Tool | Kind | Status | Scopes | Required arguments | Result fields | Hints | Backlog | Description |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `add_watch` | tool | available | Debug, Execute | workspaceId, expression | watchId, expression, result, type, variablesReference, stopGeneration, errorCode, errorMessage | Destructive, OpenWorld | G-269 | Add a watch expression that is evaluated whenever execution stops. |
| `apply_edits` | tool | available | Edit | workspaceId, path, expectedVersion, edits | path, version | Destructive | G-251 | Apply text edits to a document at an expected version. |
| `attach_debugger` | tool | available | Debug, Execute | workspaceId, configurationName | sessions | Destructive, OpenWorld | G-262 | Attach the debugger to a running process. |
| `begin_transaction` | tool | available | Edit | workspaceId, changes | transactionId, documents | - | G-277 | Begin a multi-document edit transaction. |
| `build_project` | tool | available | Execute | workspaceId, configurationId | operationId, configurationId | Destructive, OpenWorld | G-270 | Start a build and return its operation ID. |
| `cancel_build` | tool | available | Execute | workspaceId, operationId | - | Destructive, Idempotent | G-270 | Cancel a running build. |
| `cancel_operation` | tool | available | Read | operationId | id, kind, tool, state, exitCode, error, result | Destructive, Idempotent | G-278 | Cancel an asynchronous operation; the caller must be allowed to call the tool that started it. |
| `cancel_test_run` | tool | available | Execute | workspaceId, runId | - | Destructive, Idempotent | G-272 | Cancel a running test run. |
| `clean_project` | tool | available | Execute | workspaceId, configurationId | operationId, configurationId | Destructive, OpenWorld | G-270 | Start a clean of build outputs and return its operation ID. |
| `clear_breakpoints` | tool | available | Debug | workspaceId | removed | Destructive, Idempotent | G-265 | Remove all breakpoints, or all in one file. |
| `close_document` | tool | available | Read | workspaceId, path | path | Destructive, Idempotent | G-249 | Close an open document; closing one with unsaved changes also requires the edit scope. |
| `close_terminal` | tool | available | Execute | workspaceId, terminalId | - | Destructive, Idempotent | G-275 | Close a terminal and terminate its processes. |
| `close_workspace` | tool | available | Configure | workspaceId | - | Destructive, Idempotent | G-245 | Close the workspace and release its documents, watchers and providers. |
| `commit_changes` | tool | available | Edit | workspaceId, message | hash | - | G-274 | Create a commit from the staged changes. |
| `commit_transaction` | tool | available | Edit | transactionId | transactionId, documents | Destructive | G-277 | Apply a transaction's edits atomically; a version conflict rejects all of them. |
| `continue_execution` | tool | available | Debug | workspaceId | threadId, allThreadsContinued, stopSequence | - | G-263 | Resume a stopped thread or session. |
| `copy_path` | tool | available | Edit | workspaceId, source, destination | path, kind, length, lastWriteUtc, isLink, unreadable | - | G-248 | Copy a file or directory to another workspace location. |
| `create_branch` | tool | available | Edit | workspaceId, name | - | Idempotent | G-274 | Create a branch; an existing name is rejected. |
| `create_directory` | tool | available | Edit | workspaceId, path | path, kind, length, lastWriteUtc, isLink, unreadable | Idempotent | G-247 | Create a new directory; an existing path is rejected. |
| `create_file` | tool | available | Edit | workspaceId, path | path, kind, length, lastWriteUtc, isLink, unreadable | Idempotent | G-247 | Create a new file; an existing path is rejected. |
| `create_terminal` | tool | available | Execute | workspaceId | terminalId, title, state, exitCode, columns, rows | Destructive, OpenWorld | G-275 | Start a terminal running a shell. |
| `debug_test` | tool | available | Debug, Execute | workspaceId, profileId, testName | runId | Destructive, OpenWorld | G-272 | Run one test under the debugger. |
| `delete_path` | tool | available | Edit | workspaceId, path | - | Destructive, Idempotent | G-248 | Delete a file or directory. |
| `disable_breakpoint` | tool | available | Debug | workspaceId, path, line | path, line, enabled, condition, hitCondition, logMessage | Idempotent | G-265 | Disable a breakpoint without removing it. |
| `discover_tests` | tool | available | Execute | workspaceId | discoveryId, items, nextCursor | Destructive, OpenWorld | G-272 | Discover the tests of a project. |
| `enable_breakpoint` | tool | available | Debug | workspaceId, path, line | path, line, enabled, condition, hitCondition, logMessage | Idempotent | G-265 | Enable a breakpoint. |
| `evaluate_expression` | tool | available | Debug, Execute | workspaceId, expression | result, type, variablesReference, stopGeneration, namedVariables, indexedVariables | Destructive, OpenWorld | G-269 | Evaluate an expression in a stack frame; the expression can have side effects. |
| `execute_command` | tool | available | Execute | commandId | result | Destructive, OpenWorld | G-276 | Invoke a registered non-visual command; the command's own scope is also required. |
| `find_declaration` | tool | available | Read | workspaceId, path, offset | path, version, droppedItems, items, nextCursor | ReadOnly, Idempotent | G-259 | Locate the declaration of the symbol at a position. |
| `find_definition` | tool | available | Read | workspaceId, path, offset | path, version, droppedItems, items, nextCursor | ReadOnly, Idempotent | G-259 | Locate the definition of the symbol at a position. |
| `find_files` | tool | available | Read | workspaceId, text | files, truncated, filesScanned | ReadOnly, Idempotent | G-254 | Find workspace files by name pattern. |
| `find_implementation` | tool | available | Read | workspaceId, path, offset | path, version, droppedItems, items, nextCursor | ReadOnly, Idempotent | G-259 | Locate implementations of the symbol at a position. |
| `find_references` | tool | available | Read | workspaceId, path, offset | path, version, droppedItems, items, nextCursor | ReadOnly, Idempotent | G-259 | Locate references to the symbol at a position, paged. |
| `get_active_services` | tool | available | Read | - | services | ReadOnly, Idempotent | G-278 | List the active shared services and providers. |
| `get_breakpoint_status` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-265 | Report whether the debug adapter verified a breakpoint. |
| `get_build_diagnostics` | tool | available | Read | workspaceId, operationId | items, nextCursor | ReadOnly, Idempotent | G-270 | Return the diagnostics a build produced, paged. |
| `get_build_status` | tool | available | Read | workspaceId, operationId | operationId, configurationId, state, exitCode, error | ReadOnly, Idempotent | G-270 | Report a build's state and result. |
| `get_call_stack` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-266 | Return the call stack of a stopped thread, paged. |
| `get_capabilities` | tool | available | Read | - | profile, scopes, tools | ReadOnly, Idempotent | G-278 | Report which features and providers are available. |
| `get_changed_files` | tool | available | Read | workspaceId | files, nextCursor | ReadOnly, Idempotent | G-273 | List the changed files with their change kinds. |
| `get_child_nodes` | tool | available | Read | workspaceId, path, nodeId | path, version, nodes, offset, total, nextOffset | ReadOnly, Idempotent | G-256 | Return a syntax node's children, paged. |
| `get_command_info` | tool | available | Read | commandId | id, title, category, requiredScopes | ReadOnly, Idempotent | G-276 | Describe one registered command. |
| `get_comments` | tool | available | Read | workspaceId, path | path, version, items, truncated, nextCursor | ReadOnly, Idempotent | G-257 | List the comment ranges in a document. |
| `get_commit` | tool | available | Read | workspaceId, revision | hash, parents, authorName, authorEmail, authorDate, committerName, committerEmail, committerDate, subject, message, nextCursor | ReadOnly, Idempotent | G-273 | Return one commit's metadata. |
| `get_commit_diff` | tool | available | Read | workspaceId, revision | text, nextCursor | ReadOnly, Idempotent | G-273 | Return the diff a commit introduced, bounded. |
| `get_commit_history` | tool | available | Read | workspaceId | commits, hasMore | ReadOnly, Idempotent | G-273 | Return commit history, paged. |
| `get_completions` | tool | available | Read | workspaceId, path, offset | path, version, isIncomplete, replaceStart, items, nextCursor | ReadOnly, Idempotent | G-258 | Request completions at a position from the language server. |
| `get_current_branch` | tool | available | Read | workspaceId | branch, oid | ReadOnly, Idempotent | G-273 | Return the current branch or detached commit. |
| `get_debug_output` | tool | available | Read | workspaceId | entries, nextCursor, missedEntries, oldestRetained, latest, truncated | ReadOnly, Idempotent | G-264 | Read a debug session's captured output, paged. |
| `get_debug_status` | tool | available | Read | workspaceId, sessionId | id, name, type, request, state, active, stopGeneration, stopSequence | ReadOnly, Idempotent | G-261 | Report one debug session's state. |
| `get_debugger_capabilities` | tool | available | Read | workspaceId, sessionId | items, nextCursor | ReadOnly, Idempotent | G-261 | Report what a debug adapter or session supports. |
| `get_diagnostics` | tool | available | Read | workspaceId, path | path, version, items, nextCursor | ReadOnly, Idempotent | G-260 | Return current diagnostics for a document or the workspace, paged. |
| `get_document_diff` | tool | available | Read | workspaceId, path | path, version, changedLines, finalNewlineChanged, changes, nextCursor | ReadOnly, Idempotent | G-253 | Return the bounded diff between a document's saved and current text. |
| `get_document_info` | tool | available | Read | workspaceId, path | path, version, dirty, mode, encoding, lineEnding, language | ReadOnly, Idempotent | G-249 | Return one document's language, encoding, line endings, version and unsaved state. |
| `get_document_symbols` | tool | available | Read | workspaceId, path | path, version, droppedItems, items, nextCursor | ReadOnly, Idempotent | G-260 | List the symbols declared in a document. |
| `get_document_version` | tool | available | Read | workspaceId, path | path, version | ReadOnly, Idempotent | G-250 | Return a document's current version. |
| `get_editor_status` | tool | available | Read | - | host, workspaceOpen, workspaceTrusted, openDocuments, terminals, debugSessionActive, latestEvent | ReadOnly, Idempotent | G-278 | Report the editor's host, workspace and session state. |
| `get_enclosing_node` | tool | available | Read | workspaceId, path, offset | path, version, node | ReadOnly, Idempotent | G-256 | Return the smallest syntax node enclosing a position or range. |
| `get_events` | tool | available | Read | - | events, nextCursor, lost, oldestRetained, latest, timedOut | ReadOnly, Idempotent | G-278 | Return events after a sequence cursor, bounded. |
| `get_file_diff` | tool | available | Read | workspaceId, path | text, nextCursor | ReadOnly, Idempotent | G-273 | Return the diff of one file, bounded. |
| `get_file_info` | tool | available | Read | workspaceId, path | path, kind, length, lastWriteUtc, isLink, unreadable | ReadOnly, Idempotent | G-246 | Return metadata for one workspace path: kind, size and timestamps. |
| `get_git_diff` | tool | available | Read | workspaceId | text, nextCursor | ReadOnly, Idempotent | G-273 | Return the staged or unstaged diff of the working tree, bounded. |
| `get_git_status` | tool | available | Read | workspaceId | head, oid, upstream, ahead, behind, entries, nextCursor | ReadOnly, Idempotent | G-273 | Return the repository status: branch, staged, unstaged and untracked paths. |
| `get_global_variables` | tool | available | Read | workspaceId, threadId, frameId, stopGeneration | items, nextStart, nextCursor | ReadOnly, Idempotent | G-267 | List the global variables visible from a stack frame, paged. |
| `get_hover_information` | tool | available | Read | workspaceId, path, offset | path, version, isMarkdown, text, nextCursor | ReadOnly, Idempotent | G-258 | Request hover information at a position from the language server. |
| `get_language_configuration` | tool | available | Read | languageId | id, name, extensions, fileNames, grammar, hasLanguageServer, hasDebugAdapter | ReadOnly, Idempotent | G-276 | Return one language definition. |
| `get_language_provider_setup_guidance` | tool | available | Read | workspaceId, languageId | languageId, name, prerequisites | ReadOnly, Idempotent | G-279 | Report a language provider's prerequisites and how to set it up. |
| `get_language_server_status` | tool | available | Read | workspaceId, path | path, languageId, hasServer, trusted, isRunning, failureCode, failureMessage | ReadOnly, Idempotent | G-260 | Report each language server's state and capabilities. |
| `get_local_variables` | tool | available | Read | workspaceId, threadId, frameId, stopGeneration | items, nextStart, nextCursor | ReadOnly, Idempotent | G-267 | List the local variables of a stack frame, paged. |
| `get_memory_usage` | tool | available | Read | - | managedHeapBytes, workingSetBytes, gen0Collections, gen1Collections, gen2Collections | ReadOnly, Idempotent | G-278 | Report process memory metrics. |
| `get_operation_status` | tool | available | Read | operationId | id, kind, tool, state, exitCode, error, result | ReadOnly, Idempotent | G-278 | Report an asynchronous operation's state and result. |
| `get_parent_node` | tool | available | Read | workspaceId, path, nodeId | path, version, parent | ReadOnly, Idempotent | G-256 | Return a syntax node's parent. |
| `get_process_output` | tool | available | Read | workspaceId, processId | text, nextCursor | ReadOnly, Idempotent | G-271 | Read a started program's captured stdout and stderr, paged. |
| `get_process_status` | tool | available | Read | workspaceId, processId | operationId, configurationId, state, exitCode, error | ReadOnly, Idempotent | G-271 | Report a started program's state and exit code. |
| `get_scopes` | tool | available | Read | workspaceId, threadId, frameId, stopGeneration | items, nextCursor | ReadOnly, Idempotent | G-266 | Return the variable scopes of a stack frame. |
| `get_service_diagnostics` | tool | available | Read | - | items, nextCursor | ReadOnly, Idempotent | G-278 | Return bounded diagnostic logs of the shared services, with secrets redacted. |
| `get_setting` | tool | available | Read | name | name, value | ReadOnly, Idempotent | G-276 | Return one setting, with secrets omitted. |
| `get_settings` | tool | available | Read | - | items, nextCursor | ReadOnly, Idempotent | G-276 | Return the settings, with secrets omitted. |
| `get_signature_help` | tool | available | Read | workspaceId, path, offset | path, version, label, activeParameter | ReadOnly, Idempotent | G-258 | Request signature help at a position from the language server. |
| `get_stack_frame` | tool | available | Read | workspaceId, threadId, frameId, stopGeneration | threadId, frameId, stopGeneration, name, path, line, column, presentationHint | ReadOnly, Idempotent | G-266 | Return one stack frame. |
| `get_supported_languages` | tool | available | Read | - | languages, nextCursor | ReadOnly, Idempotent | G-257 | List known languages and whether a grammar is available for each. |
| `get_syntax_errors` | tool | available | Read | workspaceId, path | path, version, items, truncated, nextCursor | ReadOnly, Idempotent | G-257 | List the error and missing nodes in a document's syntax tree. |
| `get_syntax_node` | tool | available | Read | workspaceId, path, nodeId | path, version, node | ReadOnly, Idempotent | G-256 | Return one syntax node by ID. |
| `get_syntax_tokens` | tool | available | Read | workspaceId, path | path, version, items, nextCursor | ReadOnly, Idempotent | G-257 | Return highlighting tokens for a range of a document. |
| `get_syntax_tree` | tool | available | Read | workspaceId, path | path, version, root, children, total, nextOffset | ReadOnly, Idempotent | G-256 | Return a document's syntax tree, bounded, with its version. |
| `get_terminal_status` | tool | available | Read | workspaceId, terminalId | terminalId, title, state, exitCode, columns, rows | ReadOnly, Idempotent | G-275 | Report a terminal's state, size and exit code. |
| `get_test_output` | tool | available | Read | workspaceId, runId | text, nextCursor | ReadOnly, Idempotent | G-272 | Read the captured output of a test run, paged. |
| `get_test_results` | tool | available | Read | workspaceId, runId | items, nextCursor | ReadOnly, Idempotent | G-272 | Return structured results of a test run, paged. |
| `get_test_status` | tool | available | Read | workspaceId, runId | status, passed, failed, skipped, partial, error | ReadOnly, Idempotent | G-272 | Report a test run's state. |
| `get_transaction_status` | tool | available | Read | transactionId | transactionId, state, documents, openTransactions | ReadOnly, Idempotent | G-277 | Report a transaction's state. |
| `get_type_definition` | tool | available | Read | workspaceId, path, offset | path, version, droppedItems, items, nextCursor | ReadOnly, Idempotent | G-259 | Locate the type definition of the symbol at a position. |
| `get_unsaved_changes` | tool | available | Read | workspaceId | documents, nextCursor | ReadOnly, Idempotent | G-253 | Summarize the unsaved changes in open documents. |
| `get_variable_children` | tool | available | Read | workspaceId, variablesReference, stopGeneration | items, nextStart, nextCursor | ReadOnly, Idempotent | G-267 | List the children of a structured variable, paged. |
| `get_variable_value` | tool | available | Read | workspaceId, variablesReference, stopGeneration, name | text, nextCursor | ReadOnly, Idempotent | G-267 | Return one variable's value. |
| `get_watch_values` | tool | available | Debug, Execute | workspaceId | items, nextCursor | Destructive, OpenWorld | G-269 | Evaluate the watch expressions and return their values. |
| `get_workspace` | tool | available | Read | - | workspaceId, root | ReadOnly, Idempotent | G-245 | Describe the open workspace: root, exclusions and state. |
| `get_workspace_tree` | tool | available | Read | workspaceId | entries, nextCursor | ReadOnly, Idempotent | G-246 | List the workspace directory tree, paged, honoring exclusions. |
| `interrupt_terminal` | tool | available | Execute | workspaceId, terminalId | - | Destructive | G-275 | Send an interrupt to a terminal's foreground process. |
| `list_branches` | tool | available | Read | workspaceId | branches, nextCursor | ReadOnly, Idempotent | G-273 | List the local branches. |
| `list_breakpoints` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-265 | List breakpoints with their state. |
| `list_build_configurations` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-270 | List the available build configurations. |
| `list_commands` | tool | available | Read | - | items, nextCursor | ReadOnly, Idempotent | G-276 | List the registered non-visual commands. |
| `list_debug_configurations` | tool | available | Read | workspaceId | items, nextCursor, diagnosticCount | ReadOnly, Idempotent | G-261 | List the available debug configurations. |
| `list_debug_sessions` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-261 | List debug sessions. |
| `list_debug_threads` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-263 | List the threads of a debug session. |
| `list_files` | tool | available | Read | workspaceId | entries, nextCursor | ReadOnly, Idempotent | G-246 | List the entries of one workspace directory, paged. |
| `list_language_configurations` | tool | available | Read | - | items, nextCursor | ReadOnly, Idempotent | G-276 | List the language definitions. |
| `list_open_documents` | tool | available | Read | workspaceId | documents, nextCursor | ReadOnly, Idempotent | G-249 | List open documents with their versions and unsaved state. |
| `list_projects` | tool | available | Read | workspaceId | startupProject, truncated, projects | ReadOnly, Idempotent | G-280 | List the discovered projects and the startup project. |
| `list_resources` | resource | resource | Read | - | - | ReadOnly, Idempotent | G-281 | List the readable workspace and document resources and resource templates. |
| `list_run_configurations` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-280 | List the available run configurations. |
| `list_terminals` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-275 | List terminals. |
| `list_test_configurations` | tool | available | Read | workspaceId | items, nextCursor | ReadOnly, Idempotent | G-272 | List the available test configurations. |
| `move_path` | tool | available | Edit | workspaceId, source, destination | path, kind, length, lastWriteUtc, isLink, unreadable | - | G-248 | Move a file or directory to another workspace location. |
| `open_document` | tool | available | Read | workspaceId, path | path, version, dirty, mode, encoding, lineEnding | Idempotent | G-249 | Open a file as a live document shared with the editor. |
| `open_workspace` | tool | available | Configure | root | workspaceId, root | Idempotent | G-245 | Open a folder as the workspace root. |
| `pause_execution` | tool | available | Debug | workspaceId | threadId, stopSequence | Idempotent | G-263 | Pause a running thread or session. |
| `preview_replacement` | tool | available | Read | workspaceId, pattern, replacement | path, version, items, files, totalReplacements, truncated, nextCursor | ReadOnly, Idempotent | G-255 | Preview the changes a replacement would make without applying them. |
| `preview_transaction` | tool | available | Read | transactionId | transactionId, documents | ReadOnly, Idempotent | G-277 | Preview the changes a transaction would make. |
| `query_syntax_tree` | tool | available | Read | workspaceId, path, query | path, version, truncated, matchLimitExceeded, captures, nextCursor | ReadOnly, Idempotent | G-257 | Run a Tree-sitter query against a document and return its captures. |
| `read_document` | tool | available | Read | workspaceId, path | path, version, text, startLine, lineCount, totalLines, hasMore | ReadOnly, Idempotent | G-250 | Read a document's current text, including unsaved changes, paged. |
| `read_document_range` | tool | available | Read | workspaceId, path, offset, length | path, version, text, nextCursor | ReadOnly, Idempotent | G-250 | Read the text of one range of a document. |
| `read_resource` | resource | resource | Read | - | - | ReadOnly, Idempotent | G-281 | Read one workspace or document resource by URI. |
| `read_terminal_output` | tool | available | Read, Execute | workspaceId, terminalId | text, nextCursor, missedLines, truncated, state | ReadOnly, Idempotent | G-275 | Read a terminal's bounded scrollback, paged. |
| `redo_edit` | tool | available | Edit | workspaceId, path | path, version | Destructive | G-251 | Redo the last undone edit in a document's shared history. |
| `reload_document` | tool | available | Edit | workspaceId, path | path, version | Destructive, Idempotent | G-252 | Reload a document from disk, replacing its text. |
| `remove_breakpoint` | tool | available | Debug | workspaceId, path, line | path, line, enabled, condition, hitCondition, logMessage | Destructive, Idempotent | G-265 | Remove one breakpoint. |
| `remove_watch` | tool | available | Debug | workspaceId, watchId | watchId, expression, result, type, variablesReference, stopGeneration, errorCode, errorMessage | Destructive, Idempotent | G-269 | Remove a watch expression. |
| `rename_path` | tool | available | Edit | workspaceId, path, newName | path, kind, length, lastWriteUtc, isLink, unreadable | - | G-248 | Rename a file or directory in place. |
| `replace_document` | tool | available | Edit | workspaceId, path, expectedVersion, text | path, version | Destructive, Idempotent | G-251 | Replace a document's whole text. |
| `replace_in_document` | tool | available | Edit | workspaceId, path, expectedVersion, pattern, replacement | path, version | Destructive | G-255 | Replace search matches in one document. |
| `replace_in_workspace` | tool | available | Edit | workspaceId, pattern, replacement, expected | changed, totalReplacements | Destructive | G-255 | Replace search matches across workspace files from a preview. |
| `restart_debugging` | tool | available | Debug, Execute | workspaceId, sessionId | id, name, type, request, state, active, stopGeneration, stopSequence | Destructive, OpenWorld | G-262 | Restart a debug session. |
| `restart_language_provider` | tool | available | Configure | workspaceId, path | - | Destructive | G-279 | Restart a language provider, keeping open documents. |
| `rollback_transaction` | tool | available | Edit | transactionId | transactionId, state | Destructive, Idempotent | G-277 | Discard a transaction without changing any text. |
| `run_project` | tool | available | Execute | workspaceId, configurationId | operationId, configurationId | Destructive, OpenWorld | G-271 | Start a program from a run configuration. |
| `run_test` | tool | available | Execute | workspaceId, profileId, testName | runId | Destructive, OpenWorld | G-272 | Start a run of one test and return its operation ID. |
| `run_tests` | tool | available | Execute | workspaceId, profileId | runId | Destructive, OpenWorld | G-272 | Start a test run, optionally filtered, and return its operation ID. |
| `save_all_documents` | tool | available | Edit | workspaceId | saved, failedCount, failures | Destructive, Idempotent | G-252 | Save every document that has unsaved changes. |
| `save_document` | tool | available | Edit | workspaceId, path | path, version | Destructive, Idempotent | G-252 | Write a document's text to its file. |
| `search_document` | tool | available | Read | workspaceId, path, pattern | path, version, matches, nextCursor, truncated | ReadOnly, Idempotent | G-254 | Search one document's text with a literal or regex pattern. |
| `search_workspace` | tool | available | Read | workspaceId, pattern | files, nextCursor, filesScanned, skipped | ReadOnly, Idempotent | G-254 | Search workspace files with a literal or regex pattern, paged. |
| `search_workspace_symbols` | tool | available | Read | workspaceId, path, query | path, version, droppedItems, items, nextCursor | ReadOnly, Idempotent | G-260 | Search workspace symbols by name, paged. |
| `select_startup_project` | tool | available | Configure | workspaceId, path | - | Idempotent | G-280 | Select the startup project used by build, run and debug. |
| `set_breakpoint` | tool | available | Debug | workspaceId, path, line | path, line, enabled, condition, hitCondition, logMessage | Idempotent | G-265 | Set an unconditional breakpoint at a source location. |
| `set_breakpoint_condition` | tool | available | Debug, Execute | workspaceId, path, line | path, line, enabled, condition, hitCondition, logMessage | Destructive, OpenWorld | G-265 | Set or clear a breakpoint's condition, hit count or log message. |
| `set_exception_breakpoints` | tool | available | Debug | workspaceId, filters | filters | Idempotent | G-265 | Choose which exception filters stop execution. |
| `set_expression_value` | tool | available | Debug, Execute | workspaceId, expression, value | value, type, variablesReference, stopGeneration, namedVariables, indexedVariables | Destructive, OpenWorld | G-268 | Evaluate a value and assign it to an assignable expression in the debuggee. |
| `set_setting` | tool | available | Configure | name, value | - | Idempotent | G-276 | Change one setting. |
| `set_variable_value` | tool | available | Debug, Execute | workspaceId, variablesReference, stopGeneration, name, value | value, type, variablesReference, stopGeneration, namedVariables, indexedVariables | Destructive, OpenWorld | G-268 | Assign a new value to a variable in the debuggee. |
| `stage_files` | tool | available | Edit | workspaceId, paths | - | Idempotent | G-274 | Stage the selected paths. |
| `start_debugging` | tool | available | Debug, Execute | workspaceId, configurationName | sessions | Destructive, OpenWorld | G-262 | Launch a program under the debugger from a debug configuration. |
| `step_into` | tool | available | Debug | workspaceId | threadId, allThreadsContinued, stopSequence | - | G-263 | Step into the next call on a stopped thread. |
| `step_out` | tool | available | Debug | workspaceId | threadId, allThreadsContinued, stopSequence | - | G-263 | Step out of the current function on a stopped thread. |
| `step_over` | tool | available | Debug | workspaceId | threadId, allThreadsContinued, stopSequence | - | G-263 | Step over the next statement on a stopped thread. |
| `stop_debugging` | tool | available | Debug | workspaceId, sessionId | sessionId | Destructive, Idempotent | G-262 | End a debug session. |
| `stop_process` | tool | available | Execute | workspaceId, processId | - | Destructive, Idempotent | G-271 | Terminate a started program and its child processes. |
| `switch_branch` | tool | available | Edit | workspaceId, name | - | Destructive, Idempotent | G-274 | Switch the working tree to another branch; refused when changes would be lost. |
| `undo_edit` | tool | available | Edit | workspaceId, path | path, version | Destructive | G-251 | Undo the last edit in a document's shared history. |
| `unstage_files` | tool | available | Edit | workspaceId, paths | - | Destructive, Idempotent | G-274 | Unstage the selected paths. |
| `wait_for_debug_event` | tool | available | Read | workspaceId | events, nextCursor, lost, oldestRetained, latest, timedOut | ReadOnly, Idempotent | G-264 | Wait, up to a timeout, for the next debug event after a cursor. |
| `write_terminal` | tool | available | Execute | workspaceId, terminalId, text | - | Destructive, OpenWorld | G-275 | Send input to a terminal. |
