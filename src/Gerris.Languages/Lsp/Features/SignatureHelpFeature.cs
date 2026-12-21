using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>How signature help was triggered (LSP 3.17 <c>SignatureHelpTriggerKind</c>, the kinds this client sends).</summary>
internal enum SignatureTriggerKind
{
    /// <summary>The user invoked signature help explicitly.</summary>
    Invoked = 1,

    /// <summary>A trigger character was typed; the request carries that character.</summary>
    TriggerCharacter = 2,
}

/// <summary>
/// <c>textDocument/signatureHelp</c> (LSP 3.17 §3.15). Gated on <c>signatureHelpProvider</c>. The active signature and
/// parameter indexes are kept by <see cref="SignatureHelpResults"/>; a result for a moved document is discarded with
/// <see cref="ErrorCodes.StaleVersion"/>.
/// </summary>
internal static class SignatureHelpFeature
{
    /// <summary>
    /// Requests signature help at <paramref name="offset"/>. A <see cref="SignatureTriggerKind.TriggerCharacter"/>
    /// request requires <paramref name="triggerCharacter"/>; it fails with <see cref="ErrorCodes.InvalidArgument"/> when missing.
    /// </summary>
    public static async Task<OperationResult<SignatureHelpResult?>> RequestAsync(
        LspClient client,
        Document document,
        AbsolutePath path,
        int offset,
        SignatureTriggerKind kind,
        char? triggerCharacter,
        CancellationToken cancellationToken = default)
    {
        if (kind == SignatureTriggerKind.TriggerCharacter && triggerCharacter is null)
        {
            return OperationResult<SignatureHelpResult?>.Failure(
                ErrorCodes.InvalidArgument,
                "A trigger-character signature request needs the trigger character.",
                new Dictionary<string, string> { ["reason"] = "missing_trigger_character" });
        }

        var gate = LspFeatureRequests.Gate(client, "signatureHelpProvider");
        if (!gate.IsSuccess)
        {
            return gate.Error!;
        }

        var response = await LspFeatureRequests.SendAsync(
            client,
            gate.Value,
            "textDocument/signatureHelp",
            document,
            path,
            offset,
            writer => WriteContext(writer, kind, triggerCharacter),
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        var help = SignatureHelpResults.Normalize(response.Value.Result);
        return help.IsSuccess
            ? OperationResult<SignatureHelpResult?>.Success(help.Value)
            : help.Error!;
    }

    private static void WriteContext(Utf8JsonWriter writer, SignatureTriggerKind kind, char? triggerCharacter)
    {
        writer.WriteStartObject("context");
        writer.WriteNumber("triggerKind", (int)kind);
        if (kind == SignatureTriggerKind.TriggerCharacter)
        {
            writer.WriteString("triggerCharacter", triggerCharacter!.Value.ToString());
        }

        writer.WriteBoolean("isRetrigger", false);
        writer.WriteEndObject();
    }
}
