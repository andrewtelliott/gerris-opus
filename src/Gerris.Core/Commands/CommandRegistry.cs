using System.Text.Json;
using System.Text.RegularExpressions;
using Gerris.Core.Results;

namespace Gerris.Core.Commands;

/// <summary>
/// Metadata of a registered command. <see cref="UiOnly"/> commands are invisible and not callable by restricted
/// callers. <see cref="RequiredScope"/> is an opaque scope name: the caller's <see cref="CommandContext.Allows"/>
/// decides it, so Core does not know the MCP scope model.
/// </summary>
public sealed record CommandDescriptor(string Id, string Title, string Category, string? RequiredScope = null, bool UiOnly = false);

/// <summary>
/// Who is invoking a command. <see cref="Allows"/> is null for an unrestricted caller (the desktop UI). A restricted
/// caller passes a predicate over scope names; the registry then hides <see cref="CommandDescriptor.UiOnly"/> commands
/// and denies commands whose <see cref="CommandDescriptor.RequiredScope"/> is not allowed. Handlers that invoke other
/// commands pass their context on, so nested invocations are checked the same way.
/// </summary>
public sealed record CommandContext(string Origin, Func<string, bool>? Allows = null)
{
    public static CommandContext Desktop { get; } = new("desktop");
}

public delegate ValueTask<OperationResult<JsonElement?>> CommandHandler(CommandContext context, JsonElement? arguments, CancellationToken cancellationToken);

/// <summary>
/// Single registry of commands shared by keyboard shortcuts, the command palette and MCP. Cancellation flows to
/// handlers and surfaces to the caller as <see cref="OperationCanceledException"/>; other handler failures become
/// structured errors.
/// </summary>
public sealed partial class CommandRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (CommandDescriptor Descriptor, CommandHandler Handler)> _commands = new(StringComparer.Ordinal);

    public OperationResult<Unit> Register(CommandDescriptor descriptor, CommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(handler);
        if (!IdPattern().IsMatch(descriptor.Id))
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument,
                $"Command id '{descriptor.Id}' must be dot-separated lowercase segments (e.g. 'gerris.file.save').");
        }

        if (!descriptor.UiOnly && string.IsNullOrWhiteSpace(descriptor.RequiredScope))
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument,
                $"Command '{descriptor.Id}' must declare a RequiredScope unless it is UiOnly.");
        }

        lock (_gate)
        {
            if (!_commands.TryAdd(descriptor.Id, (descriptor, handler)))
            {
                return OperationResult<Unit>.Failure(ErrorCodes.AlreadyExists, $"Command '{descriptor.Id}' is already registered.");
            }
        }

        return OperationResult.Success();
    }

    public IReadOnlyList<CommandDescriptor> List()
    {
        lock (_gate)
        {
            return [.. _commands.Values.Select(c => c.Descriptor).OrderBy(d => d.Id, StringComparer.Ordinal)];
        }
    }

    public CommandDescriptor? Find(string id)
    {
        lock (_gate)
        {
            return _commands.TryGetValue(id, out var command) ? command.Descriptor : null;
        }
    }

    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before or during the handler.</exception>
    public async ValueTask<OperationResult<JsonElement?>> InvokeAsync(string id, JsonElement? arguments, CommandContext context, CancellationToken cancellationToken)
    {
        CommandDescriptor descriptor;
        CommandHandler handler;
        lock (_gate)
        {
            if (!_commands.TryGetValue(id, out var command))
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, $"Unknown command '{id}'.");
            }

            (descriptor, handler) = command;
        }

        if (context.Allows is { } allows)
        {
            if (descriptor.UiOnly)
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, $"Unknown command '{id}'.");
            }

            if (string.IsNullOrWhiteSpace(descriptor.RequiredScope))
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.PermissionDenied, $"Command '{id}' declares no scope, so restricted callers cannot run it.");
            }

            if (!allows(descriptor.RequiredScope))
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.PermissionDenied, $"Command '{id}' needs the '{descriptor.RequiredScope}' scope.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await handler(context, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return OperationResult<JsonElement?>.Failure(OperationError.FromException(exception));
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9]*(?:[._-][a-z0-9]+)*$")]
    private static partial Regex IdPattern();
}
