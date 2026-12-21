using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gerris.Core.Results;

namespace Gerris.Mcp;

/// <summary>One page of items; <see cref="NextCursor"/> is null on the last page.</summary>
public sealed record McpPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>One slice of text; <see cref="NextCursor"/> is null on the last slice.</summary>
public sealed record McpTextPage(string Text, string? NextCursor);

/// <summary>
/// Bounded paging for tool responses. A page's serialized UTF-8 size, as <see cref="McpResults.Success{T}"/> writes it,
/// stays within <see cref="MaxPageBytes"/>; larger results continue through the <c>nextCursor</c> of the page.
/// </summary>
/// <remarks>
/// <para>
/// Cursors are opaque: <c>base64("v1" NUL kind NUL fingerprint NUL offset)</c>, where the fingerprint is a hash of the
/// caller's <c>version</c> (a document version, a listing generation, …). A cursor that does not parse, or names
/// another kind of page or an offset past the end, is <c>invalid_argument</c>. A cursor issued for another version is
/// <c>stale_version</c>: the content changed, so the caller restarts without a cursor.
/// </para>
/// <para>
/// Items are serialized one at a time into a buffer, and serialization stops at the first item that does not fit, so
/// the cost of a page is bounded by its size, not by the size of the source. Text is cut at code point boundaries; a
/// surrogate pair is never split. The cut is measured as JSON-escaped bytes, the way the text block is written.
/// </para>
/// </remarks>
public static class McpPaging
{
    /// <summary>Upper bound on the serialized UTF-8 bytes of one page response.</summary>
    public const int MaxPageBytes = 64 * 1024;

    /// <summary>Bytes of a page response that are not its payload: property names, separators and the cursor.</summary>
    private const int EnvelopeBytes = 256;

    /// <summary>The payload budget of one page: its items or its text, JSON-escaped.</summary>
    private const int PayloadBytes = MaxPageBytes - EnvelopeBytes;

    /// <summary>Longest cursor accepted; cursors this package issues are far shorter.</summary>
    private const int MaxCursorLength = 256;

    private const string ItemsKind = "items";
    private const string TextKind = "text";

    // Same encoder as McpResults: a page is measured in the bytes the text block carries.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    /// <summary>
    /// The page of <paramref name="items"/> that starts at <paramref name="cursor"/> (null: the first page). Items are
    /// added while their serialized size fits the payload budget; <paramref name="items"/> is indexed only for the
    /// items of the page and the first item after it.
    /// </summary>
    /// <param name="version">Identifies the content <paramref name="items"/> comes from; a cursor from another version is stale.</param>
    /// <returns><c>limit_exceeded</c> when the first item alone does not fit, since no page could ever contain it.</returns>
    public static OperationResult<McpPage<T>> Items<T>(IReadOnlyList<T> items, string version, string? cursor, JsonTypeInfo<T> itemType)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(itemType);
        var start = DecodeCursor(cursor, ItemsKind, version, items.Count);
        if (!start.IsSuccess)
        {
            return OperationResult<McpPage<T>>.Failure(start.Error!);
        }

        var offset = start.Value;
        var page = new List<T>();
        var buffer = new ArrayBufferWriter<byte>();
        var used = 0;
        for (var index = offset; index < items.Count; index++)
        {
            var item = items[index];
            buffer.Clear();
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                JsonSerializer.Serialize(writer, item, itemType);
            }

            var separator = page.Count > 0 ? 1 : 0;
            if (used + separator + buffer.WrittenCount > PayloadBytes)
            {
                break;
            }

            used += separator + buffer.WrittenCount;
            page.Add(item);
        }

        if (page.Count == 0 && offset < items.Count)
        {
            return OperationResult<McpPage<T>>.Failure(ErrorCodes.LimitExceeded, $"Item {offset} serializes to more than {PayloadBytes} bytes and cannot be paged.");
        }

        var next = offset + page.Count < items.Count ? EncodeCursor(ItemsKind, version, offset + page.Count) : null;
        return OperationResult.Success(new McpPage<T>(page, next));
    }

    /// <summary>
    /// The slice of <paramref name="text"/> that starts at <paramref name="cursor"/> (null: the start), as much as fits
    /// the payload budget once JSON-escaped. A slice always ends on a code point boundary. Each unpaired surrogate is
    /// returned as U+FFFD, one character for one, so cursor offsets still index the original text.
    /// </summary>
    /// <param name="version">Identifies the content <paramref name="text"/> comes from; a cursor from another version is stale.</param>
    public static OperationResult<McpTextPage> Text(string text, string version, string? cursor)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(version);
        var start = DecodeCursor(cursor, TextKind, version, text.Length);
        if (!start.IsSuccess)
        {
            return OperationResult<McpTextPage>.Failure(start.Error!);
        }

        var offset = start.Value;
        if (offset > 0 && offset < text.Length && char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1]))
        {
            return OperationResult<McpTextPage>.Failure(ErrorCodes.InvalidArgument, MalformedCursor);
        }

        // A page takes at most PayloadBytes + 1 characters; the extra one keeps every cut inside the window.
        var window = Sanitized(text.AsSpan(offset, Math.Min(text.Length - offset, PayloadBytes + 2)));
        var take = FitPrefix(window, PayloadBytes);
        var next = offset + take < text.Length ? EncodeCursor(TextKind, version, offset + take) : null;
        return OperationResult.Success(new McpTextPage(window[..take], next));
    }

    /// <summary>
    /// The largest prefix length whose JSON-escaped size fits <paramref name="budget"/>, aligned to a code point
    /// boundary. The size of a prefix only grows with its length, so bisection finds the largest fitting length.
    /// Each measured prefix is at most <c>budget + 1</c> characters long, since a character encodes to at least one byte.
    /// </summary>
    private static int FitPrefix(ReadOnlySpan<char> rest, int budget)
    {
        var low = 0;
        var high = Math.Min(rest.Length, budget + 1) + 1;
        while (high - low > 1)
        {
            var middle = low + ((high - low) / 2);
            if (JsonEscapedBytes(rest[..Aligned(rest, middle)]) <= budget)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return Aligned(rest, low);
    }

    /// <summary>Moves a cut that would separate a surrogate pair back in front of its high surrogate.</summary>
    private static int Aligned(ReadOnlySpan<char> rest, int length) =>
        length > 0 && length < rest.Length && char.IsHighSurrogate(rest[length - 1]) ? length - 1 : length;

    /// <summary>Copies <paramref name="value"/> with each unpaired surrogate replaced by U+FFFD, so it can be encoded as UTF-8.</summary>
    private static string Sanitized(ReadOnlySpan<char> value)
    {
        var chars = value.ToArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsHighSurrogate(chars[i]) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(chars[i]))
            {
                chars[i] = '\uFFFD';
            }
        }

        return new string(chars);
    }

    private static int JsonEscapedBytes(ReadOnlySpan<char> value) => JsonEncodedText.Encode(value, Encoder).EncodedUtf8Bytes.Length;

    private const string MalformedCursor = "The cursor is malformed; restart without a cursor.";

    private static OperationResult<int> DecodeCursor(string? cursor, string kind, string version, int limit)
    {
        if (cursor is null)
        {
            return OperationResult.Success(0);
        }

        var fields = DecodeFields(cursor);
        if (fields is not { Length: 4 }
            || fields[0] != "v1"
            || fields[1] != kind
            || !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            || offset > limit)
        {
            return OperationResult<int>.Failure(ErrorCodes.InvalidArgument, MalformedCursor);
        }

        return fields[2] == Fingerprint(version)
            ? OperationResult.Success(offset)
            : OperationResult<int>.Failure(ErrorCodes.StaleVersion, "The cursor has expired: the content changed since it was issued; restart without a cursor.");
    }

    private static string[]? DecodeFields(string cursor)
    {
        if (cursor.Length > MaxCursorLength)
        {
            return null;
        }

        try
        {
            // NUL separates fields: it cannot occur in the kind, a hex fingerprint or a number.
            return Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('\0');
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string EncodeCursor(string kind, string version, int offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join('\0', "v1", kind, Fingerprint(version), offset.ToString(CultureInfo.InvariantCulture))));

    private static string Fingerprint(string version) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version)).AsSpan(0, 16));
}
