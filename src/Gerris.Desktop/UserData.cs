namespace Gerris.Desktop;

/// <summary>The one place the desktop app's per-user files live: <c>&lt;LocalApplicationData&gt;/Gerris</c>.</summary>
internal static class UserData
{
    /// <summary>The folder for per-user files such as <c>session.json</c>. Not created here; writers create it when they save.</summary>
    /// <remarks>The <c>GERRIS_DATA_DIRECTORY</c> environment variable, when set, replaces the folder: the benchmark harness uses it to keep its runs out of the user's profile.</remarks>
    public static string Folder =>
        Environment.GetEnvironmentVariable("GERRIS_DATA_DIRECTORY") is { Length: > 0 } dataDirectory
            ? dataDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gerris");
}
