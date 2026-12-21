using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Gerris.Mcp;

/// <summary>
/// Byte budget for list results that are not paged by a cursor (search, replace and transaction tools). It uses the
/// same bound <see cref="McpPaging"/> enforces, less room for the other fields of the response.
/// </summary>
internal static class ResponseBudget
{
    /// <summary>Bytes a list may take in one response, leaving room for the envelope fields.</summary>
    public const int ListBytes = McpPaging.MaxPageBytes - 4 * 1024;

    /// <summary>JSON size of one value, as the default encoder writes it (an upper bound for the relaxed encoder).</summary>
    public static int Bytes<T>(T value, JsonTypeInfo<T> type) => JsonSerializer.SerializeToUtf8Bytes(value, type).Length + 1;

    /// <summary>How many leading items fit in <paramref name="budget"/> bytes of JSON, counting a separator per item.</summary>
    public static int FitCount<T>(IReadOnlyList<T> items, JsonTypeInfo<T> type, int budget)
    {
        var used = 0;
        for (var i = 0; i < items.Count; i++)
        {
            used += Bytes(items[i], type);
            if (used > budget)
            {
                return i;
            }
        }

        return items.Count;
    }
}
