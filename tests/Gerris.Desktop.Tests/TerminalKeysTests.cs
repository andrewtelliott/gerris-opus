using Avalonia.Input;
using Gerris.Desktop.Terminals;

namespace Gerris.Desktop.Tests;

[TestClass]
public sealed class TerminalKeysTests
{
    [TestMethod]
    public void Encode_EditingKeys_SendTheirControlBytes()
    {
        Assert.AreEqual("\r", TerminalKeys.Encode(Key.Enter, KeyModifiers.None, false));
        Assert.AreEqual("\x7f", TerminalKeys.Encode(Key.Back, KeyModifiers.None, false));
        Assert.AreEqual("\t", TerminalKeys.Encode(Key.Tab, KeyModifiers.None, false));
        Assert.AreEqual("\x1b[Z", TerminalKeys.Encode(Key.Tab, KeyModifiers.Shift, false));
        Assert.AreEqual("\x1b[3~", TerminalKeys.Encode(Key.Delete, KeyModifiers.None, false));
        Assert.AreEqual("\x1b[15~", TerminalKeys.Encode(Key.F5, KeyModifiers.None, false));
        Assert.AreEqual("\x1bOP", TerminalKeys.Encode(Key.F1, KeyModifiers.None, false));
    }

    [TestMethod]
    public void Encode_CursorKeys_FollowTheApplicationCursorMode()
    {
        Assert.AreEqual("\x1b[A", TerminalKeys.Encode(Key.Up, KeyModifiers.None, false));
        Assert.AreEqual("\x1bOA", TerminalKeys.Encode(Key.Up, KeyModifiers.None, true));
    }

    [TestMethod]
    public void Encode_ModifiedCursorKey_CarriesTheModifierParameter()
    {
        Assert.AreEqual("\x1b[1;5A", TerminalKeys.Encode(Key.Up, KeyModifiers.Control, false));
        Assert.AreEqual("\x1b[1;5A", TerminalKeys.Encode(Key.Up, KeyModifiers.Control, true));
    }

    [TestMethod]
    public void Encode_ControlLetters_MapToTheirControlCodes()
    {
        for (var offset = 0; offset < 26; offset++)
        {
            var key = Key.A + offset;
            Assert.AreEqual(((char)(1 + offset)).ToString(), TerminalKeys.Encode(key, KeyModifiers.Control, false), key.ToString());
        }
    }

    [TestMethod]
    public void Encode_PrintableLetterWithoutControl_IsLeftToTextInput()
    {
        Assert.IsNull(TerminalKeys.Encode(Key.A, KeyModifiers.None, false));
    }
}
