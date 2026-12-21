namespace Gerris.Engine;

/// <summary>
/// The one per-user data folder shared by every host: <c>&lt;LocalApplicationData&gt;/Gerris</c>. The
/// <c>GERRIS_DATA_DIRECTORY</c> environment variable, when set, replaces it: the benchmark harness uses it, and the test
/// processes point it at a per-process temp folder so no test writes the user's profile. Not created here; writers create it when they save.
/// </summary>
public static class UserDataFolder
{
    /// <summary>The environment variable that overrides the folder.</summary>
    public const string EnvironmentVariable = "GERRIS_DATA_DIRECTORY";

    /// <summary>The folder for per-user files (session, settings, locks, MCP token).</summary>
    public static string Path => Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } folder
        ? folder
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gerris");
}
