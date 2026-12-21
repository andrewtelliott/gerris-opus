using Gerris.Core.Paths;

namespace Gerris.Desktop.Explorer;

/// <summary>What one visible row of the explorer stands for.</summary>
internal enum RowKind
{
    /// <summary>A file or folder entry.</summary>
    Entry,

    /// <summary>A folder's "Loading…" line or its listing error.</summary>
    Status,

    /// <summary>A folder's "Load more…" line for its next page.</summary>
    LoadMore,
}

/// <summary>
/// One visible row. Only listed entries have rows: a folder that is not expanded has no child rows and no child nodes.
/// </summary>
internal sealed class ExplorerRow(RowKind kind, TreeNode node, int depth, string text, bool isError = false)
{
    /// <summary>Gets what the row stands for.</summary>
    public RowKind Kind { get; } = kind;

    /// <summary>Gets the entry (Entry rows) or the folder the row belongs to (Status and LoadMore rows).</summary>
    public TreeNode Node { get; } = node;

    /// <summary>Gets the nesting depth; top-level rows are 0.</summary>
    public int Depth { get; } = depth;

    /// <summary>Gets the display text.</summary>
    public string Text { get; } = text;

    /// <summary>Gets whether the row reports an error.</summary>
    public bool IsError { get; } = isError;
}

/// <summary>
/// A listed workspace entry. Child nodes exist only while the folder is expanded and listed; collapsing a folder releases them.
/// </summary>
internal sealed class TreeNode(WorkspacePath path, bool isDirectory, int depth)
{
    /// <summary>Gets the entry's workspace path.</summary>
    public WorkspacePath Path { get; } = path;

    /// <summary>Gets the entry name.</summary>
    public string Name => Path.Name;

    /// <summary>Gets the key under which an expanded folder is registered (the relative path, "" for the root).</summary>
    public string Key => Path.Value;

    /// <summary>Gets whether the entry is a folder.</summary>
    public bool IsDirectory { get; } = isDirectory;

    /// <summary>Gets the nesting depth; the workspace root is -1.</summary>
    public int Depth { get; } = depth;

    /// <summary>Gets or sets whether a folder is expanded.</summary>
    public bool Expanded { get; set; }

    /// <summary>Gets or sets the listed children; null until the folder has been listed.</summary>
    public List<TreeNode>? Children { get; set; }

    /// <summary>Gets or sets the cursor for the next page; null when the folder has no further pages.</summary>
    public string? Cursor { get; set; }

    /// <summary>Gets or sets the Loading or error line shown under the folder.</summary>
    public ExplorerRow? Status { get; set; }

    /// <summary>Gets or sets the folder's "Load more…" row, created once and reused so refreshes do not replace it.</summary>
    public ExplorerRow? MoreRow { get; set; }

    /// <summary>Gets or sets the message from the last failed open of this file.</summary>
    public string? OpenError { get; set; }

    /// <summary>Gets or sets the row shown for this entry; null for the root.</summary>
    public ExplorerRow? Row { get; set; }

    /// <summary>Gets or sets the listing generation; bumped on every listing start and on detach, so older results are dropped.</summary>
    public int Generation { get; set; }
}
