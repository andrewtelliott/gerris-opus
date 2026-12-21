using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>How a completion request was triggered (LSP 3.17 <c>CompletionTriggerKind</c>).</summary>
internal enum CompletionTriggerKind
{
    /// <summary>The user invoked completion explicitly.</summary>
    Invoked = 1,

    /// <summary>A trigger character was typed; the request carries that character.</summary>
    TriggerCharacter = 2,

    /// <summary>
    /// The user kept typing into a list whose previous response had <c>isIncomplete</c> set. The caller sends this
    /// kind for the next request; the service does not loop on its own.
    /// </summary>
    TriggerForIncomplete = 3,
}

/// <summary>
/// A completion list for the version it was requested at. <see cref="Snapshot"/> and <see cref="CaretOffset"/> let the
/// list be applied against the same text it was computed for.
/// </summary>
internal sealed record CompletionOutcome(
    DocumentVersion Version,
    TextSnapshot Snapshot,
    int CaretOffset,
    PositionEncoding Encoding,
    CompletionResult Result);

/// <summary>
/// <c>textDocument/completion</c> and <c>completionItem/resolve</c> (LSP 3.17 §3.15). Requests are gated on
/// <c>completionProvider</c>; resolve additionally needs <c>resolveProvider</c>. A list with <c>IsIncomplete</c> is
/// returned as it is: the caller re-requests with <see cref="CompletionTriggerKind.TriggerForIncomplete"/>.
/// </summary>
internal static class CompletionFeature
{
    private const string Provider = "completionProvider";

    /// <summary>
    /// Requests the completions at <paramref name="offset"/>. A <see cref="CompletionTriggerKind.TriggerCharacter"/>
    /// request requires <paramref name="triggerCharacter"/>; other kinds ignore it. Fails with
    /// <see cref="ErrorCodes.InvalidArgument"/> when a trigger character is missing.
    /// </summary>
    public static async Task<OperationResult<CompletionOutcome>> RequestAsync(
        LspClient client,
        Document document,
        AbsolutePath path,
        int offset,
        CompletionTriggerKind kind,
        char? triggerCharacter,
        CancellationToken cancellationToken = default)
    {
        if (kind == CompletionTriggerKind.TriggerCharacter && triggerCharacter is null)
        {
            return OperationResult<CompletionOutcome>.Failure(
                ErrorCodes.InvalidArgument,
                "A trigger-character completion needs the trigger character.",
                new Dictionary<string, string> { ["reason"] = "missing_trigger_character" });
        }

        var gate = LspFeatureRequests.Gate(client, Provider);
        if (!gate.IsSuccess)
        {
            return gate.Error!;
        }

        var response = await LspFeatureRequests.SendAsync(
            client,
            gate.Value,
            "textDocument/completion",
            document,
            path,
            offset,
            writer => WriteContext(writer, kind, triggerCharacter),
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        var list = CompletionResults.Normalize(response.Value.Result);
        if (!list.IsSuccess)
        {
            return list.Error!;
        }

        return OperationResult<CompletionOutcome>.Success(new CompletionOutcome(
            response.Value.Version,
            response.Value.Snapshot,
            offset,
            gate.Value.PositionEncoding,
            list.Value));
    }

    /// <summary>
    /// Resolves a list item's details (<c>completionItem/resolve</c>), passing its raw form back unchanged. Fails with
    /// <see cref="ErrorCodes.Unsupported"/> (<c>reason=resolve_not_advertised</c>) unless the server sets
    /// <c>completionProvider.resolveProvider</c>.
    /// </summary>
    public static async Task<OperationResult<CompletionItemResult>> ResolveAsync(
        LspClient client,
        CompletionItemResult item,
        CancellationToken cancellationToken = default)
    {
        var gate = LspFeatureRequests.Gate(client, Provider);
        if (!gate.IsSuccess)
        {
            return gate.Error!;
        }

        var provider = gate.Value.Provider(Provider);
        bool resolvable = provider.ValueKind == JsonValueKind.Object &&
            provider.TryGetProperty("resolveProvider", out var flag) &&
            flag.ValueKind == JsonValueKind.True;
        if (!resolvable)
        {
            return OperationResult<CompletionItemResult>.Failure(
                ErrorCodes.Unsupported,
                "The language server does not resolve completion items.",
                new Dictionary<string, string> { ["reason"] = "resolve_not_advertised", ["provider"] = Provider });
        }

        var response = await client.RequestAsync("completionItem/resolve", item.Raw, null, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        return CompletionResults.NormalizeItem(response.Value);
    }

    private static void WriteContext(Utf8JsonWriter writer, CompletionTriggerKind kind, char? triggerCharacter)
    {
        writer.WriteStartObject("context");
        writer.WriteNumber("triggerKind", (int)kind);
        if (kind == CompletionTriggerKind.TriggerCharacter)
        {
            writer.WriteString("triggerCharacter", triggerCharacter!.Value.ToString());
        }

        writer.WriteEndObject();
    }
}
