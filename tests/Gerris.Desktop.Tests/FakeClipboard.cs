using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Tests;

/// <summary>An in-memory clipboard: answers at once unless <see cref="Busy"/> holds it back, and can refuse like a clipboard held by another process.</summary>
internal sealed class FakeClipboard : ITextClipboard
{
    /// <summary>What the clipboard holds; null means no text.</summary>
    public string? Text { get; set; }

    /// <summary>When true, reads return nothing and writes are refused.</summary>
    public bool Refuses { get; set; }

    /// <summary>When set, a write only completes once this completes.</summary>
    public TaskCompletionSource? Busy { get; set; }

    public int Writes { get; private set; }

    public Task<string?> GetTextAsync() => Task.FromResult(Refuses ? null : Text);

    public async Task<bool> SetTextAsync(string text)
    {
        if (Busy is { } busy)
        {
            await busy.Task;
        }

        if (Refuses)
        {
            return false;
        }

        Text = text;
        Writes++;
        return true;
    }
}
