using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The text clipboard the editor cuts, copies and pastes through: the operating system's in the application, an
/// in-memory one in automated tests.
/// </summary>
internal interface ITextClipboard
{
    /// <summary>The clipboard's text; null when it holds no text or cannot be read right now.</summary>
    Task<string?> GetTextAsync();

    /// <summary>Puts <paramref name="text"/> on the clipboard. False when the clipboard refused it (nothing was stored).</summary>
    Task<bool> SetTextAsync(string text);
}

/// <summary>The platform clipboard of the window that <paramref name="owner"/> is shown in.</summary>
internal sealed class PlatformTextClipboard(Visual owner) : ITextClipboard
{
    public async Task<string?> GetTextAsync()
    {
        if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard)
        {
            return null;
        }

        try
        {
            return await clipboard.TryGetTextAsync();
        }
#pragma warning disable CA1031 // Platform clipboards fail in platform-specific ways while another process holds them; the paste is then skipped.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    public async Task<bool> SetTextAsync(string text)
    {
        if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard)
        {
            return false;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            return true;
        }
#pragma warning disable CA1031 // As above; the caller keeps the text (a cut removes nothing) when the clipboard did not take it.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }
}
