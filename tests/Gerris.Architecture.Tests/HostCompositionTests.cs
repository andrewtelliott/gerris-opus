using System.Diagnostics;
using System.Text.Json;
using Gerris.Desktop;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-022: desktop and headless compose the same engine services; headless never loads UI assemblies.</summary>
[TestClass]
public sealed class HostCompositionTests
{
    [TestMethod]
    public void CreateEngine_DesktopAndHeadless_ResolveSameServiceImplementations()
    {
        using var temp = TempWorkspace.Create();
        using var desktop = DesktopHost.CreateEngine(temp.PathOf("desktop"));
        using var headless = HeadlessHost.CreateEngine(temp.PathOf("headless"));

        Assert.AreEqual(EngineHost.Desktop, desktop.Options.Host);
        Assert.AreEqual(EngineHost.Headless, headless.Options.Host);
        Assert.IsNotEmpty(desktop.DescribeServices());
        CollectionAssert.AreEqual(desktop.DescribeServices().ToList(), headless.DescribeServices().ToList());
    }

    [TestMethod]
    public void CreateEngine_EachCall_YieldsIndependentEngineState()
    {
        var first = HeadlessHost.CreateEngine();
        var second = HeadlessHost.CreateEngine();

        first.Events.Publish(new EngineEvent("test"));

        Assert.AreNotSame(first.Commands, second.Commands);
        Assert.AreEqual(1, first.Events.Latest);
        Assert.AreEqual(0, second.Events.Latest);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task HeadlessProcess_Describe_SameServicesAndNoUiAssembliesLoaded()
    {
        var executable = Path.Combine(RepoPaths.Root, "src", "Gerris.Headless", "bin", RepoPaths.Configuration, "net10.0",
            OperatingSystem.IsWindows() ? "gerris-headless.exe" : "gerris-headless");
        var psi = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("--describe");

        using var process = Process.Start(psi)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        using var json = JsonDocument.Parse(stdout);
        var services = json.RootElement.GetProperty("services").EnumerateArray()
            .Select(s => new ServiceDescription(s.GetProperty("name").GetString()!, s.GetProperty("implementation").GetString()!))
            .ToList();
        var assemblies = json.RootElement.GetProperty("loadedAssemblies").EnumerateArray().Select(a => a.GetString()!).ToList();

        Assert.AreEqual(0, process.ExitCode);
        Assert.AreEqual("Headless", json.RootElement.GetProperty("host").GetString());
        // The child has no --data-dir, so it is compared with an in-process headless engine that has none too.
        using var headless = HeadlessHost.CreateEngine();
        CollectionAssert.AreEqual(headless.DescribeServices().ToList(), services);
        Assert.Contains("Gerris.Engine", assemblies);
        Assert.IsEmpty(assemblies.Where(a => a.StartsWith("Avalonia", StringComparison.Ordinal) || a == "Gerris").ToList(),
            "Headless loaded UI assemblies: " + string.Join(", ", assemblies));
    }
}
