[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Gerris.Fixtures.Tests;

[TestClass]
public sealed class FixtureGeneratorTests
{
    /// <summary>
    /// Pinned identities. A change here is a benchmark-fixture change: rerun baselines (G-002 methodology).
    /// </summary>
    private static readonly Dictionary<FixtureKind, FixtureManifest> Pinned = new()
    {
        [FixtureKind.EmptyWorkspace] = new(0, 0, 0, "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"),
        [FixtureKind.MixedWebSolution] = new(96, 36, 32456, "33824685c78ca02505e0112b0f18281b6ef1b7c05834d1bb3cdf2b13ff0195cc"),
        [FixtureKind.LargeFile] = new(1, 0, 104_857_600, "0841fd991c0a7906088ee4fb307dfede3fef3c2bb32b1ddaadd485cdf27c3b20"),
        [FixtureKind.HundredThousandFileTree] = new(100_000, 1_112, 8_890_332, "6fdacfdb2366b5007b95f5a328c0d496c230bbcc5043f28df548cca74ee5e269"),
    };

    [TestMethod]
    [DataRow(FixtureKind.EmptyWorkspace)]
    [DataRow(FixtureKind.MixedWebSolution)]
    [DataRow(FixtureKind.LargeFile)]
    [DataRow(FixtureKind.HundredThousandFileTree)]
    public void ComputeManifest_RepeatedRuns_MatchPinnedCountsSizesAndHash(FixtureKind kind)
    {
        var first = FixtureGenerator.ComputeManifest(kind);
        var second = FixtureGenerator.ComputeManifest(kind);

        Assert.AreEqual(first, second, "Generator output changed between runs (non-deterministic).");
        Assert.AreEqual(Pinned[kind], first);
    }

    [TestMethod]
    [DataRow(FixtureKind.EmptyWorkspace)]
    [DataRow(FixtureKind.MixedWebSolution)]
    [DataRow(FixtureKind.LargeFile)]
    [DataRow(FixtureKind.HundredThousandFileTree)]
    public void Generate_ToDisk_DiskContentMatchesPinnedManifest(FixtureKind kind)
    {
        var target = NewTempPath();
        try
        {
            var written = FixtureGenerator.Generate(kind, target);
            var onDisk = FixtureGenerator.ReadManifest(target);

            Assert.AreEqual(Pinned[kind], written);
            Assert.AreEqual(Pinned[kind], onDisk);
        }
        finally
        {
            DeleteTree(target);
        }
    }

    [TestMethod]
    public void Generate_LargeFile_IsExact100MiBOfAsciiWithLfOnly()
    {
        var target = NewTempPath();
        try
        {
            FixtureGenerator.Generate(FixtureKind.LargeFile, target);
            var path = Path.Combine(target, FixtureGenerator.LargeFileName);
            Assert.AreEqual(100L * 1024 * 1024, new FileInfo(path).Length);

            long lines = 0, carriageReturns = 0, nonAscii = 0;
            var last = (byte)0;
            using (var stream = File.OpenRead(path))
            {
                var buffer = new byte[1 << 16];
                int read;
                while ((read = stream.Read(buffer)) > 0)
                {
                    foreach (var b in buffer.AsSpan(0, read))
                    {
                        lines += b == '\n' ? 1 : 0;
                        carriageReturns += b == '\r' ? 1 : 0;
                        nonAscii += b > 0x7F ? 1 : 0;
                        last = b;
                    }
                }
            }

            Assert.AreEqual((byte)'\n', last);
            Assert.AreEqual(0, carriageReturns);
            Assert.AreEqual(0, nonAscii);
            Assert.IsGreaterThan(1_000_000, lines, "Expected a realistic line count (> 1M lines) for a 100 MiB source file.");
        }
        finally
        {
            DeleteTree(target);
        }
    }

    [TestMethod]
    public void Generate_MixedWebSolution_CoversEveryV1LanguageFamily()
    {
        var target = NewTempPath();
        try
        {
            FixtureGenerator.Generate(FixtureKind.MixedWebSolution, target);
            var names = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .ToList();
            string[] requiredSuffixes =
            [
                ".cs", ".cshtml", ".razor", ".html", ".css", ".scss", ".sass", ".less", ".js", ".ts", ".tsx", ".jsx",
                ".vue", ".py", ".sql", ".xml", ".xslt", ".json", ".yaml", ".md", ".ps1", ".sh", ".csproj", ".props",
                ".sln", ".slnx", "Dockerfile", ".toml", ".ini", ".env.example", ".txt",
            ];
            var missing = requiredSuffixes.Where(s => !names.Any(n => n!.EndsWith(s, StringComparison.Ordinal))).ToList();

            Assert.IsEmpty(missing, "Missing language families: " + string.Join(", ", missing));
        }
        finally
        {
            DeleteTree(target);
        }
    }

    [TestMethod]
    public void Generate_NonEmptyTarget_IsRejectedWithoutWriting()
    {
        var target = NewTempPath();
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "user data");
        try
        {
            Assert.ThrowsExactly<IOException>(() => FixtureGenerator.Generate(FixtureKind.MixedWebSolution, target));
            Assert.AreEqual(1, Directory.EnumerateFileSystemEntries(target).Count());
            Assert.AreEqual("user data", File.ReadAllText(Path.Combine(target, "keep.txt")));
        }
        finally
        {
            DeleteTree(target);
        }
    }

    private static string NewTempPath() =>
        Path.Combine(Path.GetTempPath(), "gerris-fixture-tests", Guid.NewGuid().ToString("N"));

    private static void DeleteTree(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
