using Gerris.Headless;

namespace Gerris.Headless.Tests;

[TestClass]
public sealed class HeadlessArgumentsTests
{
    [TestMethod]
    public void TryParse_DataDirFlag_CarriesThePath()
    {
        var parsed = ServeOptions.TryParse(["--workspace", "ws", "--stdio", "--data-dir", "/var/gerris"], out var options);

        Assert.IsTrue(parsed);
        Assert.AreEqual("/var/gerris", options!.DataDirectory);
    }

    [TestMethod]
    public void TryParse_NoDataDirFlag_DataDirectoryIsNone()
    {
        var parsed = ServeOptions.TryParse(["--workspace", "ws", "--stdio"], out var options);

        Assert.IsTrue(parsed);
        Assert.IsNull(options!.DataDirectory);
    }

    [TestMethod]
    public void TryParse_DataDirWithoutValue_Refused()
    {
        var parsed = ServeOptions.TryParse(["--workspace", "ws", "--stdio", "--data-dir"], out var options);

        Assert.IsFalse(parsed);
        Assert.IsNull(options);
    }
}
