using Avalonia.Input;

namespace Gerris.Desktop.Terminals;

/// <summary>
/// Maps keys that send no text (arrows, editing keys, function keys, Ctrl+letter) to the xterm byte sequences a
/// terminal program expects. Printable text arrives through text input and is not mapped here.
/// </summary>
internal static class TerminalKeys
{
    /// <summary>
    /// The bytes to send for <paramref name="key"/> pressed with <paramref name="modifiers"/>, or null when the key
    /// sends nothing of its own. <paramref name="applicationCursor"/> selects the cursor-key form the program asked for (DECCKM).
    /// </summary>
    public static string? Encode(Key key, KeyModifiers modifiers, bool applicationCursor)
    {
        var control = (modifiers & KeyModifiers.Control) != 0;
        var shift = (modifiers & KeyModifiers.Shift) != 0;
        var parameter = 1 + (shift ? 1 : 0) + ((modifiers & KeyModifiers.Alt) != 0 ? 2 : 0) + (control ? 4 : 0);

        switch (key)
        {
            case Key.Enter:
                return "\r";
            case Key.Back:
                return "\x7f";
            case Key.Tab:
                return shift ? "\x1b[Z" : "\t";
            case Key.Escape:
                return "\x1b";
            case Key.Up:
                return Cursor('A');
            case Key.Down:
                return Cursor('B');
            case Key.Right:
                return Cursor('C');
            case Key.Left:
                return Cursor('D');
            case Key.Home:
                return Cursor('H');
            case Key.End:
                return Cursor('F');
            case Key.Insert:
                return Tilde(2);
            case Key.Delete:
                return Tilde(3);
            case Key.PageUp:
                return Tilde(5);
            case Key.PageDown:
                return Tilde(6);
            case Key.F1:
                return Function("\x1bOP", 'P');
            case Key.F2:
                return Function("\x1bOQ", 'Q');
            case Key.F3:
                return Function("\x1bOR", 'R');
            case Key.F4:
                return Function("\x1bOS", 'S');
            case Key.F5:
                return Tilde(15);
            case Key.F6:
                return Tilde(17);
            case Key.F7:
                return Tilde(18);
            case Key.F8:
                return Tilde(19);
            case Key.F9:
                return Tilde(20);
            case Key.F10:
                return Tilde(21);
            case Key.F11:
                return Tilde(23);
            case Key.F12:
                return Tilde(24);
            case Key.Space when control:
                return "\0";
        }

        if (control && key is >= Key.A and <= Key.Z)
        {
            return ((char)(1 + (key - Key.A))).ToString();
        }

        return null;

        string Cursor(char final) =>
            parameter > 1 ? $"\x1b[1;{parameter}{final}" : applicationCursor ? $"\x1bO{final}" : $"\x1b[{final}";

        string Tilde(int number) => parameter > 1 ? $"\x1b[{number};{parameter}~" : $"\x1b[{number}~";

        string Function(string plain, char final) => parameter > 1 ? $"\x1b[1;{parameter}{final}" : plain;
    }
}
