using Avalonia.Input;
using Avalonia.Input.Platform;

namespace Gerris.Desktop.Editing;

/// <summary>
/// Maps key presses to editor actions through the platform's own hotkey configuration, so macOS gets Command and
/// Option where Windows gets Control (for example line start is Home everywhere and also Cmd+Left on macOS).
/// </summary>
internal static class EditorKeyMap
{
    /// <summary>The caret movement <paramref name="e"/> asks for, if any; <paramref name="extend"/> when it should extend the selection.</summary>
    public static CaretMotion? Motion(KeyEventArgs e, PlatformHotkeyConfiguration keys, out bool extend)
    {
        extend = (e.KeyModifiers & keys.SelectionModifiers) == keys.SelectionModifiers;
        if (Matches(keys.MoveCursorToTheStartOfDocument, e) || Matches(keys.MoveCursorToTheStartOfDocumentWithSelection, e))
        {
            return CaretMotion.DocumentStart;
        }

        if (Matches(keys.MoveCursorToTheEndOfDocument, e) || Matches(keys.MoveCursorToTheEndOfDocumentWithSelection, e))
        {
            return CaretMotion.DocumentEnd;
        }

        if (Matches(keys.MoveCursorToTheStartOfLine, e) || Matches(keys.MoveCursorToTheStartOfLineWithSelection, e))
        {
            return CaretMotion.LineStart;
        }

        if (Matches(keys.MoveCursorToTheEndOfLine, e) || Matches(keys.MoveCursorToTheEndOfLineWithSelection, e))
        {
            return CaretMotion.LineEnd;
        }

        var modifiers = e.KeyModifiers & ~keys.SelectionModifiers;
        if (modifiers == KeyModifiers.None)
        {
            return e.Key switch
            {
                Key.Left => CaretMotion.Left,
                Key.Right => CaretMotion.Right,
                Key.Up => CaretMotion.Up,
                Key.Down => CaretMotion.Down,
                Key.PageUp => CaretMotion.PageUp,
                Key.PageDown => CaretMotion.PageDown,
                _ => null,
            };
        }

        if (modifiers == keys.WholeWordTextActionModifiers)
        {
            return e.Key switch
            {
                Key.Left => CaretMotion.WordLeft,
                Key.Right => CaretMotion.WordRight,
                _ => null,
            };
        }

        // Mac keyboards usually lack Home and End: Command with the vertical arrows goes to the ends of the text.
        if (modifiers == KeyModifiers.Meta && keys.CommandModifiers == KeyModifiers.Meta)
        {
            return e.Key switch
            {
                Key.Up => CaretMotion.DocumentStart,
                Key.Down => CaretMotion.DocumentEnd,
                _ => null,
            };
        }

        return null;
    }

    public static bool Matches(List<KeyGesture> gestures, KeyEventArgs e)
    {
        foreach (var gesture in gestures)
        {
            if (gesture.Matches(e))
            {
                return true;
            }
        }

        return false;
    }
}
