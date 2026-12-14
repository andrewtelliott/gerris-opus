using System.Diagnostics;
using Gerris.Fixtures;

const string usage = """
    usage:
      Gerris.Fixtures generate <kind> <empty-target-dir>   write a fixture and print its manifest
      Gerris.Fixtures manifest <kind>                      print the manifest without writing files
    kinds: EmptyWorkspace | MixedWebSolution | LargeFile | HundredThousandFileTree
    """;

if (args.Length < 2 || !Enum.TryParse<FixtureKind>(args[1], ignoreCase: true, out var kind))
{
    Console.Error.WriteLine(usage);
    return 2;
}

var stopwatch = Stopwatch.StartNew();
FixtureManifest manifest;
switch (args[0])
{
    case "generate" when args.Length == 3:
        manifest = FixtureGenerator.Generate(kind, args[2]);
        break;
    case "manifest" when args.Length == 2:
        manifest = FixtureGenerator.ComputeManifest(kind);
        break;
    default:
        Console.Error.WriteLine(usage);
        return 2;
}

Console.WriteLine(
    $"{kind}: files={manifest.FileCount} dirs={manifest.DirectoryCount} bytes={manifest.TotalBytes} " +
    $"sha256={manifest.ContentHash} elapsedMs={stopwatch.ElapsedMilliseconds}");
return 0;
