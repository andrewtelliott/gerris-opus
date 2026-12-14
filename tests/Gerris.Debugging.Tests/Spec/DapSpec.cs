using System.Text.Json;
using Gerris.TestKit;

namespace Gerris.Debugging.Tests.Spec;

/// <summary>
/// The captured contract the product code mirrors (spec-fidelity):
/// <list type="bullet">
/// <item><c>debugAdapterProtocol.json</c>: the machine-readable schema of Debug Adapter Protocol 1.71 from
/// https://microsoft.github.io/debug-adapter-protocol/debugAdapterProtocol.json, captured 2026-12-14, unmodified
/// (SHA-256 ff8ae4c6cfd588a050e9346c35fd104748a27ef4518d1c3268529ca6f8ff5818; © Microsoft, MIT / CC BY 4.0).</item>
/// <item><c>lldb-dap-initialize-response.json</c>: the initialize response recorded from Xcode 27.2's lldb-dap
/// (LLVM 21.0.0) on 2026-12-14.</item>
/// </list>
/// </summary>
internal static class DapSpec
{
    private static readonly Lazy<JsonElement> Schema = new(() => Load("debugAdapterProtocol.json"));

    public static JsonElement Definitions => Schema.Value.GetProperty("definitions");

    public static JsonElement Load(string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Root, "tests", "Gerris.Debugging.Tests", "Spec", file)));
        return document.RootElement.Clone();
    }

    /// <summary>Property schemas of a plain object definition such as <c>Capabilities</c> or <c>Source</c>.</summary>
    public static JsonElement Properties(string definition) => Definitions.GetProperty(definition).GetProperty("properties");

    /// <summary>Names listed under <c>required</c> for a plain object definition.</summary>
    public static string[] Required(string definition) =>
        Definitions.GetProperty(definition).TryGetProperty("required", out var required)
            ? [.. required.EnumerateArray().Select(e => e.GetString()!)]
            : [];

    /// <summary>The specific part (second <c>allOf</c> member) of a request, response or event definition.</summary>
    public static JsonElement Message(string definition) => Definitions.GetProperty(definition).GetProperty("allOf")[1];
}
