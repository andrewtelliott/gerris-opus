using Gerris.Core.Results;
using Gerris.Core.Text;
using TreeSitter;

namespace Gerris.Languages.Syntax;

/// <summary>What a <see cref="SyntaxFinding"/> marks in the source.</summary>
public enum SyntaxFindingKind
{
    /// <summary>A node the parser could not fit into the grammar (<c>ERROR</c>); its range is the text it covers.</summary>
    Error,

    /// <summary>A token the parser inserted to recover (<c>MISSING</c>); its range is empty, at the insertion point.</summary>
    Missing,

    /// <summary>A comment node of the grammar's comment type.</summary>
    Comment,
}

/// <summary>One error, missing token or comment in a parsed document.</summary>
/// <param name="Kind">What the finding marks.</param>
/// <param name="NodeType">The grammar's node type, e.g. <c>ERROR</c>, <c>;</c> or <c>comment</c>.</param>
/// <param name="Range">The extent in UTF-16 code units, the same offsets as the parsed snapshot.</param>
public readonly record struct SyntaxFinding(SyntaxFindingKind Kind, string NodeType, TextRange Range);

/// <summary>Findings in document order, with <see cref="Truncated"/> set when the bound stopped the walk early.</summary>
/// <param name="Findings">Findings in the order the tree is walked (document order).</param>
/// <param name="Truncated">True when more findings existed than the bound allowed.</param>
public sealed record SyntaxFindingSet(IReadOnlyList<SyntaxFinding> Findings, bool Truncated);

/// <summary>
/// G-105: extracts the error, missing-token and comment ranges of a parsed tree. Comments are the nodes of type
/// <c>comment</c>, the comment extra every bundled grammar defines; a grammar without one yields no comments.
/// </summary>
public static class SyntaxFindings
{
    /// <summary>The default bound on findings returned by <see cref="Extract"/>.</summary>
    public const int DefaultMaxFindings = 10_000;

    /// <summary>
    /// Walks the whole tree once and returns its errors, missing tokens and comments in document order.
    /// </summary>
    /// <param name="tree">A live tree; the result holds values only, so the tree may be disposed afterwards.</param>
    /// <param name="maxFindings">Upper bound on the findings returned; the walk stops at the bound and sets <see cref="SyntaxFindingSet.Truncated"/>.</param>
    /// <param name="cancellationToken">Checked before every visited node; a cancelled walk is <see cref="ErrorCodes.Cancelled"/>.</param>
    /// <returns>The findings, or <see cref="ErrorCodes.InvalidArgument"/> when <paramref name="maxFindings"/> is below 1.</returns>
    public static OperationResult<SyntaxFindingSet> Extract(SyntaxTree tree, int maxFindings = DefaultMaxFindings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tree);
        if (maxFindings < 1)
        {
            return OperationResult<SyntaxFindingSet>.Failure(ErrorCodes.InvalidArgument, "maxFindings must be at least 1.");
        }

        var findings = new List<SyntaxFinding>();
        using var cursor = tree.Root.Walk();
        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return OperationResult<SyntaxFindingSet>.Failure(ErrorCodes.Cancelled, "The syntax extraction was cancelled.");
            }

            var node = cursor.CurrentNode;
            var kind = Classify(node);
            if (kind is { } found)
            {
                if (findings.Count == maxFindings)
                {
                    return OperationResult.Success(new SyntaxFindingSet(findings, Truncated: true));
                }

                findings.Add(new SyntaxFinding(found, node.Type, TextRange.FromBounds(node.StartIndex, node.EndIndex)));
            }

            // Pre-order walk without recursion, so deep trees cannot overflow the stack.
            if (cursor.GotoFirstChild())
            {
                continue;
            }

            while (!cursor.GotoNextSibling())
            {
                if (!cursor.GotoParent())
                {
                    return OperationResult.Success(new SyntaxFindingSet(findings, Truncated: false));
                }
            }
        }
    }

    private static SyntaxFindingKind? Classify(Node node)
    {
        if (node.IsMissing)
        {
            return SyntaxFindingKind.Missing;
        }

        if (node.IsError)
        {
            return SyntaxFindingKind.Error;
        }

        return IsComment(node.Type) ? SyntaxFindingKind.Comment : null;
    }

    /// <summary>
    /// The comment node types of the bundled grammars: <c>comment</c> for C#, HTML, CSS, JavaScript, TypeScript, TSX, JSON,
    /// Python and Bash; Razor adds <c>razor_comment</c> (<c>@* *@</c>) and <c>html_comment</c>.
    /// </summary>
    private static bool IsComment(string type) => type is "comment" or "razor_comment" or "html_comment";
}
