using System.Text.Json.Serialization;

namespace Gerris.Desktop.Session;

/// <summary>Source-generated JSON for the session file (NativeAOT: no reflection).</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SessionState))]
internal sealed partial class SessionJson : JsonSerializerContext
{
}
