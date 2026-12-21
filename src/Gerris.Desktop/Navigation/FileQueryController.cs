using Gerris.Core.Results;
using Gerris.Core.Search;

namespace Gerris.Desktop.Navigation;

/// <summary>The answer to one file-name query: the matches to list, or the error that stopped the search.</summary>
internal sealed record FileQueryResult(string Query, IReadOnlyList<FileNameMatch> Matches, bool Truncated, OperationError? Error);

/// <summary>
/// Runs file-name queries as the user types. Each <see cref="Update"/> cancels the search of the previous text, and a result
/// is published only if it belongs to the newest text, so a late answer to an old query never replaces the current list.
/// Must be called on the UI thread: results are published on the thread that called <see cref="Update"/>.
/// </summary>
internal sealed class FileQueryController(Func<string, CancellationToken, Task<OperationResult<FileNameSearchResult>>> search)
{
    /// <summary>The most matches a query publishes.</summary>
    public const int MaxResults = 50;

    private CancellationTokenSource? _cancellation;
    private int _generation;

    /// <summary>Raised with the result for the newest query text.</summary>
    public event Action<FileQueryResult>? Changed;

    /// <summary>Starts a search for <paramref name="text"/>, cancelling the search of the text before it. Blank text publishes an empty result without searching.</summary>
    public void Update(string text)
    {
        Cancel();
        var generation = ++_generation;
        if (string.IsNullOrWhiteSpace(text))
        {
            Changed?.Invoke(new FileQueryResult(text, [], false, null));
            return;
        }

        var cancellation = _cancellation = new CancellationTokenSource();
        _ = RunAsync(generation, text, cancellation.Token);
    }

    /// <summary>Cancels the search in flight and drops its result.</summary>
    public void Cancel()
    {
        _generation++;
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
    }

    private async Task RunAsync(int generation, string text, CancellationToken token)
    {
        OperationResult<FileNameSearchResult> result;
        try
        {
            result = await search(text, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (token.IsCancellationRequested || generation != _generation)
        {
            return;
        }

        Changed?.Invoke(result.IsSuccess
            ? new FileQueryResult(text, result.Value.Matches, result.Value.Truncated, null)
            : new FileQueryResult(text, [], false, result.Error));
    }
}
