namespace Gerris.Mcp;

/// <summary>
/// The named permission sets a client connects with (G-241). A profile fixes the scopes a session is granted, and so
/// which tools <c>tools/list</c> shows and which calls are allowed.
/// </summary>
public enum McpProfile
{
    /// <summary>Inspect only: <see cref="McpScopes.Read"/>.</summary>
    ReadOnly,

    /// <summary>Read, change files and documents, and run builds, tests and programs.</summary>
    Programmer,

    /// <summary>Read, steer existing debug sessions and run programs under them.</summary>
    Debug,

    /// <summary>Every scope, including workspace and settings changes.</summary>
    Full,
}

/// <summary>Maps each <see cref="McpProfile"/> to the scopes it grants.</summary>
public static class McpProfiles
{
    /// <summary>The scopes granted by <paramref name="profile"/>.</summary>
    public static McpScopes ScopesOf(McpProfile profile) => profile switch
    {
        McpProfile.ReadOnly => McpScopes.Read,
        McpProfile.Programmer => McpScopes.Read | McpScopes.Edit | McpScopes.Execute,
        McpProfile.Debug => McpScopes.Read | McpScopes.Debug | McpScopes.Execute,
        McpProfile.Full => McpScopes.All,
        _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Unknown MCP profile."),
    };
}
