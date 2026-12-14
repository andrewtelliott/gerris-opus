namespace Gerris.Core.Results;

/// <summary>Stable machine-readable error codes shared by desktop, headless and MCP. Values never change once published.</summary>
public static class ErrorCodes
{
    public const string InvalidArgument = "invalid_argument";
    public const string NotFound = "not_found";
    public const string AlreadyExists = "already_exists";
    public const string StaleVersion = "stale_version";
    public const string Conflict = "conflict";
    public const string InvalidState = "invalid_state";
    public const string PermissionDenied = "permission_denied";
    public const string OutsideWorkspace = "outside_workspace";
    public const string Unsupported = "unsupported";
    public const string ProviderUnavailable = "provider_unavailable";
    public const string ProviderFailure = "provider_failure";
    public const string LimitExceeded = "limit_exceeded";
    public const string Cancelled = "cancelled";
    public const string Timeout = "timeout";
    public const string Internal = "internal";

    public static IReadOnlyList<string> All { get; } =
    [
        InvalidArgument, NotFound, AlreadyExists, StaleVersion, Conflict, InvalidState, PermissionDenied, OutsideWorkspace,
        Unsupported, ProviderUnavailable, ProviderFailure, LimitExceeded, Cancelled, Timeout, Internal,
    ];
}

/// <summary>A failure that is safe to show to users and agents: a stable code, a message and optional string details.</summary>
public sealed record OperationError(string Code, string Message, IReadOnlyDictionary<string, string>? Details = null)
{
    /// <summary>
    /// Converts an unexpected exception without leaking stack traces or inner exceptions: only the exception type
    /// name and the first line of its message survive.
    /// </summary>
    public static OperationError FromException(Exception exception)
    {
        var code = exception switch
        {
            OperationCanceledException => ErrorCodes.Cancelled,
            TimeoutException => ErrorCodes.Timeout,
            UnauthorizedAccessException => ErrorCodes.PermissionDenied,
            FileNotFoundException or DirectoryNotFoundException => ErrorCodes.NotFound,
            ArgumentException => ErrorCodes.InvalidArgument,
            NotSupportedException => ErrorCodes.Unsupported,
            _ => ErrorCodes.Internal,
        };
        var message = exception.Message;
        var newline = message.AsSpan().IndexOfAny('\r', '\n');
        if (newline >= 0)
        {
            message = message[..newline];
        }

        return new OperationError(code, $"{exception.GetType().Name}: {message}");
    }

    public override string ToString() => $"{Code}: {Message}";
}
