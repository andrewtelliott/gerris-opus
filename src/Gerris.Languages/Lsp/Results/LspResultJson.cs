using System.Globalization;
using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp.Results;

/// <summary>
/// Bounds on externally supplied lists and text. An item past a bound is dropped and counted, never stored.
/// </summary>
internal static class LspLimits
{
    /// <summary>Completion items in one list.</summary>
    public const int CompletionItems = 5000;

    /// <summary>Additional text edits on one completion item. An item over the bound is dropped.</summary>
    public const int AdditionalTextEdits = 100;

    /// <summary>Commit characters on one completion item. An item over the bound is dropped.</summary>
    public const int CommitCharacters = 100;

    /// <summary>Tags on one completion item. An item over the bound is dropped.</summary>
    public const int CompletionTags = 16;

    /// <summary>Locations in one Locations result.</summary>
    public const int Locations = 10000;

    /// <summary>Diagnostics in one publishDiagnostics notification.</summary>
    public const int Diagnostics = 10000;

    /// <summary>Related information entries on one diagnostic.</summary>
    public const int RelatedInformation = 100;

    /// <summary>Document symbols across the whole hierarchy of one result.</summary>
    public const int SymbolNodes = 10000;

    /// <summary>Nesting depth of document symbols. Children below this depth are dropped.</summary>
    public const int SymbolDepth = 64;

    /// <summary>Hover marked-string entries, and signature help signatures per result.</summary>
    public const int MarkupSegments = 100;

    /// <summary>Signature help signatures per result.</summary>
    public const int Signatures = 100;

    /// <summary>Parameters per signature.</summary>
    public const int Parameters = 500;

    /// <summary>Rendered markup characters per hover or documentation value. Cut at a code point boundary.</summary>
    public const int MarkupChars = 32 * 1024;
}

/// <summary>Reads one JSON value. Returns false when the value has the wrong shape; never throws.</summary>
internal delegate bool ItemReader<T>(JsonElement element, out T item);

/// <summary>
/// Typed readers over <see cref="JsonElement"/> for LSP 3.17 results. A member that is absent or JSON null counts as
/// absent. A member that is present with the wrong shape makes its reader return false. Readers never throw.
/// </summary>
internal static class LspJson
{
    /// <summary>Returns the object member when present and not JSON null.</summary>
    public static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var member) ||
            member.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        value = member;
        return true;
    }

    /// <summary>
    /// Reads a JSON string. Returns false for other kinds and for strings that do not decode, such as an unpaired
    /// surrogate escape.
    /// </summary>
    public static bool TryString(JsonElement element, out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            value = element.GetString()!;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Reads a JSON number that fits in an <c>int</c>.</summary>
    public static bool TryInt(JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    /// <summary>Reads a non-negative JSON integer (LSP <c>uinteger</c>).</summary>
    public static bool TryUInt(JsonElement element, out int value) => TryInt(element, out value) && value >= 0;

    /// <summary>Reads a JSON boolean.</summary>
    public static bool TryBool(JsonElement element, out bool value)
    {
        value = element.ValueKind == JsonValueKind.True;
        return element.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    /// <summary>Reads a Position (LSP 3.17 <c>Position</c>): both line and character are unsigned integers.</summary>
    public static bool TryPosition(JsonElement element, out LspPosition position)
    {
        position = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !TryRequired(element, "line", TryUInt, out int line) ||
            !TryRequired(element, "character", TryUInt, out int character))
        {
            return false;
        }

        position = new LspPosition(line, character);
        return true;
    }

    /// <summary>Reads a Range (LSP 3.17 <c>Range</c>). An end before the start is malformed.</summary>
    public static bool TryRange(JsonElement element, out LspRange range)
    {
        range = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !TryRequired(element, "start", TryPosition, out LspPosition start) ||
            !TryRequired(element, "end", TryPosition, out LspPosition end))
        {
            return false;
        }

        if (end.Line < start.Line || (end.Line == start.Line && end.Character < start.Character))
        {
            return false;
        }

        range = new LspRange(start, end);
        return true;
    }

    /// <summary>Reads a required member. Returns false when it is absent or malformed.</summary>
    public static bool TryRequired<T>(JsonElement obj, string name, ItemReader<T> read, out T value)
    {
        value = default!;
        return TryGet(obj, name, out var member) && read(member, out value);
    }

    /// <summary>
    /// Reads an optional member. Returns true with no value when it is absent. Returns false when it is present but
    /// malformed.
    /// </summary>
    public static bool TryOptional<T>(JsonElement obj, string name, ItemReader<T> read, out T? value) where T : class
    {
        value = default;
        if (!TryReadMember(obj, name, read, out bool present, out T parsed))
        {
            return false;
        }

        if (present)
        {
            value = parsed;
        }

        return true;
    }

    /// <summary>Value-type overload of <see cref="TryOptional{T}"/>, for members such as <c>int?</c> or <c>LspRange?</c>.</summary>
    public static bool TryOptionalValue<T>(JsonElement obj, string name, ItemReader<T> read, out T? value) where T : struct
    {
        value = default;
        if (!TryReadMember(obj, name, read, out bool present, out T parsed))
        {
            return false;
        }

        if (present)
        {
            value = parsed;
        }

        return true;
    }

    private static bool TryReadMember<T>(JsonElement obj, string name, ItemReader<T> read, out bool present, out T parsed)
    {
        present = false;
        parsed = default!;
        if (!TryGet(obj, name, out var member))
        {
            return true;
        }

        if (!read(member, out parsed))
        {
            return false;
        }

        present = true;
        return true;
    }

    /// <summary>
    /// Reads a JSON array into a list of at most <paramref name="max"/> items. Malformed items, and items past the bound,
    /// are not stored and add to <paramref name="dropped"/>.
    /// </summary>
    public static List<T> ReadItems<T>(JsonElement array, ItemReader<T> read, int max, ref int dropped)
    {
        var items = new List<T>();
        foreach (var element in array.EnumerateArray())
        {
            if (items.Count == max)
            {
                dropped++;
                continue;
            }

            if (read(element, out var item))
            {
                items.Add(item);
            }
            else
            {
                dropped++;
            }
        }

        return items;
    }

    /// <summary>
    /// Reads a JSON array of at most <paramref name="max"/> items. Any element that does not read, or a count past the
    /// bound, makes the whole array fail, so a partial list is never returned.
    /// </summary>
    public static bool TryArray<T>(JsonElement array, ItemReader<T> read, int max, out List<T> items)
    {
        items = [];
        if (array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var element in array.EnumerateArray())
        {
            if (items.Count == max || !read(element, out var item))
            {
                items = [];
                return false;
            }

            items.Add(item);
        }

        return true;
    }

    /// <summary>The failure for a top-level result whose shape is not valid.</summary>
    public static OperationResult<T> Malformed<T>(string what) =>
        OperationResult<T>.Failure(ErrorCodes.ProviderFailure, string.Create(CultureInfo.InvariantCulture, $"{what} result is malformed."));
}
