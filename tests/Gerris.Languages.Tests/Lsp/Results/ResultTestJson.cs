using System.Text.Json;
using Gerris.Core.Text;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>Shared helpers for result normalization tests: parse a spec-shaped JSON value and build a text snapshot.</summary>
internal static class ResultTestJson
{
    /// <summary>Parses JSON and returns a root element that stays valid after the document is disposed.</summary>
    public static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Builds a snapshot holding <paramref name="text"/>.</summary>
    public static TextSnapshot Snapshot(string text)
    {
        var buffer = new TextBuffer();
        buffer.Insert(0, text);
        return buffer.Snapshot;
    }
}
