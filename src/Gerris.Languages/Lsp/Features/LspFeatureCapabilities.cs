using System.Text.Json;

namespace Gerris.Languages.Lsp.Features;

/// <summary>
/// The client's <c>textDocument</c> capabilities for the feature requests (LSP 3.17 §Client capabilities). The
/// initialize request must include them: <c>capabilities.textDocument</c> is the object this writes into.
/// The client converts snippets to plain text, accepts markdown or plain hover and signature documentation, and
/// accepts LocationLink results.
/// </summary>
internal static class LspFeatureCapabilities
{
    /// <summary>Writes the members of <c>capabilities.textDocument</c>. The caller opens and closes that object.</summary>
    public static void WriteTextDocument(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("completion");
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("contextSupport", true);
        writer.WriteStartObject("completionItem");
        writer.WriteBoolean("snippetSupport", true);
        writer.WriteBoolean("commitCharactersSupport", true);
        writer.WriteBoolean("deprecatedSupport", true);
        writer.WriteBoolean("insertReplaceSupport", true);
        writer.WriteStartObject("resolveSupport");
        WriteStrings(writer, "properties", "documentation", "detail", "additionalTextEdits");
        writer.WriteEndObject();
        writer.WriteStartObject("tagSupport");
        writer.WriteStartArray("valueSet");
        writer.WriteNumberValue(1);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WriteStartObject("hover");
        writer.WriteBoolean("dynamicRegistration", false);
        WriteStrings(writer, "contentFormat", "markdown", "plaintext");
        writer.WriteEndObject();

        writer.WriteStartObject("signatureHelp");
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("contextSupport", true);
        writer.WriteStartObject("signatureInformation");
        WriteStrings(writer, "documentationFormat", "markdown", "plaintext");
        writer.WriteStartObject("parameterInformation");
        writer.WriteBoolean("labelOffsetSupport", true);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();

        WriteLinkable(writer, "definition");
        WriteLinkable(writer, "declaration");
        WriteLinkable(writer, "implementation");
        WriteLinkable(writer, "typeDefinition");

        writer.WriteStartObject("references");
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();
    }

    private static void WriteLinkable(Utf8JsonWriter writer, string name)
    {
        writer.WriteStartObject(name);
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("linkSupport", true);
        writer.WriteEndObject();
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, params string[] values)
    {
        writer.WriteStartArray(name);
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }
}
