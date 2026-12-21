namespace Gerris.Desktop;

/// <summary>The one place the desktop app's per-user files live: <c>&lt;LocalApplicationData&gt;/Gerris</c>.</summary>
internal static class UserData
{
    /// <summary>Tests redirect the per-user folder to a temp directory; null in the app.</summary>
    internal static string? FolderOverride { get; set; }

    /// <summary>The folder for per-user files such as <c>session.json</c>. Not created here; writers create it when they save.</summary>
    public static string Folder => FolderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gerris");
}
