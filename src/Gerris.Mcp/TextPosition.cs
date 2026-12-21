using System.Text.Json.Serialization;
using Gerris.Languages.Lsp;

namespace Gerris.Mcp;

/// <summary>
/// A position as MCP tools report it: a 1-based <see cref="Line"/> and a 1-based UTF-16 <see cref="Column"/>, and the
/// UTF-16 <see cref="Offset"/> from the start of the document. Those offsets are what the edit and read tools accept back.
/// When the column could not be converted, <see cref="Column"/> and <see cref="Offset"/> are omitted and
/// <see cref="CharacterUnknown"/> is set.
/// </summary>
internal sealed record TextPosition(
    int Line,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Column,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Offset,
    bool CharacterUnknown)
{
    /// <summary>The MCP form of an internal zero-based position.</summary>
    public static TextPosition From(SourcePosition position) =>
        position.CharacterUnknown
            ? new TextPosition(position.Line + 1, null, null, true)
            : new TextPosition(position.Line + 1, position.Character + 1, position.Offset, false);

    /// <summary>The UTF-16 length from <paramref name="start"/> to <paramref name="end"/>, or null when either offset is unknown.</summary>
    public static int? LengthOf(SourcePosition? start, SourcePosition? end) =>
        start is { Offset: { } from } && end is { Offset: { } to } ? to - from : null;
}
