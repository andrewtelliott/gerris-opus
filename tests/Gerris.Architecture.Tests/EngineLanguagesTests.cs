using Gerris.Desktop;
using Gerris.Headless;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-097: the editor-facing engine of both hosts answers from the registered language definitions.</summary>
[TestClass]
public sealed class EngineLanguagesTests
{
    [TestMethod]
    public void CreateEngine_DesktopAndHeadless_UseTheShippedDefinitionsForEditingSettings()
    {
        using var temp = TempWorkspace.Create();
        using var desktop = DesktopHost.CreateEngine(temp.PathOf("desktop"));
        using var headless = HeadlessHost.CreateEngine();

        foreach (var engine in new[] { desktop, headless })
        {
            Assert.IsEmpty(engine.Languages.Diagnostics, string.Join(Environment.NewLine, engine.Languages.Diagnostics));
            var csharp = engine.Languages.Detect("src/Program.cs");
            var python = engine.Languages.Detect("tools/build.py");
            Assert.AreEqual("csharp", csharp.Id);
            Assert.AreEqual("//", csharp.Comments.Line);
            Assert.AreEqual("python", python.Id);
            Assert.AreEqual("#", python.Comments.Line);
            Assert.Contains("{", csharp.Indentation.IncreaseAfter);
            Assert.Contains(":", python.Indentation.IncreaseAfter);
            Assert.AreEqual("plaintext", engine.Languages.Detect("LICENSE").Id);
        }
    }
}
