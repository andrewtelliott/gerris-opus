using System.Collections;
using System.Globalization;
using System.Text;
using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.Platform.Processes;
using Gerris.Platform.Terminals;
using Gerris.Tools.Terminals;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Terminal tool rows (G-275). A terminal runs the user's default shell in the workspace, never a command the caller
/// names. Create and input need a trusted workspace; each terminal is session-owned, so one session cannot see or
/// drive another's, and the user's own terminals stay invisible here. Closing a session ends its terminals.
/// </summary>
internal static class TerminalTools
{
    /// <summary>Largest text one <c>write_terminal</c> call sends; a bigger payload is refused, not split.</summary>
    internal const int MaxWriteBytes = 64 * 1024;

    /// <summary>
    /// Lines and bytes one <c>read_terminal_output</c> page returns. The byte budget is small so that JSON escaping
    /// (at most six bytes per byte) keeps a page under the 64 KiB response cap.
    /// </summary>
    internal const int OutputPageLines = 200;
    internal const int OutputPageBytes = 8 * 1024;

    private const string CreateSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cwd":{"type":"string","description":"Directory relative to the workspace root; omit for the root."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string ListSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "cursor":{"type":"string","description":"nextCursor of a previous page; omit for the first page."}
        },"required":["workspaceId"],"additionalProperties":false}
        """;

    private const string TerminalSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "terminalId":{"type":"string","description":"Id returned by create_terminal."}
        },"required":["workspaceId","terminalId"],"additionalProperties":false}
        """;

    private const string WriteSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "terminalId":{"type":"string","description":"Id returned by create_terminal."},
          "text":{"type":"string","description":"Text to send exactly as given, at most 64 KiB of UTF-8; no newline is added."}
        },"required":["workspaceId","terminalId","text"],"additionalProperties":false}
        """;

    private const string OutputSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "terminalId":{"type":"string","description":"Id returned by create_terminal."},
          "cursor":{"type":"string","description":"nextCursor from a previous read; omit for the oldest retained output."}
        },"required":["workspaceId","terminalId"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("create_terminal", CreateSchema, McpToolAdapters.Sync(CreateTerminal), TerminalToolsJsonContext.Default.TerminalStatus),
        new("list_terminals", ListSchema, McpToolAdapters.Sync(ListTerminals), TerminalToolsJsonContext.Default.McpPageTerminalStatus),
        new("write_terminal", WriteSchema, McpToolAdapters.Sync(WriteTerminal), McpJsonContext.Default.Unit),
        new("read_terminal_output", OutputSchema, McpToolAdapters.Sync(ReadOutput), TerminalToolsJsonContext.Default.TerminalOutput),
        new("interrupt_terminal", TerminalSchema, McpToolAdapters.Sync(Interrupt), McpJsonContext.Default.Unit),
        new("close_terminal", TerminalSchema, McpToolAdapters.Sync(Close), McpJsonContext.Default.Unit),
        new("get_terminal_status", TerminalSchema, McpToolAdapters.Sync(GetStatus), TerminalToolsJsonContext.Default.TerminalStatus),
    ];

    private static CallToolResult CreateTerminal(McpToolCall call) =>
        call.WithWorkspace(TerminalToolsJsonContext.Default.CreateTerminalArgs, (args, workspace) =>
        {
            if (!call.Session.Engine.IsTrusted(workspace.Root))
            {
                return Untrusted();
            }

            var directory = workspace.Root.Path.Value;
            if (args.Cwd is not null)
            {
                var resolved = workspace.Root.Resolve(args.Cwd);
                if (!resolved.IsSuccess)
                {
                    return McpResults.Failure(resolved.Error);
                }

                directory = resolved.Value.Absolute.Value;
            }

            var started = call.Session.Engine.Terminals.Create(
                new TerminalStartOptions(Shell: ScrubbedShell(), WorkingDirectory: directory, Title: "Agent"), select: false);
            if (!started.IsSuccess)
            {
                return McpResults.Failure(started.Error);
            }

            var owned = call.Session.OwnedTerminals.Add(call.Session, started.Value);
            if (!owned.IsSuccess)
            {
                // A shell no session can reach must not keep running.
                started.Value.Close();
                return McpResults.Failure(owned.Error);
            }

            return McpResults.Success(Describe(owned.Value, started.Value), TerminalToolsJsonContext.Default.TerminalStatus);
        });

    private static CallToolResult ListTerminals(McpToolCall call) =>
        call.WithWorkspace(TerminalToolsJsonContext.Default.ListTerminalsArgs, (args, _) =>
        {
            var items = call.Session.OwnedTerminals.List(call.Session)
                .Select(entry => Describe(entry.Id, entry.Value))
                .ToList();
            return McpResults.From(McpPaging.Items(items, "terminals", args.Cursor, TerminalToolsJsonContext.Default.TerminalStatus), TerminalToolsJsonContext.Default.McpPageTerminalStatus);
        });

    private static CallToolResult WriteTerminal(McpToolCall call) =>
        call.WithWorkspace(TerminalToolsJsonContext.Default.WriteTerminalArgs, (args, workspace) =>
        {
            if (!call.Session.Engine.IsTrusted(workspace.Root))
            {
                return Untrusted();
            }

            if (Encoding.UTF8.GetByteCount(args.Text) > MaxWriteBytes)
            {
                return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, $"Text is larger than {MaxWriteBytes} bytes; send it in parts."));
            }

            var terminal = Owned(call, args.TerminalId);
            return terminal.IsSuccess
                ? McpResults.From(terminal.Value.Write(args.Text))
                : McpResults.Failure(terminal.Error);
        });

    private static CallToolResult ReadOutput(McpToolCall call) =>
        call.WithWorkspace(TerminalToolsJsonContext.Default.ReadTerminalOutputArgs, (args, workspace) =>
        {
            var terminal = Owned(call, args.TerminalId);
            if (!terminal.IsSuccess)
            {
                return McpResults.Failure(terminal.Error);
            }

            if (!long.TryParse(args.Cursor ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var cursor))
            {
                return McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, "The cursor is not one returned by read_terminal_output."));
            }

            var page = terminal.Value.ReadOutput(cursor, OutputPageLines, OutputPageBytes);
            if (!page.IsSuccess)
            {
                return McpResults.Failure(page.Error);
            }

            var text = string.Join('\n', page.Value.Lines.Select(line => line.Text));
            return McpResults.Success(
                new TerminalOutput(text, page.Value.NextCursor.ToString(CultureInfo.InvariantCulture), page.Value.MissedLines, page.Value.Truncated, terminal.Value.State.ToString()),
                TerminalToolsJsonContext.Default.TerminalOutput);
        });

    private static CallToolResult Interrupt(McpToolCall call) =>
        call.WithWorkspace(TerminalToolsJsonContext.Default.TerminalArgs, (args, workspace) =>
        {
            if (!call.Session.Engine.IsTrusted(workspace.Root))
            {
                return Untrusted();
            }

            var terminal = Owned(call, args.TerminalId);
            return terminal.IsSuccess
                ? McpResults.From(terminal.Value.Interrupt())
                : McpResults.Failure(terminal.Error);
        });

    private static CallToolResult Close(McpToolCall call) =>
        call.WithWorkspace(TerminalToolsJsonContext.Default.TerminalArgs, (args, _) =>
            McpResults.From(call.Session.OwnedTerminals.Remove(call.Session, args.TerminalId)));

    private static CallToolResult GetStatus(McpToolCall call) =>
        call.WithWorkspace(TerminalToolsJsonContext.Default.TerminalArgs, (args, _) =>
        {
            var terminal = Owned(call, args.TerminalId);
            return terminal.IsSuccess
                ? McpResults.Success(Describe(args.TerminalId, terminal.Value), TerminalToolsJsonContext.Default.TerminalStatus)
                : McpResults.Failure(terminal.Error);
        });

    /// <summary>The terminal this session started under <paramref name="id"/>; unknown and foreign ids are <c>not_found</c>.</summary>
    private static OperationResult<TerminalSession> Owned(McpToolCall call, string id) =>
        call.Session.OwnedTerminals.Find(call.Session, id);

    private static TerminalStatus Describe(string id, TerminalSession session) =>
        new(id, session.Title, session.State.ToString(), session.ExitCode, session.Size.Columns, session.Size.Rows);

    /// <summary>
    /// The user's default shell with every secret-looking variable removed (a null override deletes the name), so a
    /// shell started by an agent does not inherit Gerris' tokens. Names match <see cref="SecretRedactor.IsSecretName"/>.
    /// </summary>
    private static ProcessSpec ScrubbedShell()
    {
        var environment = new Dictionary<string, string?>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && SecretRedactor.IsSecretName(name))
            {
                environment[name] = null;
            }
        }

        return PseudoTerminal.DefaultShell() with { Environment = environment };
    }

    private static CallToolResult Untrusted() =>
        McpResults.Failure(new OperationError(ErrorCodes.PermissionDenied, ExecutionTools.UntrustedHint));
}
