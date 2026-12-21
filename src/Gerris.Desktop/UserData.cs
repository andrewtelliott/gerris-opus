namespace Gerris.Desktop;

/// <summary>The one place the desktop app's per-user files live: <c>&lt;LocalApplicationData&gt;/Gerris</c>.</summary>
internal static class UserData
{
    /// <summary>The folder for per-user files such as <c>session.json</c>. Not created here; writers create it when they save.</summary>
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gerris");
}
