using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Core.Settings;
using Gerris.Languages;
using Gerris.Languages.Definitions;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Command, settings and language-configuration tool rows (G-276). Commands run through the same registry as the UI,
/// under a context that hides UI-only commands and checks each declared scope. Provider commands and their environments
/// are never returned.
/// </summary>
internal static class ConfigurationTools
{
    private const string PageArguments = """{"type":"object","properties":{"cursor":{"type":"string"}},"additionalProperties":false}""";
    private const string NameArguments = """{"type":"object","properties":{"name":{"type":"string","minLength":1}},"required":["name"],"additionalProperties":false}""";
    private const string CommandArguments = """{"type":"object","properties":{"commandId":{"type":"string","minLength":1}},"required":["commandId"],"additionalProperties":false}""";
    private const string ExecuteArguments = """{"type":"object","properties":{"commandId":{"type":"string","minLength":1},"arguments":{}},"required":["commandId"],"additionalProperties":false}""";
    private const string SetArguments = """{"type":"object","properties":{"name":{"type":"string","minLength":1},"value":{}},"required":["name","value"],"additionalProperties":false}""";
    private const string LanguageArguments = """{"type":"object","properties":{"languageId":{"type":"string","minLength":1}},"required":["languageId"],"additionalProperties":false}""";

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("list_commands", PageArguments, McpToolAdapters.Sync(ListCommands), ConfigurationToolsJson.Default.CommandPage),
        new("get_command_info", CommandArguments, McpToolAdapters.Sync(GetCommandInfo), ConfigurationToolsJson.Default.CommandInfo),
        new("execute_command", ExecuteArguments, ExecuteCommand, ConfigurationToolsJson.Default.CommandOutcome),
        new("get_settings", PageArguments, McpToolAdapters.Sync(GetSettings), ConfigurationToolsJson.Default.SettingPage),
        new("get_setting", NameArguments, McpToolAdapters.Sync(GetSetting), ConfigurationToolsJson.Default.SettingEntry),
        new("set_setting", SetArguments, McpToolAdapters.Sync(SetSetting), McpJsonContext.Default.Unit),
        new("list_language_configurations", PageArguments, McpToolAdapters.Sync(ListLanguages), ConfigurationToolsJson.Default.LanguagePage),
        new("get_language_configuration", LanguageArguments, McpToolAdapters.Sync(GetLanguage), ConfigurationToolsJson.Default.LanguageInfo),
    ];

    /// <summary>
    /// The command context for one session: a scope is allowed exactly when the session was granted it. Unknown scope
    /// names are denied.
    /// </summary>
        internal static CommandContext CommandContextFor(McpSession session) =>
        new("mcp", scope => GrantsScope(session.Scopes, scope));

    /// <summary>Whether <paramref name="granted"/> covers every scope of a command; no scopes means none is needed.</summary>
    private static bool Grants(McpScopes granted, IReadOnlyList<string>? scopes) =>
        scopes is null || scopes.All(scope => GrantsScope(granted, scope));

    private static bool GrantsScope(McpScopes granted, string scope) =>
        Enum.TryParse(scope, out McpScopes required)
        && required is McpScopes.Read or McpScopes.Edit or McpScopes.Debug or McpScopes.Execute or McpScopes.Configure
        && granted.HasFlag(required);

    private static CallToolResult ListCommands(McpToolCall call)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.ConfigPageArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var visible = call.Session.Engine.Commands.List()
            .Where(command => !command.UiOnly && Grants(call.Session.Scopes, command.RequiredScopes))
            .Select(command => new CommandInfo(command.Id, command.Title, command.Category, command.RequiredScopes))
            .ToList();
        var page = McpPaging.Items(visible, "commands", args.Value.Cursor, ConfigurationToolsJson.Default.CommandInfo);
        return page.IsSuccess
            ? McpResults.Success(new CommandPage(page.Value.Items, page.Value.NextCursor), ConfigurationToolsJson.Default.CommandPage)
            : McpResults.Failure(page.Error);
    }

    private static CallToolResult GetCommandInfo(McpToolCall call)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.CommandIdArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var command = call.Session.Engine.Commands.Find(args.Value.CommandId);
        if (command is null || command.UiOnly || !Grants(call.Session.Scopes, command.RequiredScopes))
        {
            return McpResults.From(OperationResult<CommandInfo>.Failure(ErrorCodes.NotFound, $"No command named '{args.Value.CommandId}'."), ConfigurationToolsJson.Default.CommandInfo);
        }

        return McpResults.Success(new CommandInfo(command.Id, command.Title, command.Category, command.RequiredScopes), ConfigurationToolsJson.Default.CommandInfo);
    }

    private static async ValueTask<CallToolResult> ExecuteCommand(McpToolCall call, CancellationToken cancellationToken)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.ExecuteArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var result = await call.Session.Engine.Commands
            .InvokeAsync(args.Value.CommandId, args.Value.Arguments, CommandContextFor(call.Session), cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return McpResults.Failure(result.Error);
        }

        if (result.Value is { } value && value.GetRawText().Length > McpPaging.MaxPageBytes)
        {
            return McpResults.From(OperationResult<Unit>.Failure(ErrorCodes.LimitExceeded, $"The command result is larger than {McpPaging.MaxPageBytes} bytes."));
        }

        return McpResults.Success(new CommandOutcome(result.Value), ConfigurationToolsJson.Default.CommandOutcome);
    }

    private static CallToolResult GetSettings(McpToolCall call)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.ConfigPageArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var store = Store(call.Session);
        if (!store.IsSuccess)
        {
            return McpResults.Failure(store.Error);
        }

        var entries = SettingsEditor.Visible(store.Value).Select(pair => new SettingEntry(pair.Key, pair.Value)).ToList();
        var page = McpPaging.Items(entries, "settings", args.Value.Cursor, ConfigurationToolsJson.Default.SettingEntry);
        return page.IsSuccess
            ? McpResults.Success(new SettingPage(page.Value.Items, page.Value.NextCursor), ConfigurationToolsJson.Default.SettingPage)
            : McpResults.Failure(page.Error);
    }

    private static CallToolResult GetSetting(McpToolCall call)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.NameArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var store = Store(call.Session);
        if (!store.IsSuccess)
        {
            return McpResults.Failure(store.Error);
        }

        var setting = SettingsEditor.Get(store.Value, args.Value.Name);
        return setting.IsSuccess
            ? McpResults.Success(new SettingEntry(args.Value.Name, setting.Value), ConfigurationToolsJson.Default.SettingEntry)
            : McpResults.Failure(setting.Error);
    }

    private static CallToolResult SetSetting(McpToolCall call)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.SetArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var store = Store(call.Session);
        if (!store.IsSuccess)
        {
            return McpResults.Failure(store.Error);
        }

        return McpResults.From(SettingsEditor.Set(store.Value, args.Value.Name, args.Value.Value));
    }

    private static CallToolResult ListLanguages(McpToolCall call)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.ConfigPageArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var languages = call.Session.Engine.Languages.Languages.Select(LanguageInfo.From).ToList();
        var page = McpPaging.Items(languages, "languages", args.Value.Cursor, ConfigurationToolsJson.Default.LanguageInfo);
        return page.IsSuccess
            ? McpResults.Success(new LanguagePage(page.Value.Items, page.Value.NextCursor), ConfigurationToolsJson.Default.LanguagePage)
            : McpResults.Failure(page.Error);
    }

    private static CallToolResult GetLanguage(McpToolCall call)
    {
        var args = call.Bind(ConfigurationToolsJson.Default.LanguageIdArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var language = call.Session.Engine.Languages.Find(args.Value.LanguageId);
        return language is null
            ? McpResults.From(OperationResult<LanguageInfo>.Failure(ErrorCodes.NotFound, $"No language configuration '{args.Value.LanguageId}'."), ConfigurationToolsJson.Default.LanguageInfo)
            : McpResults.Success(LanguageInfo.From(language), ConfigurationToolsJson.Default.LanguageInfo);
    }

    private static OperationResult<SettingsStore> Store(McpSession session) =>
        session.Engine.Settings is { } store
            ? OperationResult.Success(store)
            : OperationResult<SettingsStore>.Failure(McpResults.MissingCapability("settings", null, "Settings are not persisted: the engine has no data directory."));
}

/// <summary>A command as MCP shows it: its id, title, category and the scope it needs (null when none).</summary>
internal sealed record CommandInfo(string Id, string Title, string Category, IReadOnlyList<string>? RequiredScopes);

/// <summary>The outcome of <c>execute_command</c>: the command's JSON result, or null when it returned none.</summary>
/// <param name="Result">The command's result, bounded to <see cref="McpPaging.MaxPageBytes"/>.</param>
internal sealed record CommandOutcome(JsonElement? Result);

/// <summary>One setting: its name and JSON value.</summary>
internal sealed record SettingEntry(string Name, JsonNode? Value);

/// <summary>A language configuration without its provider commands (those carry environments and are never exposed).</summary>
internal sealed record LanguageInfo(string Id, string? Name, IReadOnlyList<string> Extensions, IReadOnlyList<string> FileNames, string? Grammar, bool HasLanguageServer, bool HasDebugAdapter)
{
    /// <summary>Maps a language definition to its MCP shape.</summary>
    public static LanguageInfo From(LanguageDefinition definition) =>
        new(definition.Id, definition.Name, definition.Extensions, definition.FileNames, definition.Grammar, definition.LanguageServer is not null, definition.DebugAdapter is not null);
}

/// <summary>One page of commands.</summary>
internal sealed record CommandPage(IReadOnlyList<CommandInfo> Items, string? NextCursor);

/// <summary>One page of settings.</summary>
internal sealed record SettingPage(IReadOnlyList<SettingEntry> Items, string? NextCursor);

/// <summary>One page of language configurations.</summary>
internal sealed record LanguagePage(IReadOnlyList<LanguageInfo> Items, string? NextCursor);

/// <summary>Arguments of the paged listing tools: an optional continuation cursor.</summary>
internal sealed record ConfigPageArgs(string? Cursor = null);

/// <summary>Arguments naming one command.</summary>
internal sealed record CommandIdArgs(string CommandId);

/// <summary>Arguments of <c>execute_command</c>: the command and its optional JSON arguments.</summary>
internal sealed record ExecuteArgs(string CommandId, JsonElement? Arguments = null);

/// <summary>Arguments naming one setting.</summary>
internal sealed record NameArgs(string Name);

/// <summary>Arguments of <c>set_setting</c>.</summary>
internal sealed record SetArgs(string Name, JsonElement Value);

/// <summary>Arguments naming one language configuration.</summary>
internal sealed record LanguageIdArgs(string LanguageId);

/// <summary>Source-generated JSON contract for the configuration tools (NativeAOT-safe; same options as <see cref="McpJsonContext"/>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ConfigPageArgs))]
[JsonSerializable(typeof(CommandIdArgs))]
[JsonSerializable(typeof(ExecuteArgs))]
[JsonSerializable(typeof(NameArgs))]
[JsonSerializable(typeof(SetArgs))]
[JsonSerializable(typeof(LanguageIdArgs))]
[JsonSerializable(typeof(CommandInfo))]
[JsonSerializable(typeof(CommandOutcome))]
[JsonSerializable(typeof(CommandPage))]
[JsonSerializable(typeof(SettingEntry))]
[JsonSerializable(typeof(SettingPage))]
[JsonSerializable(typeof(LanguageInfo))]
[JsonSerializable(typeof(LanguagePage))]
internal sealed partial class ConfigurationToolsJson : JsonSerializerContext;
