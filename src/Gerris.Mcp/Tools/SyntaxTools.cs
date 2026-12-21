using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Syntax;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Syntax tool rows (G-256 tree and nodes, G-257 queries, errors, comments, tokens and languages). Every document tool
/// reads the one shared per-document <see cref="SyntaxLease"/> the engine keeps (<c>GerrisEngine.Syntax</c>), so a node id
/// and a query answer come from the same tree the UI highlights.
/// </summary>
internal static class SyntaxTools
{
    /// <summary>Children returned when a call names no <c>limit</c>.</summary>
    internal const int DefaultChildPage = 50;

    /// <summary>Most children one page returns: bounds the response size (each node is a few hundred bytes of JSON).</summary>
    internal const int MaxChildPage = 100;

    /// <summary>Longest query text accepted: bounds the request and the compile cost.</summary>
    internal const int MaxQueryLength = 4096;

    /// <summary>Largest <c>matchLimit</c> a query may request (the Tree-sitter cursor limit).</summary>
    internal const int MaxMatchLimit = 1024;

    /// <summary>Largest <c>maxCaptures</c> a query may request: the captures are held in memory before paging.</summary>
    internal const int MaxCapturesLimit = 1000;

    /// <summary>The body of one syntax tool: runs over the lease, with the engine for grammars and the cancellation of the call.</summary>
    private delegate CallToolResult SyntaxBody<in T>(T args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken);

    private const string DocumentProperties =
        """
        "workspaceId":{"type":"string","description":"Id from get_workspace."},
        "path":{"type":"string","description":"Path of the document, relative to the workspace root."}
        """;

    private const string TreeSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "offset":{"type":"integer","minimum":0,"description":"Index of the first child of the root to return. Default 0."},
          "limit":{"type":"integer","minimum":1,"maximum":100,"description":"Children of the root to return. Default 50."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string NodeSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "nodeId":{"type":"string","description":"Node id from a syntax tool of the same document version."}
        },"required":["workspaceId","path","nodeId"],"additionalProperties":false}
        """;

    private const string ChildNodesSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "nodeId":{"type":"string","description":"Node id from a syntax tool of the same document version."},
          "offset":{"type":"integer","minimum":0,"description":"Index of the first child to return. Default 0."},
          "limit":{"type":"integer","minimum":1,"maximum":100,"description":"Children to return. Default 50."}
        },"required":["workspaceId","path","nodeId"],"additionalProperties":false}
        """;

    private const string EnclosingSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "offset":{"type":"integer","minimum":0,"description":"UTF-16 offset of the position or range start."},
          "length":{"type":"integer","minimum":0,"description":"Length of the range in UTF-16 code units. Default 0 (a caret)."}
        },"required":["workspaceId","path","offset"],"additionalProperties":false}
        """;

    private const string QuerySchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "query":{"type":"string","maxLength":4096,"description":"Tree-sitter query text for the document's grammar."},
          "matchLimit":{"type":"integer","minimum":1,"maximum":1024,"description":"Matches kept in progress at once. Default 256."},
          "maxCaptures":{"type":"integer","minimum":1,"maximum":1000,"description":"Captures to return before truncation. Default 1000."},
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"required":["workspaceId","path","query"],"additionalProperties":false}
        """;

    private const string ListSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string TokensSchema =
        "{\"type\":\"object\",\"properties\":{" + DocumentProperties + "," + """
          "start":{"type":"integer","minimum":0,"description":"UTF-16 offset of the range. Give start and length together, or neither for the whole document."},
          "length":{"type":"integer","minimum":0,"description":"Length of the range in UTF-16 code units."},
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string LanguagesSchema =
        """
        {"type":"object","properties":{
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("get_syntax_tree", TreeSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.SyntaxTreeArgs, TreeBody, ct), SyntaxJsonContext.Default.SyntaxTreeResult),
        new("get_syntax_node", NodeSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.SyntaxNodeArgs, NodeBody, ct), SyntaxJsonContext.Default.SyntaxNodeResult),
        new("get_enclosing_node", EnclosingSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.EnclosingArgs, EnclosingBody, ct), SyntaxJsonContext.Default.SyntaxNodeResult),
        new("get_parent_node", NodeSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.SyntaxNodeArgs, ParentBody, ct), SyntaxJsonContext.Default.SyntaxParentResult),
        new("get_child_nodes", ChildNodesSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.ChildNodesArgs, ChildrenBody, ct), SyntaxJsonContext.Default.SyntaxChildrenResult),
        new("query_syntax_tree", QuerySchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.QuerySyntaxArgs, QueryBody, ct), SyntaxJsonContext.Default.SyntaxQueryPage),
        new("get_syntax_errors", ListSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.SyntaxListArgs, ErrorsBody, ct), SyntaxJsonContext.Default.SyntaxFindingsResult),
        new("get_comments", ListSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.SyntaxListArgs, CommentsBody, ct), SyntaxJsonContext.Default.SyntaxFindingsResult),
        new("get_syntax_tokens", TokensSchema, (call, ct) => WithLease(call, SyntaxJsonContext.Default.SyntaxTokensArgs, TokensBody, ct), SyntaxJsonContext.Default.SyntaxTokensResult),
        new("get_supported_languages", LanguagesSchema, (call, ct) => LanguagesAsync(call, ct), SyntaxJsonContext.Default.SupportedLanguagesResult),
    ];

    /// <summary>Opens the document, leases its shared syntax tree for the call, and runs <paramref name="body"/> over it.</summary>
    private static ValueTask<CallToolResult> WithLease<T>(McpToolCall call, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> contract, SyntaxBody<T> body, CancellationToken cancellationToken)
        where T : ISyntaxDocumentArguments =>
        call.WithWorkspaceAsync(
            contract,
            (args, workspace, token) => LeaseAndRun(call.Session.Engine, args, workspace, body, token),
            cancellationToken);

    private static async ValueTask<CallToolResult> LeaseAndRun<T>(GerrisEngine engine, T args, Workspace workspace, SyntaxBody<T> body, CancellationToken cancellationToken)
        where T : ISyntaxDocumentArguments
    {
        var opened = workspace.Documents.Open(args.Path);
        if (!opened.IsSuccess)
        {
            return McpResults.Failure(opened.Error);
        }

        var lease = await engine.Syntax.LeaseAsync(opened.Value.Document, cancellationToken).ConfigureAwait(false);
        if (!lease.IsSuccess)
        {
            return McpResults.Failure(lease.Error);
        }

        using (lease.Value)
        {
            return body(args, lease.Value, engine, cancellationToken);
        }
    }

    private static CallToolResult TreeBody(SyntaxTreeArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken)
    {
        var offset = args.Offset ?? 0;
        var limit = args.Limit ?? DefaultChildPage;
        if (offset < 0)
        {
            return Invalid("offset must be 0 or greater.");
        }

        if (limit is < 1 or > MaxChildPage)
        {
            return Invalid($"limit must be between 1 and {MaxChildPage}.");
        }

        var nodes = new SyntaxNodes(lease.Version, lease.Tree);
        var root = nodes.Root();
        if (!root.IsSuccess)
        {
            return McpResults.Failure(root.Error);
        }

        var children = nodes.Children(root.Value.Id, offset, limit);
        if (!children.IsSuccess)
        {
            return McpResults.Failure(children.Error);
        }

        var page = children.Value;
        return McpResults.Success(
            new SyntaxTreeResult(args.Path, lease.Version.Value, ToDto(root.Value), ToDtos(page.Nodes), page.Total, NextOffset(page)),
            SyntaxJsonContext.Default.SyntaxTreeResult);
    }

    private static CallToolResult NodeBody(SyntaxNodeArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken)
    {
        var node = new SyntaxNodes(lease.Version, lease.Tree).Get(args.NodeId);
        return node.IsSuccess
            ? McpResults.Success(new SyntaxNodeResult(args.Path, lease.Version.Value, ToDto(node.Value)), SyntaxJsonContext.Default.SyntaxNodeResult)
            : McpResults.Failure(node.Error);
    }

    private static CallToolResult ParentBody(SyntaxNodeArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken)
    {
        var parent = new SyntaxNodes(lease.Version, lease.Tree).Parent(args.NodeId);
        return parent.IsSuccess
            ? McpResults.Success(
                new SyntaxParentResult(args.Path, lease.Version.Value, parent.Value is null ? null : ToDto(parent.Value)),
                SyntaxJsonContext.Default.SyntaxParentResult)
            : McpResults.Failure(parent.Error);
    }

    private static CallToolResult EnclosingBody(EnclosingArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken)
    {
        var length = args.Length ?? 0;
        if (args.Offset < 0 || length < 0 || length > int.MaxValue - args.Offset)
        {
            return Invalid("offset and length must be 0 or greater, and the range must fit in an integer.");
        }

        var node = new SyntaxNodes(lease.Version, lease.Tree).Enclosing(TextRange.FromStartLength(args.Offset, length));
        return node.IsSuccess
            ? McpResults.Success(new SyntaxNodeResult(args.Path, lease.Version.Value, ToDto(node.Value)), SyntaxJsonContext.Default.SyntaxNodeResult)
            : McpResults.Failure(node.Error);
    }

    private static CallToolResult ChildrenBody(ChildNodesArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken)
    {
        var offset = args.Offset ?? 0;
        var limit = args.Limit ?? DefaultChildPage;
        if (offset < 0)
        {
            return Invalid("offset must be 0 or greater.");
        }

        if (limit is < 1 or > MaxChildPage)
        {
            return Invalid($"limit must be between 1 and {MaxChildPage}.");
        }

        var page = new SyntaxNodes(lease.Version, lease.Tree).Children(args.NodeId, offset, limit);
        return page.IsSuccess
            ? McpResults.Success(
                new SyntaxChildrenResult(args.Path, lease.Version.Value, ToDtos(page.Value.Nodes), page.Value.Offset, page.Value.Total, NextOffset(page.Value)),
                SyntaxJsonContext.Default.SyntaxChildrenResult)
            : McpResults.Failure(page.Error);
    }

    private static CallToolResult QueryBody(QuerySyntaxArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken)
    {
        var matchLimit = args.MatchLimit ?? SyntaxQuery.DefaultMatchLimit;
        var maxCaptures = args.MaxCaptures ?? MaxCapturesLimit;
        if (args.Query.Length == 0 || args.Query.Length > MaxQueryLength)
        {
            return Invalid($"query must be between 1 and {MaxQueryLength} characters.");
        }

        if (matchLimit is < 1 or > MaxMatchLimit)
        {
            return Invalid($"matchLimit must be between 1 and {MaxMatchLimit}.");
        }

        if (maxCaptures is < 1 or > MaxCapturesLimit)
        {
            return Invalid($"maxCaptures must be between 1 and {MaxCapturesLimit}.");
        }

        var compiled = SyntaxQuery.Compile(engine.Syntax.Grammars, lease.Tree.GrammarId, args.Query);
        if (!compiled.IsSuccess)
        {
            return McpResults.Failure(compiled.Error);
        }

        using var query = compiled.Value;
        var result = query.Execute(lease.Tree, null, maxCaptures, matchLimit, cancellationToken);
        if (!result.IsSuccess)
        {
            return McpResults.Failure(result.Error);
        }

        var captures = result.Value.Captures.Select(ToDto).ToList();
        return Page(args.Cursor, PageFingerprint(lease, args.Query), captures, SyntaxJsonContext.Default.SyntaxCaptureDto, out var page, out var failure)
            ? McpResults.Success(
                new SyntaxQueryPage(args.Path, lease.Version.Value, result.Value.Truncated, result.Value.MatchLimitExceeded, page.Items, page.NextCursor),
                SyntaxJsonContext.Default.SyntaxQueryPage)
            : McpResults.Failure(failure);
    }

    private static CallToolResult ErrorsBody(SyntaxListArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken) =>
        FindingsBody(args, lease, cancellationToken, keep: finding => finding.Kind != SyntaxFindingKind.Comment);

    private static CallToolResult CommentsBody(SyntaxListArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken) =>
        FindingsBody(args, lease, cancellationToken, keep: finding => finding.Kind == SyntaxFindingKind.Comment);

    private static CallToolResult FindingsBody(SyntaxListArgs args, SyntaxLease lease, CancellationToken cancellationToken, Func<SyntaxFinding, bool> keep)
    {
        var findings = SyntaxFindings.Extract(lease.Tree, SyntaxFindings.DefaultMaxFindings, cancellationToken);
        if (!findings.IsSuccess)
        {
            return McpResults.Failure(findings.Error);
        }

        var items = findings.Value.Findings.Where(keep).Select(ToDto).ToList();
        return Page(args.Cursor, PageFingerprint(lease, string.Empty), items, SyntaxJsonContext.Default.SyntaxFindingDto, out var page, out var failure)
            ? McpResults.Success(
                new SyntaxFindingsResult(args.Path, lease.Version.Value, page.Items, findings.Value.Truncated, page.NextCursor),
                SyntaxJsonContext.Default.SyntaxFindingsResult)
            : McpResults.Failure(failure);
    }

    private static CallToolResult TokensBody(SyntaxTokensArgs args, SyntaxLease lease, GerrisEngine engine, CancellationToken cancellationToken)
    {
        TextRange? range = null;
        if (args.Start.HasValue != args.Length.HasValue)
        {
            return Invalid("start and length must be given together.");
        }

        if (args.Start is { } start && args.Length is { } length)
        {
            if (start < 0 || length < 0 || length > int.MaxValue - start)
            {
                return Invalid("start and length must be 0 or greater, and the range must fit in an integer.");
            }

            range = TextRange.FromStartLength(start, length);
        }

        var highlighted = engine.Syntax.Highlighter.Highlight(lease.Tree, range, cancellationToken);
        if (!highlighted.IsSuccess)
        {
            return McpResults.Failure(highlighted.Error);
        }

        var tokens = highlighted.Value.Spans.Select(ToDto).ToList();
        var fingerprint = PageFingerprint(lease, range?.ToString() ?? "whole");
        return Page(args.Cursor, fingerprint, tokens, SyntaxJsonContext.Default.SyntaxTokenDto, out var page, out var failure)
            ? McpResults.Success(
                new SyntaxTokensResult(args.Path, lease.Version.Value, page.Items, page.NextCursor),
                SyntaxJsonContext.Default.SyntaxTokensResult)
            : McpResults.Failure(failure);
    }

    private static async ValueTask<CallToolResult> LanguagesAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var args = call.Bind(SyntaxJsonContext.Default.SupportedLanguagesArgs);
        if (!args.IsSuccess)
        {
            return McpResults.Failure(args.Error);
        }

        var engine = call.Session.Engine;
        var languages = new List<SupportedLanguageDto>(engine.Languages.Languages.Count);
        foreach (var definition in engine.Languages.Languages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var available = definition.Grammar is { } grammar && engine.Syntax.Grammars.Acquire(grammar) is { IsSuccess: true, Value: var lease } && Dispose(lease);
            languages.Add(new SupportedLanguageDto(definition.Id, definition.DisplayName, definition.Extensions, definition.Grammar, available));
        }

        var page = McpPaging.Items(languages, "languages", args.Value.Cursor, SyntaxJsonContext.Default.SupportedLanguageDto);
        return page.IsSuccess
            ? McpResults.Success(new SupportedLanguagesResult(page.Value.Items, page.Value.NextCursor), SyntaxJsonContext.Default.SupportedLanguagesResult)
            : McpResults.Failure(page.Error);
    }

    /// <summary>Pages <paramref name="items"/> with <see cref="McpPaging"/>; false with the error when the cursor or first item is invalid.</summary>
    private static bool Page<T>(
        string? cursor,
        string fingerprint,
        IReadOnlyList<T> items,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> itemType,
        out McpPage<T> page,
        out OperationError failure)
    {
        var result = McpPaging.Items(items, fingerprint, cursor, itemType);
        page = result.IsSuccess ? result.Value : null!;
        failure = result.IsSuccess ? default! : result.Error;
        return result.IsSuccess;
    }

    /// <summary>A cursor names the tree version it was issued for, so a changed document restarts the listing.</summary>
    private static string PageFingerprint(SyntaxLease lease, string detail) => $"{lease.Version}:{detail}";

    private static SyntaxNodeDto ToDto(SyntaxNodeInfo node) =>
        new(node.Id, node.Type, node.IsNamed, node.IsError, node.IsMissing, node.HasError, node.Range.Start, node.Range.Length, node.ChildCount, node.FieldName);

    private static List<SyntaxNodeDto> ToDtos(IReadOnlyList<SyntaxNodeInfo> nodes)
    {
        var dtos = new List<SyntaxNodeDto>(nodes.Count);
        foreach (var node in nodes)
        {
            dtos.Add(ToDto(node));
        }

        return dtos;
    }

    private static int? NextOffset(SyntaxNodePage page) =>
        page.Offset + page.Nodes.Count < page.Total ? page.Offset + page.Nodes.Count : null;

    private static SyntaxCaptureDto ToDto(SyntaxCapture capture) =>
        new(capture.Name, capture.NodeType, capture.Range.Start, capture.Range.Length, capture.PatternIndex, capture.MatchIndex);

    private static SyntaxFindingDto ToDto(SyntaxFinding finding) =>
        new(KindName(finding.Kind), finding.NodeType, finding.Range.Start, finding.Range.Length);

    private static SyntaxTokenDto ToDto(DocumentHighlightSpan span) => new(span.Start, span.Length, span.Category.ToString());

    private static string KindName(SyntaxFindingKind kind) => kind switch
    {
        SyntaxFindingKind.Error => "error",
        SyntaxFindingKind.Missing => "missing",
        _ => "comment",
    };

    private static bool Dispose(IDisposable disposable)
    {
        disposable.Dispose();
        return true;
    }

    private static CallToolResult Invalid(string message) =>
        McpResults.Failure(new OperationError(ErrorCodes.InvalidArgument, message));
}
