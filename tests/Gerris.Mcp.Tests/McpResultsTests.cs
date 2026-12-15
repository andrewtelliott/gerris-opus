using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-237: service outcomes map to MCP tool results with stable codes and one shape; no stack traces leak.</summary>
[TestClass]
public sealed class McpResultsTests
{
    [TestMethod]
    public void From_Success_StructuredContentAndTextBlockRoundTripPayload()
    {
        var payload = new McpSamplePayload("src/ÿ行.cs", 42, ["x", "<a & 'b'> 😀"]);

        var result = McpResults.From(OperationResult.Success(payload), McpResultsTestJson.Default.McpSamplePayload);

        Assert.IsNull(result.IsError);
        var text = TextOf(result);
        var fromStructured = StructuredOf(result).Deserialize(McpResultsTestJson.Default.McpSamplePayload)!;
        var fromText = JsonSerializer.Deserialize(text, McpResultsTestJson.Default.McpSamplePayload)!;
        foreach (var back in new[] { fromStructured, fromText })
        {
            Assert.AreEqual(payload.Path, back.Path);
            Assert.AreEqual(payload.Version, back.Version);
            CollectionAssert.AreEqual(payload.Tags, back.Tags);
        }

        Assert.AreEqual(text, StructuredOf(result).GetRawText(), "Text block and structured content must be the same serialization.");
        Assert.Contains("\"path\":\"src/ÿ行.cs\"", text, "Non-ASCII text must stay readable in the text block.");

        var wire = Wire(result);
        Assert.IsFalse(wire.TryGetProperty("isError", out _), "A successful result must not be flagged as an error.");
        Assert.AreEqual(payload.Path, wire.GetProperty("structuredContent").GetProperty("path").GetString());
        Assert.AreEqual("text", wire.GetProperty("content")[0].GetProperty("type").GetString());
    }

    [TestMethod]
    public void Success_NonObjectOrUnitValue_StructuredContentIsStillAJsonObject()
    {
        var list = McpResults.Success(new[] { "a", "b" }, McpResultsTestJson.Default.StringArray);
        var unit = McpResults.From(OperationResult.Success());

        Assert.AreEqual("""{"result":["a","b"]}""", StructuredOf(list).GetRawText());
        Assert.AreEqual("""{"result":["a","b"]}""", TextOf(list));
        Assert.AreEqual("{}", StructuredOf(unit).GetRawText());
        Assert.AreEqual("{}", TextOf(unit));
        Assert.IsNull(unit.IsError);
    }

    [TestMethod]
    public void Success_LargeNonAsciiPayload_IsSerializedOnceWithoutEscapeInflation()
    {
        var large = string.Concat(Enumerable.Repeat("行ÿ\"\n", 300_000));

        var result = McpResults.Success(new McpSamplePayload(large, 1, []), McpResultsTestJson.Default.McpSamplePayload);

        var text = TextOf(result);
        Assert.AreEqual(large, StructuredOf(result).GetProperty("path").GetString());
        Assert.AreEqual(text, StructuredOf(result).GetRawText());
        Assert.IsLessThan(large.Length * 2, text.Length, "Non-ASCII text must not be \\uXXXX-escaped in the text block.");
    }

    [TestMethod]
    public void From_StaleVersion_IsToolErrorWithPinnedCodeAndVersionDetails()
    {
        var failure = OperationResult<McpSamplePayload>.Failure(ErrorCodes.StaleVersion, "Document changed.",
            new Dictionary<string, string> { ["expected"] = "3", ["actual"] = "4" });

        var result = McpResults.From(failure, McpResultsTestJson.Default.McpSamplePayload);

        AssertToolError(result, "stale_version", "Document changed.", "expected=3|actual=4");
        Assert.AreEqual("""{"code":"stale_version","message":"Document changed.","details":{"expected":"3","actual":"4"}}""", StructuredOf(result).GetRawText());
        Assert.AreEqual("stale_version: Document changed.\nexpected: 3\nactual: 4", TextOf(result));
    }

    [TestMethod]
    public void MissingCapability_IsUnsupportedToolErrorNamingCapabilityAndProvider()
    {
        var withProvider = McpResults.Failure(McpResults.MissingCapability("debug.stepBack", "lldb-dap", "The debug adapter cannot step backwards."));
        OperationResult<Unit> noProvider = McpResults.MissingCapability("format.range", provider: null, "No formatter is configured for this language.");

        AssertToolError(withProvider, "unsupported", "The debug adapter cannot step backwards.", "capability=debug.stepBack|provider=lldb-dap");
        Assert.AreEqual("unsupported: The debug adapter cannot step backwards.\ncapability: debug.stepBack\nprovider: lldb-dap", TextOf(withProvider));
        AssertToolError(McpResults.From(noProvider), "unsupported", "No formatter is configured for this language.", "capability=format.range");
    }

    [TestMethod]
    public void Failure_PermissionDeniedWithNullOrEmptyDetails_KeepsShapeAndNonAsciiMessage()
    {
        const string message = "Zugriff auf »größe.txt« verweigert — 行";

        var nullDetails = McpResults.Failure(new OperationError(ErrorCodes.PermissionDenied, message));
        var emptyDetails = McpResults.Failure(new OperationError(ErrorCodes.PermissionDenied, message, new Dictionary<string, string>()));

        foreach (var result in new[] { nullDetails, emptyDetails })
        {
            AssertToolError(result, "permission_denied", message, "");
            Assert.AreEqual("{}", StructuredOf(result).GetProperty("details").GetRawText());
            Assert.AreEqual("permission_denied: " + message, TextOf(result));
        }
    }

    [TestMethod]
    public void Failure_ProviderFailure_IsToolErrorWithPinnedCodeAndReason()
    {
        var result = McpResults.Failure(new OperationError(ErrorCodes.ProviderFailure, "The debug adapter closed the connection.",
            new Dictionary<string, string> { ["reason"] = "end_of_stream" }));

        AssertToolError(result, "provider_failure", "The debug adapter closed the connection.", "reason=end_of_stream");
    }

    [TestMethod]
    public void FromException_NestedExceptionWithMultilineMessage_LeaksNoStackTraceOrInnerDetails()
    {
        Exception thrown;
        try
        {
            try
            {
                throw new InvalidOperationException("inner secret token=abc123");
            }
            catch (Exception inner)
            {
                throw new IOException("Disk write failed\n   at Some.Frame()\nmore detail", inner);
            }
        }
        catch (Exception exception)
        {
            thrown = exception;
        }

        var result = McpResults.FromException(thrown);

        Assert.IsNotNull(thrown.StackTrace);
        Assert.Contains(nameof(McpResultsTests), thrown.ToString());
        AssertToolError(result, "internal", "IOException: Disk write failed", "");
        var wire = JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(CallToolResult)));
        foreach (var leaked in new[] { " at ", nameof(McpResultsTests), "secret", "more detail", "InvalidOperationException" })
        {
            Assert.DoesNotContain(leaked, wire);
        }
    }

    [TestMethod]
    public void ProtocolErrors_AreInvalidParams_WhileRejectedArgumentValuesAreToolErrors()
    {
        var unknown = McpResults.UnknownTool("no_such_tool");
        var malformed = McpResults.MalformedCall("read_document", "arguments must be a JSON object.");
        var rejected = McpResults.From(OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, "line must be at least 1.",
            new Dictionary<string, string> { ["argument"] = "line" }));

        Assert.AreEqual(-32602, (int)unknown.ErrorCode);
        Assert.AreEqual("Unknown tool: 'no_such_tool'", unknown.Message);
        Assert.AreEqual(-32602, (int)malformed.ErrorCode);
        Assert.Contains("read_document", malformed.Message);
        Assert.Contains("arguments must be a JSON object.", malformed.Message);
        AssertToolError(rejected, "invalid_argument", "line must be at least 1.", "argument=line");
    }

    /// <summary>Checks the result as a client receives it: serialized by the SDK, then read back as plain JSON.</summary>
    private static void AssertToolError(CallToolResult result, string code, string message, string details)
    {
        var wire = Wire(result);
        Assert.IsTrue(wire.GetProperty("isError").GetBoolean());
        var error = wire.GetProperty("structuredContent");
        CollectionAssert.AreEqual(new[] { "code", "message", "details" }, error.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.AreEqual(code, error.GetProperty("code").GetString());
        Assert.AreEqual(message, error.GetProperty("message").GetString());
        Assert.AreEqual(details, string.Join('|', error.GetProperty("details").EnumerateObject().Select(p => $"{p.Name}={p.Value.GetString()}")));

        var content = wire.GetProperty("content");
        Assert.AreEqual(1, content.GetArrayLength());
        Assert.AreEqual("text", content[0].GetProperty("type").GetString());
        StringAssert.StartsWith(content[0].GetProperty("text").GetString(), $"{code}: {message}");
    }

    private static JsonElement Wire(CallToolResult result)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(CallToolResult))));
        return document.RootElement.Clone();
    }

    private static JsonElement StructuredOf(CallToolResult result) =>
        result.StructuredContent ?? throw new AssertFailedException("The result has no structured content.");

    private static string TextOf(CallToolResult result) => ((TextContentBlock)result.Content.Single()).Text;
}

internal sealed record McpSamplePayload(string Path, long Version, string[] Tags);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(McpSamplePayload))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class McpResultsTestJson : JsonSerializerContext;
