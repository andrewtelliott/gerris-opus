using Gerris.Core.Paths;

namespace Gerris.Languages.Lsp;

/// <summary>
/// The one mapping between workspace paths and the <c>file:</c> URIs LSP uses for roots and documents.
/// Each path segment is percent-encoded, so spaces, '#', '%', '?' and non-ASCII characters round-trip.
/// </summary>
internal static class LspFileUri
{
    /// <summary>Builds the <c>file:</c> URI for <paramref name="path"/>.</summary>
    public static Uri ToUri(AbsolutePath path)
    {
        var drive = path.Style == PathStyle.Windows ? "/" + path.Root.TrimEnd('\\') : string.Empty;
        var segments = string.Join('/', path.Segments.Select(segment => Uri.EscapeDataString(segment)));
        return new Uri("file://" + drive + "/" + segments, UriKind.Absolute);
    }

    /// <summary>Maps a <c>file:</c> URI back to the path it names; false for any other scheme or an invalid path.</summary>
    public static bool TryToPath(Uri uri, out AbsolutePath path)
    {
        path = default;
        return uri.IsFile && AbsolutePath.TryParse(uri.LocalPath, OperatingSystem.IsWindows() ? PathStyle.Windows : PathStyle.Unix, out path, out _);
    }
}
