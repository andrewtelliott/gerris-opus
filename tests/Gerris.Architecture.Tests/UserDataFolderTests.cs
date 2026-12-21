using Gerris.Engine;

namespace Gerris.Architecture.Tests;

/// <summary>G-286: a test process never resolves the per-user folder into the user's profile.</summary>
[TestClass]
public sealed class UserDataFolderTests
{
    [TestMethod]
    public void Path_InTestProcess_IsUnderTempDirectory()
    {
        var folder = UserDataFolder.Path;

        StringAssert.StartsWith(folder, Path.GetTempPath());
    }
}
