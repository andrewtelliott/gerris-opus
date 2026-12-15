using System.Globalization;
using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;
using TreeSitter;

namespace Gerris.Languages.Syntax;

/// <summary>A syntax node as the UI and MCP see it: no native handle, only values.</summary>
/// <param name="Id">Identifies the node within one document version (see <see cref="SyntaxNodes"/>).</param>
/// <param name="Type">The grammar's node type, e.g. <c>class_declaration</c>, <c>{</c> or <c>ERROR</c>.</param>
/// <param name="IsNamed">False for anonymous tokens such as punctuation and keywords.</param>
/// <param name="IsError">The node is an <c>ERROR</c> node: text the parser could not fit into the grammar.</param>
/// <param name="IsMissing">The parser inserted this node to recover from an error; its range is empty.</param>
/// <param name="HasError">The node is, or contains, an error or missing node.</param>
/// <param name="Range">UTF-16 code-unit offsets into the snapshot the tree was parsed from.</param>
/// <param name="ChildCount">Number of children, named and anonymous.</param>
/// <param name="FieldName">The field of the parent this node fills (e.g. <c>name</c>, <c>body</c>), if any.</param>
public sealed record SyntaxNodeInfo(
    string Id,
    string Type,
    bool IsNamed,
    bool IsError,
    bool IsMissing,
    bool HasError,
    TextRange Range,
    int ChildCount,
    string? FieldName);

/// <summary>Some of a node's children, in document order.</summary>
/// <param name="Nodes">The children from <paramref name="Offset"/> on.</param>
/// <param name="Offset">Index of the first returned child.</param>
/// <param name="Total">How many children the node has.</param>
public sealed record SyntaxNodePage(IReadOnlyList<SyntaxNodeInfo> Nodes, int Offset, int Total)
{
    public bool HasMore => Total - Nodes.Count > Offset;
}

/// <summary>
/// Projects the syntax tree of one document version to <see cref="SyntaxNodeInfo"/> values.
/// <para>
/// A node id is <c>&lt;version&gt;:&lt;path&gt;</c>, where the path lists the child index taken at each level below the
/// root, separated by dots (<c>7:</c> is the root of version 7, <c>7:3.0</c> the first child of its fourth child). Ids
/// are therefore stable for as long as the version is, need no lookup table, and an id of any other version is
/// rejected with <see cref="ErrorCodes.StaleVersion"/>. The id does not name the document; callers address that
/// separately.
/// </para>
/// <para>
/// The tree is borrowed, not owned. Like the tree itself this type is not synchronized: whoever owns the tree must
/// not dispose it while an operation runs. Operations started after disposal fail with
/// <see cref="ErrorCodes.StaleVersion"/> (reason <see cref="TreeDisposed"/>).
/// </para>
/// </summary>
public sealed class SyntaxNodes
{
    public const int DefaultPageSize = 100;

    /// <summary>Largest page <see cref="Children"/> returns; larger limits are reduced to it.</summary>
    public const int MaxPageSize = 1000;

    /// <summary><c>details.reason</c> when the tree was disposed (replaced by a newer parse, or its document closed).</summary>
    public const string TreeDisposed = "tree_disposed";

    private readonly SyntaxTree _tree;
    private readonly string _rootId;

    /// <param name="version">The document version <paramref name="tree"/> was parsed from.</param>
    /// <param name="tree">The tree to describe; the caller keeps ownership.</param>
    public SyntaxNodes(DocumentVersion version, SyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        Version = version;
        _tree = tree;
        _rootId = string.Create(CultureInfo.InvariantCulture, $"{version.Value}:");
    }

    public DocumentVersion Version { get; }

    public OperationResult<SyntaxNodeInfo> Root()
    {
        var walk = Walk();
        if (!walk.IsSuccess)
        {
            return walk.Error;
        }

        using var cursor = walk.Value;
        return OperationResult.Success(Describe(cursor, _rootId));
    }

    /// <summary>
    /// The node with this id. A malformed id is <see cref="ErrorCodes.InvalidArgument"/>, an id of another version
    /// <see cref="ErrorCodes.StaleVersion"/>, and a path that leaves the tree <see cref="ErrorCodes.NotFound"/>.
    /// </summary>
    public OperationResult<SyntaxNodeInfo> Get(string id)
    {
        var located = Locate(id);
        if (!located.IsSuccess)
        {
            return located.Error;
        }

        using var cursor = located.Value;
        return OperationResult.Success(Describe(cursor, id));
    }

    /// <summary>
    /// Up to <paramref name="limit"/> children of a node (at most <see cref="MaxPageSize"/>), starting at child
    /// <paramref name="offset"/>. A leaf, or an offset past the last child, yields an empty page.
    /// </summary>
    public OperationResult<SyntaxNodePage> Children(string id, int offset = 0, int limit = DefaultPageSize)
    {
        if (offset < 0 || limit < 1)
        {
            return new OperationError(ErrorCodes.InvalidArgument, "Paging requires offset >= 0 and limit >= 1.");
        }

        var located = Locate(id);
        if (!located.IsSuccess)
        {
            return located.Error;
        }

        using var cursor = located.Value;
        var total = cursor.CurrentNode.Children.Count;
        var count = Math.Max(0, Math.Min(Math.Min(limit, MaxPageSize), total - offset));
        var nodes = new List<SyntaxNodeInfo>(count);
        if (count > 0 && GotoChild(cursor, offset))
        {
            do
            {
                nodes.Add(Describe(cursor, ChildId(id, offset + nodes.Count)));
            }
            while (nodes.Count < count && cursor.GotoNextSibling());
        }

        return OperationResult.Success(new SyntaxNodePage(nodes, offset, total));
    }

    /// <summary>The node's parent, or <see langword="null"/> for the root.</summary>
    public OperationResult<SyntaxNodeInfo?> Parent(string id)
    {
        var located = Locate(id);
        if (!located.IsSuccess)
        {
            return located.Error;
        }

        using var cursor = located.Value;
        if (!cursor.GotoParent())
        {
            return OperationResult<SyntaxNodeInfo?>.Success(null);
        }

        // Drop the last index: everything from the last dot, or the whole path of a child of the root.
        var parentId = id[..Math.Max(id.LastIndexOf('.'), id.IndexOf(':') + 1)];
        return OperationResult<SyntaxNodeInfo?>.Success(Describe(cursor, parentId));
    }

    /// <summary>The smallest named node around the character after <paramref name="offset"/> (see <see cref="Enclosing(TextRange)"/>).</summary>
    public OperationResult<SyntaxNodeInfo> Enclosing(int offset) =>
        offset >= 0
            ? Enclosing(TextRange.Caret(offset))
            : new OperationError(ErrorCodes.InvalidArgument, "The offset must not be negative.");

    /// <summary>
    /// The smallest named node that covers <paramref name="range"/>. An empty range stands for the character that
    /// follows it, so a caret between two tokens selects the one on its right, and a caret in whitespace or at the
    /// end of the document selects the node around it. Empty (missing) nodes never enclose anything. The root is the
    /// answer when no smaller node qualifies. A range outside the document is <see cref="ErrorCodes.InvalidArgument"/>.
    /// </summary>
    public OperationResult<SyntaxNodeInfo> Enclosing(TextRange range)
    {
        var walk = Walk();
        if (!walk.IsSuccess)
        {
            return walk.Error;
        }

        using var cursor = walk.Value;
        var length = cursor.CurrentNode.Tree.Source.Length;
        if (!range.FitsIn(length))
        {
            return new OperationError(ErrorCodes.InvalidArgument, $"{range} lies outside the parsed document (length {length}).",
                new Dictionary<string, string> { ["length"] = length.ToString(CultureInfo.InvariantCulture) });
        }

        // Descend through the child that holds the first character of the range for as long as that child covers
        // the whole range, remembering the deepest named node on the way.
        var id = new StringBuilder(_rootId);
        var depth = 0;
        var namedDepth = 0;
        var namedIdLength = id.Length;
        while (true)
        {
            // Moves to the first child that ends after the offset and tells its index.
            var index = cursor.GotoFirstChild(range.Start);
            if (index < 0)
            {
                break;
            }

            depth++;
            var node = cursor.CurrentNode;
            if (node.StartIndex > range.Start || node.EndIndex < range.End)
            {
                break;
            }

            if (depth > 1)
            {
                id.Append('.');
            }

            id.Append(CultureInfo.InvariantCulture, $"{index}");
            if (node.IsNamed)
            {
                namedDepth = depth;
                namedIdLength = id.Length;
            }
        }

        for (; depth > namedDepth; depth--)
        {
            cursor.GotoParent();
        }

        return OperationResult.Success(Describe(cursor, id.ToString(0, namedIdLength)));
    }

    /// <summary>A cursor on the root. Every operation starts here because only a cursor that came down from the root knows field names.</summary>
    private OperationResult<TreeCursor> Walk()
    {
        try
        {
            return OperationResult.Success(_tree.Root.Walk());
        }
        catch (ObjectDisposedException)
        {
            return new OperationError(ErrorCodes.StaleVersion, $"The syntax tree of version {Version} is no longer available.",
                new Dictionary<string, string> { ["reason"] = TreeDisposed, ["actual"] = Version.ToString() });
        }
    }

    /// <summary>Validates the id and returns a cursor on its node; the caller disposes the cursor.</summary>
    private OperationResult<TreeCursor> Locate(string id)
    {
        var text = id.AsSpan();
        var colon = text.IndexOf(':');
        if (colon < 0 || !TryParseNumber(text[..colon], out long idVersion))
        {
            return Malformed();
        }

        // The whole id is checked before anything else so that a malformed id is reported as such whatever its version.
        var path = text[(colon + 1)..];
        for (var rest = path; !rest.IsEmpty;)
        {
            if (!TryReadIndex(ref rest, out _))
            {
                return Malformed();
            }
        }

        if (idVersion != Version.Value)
        {
            return new OperationError(ErrorCodes.StaleVersion,
                $"The node id belongs to version {idVersion} but the syntax tree is for version {Version}.",
                new Dictionary<string, string> { ["expected"] = idVersion.ToString(CultureInfo.InvariantCulture), ["actual"] = Version.ToString() });
        }

        var walk = Walk();
        if (!walk.IsSuccess)
        {
            return walk;
        }

        var cursor = walk.Value;
        for (var rest = path; !rest.IsEmpty;)
        {
            _ = TryReadIndex(ref rest, out var index);
            if (!GotoChild(cursor, index))
            {
                cursor.Dispose();
                return new OperationError(ErrorCodes.NotFound, $"The syntax tree of version {Version} has no node at that path.");
            }
        }

        return walk;
    }

    private static OperationError Malformed() =>
        new(ErrorCodes.InvalidArgument, "Not a syntax node id (expected '<version>:<child>.<child>…' as returned for a node).");

    /// <summary>Takes the first child index off <paramref name="path"/>, with its separator when another index follows.</summary>
    private static bool TryReadIndex(ref ReadOnlySpan<char> path, out int index)
    {
        var dot = path.IndexOf('.');
        var digits = dot < 0 ? path : path[..dot];
        path = dot < 0 ? default : path[(dot + 1)..];
        index = 0;
        return (dot < 0 || !path.IsEmpty) && TryParseNumber(digits, out index);
    }

    /// <summary>Accepts only the form ids are written in (ASCII digits, no sign, no leading zero), so one node has one id.</summary>
    private static bool TryParseNumber<T>(ReadOnlySpan<char> digits, out T value)
        where T : struct, System.Numerics.INumber<T>
    {
        value = default;
        return (digits.Length == 1 || (digits.Length > 1 && digits[0] != '0'))
            && T.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool GotoChild(TreeCursor cursor, int index)
    {
        if (!cursor.GotoFirstChild())
        {
            return false;
        }

        for (; index > 0; index--)
        {
            if (!cursor.GotoNextSibling())
            {
                return false;
            }
        }

        return true;
    }

    private static string ChildId(string parentId, int index) =>
        parentId.EndsWith(':')
            ? string.Create(CultureInfo.InvariantCulture, $"{parentId}{index}")
            : string.Create(CultureInfo.InvariantCulture, $"{parentId}.{index}");

    private static SyntaxNodeInfo Describe(TreeCursor cursor, string id)
    {
        var node = cursor.CurrentNode;
        return new SyntaxNodeInfo(
            id,
            node.Type,
            node.IsNamed,
            node.IsError,
            node.IsMissing,
            node.HasError,
            TextRange.FromBounds(node.StartIndex, node.EndIndex),
            node.Children.Count,
            cursor.CurrentFieldName);
    }
}
