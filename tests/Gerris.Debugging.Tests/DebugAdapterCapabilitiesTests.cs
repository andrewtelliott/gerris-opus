using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Debugging.Protocol;
using Gerris.Debugging.Tests.Spec;

namespace Gerris.Debugging.Tests;

/// <summary>G-157: the capability model mirrors the DAP <c>Capabilities</c> type.</summary>
[TestClass]
public sealed class DebugAdapterCapabilitiesTests
{
    private static readonly string[] ListProperties =
        ["exceptionBreakpointFilters", "completionTriggerCharacters", "additionalModuleColumns", "supportedChecksumAlgorithms", "breakpointModes"];

    [TestMethod]
    public void FlagNames_MatchTheSpecificationSchema()
    {
        var properties = DapSpec.Properties("Capabilities").EnumerateObject().ToList();
        var booleans = properties.Where(p => p.Value.GetProperty("type").GetString() == "boolean").Select(p => p.Name).ToList();
        var others = properties.Where(p => p.Value.GetProperty("type").GetString() != "boolean").Select(p => p.Name).ToList();

        CollectionAssert.AreEqual(booleans, DapCapability.All.ToList());
        CollectionAssert.AreEquivalent(ListProperties, others);
    }

    [TestMethod]
    public void Parse_RecordedLldbDapResponse_ReportsItsFlagsAndFilters()
    {
        var body = DapSpec.Load("lldb-dap-initialize-response.json").GetProperty("body");

        var result = DebugAdapterCapabilities.Parse(body);

        Assert.IsTrue(result.IsSuccess, result.ToString());
        var capabilities = result.Value;
        Assert.IsTrue(capabilities.Supports(DapCapability.SupportsSetVariable));
        Assert.IsTrue(capabilities.Supports(DapCapability.SupportsConfigurationDoneRequest));
        Assert.IsTrue(capabilities.Supports(DapCapability.SupportTerminateDebuggee));
        Assert.IsFalse(capabilities.Supports(DapCapability.SupportsStepBack));
        Assert.IsFalse(capabilities.Supports(DapCapability.SupportsSetExpression));
        Assert.HasCount(22, capabilities.Flags);
        // Vendor extensions that are not booleans ("$__lldb_version") are not capabilities.
        Assert.IsFalse(capabilities.Supports("$__lldb_version"));
        Assert.HasCount(6, capabilities.ExceptionBreakpointFilters);
        var first = capabilities.ExceptionBreakpointFilters[0];
        Assert.AreEqual("cpp_catch", first.Filter);
        Assert.AreEqual("C++ Catch", first.Label);
        Assert.AreEqual("C++ Catch", first.Description);
        Assert.IsTrue(first.SupportsCondition);
        Assert.IsNull(first.Default);
        CollectionAssert.AreEqual(new[] { ".", " ", "\t" }, capabilities.CompletionTriggerCharacters.ToList());
        Assert.IsEmpty(capabilities.BreakpointModes);
    }

    [TestMethod]
    public void Parse_AbsentBodyOrFalseFlag_MeansUnsupported()
    {
        var absent = DebugAdapterCapabilities.Parse(default);
        var explicitFalse = DebugAdapterCapabilities.Parse(Json("""{"supportsSetVariable":false,"supportsStepBack":true}"""));

        Assert.IsTrue(absent.IsSuccess);
        Assert.IsEmpty(absent.Value.Flags);
        Assert.IsFalse(explicitFalse.Value.Supports(DapCapability.SupportsSetVariable));
        Assert.IsTrue(explicitFalse.Value.Supports(DapCapability.SupportsStepBack));
    }

    [TestMethod]
    public void Parse_EveryListProperty_IsPreserved()
    {
        const string json = """
            {
              "exceptionBreakpointFilters": [{"filter":"uncaught","label":"Uncaught","default":true,"conditionDescription":"type name"}],
              "completionTriggerCharacters": [".", "["],
              "additionalModuleColumns": [{"attributeName":"arch","label":"Architecture","format":"{0}","type":"string","width":12}],
              "supportedChecksumAlgorithms": ["MD5", "SHA256"],
              "breakpointModes": [{"mode":"hardware","label":"Hardware","description":"Uses a debug register","appliesTo":["source","instruction"]}],
              "supportsFutureFeature": true
            }
            """;

        var capabilities = DebugAdapterCapabilities.Parse(Json(json)).Value;
        var reparsed = DebugAdapterCapabilities.Parse(Json(capabilities.ToJson())).Value;

        Assert.IsTrue(capabilities.ExceptionBreakpointFilters[0].Default);
        Assert.AreEqual("type name", capabilities.ExceptionBreakpointFilters[0].ConditionDescription);
        Assert.AreEqual(12, capabilities.AdditionalModuleColumns[0].Width);
        Assert.AreEqual("arch", capabilities.AdditionalModuleColumns[0].AttributeName);
        CollectionAssert.AreEqual(new[] { "MD5", "SHA256" }, capabilities.SupportedChecksumAlgorithms.ToList());
        CollectionAssert.AreEqual(new[] { "source", "instruction" }, capabilities.BreakpointModes[0].AppliesTo);
        // The flag set is open-ended: a boolean flag newer than this client is still reported.
        Assert.IsTrue(capabilities.Supports("supportsFutureFeature"));
        Assert.IsTrue(JsonElement.DeepEquals(Json(json), Json(capabilities.ToJson())), capabilities.ToJson());
        Assert.AreEqual(capabilities.ToJson(), reparsed.ToJson());
    }

    [TestMethod]
    public void Merge_CapabilitiesEvent_ChangesOnlyTheReportedProperties()
    {
        var initial = DebugAdapterCapabilities.Parse(Json(
            """{"supportsSetVariable":true,"supportsStepBack":true,"completionTriggerCharacters":["."],"supportedChecksumAlgorithms":["MD5"]}""")).Value;

        var merged = initial.Merge(Json("""{"supportsStepBack":false,"supportsRestartFrame":true,"completionTriggerCharacters":[">"]}"""));

        Assert.IsTrue(merged.IsSuccess, merged.ToString());
        Assert.IsTrue(merged.Value.Supports(DapCapability.SupportsSetVariable));
        Assert.IsFalse(merged.Value.Supports(DapCapability.SupportsStepBack));
        Assert.IsTrue(merged.Value.Supports(DapCapability.SupportsRestartFrame));
        CollectionAssert.AreEqual(new[] { ">" }, merged.Value.CompletionTriggerCharacters.ToList());
        CollectionAssert.AreEqual(new[] { "MD5" }, merged.Value.SupportedChecksumAlgorithms.ToList());
        // The original is immutable.
        Assert.IsTrue(initial.Supports(DapCapability.SupportsStepBack));
    }

    [TestMethod]
    [DataRow("""{"supportsSetVariable":"yes"}""", "supportsSetVariable")]
    [DataRow("""{"supportsStepBack":1}""", "supportsStepBack")]
    [DataRow("""["supportsSetVariable"]""", "(root)")]
    [DataRow("""{"exceptionBreakpointFilters":[{"filter":"uncaught"}]}""", null)]
    [DataRow("""{"exceptionBreakpointFilters":[{"filter":"uncaught","label":null}]}""", null)]
    [DataRow("""{"breakpointModes":[{"mode":"hardware","label":"Hardware"}]}""", null)]
    [DataRow("""{"completionTriggerCharacters":"."}""", null)]
    public void Parse_ViolatesTheSpecification_IsAStructuredFailure(string json, string? property)
    {
        var result = DebugAdapterCapabilities.Parse(Json(json));

        Assert.IsFalse(result.IsSuccess, "Malformed capabilities were accepted.");
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error.Code);
        Assert.AreEqual("malformed_capabilities", result.Error.Details!["reason"]);
        if (property is not null)
        {
            Assert.AreEqual(property, result.Error.Details["property"]);
        }
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
