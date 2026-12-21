using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Read-only MCP resources for the files of the session's current workspace (G-281). Gated by the Read scope through
/// the <c>list_resources</c> and <c>read_resource</c> catalog entries.
/// </summary>
/// <remarks>
/// <para>
/// <b>URI form</b>: <c>gerris://workspace/{path}[?version=N]</c>. The path is workspace-relative; every segment is
/// percent-encoded on its own (<c>/</c> separates segments and is never escaped). A decoded segment that is empty,
/// <c>.</c>, <c>..</c>, or contains <c>/</c>, <c>\</c> or NUL is <c>invalid_argument</c>, and a path that resolves
/// outside the workspace is <c>outside_workspace</c>. The only query parameter is <c>version</c>, a document version.
/// </para>
/// <para>
/// <b>Contents</b>: an open document is read as its live text, unsaved edits included; <c>version</c> must equal the
/// document's current version, else <c>stale_version</c>. A file that is not open is read from disk; <c>version</c>
/// on it is <c>invalid_state</c>. A text file is returned as <c>text/plain</c>. A file the loader refuses as binary is
/// returned as a base64 blob (<c>application/octet-stream</c>) when it fits <see cref="MaxBlobBytes"/>.
/// </para>
/// <para>
/// <b>Size</b>: a response carries at most <see cref="McpPaging.MaxPageBytes"/> bytes of JSON. Larger text or blobs
/// are <c>limit_exceeded</c>; <c>resources/read</c> has no cursor, so a caller reads the range it needs with the
/// document tools instead.
/// </para>
/// <para>
/// <b>Listing</b>: <c>resources/list</c> pages the open documents of the workspace (sorted by path). Any other file
/// is reached through the template <c>resources/templates/list</c> advertises.
/// </para>
/// <para>
/// Failures reach the client as JSON-RPC errors whose message starts with the stable <see cref="ErrorCodes"/> code,
/// as tool errors do. <c>not_found</c> uses the MCP resource-not-found code.
/// </para>
/// </remarks>
public static class McpResources
{
    /// <summary>URI prefix of every workspace resource.</summary>
    public const string UriPrefix = "gerris://workspace/";

    /// <summary>The template <c>resources/templates/list</c> advertises for any workspace file.</summary>
    public const string UriTemplate = "gerris://workspace/{+path}{?version}";

    /// <summary>Largest raw file served as a blob; base64 of it, with the response envelope, stays within one page.</summary>
    public const int MaxBlobBytes = McpPaging.MaxPageBytes * 3 / 4 - 1024;

    private const string TextMime = "text/plain";
    private const string BlobMime = "application/octet-stream";
    private const string VersionKey = "version";

    /// <summary>One entry of <c>resources/list</c>; paged by <see cref="McpPaging"/>.</summary>
    public sealed record ResourceEntry(string Uri, string Name);

    /// <summary>The URI names this path; each segment is percent-encoded, so the path round-trips through <see cref="Parse"/>.</summary>
    public static string UriOf(string relativePath)
    {
        var segments = relativePath.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.EscapeDataString(segments[i]);
        }

        return UriPrefix + string.Join('/', segments);
    }

    /// <summary>Answers <c>resources/list</c>: a page of the open documents, sorted by path.</summary>
    public static ListResourcesResult ListResources(McpSession session, string? cursor)
    {
        var workspace = Authorize(session, "list_resources");
        var entries = workspace.Documents.OpenDocuments
            .Select(open => open.Location.Relative.Value)
            .Order(StringComparer.Ordinal)
            .Select(path => new ResourceEntry(UriOf(path), path.Split('/')[^1]))
            .ToList();
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries.Select(e => e.Uri)))));
        var page = McpPaging.Items(entries, version, cursor, McpResourceJsonContext.Default.ResourceEntry);
        if (!page.IsSuccess)
        {
            throw Refused(page.Error);
        }

        return new ListResourcesResult
        {
            Resources = page.Value.Items.Select(e => new Resource { Uri = e.Uri, Name = e.Name, MimeType = TextMime }).ToList(),
            NextCursor = page.Value.NextCursor,
        };
    }

    /// <summary>Answers <c>resources/templates/list</c>: the one template for any workspace file.</summary>
    public static ListResourceTemplatesResult ListTemplates(McpSession session)
    {
        Authorize(session, "list_resources");
        return new ListResourceTemplatesResult
        {
            ResourceTemplates =
            [
                new ResourceTemplate
                {
                    UriTemplate = UriTemplate,
                    Name = "workspace-file",
                    Description = "A workspace file or open document. Open documents are read as live text; version must match the document.",
                    MimeType = TextMime,
                },
            ],
        };
    }

    /// <summary>Answers <c>resources/read</c>. Errors are thrown as <see cref="McpProtocolException"/> (see the type remarks).</summary>
    public static ReadResourceResult Read(McpSession session, string uri)
    {
        var workspace = Authorize(session, "read_resource");
        var target = Parse(uri);
        if (!target.IsSuccess)
        {
            throw Refused(target.Error);
        }

        var resolved = workspace.Root.Resolve(target.Value.Path);
        if (!resolved.IsSuccess)
        {
            throw Refused(resolved.Error);
        }

        var open = workspace.Documents.Find(target.Value.Path);
        if (open is not null)
        {
            var (version, snapshot) = open.Document.Current;
            if (target.Value.Version is { } wanted && wanted != version.Value)
            {
                throw Refused(new OperationError(ErrorCodes.StaleVersion,
                    $"'{target.Value.Path}' is at version {version.Value}, not {wanted}.",
                    new Dictionary<string, string> { ["currentVersion"] = version.Value.ToString(CultureInfo.InvariantCulture) }));
            }

            return Text(uri, snapshot.GetText());
        }

        if (target.Value.Version is not null)
        {
            throw Refused(new OperationError(ErrorCodes.InvalidState,
                "A versioned resource names an open document; open it first or drop the version.",
                new Dictionary<string, string> { ["reason"] = "not_open" }));
        }

        if (!resolved.Value.Exists)
        {
            throw new McpProtocolException(
                $"{ErrorCodes.NotFound}: '{target.Value.Path}' does not exist.", McpErrorCode.ResourceNotFound);
        }

        var absolute = resolved.Value.Absolute.Value;
        var length = new FileInfo(absolute).Length;
        if (length > McpPaging.MaxPageBytes)
        {
            throw Refused(TooLarge(target.Value.Path, length));
        }

        var loaded = DocumentLoader.Load(absolute);
        if (loaded.IsSuccess)
        {
            var text = loaded.Value.Document.Snapshot.GetText();
            if (!FitsTextBlock(text))
            {
                throw Refused(TooLarge(target.Value.Path, length));
            }

            return Text(uri, text);
        }

        if (loaded.Error.Code != ErrorCodes.Unsupported)
        {
            throw Refused(loaded.Error);
        }

        if (length > MaxBlobBytes)
        {
            throw Refused(TooLarge(target.Value.Path, length));
        }

        return new ReadResourceResult
        {
            Contents =
            [
                new BlobResourceContents
                {
                    Uri = uri,
                    MimeType = BlobMime,
                    // The SDK writes the payload bytes as the JSON string, so they must already be the base64 text.
                    Blob = Encoding.ASCII.GetBytes(Convert.ToBase64String(File.ReadAllBytes(absolute))),
                },
            ],
        };
    }

    /// <summary>
    /// Parses a resource URI into a workspace-relative path and optional version. Segments are split before
    /// decoding, so an encoded <c>%2F</c> cannot create a separator, and a decoded <c>..</c> is refused here.
    /// </summary>
    internal static OperationResult<Target> Parse(string uri)
    {
        if (!uri.StartsWith(UriPrefix, StringComparison.Ordinal))
        {
            return Invalid($"'{uri}' is not a {UriPrefix} resource URI.");
        }

        var query = uri.IndexOf('?', StringComparison.Ordinal);
        var body = query < 0 ? uri[UriPrefix.Length..] : uri[UriPrefix.Length..query];
        if (body.Length == 0)
        {
            return Invalid("The resource URI names no file.");
        }

        var decoded = new List<string>();
        foreach (var raw in body.Split('/'))
        {
            var segment = Uri.UnescapeDataString(raw);
            if (segment is "" or "." or ".." || segment.IndexOfAny(['/', '\\', '\0']) >= 0)
            {
                return Invalid($"Path segment '{raw}' is not a plain file name.");
            }

            decoded.Add(segment);
        }

        long? version = null;
        if (query >= 0)
        {
            var parameter = uri[(query + 1)..];
            if (!parameter.StartsWith(VersionKey + "=", StringComparison.Ordinal)
                || !long.TryParse(parameter[(VersionKey.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                return Invalid($"Unsupported query '{parameter}'; only version=<number> is accepted.");
            }

            version = parsed;
        }

        return OperationResult.Success(new Target(string.Join('/', decoded), version));
    }

    /// <summary>A parsed resource URI: workspace-relative path and the optional document version.</summary>
    internal sealed record Target(string Path, long? Version);

    private static Workspace Authorize(McpSession session, string tool)
    {
        if (!McpToolCatalog.IsAllowed(tool, session.Scopes))
        {
            throw Refused(new OperationError(ErrorCodes.PermissionDenied, $"The session lacks the scope of '{tool}'."));
        }

        var description = session.GetWorkspace();
        if (!description.IsSuccess)
        {
            throw Refused(description.Error);
        }

        var workspace = session.Resolve(description.Value.WorkspaceId);
        if (!workspace.IsSuccess)
        {
            throw Refused(workspace.Error);
        }

        return workspace.Value;
    }

    private static ReadResourceResult Text(string uri, string text)
    {
        if (!FitsTextBlock(text))
        {
            throw Refused(new OperationError(ErrorCodes.LimitExceeded,
                $"The text is larger than {McpPaging.MaxPageBytes:N0} bytes once JSON-encoded; read a range with the document tools."));
        }

        return new ReadResourceResult
        {
            Contents = [new TextResourceContents { Uri = uri, MimeType = TextMime, Text = text }],
        };
    }

    // The SDK serializes the text with its default encoder, so the page budget is measured in that encoding.
    private static bool FitsTextBlock(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > McpPaging.MaxPageBytes)
        {
            return false;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(text);
        }

        return buffer.WrittenCount <= McpPaging.MaxPageBytes - 256;
    }

    private static OperationError TooLarge(string path, long length) =>
        new(ErrorCodes.LimitExceeded,
            $"'{path}' is {length:N0} bytes; resources are served up to {McpPaging.MaxPageBytes:N0} bytes of JSON.",
            new Dictionary<string, string> { ["bytes"] = length.ToString(CultureInfo.InvariantCulture) });

    private static OperationResult<Target> Invalid(string message) =>
        OperationResult<Target>.Failure(ErrorCodes.InvalidArgument, message);

    private static McpProtocolException Refused(OperationError error) =>
        new($"{error.Code}: {error.Message}", McpErrorCode.InvalidParams);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(McpResources.ResourceEntry))]
internal sealed partial class McpResourceJsonContext : JsonSerializerContext;
