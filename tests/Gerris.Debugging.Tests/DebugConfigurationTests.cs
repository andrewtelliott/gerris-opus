using Gerris.Core.Results;

namespace Gerris.Debugging.Tests;

/// <summary>G-157: launch/attach configurations round-trip; invalid type and required fields are rejected.</summary>
[TestClass]
public sealed class DebugConfigurationTests
{
    private static readonly DebugAdapterCatalog Catalog = new(
    [
        new DebugAdapterDefinition(
            "fake",
            "Fake adapter",
            Launch:
            [
                new DebugArgument("program", DebugArgumentKind.String, Required: true),
                new DebugArgument("args", DebugArgumentKind.Array),
                new DebugArgument("env", DebugArgumentKind.Object),
                new DebugArgument("stopOnEntry", DebugArgumentKind.Boolean),
            ],
            Attach: [new DebugArgument("pid", DebugArgumentKind.Number, Required: true)]),
        new DebugAdapterDefinition("launch-only", "Launch only", Launch: [], Attach: null),
    ]);

    [TestMethod]
    public void Parse_ValidLaunch_RoundTripsThroughJson()
    {
        const string json = """
            {
              "name": "Run tests ✓",
              "type": "fake",
              "request": "launch",
              "program": "/work/app dir/app",
              "args": ["--flag", "a b", "\"quoted\""],
              "env": { "PATH_EXTRA": "/opt/x", "EMPTY": "" },
              "stopOnEntry": true,
              "noDebug": true,
              "adapterSpecific": { "nested": [1, 2.5, null, { "deep": false }] }
            }
            """;

        var parsed = DebugConfiguration.Parse(json, Catalog);
        Assert.IsTrue(parsed.IsSuccess, parsed.ToString());
        var configuration = parsed.Value;
        var reparsed = DebugConfiguration.Parse(configuration.ToJson(), Catalog);

        Assert.AreEqual("Run tests ✓", configuration.Name);
        Assert.AreEqual("fake", configuration.Type);
        Assert.AreEqual(DebugRequestKind.Launch, configuration.Request);
        Assert.AreEqual("launch", configuration.Command);
        Assert.IsTrue(configuration.NoDebug);
        // The DAP arguments are every property except the three that select the adapter, in configured order.
        Assert.AreEqual(
            """{"program":"/work/app dir/app","args":["--flag","a b","\"quoted\""],"env":{"PATH_EXTRA":"/opt/x","EMPTY":""},"stopOnEntry":true,"noDebug":true,"adapterSpecific":{"nested":[1,2.5,null,{"deep":false}]}}""",
            configuration.Arguments.GetRawText());
        Assert.IsTrue(reparsed.IsSuccess, reparsed.ToString());
        Assert.AreEqual(configuration, reparsed.Value);
        Assert.AreEqual(configuration.ToJson(), reparsed.Value.ToJson());
    }

    [TestMethod]
    public void Parse_ValidAttach_RoundTripsThroughJson()
    {
        var parsed = DebugConfiguration.Parse("""{"type":"fake","pid":4242,"request":"attach","name":"Attach","noDebug":"adapter-defined"}""", Catalog);
        Assert.IsTrue(parsed.IsSuccess, parsed.ToString());
        var configuration = parsed.Value;
        var reparsed = DebugConfiguration.Parse(configuration.ToJson(), Catalog);

        Assert.AreEqual(DebugRequestKind.Attach, configuration.Request);
        Assert.AreEqual("attach", configuration.Command);
        Assert.AreEqual(4242, configuration.Arguments.GetProperty("pid").GetInt32());
        // noDebug is a launch argument in DAP; on attach it is an adapter-defined property and passes through.
        Assert.IsFalse(configuration.NoDebug);
        Assert.AreEqual("""{"name":"Attach","type":"fake","request":"attach","pid":4242,"noDebug":"adapter-defined"}""", configuration.ToJson());
        Assert.IsTrue(reparsed.IsSuccess, reparsed.ToString());
        Assert.AreEqual(configuration, reparsed.Value);
    }

    [TestMethod]
    public void Equals_DifferentArguments_AreNotEqual()
    {
        var first = DebugConfiguration.Parse("""{"name":"A","type":"fake","request":"launch","program":"/a"}""", Catalog).Value;
        var second = DebugConfiguration.Parse("""{"name":"A","type":"fake","request":"launch","program":"/b"}""", Catalog).Value;

        Assert.AreNotEqual(first, second);
    }

    [TestMethod]
    [DataRow("""{"name":"A","type":"netcore","request":"launch","program":"/a"}""", "unknown_type")]
    [DataRow("""{"name":"A","type":"Fake","request":"launch","program":"/a"}""", "unknown_type")]
    [DataRow("""{"name":"A","type":42,"request":"launch","program":"/a"}""", "invalid_field")]
    [DataRow("""{"name":"A","type":"","request":"launch","program":"/a"}""", "invalid_field")]
    [DataRow("""{"name":"A","type":null,"request":"launch","program":"/a"}""", "invalid_field")]
    [DataRow("""{"name":"A","request":"launch","program":"/a"}""", "missing_field")]
    public void Parse_InvalidType_IsRejected(string json, string reason)
    {
        var result = DebugConfiguration.Parse(json, Catalog);

        AssertInvalid(result, reason, "type");
    }

    [TestMethod]
    [DataRow("""{"type":"fake","request":"launch","program":"/a"}""", "name", "missing_field")]
    [DataRow("""{"name":"  ","type":"fake","request":"launch","program":"/a"}""", "name", "invalid_field")]
    [DataRow("""{"name":"A","type":"fake","program":"/a"}""", "request", "missing_field")]
    [DataRow("""{"name":"A","type":"fake","request":"run","program":"/a"}""", "request", "invalid_field")]
    [DataRow("""{"name":"A","type":"fake","request":"Launch","program":"/a"}""", "request", "invalid_field")]
    [DataRow("""{"name":"A","type":"fake","request":"launch"}""", "program", "missing_field")]
    [DataRow("""{"name":"A","type":"fake","request":"attach","program":"/a"}""", "pid", "missing_field")]
    [DataRow("""{"name":"A","type":"fake","request":"launch","program":["/a"]}""", "program", "invalid_field")]
    [DataRow("""{"name":"A","type":"fake","request":"attach","pid":"4242"}""", "pid", "invalid_field")]
    [DataRow("""{"name":"A","type":"fake","request":"launch","program":"/a","args":"--flag"}""", "args", "invalid_field")]
    [DataRow("""{"name":"A","type":"fake","request":"launch","program":"/a","noDebug":"yes"}""", "noDebug", "invalid_field")]
    [DataRow("""{"name":"A","type":"fake","request":"launch","program":"/a","__restart":{"x":1}}""", "__restart", "reserved_field")]
    public void Parse_MissingOrInvalidFields_AreRejected(string json, string field, string reason)
    {
        var result = DebugConfiguration.Parse(json, Catalog);

        AssertInvalid(result, reason, field);
    }

    [TestMethod]
    [DataRow("""["not","an","object"]""", "not_object")]
    [DataRow("""{"name":"A","type":"fake",""", "invalid_json")]
    [DataRow("""{"name":"A","type":"fake","request":"launch","program":"/a","program":"/b"}""", "invalid_json")]
    public void Parse_MalformedDocument_IsRejected(string json, string reason)
    {
        var result = DebugConfiguration.Parse(json, Catalog);

        AssertInvalid(result, reason, "(root)");
    }

    [TestMethod]
    public void Parse_RequestTheAdapterDoesNotOffer_IsUnsupported()
    {
        var result = DebugConfiguration.Parse("""{"name":"A","type":"launch-only","request":"attach"}""", Catalog);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.Unsupported, result.Error.Code);
        Assert.AreEqual("request_not_supported", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public void Catalog_DuplicateType_IsRejected()
    {
        var definition = new DebugAdapterDefinition("fake", "Fake", Launch: [], Attach: null);

        Assert.ThrowsExactly<ArgumentException>(() => new DebugAdapterCatalog([definition, definition with { DisplayName = "Other" }]));
    }

    private static void AssertInvalid(OperationResult<DebugConfiguration> result, string reason, string field)
    {
        Assert.IsFalse(result.IsSuccess, "The configuration was accepted.");
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error.Code);
        Assert.AreEqual(reason, result.Error.Details!["reason"], result.Error.Message);
        Assert.AreEqual(field, result.Error.Details["field"], result.Error.Message);
    }
}
