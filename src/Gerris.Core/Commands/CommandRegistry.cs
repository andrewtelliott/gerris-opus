using System.Text.Json;
using System.Text.RegularExpressions;
using Gerris.Core.Results;

namespace Gerris.Core.Commands;

/// <summary>Metadata of a registered command. <see cref="UiOnly"/> commands are never exposed to MCP (G-276).</summary>
public sealed record CommandDescriptor(string Id, string Title, string Category, string? RequiredScope = null, bool UiOnly = false);

/// <summary>Who is invoking a command; permission checks (G-288) use it.</summary>
public sealed record CommandContext(string Origin)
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
        CommandHandler handler;
        lock (_gate)
        {
            if (!_commands.TryGetValue(id, out var command))
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, $"Unknown command '{id}'.");
            }

            handler = command.Handler;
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
