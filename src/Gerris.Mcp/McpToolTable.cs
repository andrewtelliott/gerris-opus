using Gerris.Core.Security;

namespace Gerris.Mcp;

/// <summary>
/// The single list of tool groups this server exposes. Adding a group means one file with its rows and one line
/// here; the registry rejects a row whose name is not a catalog tool.
/// </summary>
public static class McpToolTable
{
    /// <summary>Builds the registry of every implemented tool; <paramref name="redactor"/> is applied to every result (G-290).</summary>
    public static McpToolRegistry CreateRegistry(SecretRedactor? redactor = null) =>
        McpToolRegistry.Create(
        [
            .. WorkspaceTools.Registrations,
            .. TreeTools.Registrations,
            .. FileCreationTools.Registrations,
            .. FileMutationTools.Registrations,
            .. DocumentTools.Registrations,
            .. DocumentLifecycleTools.Registrations,
            .. DocumentReadTools.Registrations,
            .. DocumentEditTools.Registrations,
            .. DocumentPersistenceTools.Registrations,
            .. DocumentDiffTools.Registrations,
            .. SearchTools.Registrations,
            .. ReplaceTools.Registrations,
            .. TransactionTools.Registrations,
            .. GitTools.Registrations,
            .. SyntaxTools.Registrations,
            .. CompletionTools.Registrations,
            .. NavigationTools.Registrations,
            .. LanguageTools.Registrations,
            .. ConfigurationTools.Registrations,
            .. SystemTools.Registrations,
            .. OperationTools.Registrations,
            .. ProjectTools.Registrations,
            .. LanguageProviderTools.Registrations,
            .. BuildTools.Registrations,
            .. RunTools.Registrations,
            .. TerminalTools.Registrations,
            .. TestTools.Registrations,
            .. DebugInspectTools.Registrations,
            .. DebugSessionTools.Registrations,
            .. DebugStepTools.Registrations,
            .. DebugBreakpointTools.Registrations,
            .. DebugStackTools.Registrations,
            .. DebugVariableTools.Registrations,
            .. DebugWriteTools.Registrations,
            .. DebugExpressionTools.Registrations,
            .. DebugEventTools.Registrations,
        ], redactor);
}
