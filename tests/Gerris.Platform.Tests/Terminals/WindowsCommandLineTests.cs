using Gerris.Platform.Terminals;

namespace Gerris.Platform.Tests.Terminals;

/// <summary>G-198: the command line and environment block handed to CreateProcessW (pure; runs on every OS).</summary>
[TestClass]
public sealed class WindowsCommandLineTests
{
    [TestMethod]
    public void Build_ArgumentsWithSpacesQuotesAndBackslashes_AreQuotedForTheStandardParser()
    {
        var line = WindowsCommandLine.Build(
            @"C:\Program Files\PowerShell\pwsh.exe",
            ["-NoLogo", "a b", "say \"hi\"", @"trail\", "", @"C:\dir with space\", "a\\\\\"b"]);

        Assert.AreEqual(
            "\"C:\\Program Files\\PowerShell\\pwsh.exe\" -NoLogo \"a b\" \"say \\\"hi\\\"\" trail\\ \"\" \"C:\\dir with space\\\\\" \"a\\\\\\\\\\\"b\"",
            line);
    }

    [TestMethod]
    public void Build_PlainExecutableWithoutArguments_IsLeftUnquoted()
    {
        Assert.AreEqual(@"C:\Windows\System32\cmd.exe", WindowsCommandLine.Build(@"C:\Windows\System32\cmd.exe", []));
    }

    [TestMethod]
    public void EnvironmentBlock_Variables_AreSortedIgnoringCaseAndDoubleNullTerminated()
    {
        var block = WindowsCommandLine.EnvironmentBlock(new Dictionary<string, string> { ["beta"] = "2", ["Alpha"] = "1 one", ["GAMMA"] = "" });

        Assert.AreEqual("Alpha=1 one\0beta=2\0GAMMA=\0\0", block);
    }
}
