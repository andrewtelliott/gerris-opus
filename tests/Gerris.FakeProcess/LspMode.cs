using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Gerris.FakeProcess;

/// <summary>
/// The <c>lsp:&lt;label&gt;</c> operation: a minimal language server on stdin/stdout with Content-Length framing. It
/// answers <c>initialize</c> with a completion provider, <c>textDocument/completion</c> with one item labelled
/// <c>label</c>, every other request with a null result, and ends on the <c>exit</c> notification. Notifications
/// other than <c>exit</c> are ignored.
/// </summary>
/// <remarks>
/// The <c>lsp-record:&lt;logPath&gt;</c> operation is the same server that also asks for save notifications with text,
/// registers a watcher for <c>**&#47;*.demo</c> once <c>initialized</c> arrives, and appends each notification it receives to
/// <c>logPath</c> as <c>method TAB params</c>, one per line.
/// </remarks>
internal static class LspMode
{
    private const string RecordingCapabilities =
        """{"capabilities":{"textDocumentSync":{"openClose":true,"change":1,"save":{"includeText":true}},"completionProvider":{},"hoverProvider":true,"signatureHelpProvider":{},"definitionProvider":true,"referencesProvider":true}}""";

    private const string WatcherRegistration =
        """{"jsonrpc":"2.0","id":1000,"method":"client/registerCapability","params":{"registrations":[{"id":"demo-watch","method":"workspace/didChangeWatchedFiles","registerOptions":{"watchers":[{"globPattern":"**/*.demo"}]}}]}}""";

    public static void Run(Stream input, Stream output, string label, string? logPath = null)
    {
        var encodedLabel = JsonEncodedText.Encode(label).ToString();
        var text = string.Empty;
        var uri = string.Empty;
        while (ReadFrame(input) is { } payload)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var method = root.TryGetProperty("method", out var methodElement) ? methodElement.GetString() : null;
            if (method is null)
            {
                continue;
            }

            if (!root.TryGetProperty("id", out var id))
            {
                if (method == "exit")
                {
                    return;
                }

                if (logPath is not null)
                {
                    File.AppendAllText(logPath, $"{method}\t{(root.TryGetProperty("params", out var parameters) ? parameters.GetRawText() : "null")}\n");
                    if (method == "initialized")
                    {
                        WriteFrame(output, WatcherRegistration);
                    }
                }

                // Full-sync documents: the text is the whole document, so the last copy seen is the current one.
                if (method is "textDocument/didOpen" or "textDocument/didChange")
                {
                    var parameters = root.GetProperty("params");
                    text = ReadDocumentText(parameters, method);
                    if (method == "textDocument/didOpen")
                    {
                        uri = parameters.GetProperty("textDocument").GetProperty("uri").GetString() ?? string.Empty;
                    }
                }

                continue;
            }

            var result = method switch
            {
                "initialize" => logPath is null
                    ? """{"capabilities":{"textDocumentSync":1,"completionProvider":{},"hoverProvider":true,"signatureHelpProvider":{},"definitionProvider":true,"referencesProvider":true}}"""
                    : RecordingCapabilities,
                "textDocument/completion" => $"{{\"isIncomplete\":false,\"items\":[{{\"label\":\"{encodedLabel}\"}}]}}",
                "textDocument/hover" => $"{{\"contents\":{{\"kind\":\"plaintext\",\"value\":{JsonSerializer.Serialize(text)}}}}}",
                "textDocument/signatureHelp" => $"{{\"signatures\":[{{\"label\":{JsonSerializer.Serialize(text)}}}],\"activeSignature\":0}}",
                "textDocument/definition" or "textDocument/references" => $"[{{\"uri\":{JsonSerializer.Serialize(TargetUri(text, uri))},\"range\":{{\"start\":{{\"line\":0,\"character\":0}},\"end\":{{\"line\":0,\"character\":3}}}}}}]",
                _ => "null",
            };
            WriteFrame(output, $"{{\"jsonrpc\":\"2.0\",\"id\":{id.GetRawText()},\"result\":{result}}}");
        }
    }

    // The location answered by definition/references: the document itself, or a file outside any workspace when the
    // text starts with "outside-target" (so a test can ask for an external target by editing the document).
    private static string TargetUri(string text, string documentUri) =>
        text.StartsWith("outside-target", StringComparison.Ordinal) ? "file:///outside/elsewhere.demo" : documentUri;

    private static string ReadDocumentText(JsonElement parameters, string? method) =>
        method == "textDocument/didOpen"
            ? parameters.GetProperty("textDocument").GetProperty("text").GetString() ?? string.Empty
            : parameters.GetProperty("contentChanges").EnumerateArray().Last().GetProperty("text").GetString() ?? string.Empty;

    /// <summary>Next frame payload, or null at a clean end of stream between frames.</summary>
    private static string? ReadFrame(Stream input)
    {
        var header = new List<byte>(64);
        while (true)
        {
            var next = input.ReadByte();
            if (next < 0)
            {
                return header.Count == 0 ? null : throw new EndOfStreamException("The stream ended inside a frame header.");
            }

            header.Add((byte)next);
            if (header.Count >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n')
            {
                break;
            }
        }

        var text = Encoding.ASCII.GetString([.. header]);
        var length = text.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(line => int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture))
            .First();
        var body = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = input.Read(body, read, length - read);
            if (count == 0)
            {
                throw new EndOfStreamException("The stream ended inside a frame body.");
            }

            read += count;
        }

        return Encoding.UTF8.GetString(body);
    }

    private static void WriteFrame(Stream output, string payload)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        output.Write(header);
        output.Write(body);
        output.Flush();
    }
}
