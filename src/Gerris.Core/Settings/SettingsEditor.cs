using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gerris.Core.Results;
using Gerris.Core.Security;

namespace Gerris.Core.Settings;

/// <summary>
/// Reads and changes single settings through a <see cref="SettingsStore"/>. A secret-named setting (see
/// <see cref="SecretRedactor.IsSecretName"/>) is never returned and cannot be changed, so a caller cannot see or
/// overwrite it through this path. A change is parsed and validated exactly as a file load is, then saved atomically.
/// </summary>
public static class SettingsEditor
{
    /// <summary>The settings a caller may see: every top-level setting except secret-named ones.</summary>
    public static JsonObject Visible(SettingsStore store)
    {
        var all = Full(store.Load().Settings);
        foreach (var name in all.Select(pair => pair.Key).Where(SecretRedactor.IsSecretName).ToList())
        {
            all.Remove(name);
        }

        return all;
    }

    /// <summary>One visible setting; <c>not_found</c> for an unknown or secret-named name.</summary>
    public static OperationResult<JsonNode> Get(SettingsStore store, string name)
    {
        var visible = Visible(store);
        return visible.TryGetPropertyValue(name, out var value) && value is not null
            ? OperationResult.Success(value.DeepClone())
            : OperationResult<JsonNode>.Failure(ErrorCodes.NotFound, $"No setting named '{name}'.");
    }

    /// <summary>
    /// Sets one top-level setting to <paramref name="value"/> and saves the file. <c>invalid_argument</c> for a secret
    /// name or a value that fails the same validation a file load applies (the file is left unchanged).
    /// </summary>
    public static OperationResult<Unit> Set(SettingsStore store, string name, JsonElement value)
    {
        if (string.IsNullOrEmpty(name) || SecretRedactor.IsSecretName(name))
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, $"'{name}' is not a setting that can be changed.");
        }

        if (!BuiltInNames.Contains(name))
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, $"'{name}' is not a known setting.");
        }

        var settings = store.Load().Settings;
        var node = Full(settings);
        node[name] = JsonNode.Parse(value.GetRawText());
        var diagnostics = new List<SettingsDiagnostic>();
        var parsed = EditorSettingsJson.Parse(Encoding.UTF8.GetBytes(node.ToJsonString()), diagnostics);
        if (diagnostics.Count > 0)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, string.Join("; ", diagnostics.Select(d => d.ToString())));
        }

        return store.Save(parsed);
    }

    /// <summary>Top-level names of the built-in settings. Extra fields carried in a file are not settable through this.</summary>
    private static readonly HashSet<string> BuiltInNames = Full(EditorSettings.Default).Select(static pair => pair.Key).ToHashSet(StringComparer.Ordinal);

    private static JsonObject Full(EditorSettings settings)
    {
        var bytes = EditorSettingsJson.Serialize(settings);
        return JsonNode.Parse(new ReadOnlySpan<byte>(bytes.Array, bytes.Offset, bytes.Count))!.AsObject();
    }
}
