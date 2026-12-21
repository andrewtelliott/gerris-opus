using Gerris.Core.Security;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-208: launch layers merge by precedence; displayed values are redacted while the process gets the real ones.</summary>
[TestClass]
public sealed class LaunchMergeTests
{
    [TestMethod]
    public void Merge_AllFourLayers_HigherLayerWinsPerVariable()
    {
        var inherited = Env(("A", "inherited"), ("B", "inherited"), ("C", "inherited"), ("D", "inherited"));
        var profile = Profile(new[] { "p" }, Env(("B", "profile"), ("C", "profile")));
        var command = Command(Array.Empty<string>(), Env(("C", "command")));
        var overrides = new LaunchOverrides(Environment: Env(("D", "explicit")));

        var merged = LaunchMerge.Merge(inherited, profile, command, overrides);

        Assert.AreEqual("inherited", merged.Environment["A"]);
        Assert.AreEqual("profile", merged.Environment["B"]);
        Assert.AreEqual("command", merged.Environment["C"]);
        Assert.AreEqual("explicit", merged.Environment["D"]);
    }

    [TestMethod]
    public void Merge_CommandArgumentsEmpty_KeepsProfileArguments()
    {
        var merged = LaunchMerge.Merge(Env(), Profile(new[] { "--profile" }, Env()), Command(Array.Empty<string>(), Env()), null);

        CollectionAssert.AreEqual(new[] { "--profile" }, merged.Arguments.ToArray());
    }

    [TestMethod]
    public void Merge_ExplicitArgumentsSet_ReplaceLowerArgumentsAsWhole()
    {
        var merged = LaunchMerge.Merge(Env(), Profile(new[] { "--profile" }, Env()), Command(new[] { "--command" }, Env()), new LaunchOverrides(new[] { "--explicit" }));

        CollectionAssert.AreEqual(new[] { "--explicit" }, merged.Arguments.ToArray());
    }

    [TestMethod]
    public void Merge_ExplicitEmptyArguments_ClearsLowerArguments()
    {
        var merged = LaunchMerge.Merge(Env(), Profile(new[] { "--profile" }, Env()), null, new LaunchOverrides(Array.Empty<string>()));

        Assert.AreEqual(0, merged.Arguments.Count);
    }

    [TestMethod]
    public void Display_SecretValuesRedactedButProcessEnvironmentKeepsRealValues()
    {
        var profile = Profile(
            new[] { "--password", "hunter2", "--connectionString=Server=db;Password=x", "--name=ok" },
            Env(("API_TOKEN", "real-token"), ("NAME", "visible")));

        var merged = LaunchMerge.Merge(Env(), profile, null, null);
        var display = merged.Display();

        Assert.AreEqual("real-token", merged.Environment["API_TOKEN"]);
        Assert.AreEqual("hunter2", merged.Arguments[1]);
        Assert.AreEqual(SecretRedactor.Marker, display.Environment["API_TOKEN"]);
        Assert.AreEqual("visible", display.Environment["NAME"]);
        CollectionAssert.AreEqual(
            new[] { "--password", SecretRedactor.Marker, "--connectionString=" + SecretRedactor.Marker, "--name=ok" },
            display.Arguments.ToArray());
    }

    [TestMethod]
    public void Display_SecretOptionFollowedByDashValue_RedactsTheValue()
    {
        var merged = LaunchMerge.Merge(Env(), Profile(new[] { "--password", "-abc123", "--name", "-x" }, Env()), null, null);

        CollectionAssert.AreEqual(
            new[] { "--password", SecretRedactor.Marker, "--name", "-x" },
            merged.Display().Arguments.ToArray());
    }

    [TestMethod]
    public void Display_UrlWithPassword_RedactsOnlyThePassword()
    {
        var profile = Profile(
            new[] { "https://user:pass@host/x", "--url=https://u:p@h", "https://host:8080/no-userinfo" },
            Env(("ENDPOINT", "https://me:hunter2@h")));

        var display = LaunchMerge.Merge(Env(), profile, null, null).Display();

        CollectionAssert.AreEqual(
            new[] { "https://user:[redacted]@host/x", "--url=https://u:[redacted]@h", "https://host:8080/no-userinfo" },
            display.Arguments.ToArray());
        Assert.AreEqual("https://me:[redacted]@h", display.Environment["ENDPOINT"]);
    }

    [TestMethod]
    public void Display_InheritedVariables_NotShown()
    {
        var merged = LaunchMerge.Merge(Env(("PATH", "/usr/bin"), ("HOME", "/home/me")), null, null, null);

        Assert.AreEqual(0, merged.Display().Environment.Count);
        Assert.AreEqual("/usr/bin", merged.Environment["PATH"]);
    }

    [TestMethod]
    [DataRow("API_TOKEN", true)]
    [DataRow("db_connection-string", true)]
    [DataRow("ClientSecret", true)]
    [DataRow("PASSWD", true)]
    [DataRow("ACCESS_KEY_ID", true)]
    [DataRow("apiKey", true)]
    [DataRow("API_KEY", true)]
    [DataRow("NAME", false)]
    [DataRow("PATH", false)]
    [DataRow("KEYBOARD", false)]
    [DataRow("MONKEY", false)]
    public void IsSecretName_VariousSpellings_MatchesMarkers(string name, bool expected)
    {
        Assert.AreEqual(expected, SecretRedactor.IsSecretName(name));
    }

    [TestMethod]
    public void Merge_ProfileApplicationUrls_SetAspnetcoreUrlsAtProfileLayer()
    {
        var profile = new LaunchProfile("Web", [], new Dictionary<string, string>(), ["https://localhost:5001", "http://localhost:5000"]);

        var merged = LaunchMerge.Merge(Env(), profile, null, null);

        Assert.AreEqual("https://localhost:5001;http://localhost:5000", merged.Environment["ASPNETCORE_URLS"]);
        CollectionAssert.Contains(merged.Overridden.ToList(), "ASPNETCORE_URLS");
    }

    [TestMethod]
    public void Merge_ExplicitEnvironmentVariable_OverridesProfileApplicationUrls()
    {
        var profile = new LaunchProfile("Web", [], Env(("ASPNETCORE_URLS", "http://localhost:7000")), ["http://localhost:5000"]);

        var merged = LaunchMerge.Merge(Env(), profile, null, null);

        Assert.AreEqual("http://localhost:7000", merged.Environment["ASPNETCORE_URLS"]);
    }

    private static Dictionary<string, string> Env(params (string Name, string Value)[] pairs)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in pairs)
        {
            env[name] = value;
        }

        return env;
    }

    private static LaunchProfile Profile(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment) =>
        new("Web", arguments, environment, []);

    private static ExecutionCommand Command(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment) =>
        new()
        {
            Id = "command",
            Kind = ExecutionCommandKind.Run,
            Executable = "app",
            Arguments = arguments,
            Environment = environment,
        };
}
