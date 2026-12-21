using System.Text.Json.Serialization;

namespace Gerris.Mcp;

/// <summary>Arguments of <c>create_terminal</c>: the workspace and an optional directory inside it.</summary>
internal sealed class CreateTerminalArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Directory relative to the workspace root; null starts the shell in the root.</summary>
    public string? Cwd { get; init; }
}

/// <summary>Arguments of <c>list_terminals</c>: the workspace and an optional cursor.</summary>
internal sealed class ListTerminalsArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Cursor from a previous page of the same listing; null for the first page.</summary>
    public string? Cursor { get; init; }
}

/// <summary>Arguments that name one terminal this session started.</summary>
internal sealed class TerminalArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    /// <summary>Id returned by <c>create_terminal</c>.</summary>
    public required string TerminalId { get; init; }
}

/// <summary>Arguments of <c>write_terminal</c>: the terminal and the text to send, exactly as given.</summary>
internal sealed class WriteTerminalArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string TerminalId { get; init; }

    /// <summary>Sent as UTF-8 with no newline added; at most 64 KiB.</summary>
    public required string Text { get; init; }
}

/// <summary>Arguments of <c>read_terminal_output</c>: the terminal and the cursor of the previous page.</summary>
internal sealed class ReadTerminalOutputArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string TerminalId { get; init; }

    /// <summary>Cursor from a previous page; null reads from the oldest retained output.</summary>
    public string? Cursor { get; init; }
}

/// <summary>A terminal's state at the time of the call; the same shape for <c>list_terminals</c> and <c>get_terminal_status</c>.</summary>
/// <param name="TerminalId">Session-owned id.</param>
/// <param name="Title">The title the program set, else the shell's name.</param>
/// <param name="State">Running, Exited or Closed.</param>
/// <param name="ExitCode">The shell's exit code once it has exited; null while it runs.</param>
internal sealed record TerminalStatus(string TerminalId, string Title, string State, int? ExitCode, int Columns, int Rows);

/// <summary>
/// One page of terminal output. <paramref name="Text"/> joins the lines with line feeds; <paramref name="NextCursor"/>
/// continues the read. <paramref name="MissedLines"/> counts lines the scrollback cap dropped before this reader saw
/// them: the lost marker.
/// </summary>
internal sealed record TerminalOutput(string Text, string NextCursor, long MissedLines, bool Truncated, string State);

/// <summary>JSON contexts of the terminal rows (G-275); same options as the other tool contexts.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CreateTerminalArgs))]
[JsonSerializable(typeof(ListTerminalsArgs))]
[JsonSerializable(typeof(TerminalArgs))]
[JsonSerializable(typeof(WriteTerminalArgs))]
[JsonSerializable(typeof(ReadTerminalOutputArgs))]
[JsonSerializable(typeof(TerminalStatus))]
[JsonSerializable(typeof(McpPage<TerminalStatus>))]
[JsonSerializable(typeof(TerminalOutput))]
internal sealed partial class TerminalToolsJsonContext : JsonSerializerContext;
