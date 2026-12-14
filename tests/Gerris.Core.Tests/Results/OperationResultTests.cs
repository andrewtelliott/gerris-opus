using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Results;

namespace Gerris.Core.Tests.Results;

/// <summary>G-019: shared result/error format round-trips through JSON with stable codes and no stack traces.</summary>
[TestClass]
public sealed class OperationResultTests
{
    [TestMethod]
    public void Serialize_Success_RoundTripsValueThroughEnvelope()
    {
        var result = OperationResult.Success(new SampleDto("src/a.cs", 42, ["x", "ÿ😀"]));

        var json = OperationResultJson.Serialize(result, TestJson.Default.SampleDto);
        var back = OperationResultJson.Deserialize(json, TestJson.Default.SampleDto);

        Assert.IsTrue(back.IsSuccess);
        Assert.AreEqual("src/a.cs", back.Value.Path);
        Assert.AreEqual(42, back.Value.Version);
        CollectionAssert.AreEqual(new[] { "x", "ÿ😀" }, back.Value.Tags);
        StringAssert.StartsWith(json, """{"ok":true,"value":""");
    }

    [TestMethod]
    public void Serialize_Failure_RoundTripsCodeMessageAndDetails()
    {
        var result = OperationResult<SampleDto>.Failure(ErrorCodes.StaleVersion, "Document changed.",
            new Dictionary<string, string> { ["expected"] = "3", ["actual"] = "4" });

        var json = OperationResultJson.Serialize(result, TestJson.Default.SampleDto);
        var back = OperationResultJson.Deserialize(json, TestJson.Default.SampleDto);

        Assert.IsFalse(back.IsSuccess);
        Assert.AreEqual("stale_version", back.Error.Code);
        Assert.AreEqual("Document changed.", back.Error.Message);
        Assert.AreEqual("4", back.Error.Details!["actual"]);
        Assert.AreEqual("""{"ok":false,"error":{"code":"stale_version","message":"Document changed.","details":{"expected":"3","actual":"4"}}}""", json);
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
        catch (Exception ex)
        {
            thrown = ex;
        }

        var json = OperationResultJson.Serialize(OperationResult<SampleDto>.Failure(OperationError.FromException(thrown)), TestJson.Default.SampleDto);

        Assert.IsNotNull(thrown.StackTrace);
        Assert.DoesNotContain(" at ", json);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("more detail", json);
        StringAssert.Contains(json, "\"code\":\"internal\"");
        StringAssert.Contains(json, "IOException: Disk write failed");
    }

    [TestMethod]
    public void FromException_KnownExceptionTypes_MapToStableCodes()
    {
        Assert.AreEqual(ErrorCodes.Cancelled, OperationError.FromException(new OperationCanceledException()).Code);
        Assert.AreEqual(ErrorCodes.Timeout, OperationError.FromException(new TimeoutException()).Code);
        Assert.AreEqual(ErrorCodes.NotFound, OperationError.FromException(new FileNotFoundException("x")).Code);
        Assert.AreEqual(ErrorCodes.PermissionDenied, OperationError.FromException(new UnauthorizedAccessException()).Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, OperationError.FromException(new ArgumentOutOfRangeException("x")).Code);
    }

    [TestMethod]
    public void ErrorCodes_PublishedValues_NeverChange()
    {
        // Renaming a code breaks MCP clients and persisted transcripts; this list is the published contract.
        CollectionAssert.AreEqual(
            new[]
            {
                "invalid_argument", "not_found", "already_exists", "stale_version", "conflict", "invalid_state", "permission_denied",
                "outside_workspace", "unsupported", "provider_unavailable", "provider_failure", "limit_exceeded", "cancelled", "timeout", "internal",
            },
            ErrorCodes.All.ToArray());
    }

    [TestMethod]
    [DataRow("""{"value":1}""")]
    [DataRow("""{"ok":false}""")]
    [DataRow("""{"ok":false,"error":{"message":"no code"}}""")]
    [DataRow("""{"ok":true}""")]
    public void Deserialize_MalformedEnvelope_ThrowsJsonException(string json)
    {
        Assert.ThrowsExactly<JsonException>(() => OperationResultJson.Deserialize(json, TestJson.Default.SampleDto));
    }

    [TestMethod]
    public void Value_OnFailure_ThrowsWithError()
    {
        OperationResult<int> failure = new OperationError(ErrorCodes.NotFound, "missing");

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => failure.Value);
        StringAssert.Contains(error.Message, "not_found");
    }
}

public sealed record SampleDto(string Path, long Version, string[] Tags);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SampleDto))]
internal sealed partial class TestJson : JsonSerializerContext;
