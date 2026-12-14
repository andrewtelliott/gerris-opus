using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gerris.Engine;

namespace Gerris.Headless;

public static class Program
{
    public const string Usage = """
        usage: gerris-headless [--version] [--help] [--describe]
          --describe   print the engine's services and loaded assemblies as JSON, then exit
        """;

    public static int Main(string[] args)
    {
        switch (args)
        {
            case ["--version"]:
                Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown");
                return 0;
            case ["--help"]:
                Console.WriteLine(Usage);
                return 0;
            case ["--describe"]:
                using (var engine = HeadlessHost.CreateEngine())
                {
                    var description = new HostDescription(
                        engine.Options.Host.ToString(),
                        engine.DescribeServices(),
                        [.. AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name ?? "?").Order(StringComparer.Ordinal)]);
                    Console.WriteLine(JsonSerializer.Serialize(description, HeadlessJson.Default.HostDescription));
                }

                return 0;
            default:
                Console.Error.WriteLine(Usage);
                return 2;
        }
    }
}

/// <summary>Headless composition: the shared engine with no UI in front of it.</summary>
public static class HeadlessHost
{
    public static GerrisEngine CreateEngine() => GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
}

public sealed record HostDescription(string Host, IReadOnlyList<ServiceDescription> Services, IReadOnlyList<string> LoadedAssemblies);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostDescription))]
internal sealed partial class HeadlessJson : JsonSerializerContext;
