using System.Runtime.CompilerServices;
using System.Text;

namespace Gerris.TestKit;

/// <summary>
/// A private directory tree for one test. Every instance gets its own root (safe under parallel tests),
/// writes are confined to that root, and <see cref="Dispose"/> removes everything it created.
/// </summary>
public sealed class TempWorkspace : IDisposable
{
    private static readonly string BaseDirectory = Path.Combine(Path.GetTempPath(), "gerris-tests");
    private bool _disposed;

    private TempWorkspace(string root) => Root = root;

    /// <summary>Absolute path of the workspace root (exists until disposed).</summary>
    public string Root { get; }

    /// <summary>Creates an empty workspace; the caller's member name prefixes the directory to ease debugging.</summary>
    public static TempWorkspace Create([CallerMemberName] string owner = "test")
    {
        var safeOwner = new string(owner.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').Take(40).ToArray());
        var root = Path.Combine(BaseDirectory, $"{safeOwner}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return new TempWorkspace(root);
    }

    /// <summary>Absolute path for a workspace-relative path ('/' or OS separators). Rejects paths leaving the root.</summary>
    public string PathOf(string relative)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Path.IsPathRooted(relative))
        {
            throw new ArgumentException($"'{relative}' must be relative to the workspace.", nameof(relative));
        }

        var full = Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = Root.EndsWith(Path.DirectorySeparatorChar) ? Root : Root + Path.DirectorySeparatorChar;
        if (full != Root && !full.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{relative}' escapes the workspace root.", nameof(relative));
        }

        return full;
    }

    public string WriteText(string relative, string content, Encoding? encoding = null)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    public string WriteBytes(string relative, ReadOnlySpan<byte> content)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    public string CreateDirectory(string relative)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!Directory.Exists(Root))
        {
            return;
        }

        // Tests may leave read-only files or directories behind; restore write access before deleting.
        foreach (var entry in new DirectoryInfo(Root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if (entry.LinkTarget is null && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }

            if (!OperatingSystem.IsWindows() && entry is DirectoryInfo && entry.LinkTarget is null)
            {
                entry.UnixFileMode |= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            }
        }

        Directory.Delete(Root, recursive: true);
    }
}
