using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Gerris.Core.Results;
using Gerris.Platform.Native;
using Gerris.TestKit;

namespace Gerris.Platform.Tests.Native;

/// <summary>G-029: per-RID native library resolution with header verification and actionable errors.</summary>
[TestClass]
public sealed class NativeLibraryLocatorTests
{
    /// <summary>The restored TreeSitter.DotNet package ships real binaries for every RID; no download involved.</summary>
    private static readonly string TreeSitterPackage = Path.Combine(
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(RepoPaths.Root, ".nuget", "packages"),
        "treesitter.dotnet", "1.3.0");

    [TestMethod]
    [DataRow("osx-arm64", BinaryFormat.MachO, Architecture.Arm64, "libtree-sitter.dylib")]
    [DataRow("osx-x64", BinaryFormat.MachO, Architecture.X64, "libtree-sitter.dylib")]
    [DataRow("win-x64", BinaryFormat.PortableExecutable, Architecture.X64, "tree-sitter.dll")]
    [DataRow("win-arm64", BinaryFormat.PortableExecutable, Architecture.Arm64, "tree-sitter.dll")]
    [DataRow("linux-x64", BinaryFormat.Elf, Architecture.X64, "libtree-sitter.so")]
    [DataRow("linux-arm64", BinaryFormat.Elf, Architecture.Arm64, "libtree-sitter.so")]
    public void Resolve_KnownRid_ReturnsBinaryForThatOsAndCpu(string rid, BinaryFormat format, Architecture architecture, string fileName)
    {
        var locator = new NativeLibraryLocator([TreeSitterPackage]);

        var resolved = locator.Resolve("tree-sitter", RuntimeTarget.Parse(rid));

        Assert.IsTrue(resolved.IsSuccess, resolved.Error?.ToString());
        Assert.AreEqual(Path.Combine(TreeSitterPackage, "runtimes", rid, "native", fileName), resolved.Value);
        var info = NativeBinary.Inspect(resolved.Value);
        Assert.AreEqual(format, info.Format);
        CollectionAssert.AreEqual(new[] { architecture }, info.Architectures.ToArray());
    }

    [TestMethod]
    public void Resolve_OnlyWrongArchitecturePresent_ReturnsActionableUnsupportedError()
    {
        using var workspace = TempWorkspace.Create();
        var x64 = File.ReadAllBytes(Path.Combine(TreeSitterPackage, "runtimes", "osx-x64", "native", "libtree-sitter.dylib"));
        var planted = workspace.WriteBytes("runtimes/osx-arm64/native/libgrammar.dylib", x64);

        var result = new NativeLibraryLocator([workspace.Root]).Resolve("grammar", RuntimeTarget.Parse("osx-arm64"));

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, planted);
        StringAssert.Contains(result.Error.Message, "for X64");
        StringAssert.Contains(result.Error.Message, "Install a Arm64 build of 'grammar'");
    }

    [TestMethod]
    public void Resolve_WrongArchitectureFirstThenCompatible_SkipsToCompatibleBinary()
    {
        using var badDir = TempWorkspace.Create();
        badDir.WriteBytes("libtree-sitter.dylib", File.ReadAllBytes(Path.Combine(TreeSitterPackage, "runtimes", "osx-x64", "native", "libtree-sitter.dylib")));

        var resolved = new NativeLibraryLocator([badDir.Root, TreeSitterPackage]).Resolve("tree-sitter", RuntimeTarget.Parse("osx-arm64"));

        StringAssert.StartsWith(resolved.Value, TreeSitterPackage);
    }

    [TestMethod]
    public void Resolve_Missing_ReturnsNotFoundListingProbedPaths()
    {
        using var workspace = TempWorkspace.Create();

        var result = new NativeLibraryLocator([workspace.Root]).Resolve("absent", RuntimeTarget.Parse("win-arm64"));

        Assert.AreEqual(ErrorCodes.NotFound, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, Path.Combine(workspace.Root, "runtimes", "win-arm64", "native", "absent.dll"));
    }

    [TestMethod]
    public void Resolve_NonBinaryFile_IsReportedAsUnrecognized()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("libfake.so", "#!/bin/sh\necho not an ELF\n");

        var result = new NativeLibraryLocator([workspace.Root]).Resolve("fake", RuntimeTarget.Parse("linux-x64"));

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, "not a recognized native binary");
    }

    [TestMethod]
    public void Inspect_UniversalMachOHeader_ReportsEveryArchitecture()
    {
        using var workspace = TempWorkspace.Create();
        var fat = new byte[64];
        BinaryPrimitives.WriteUInt32BigEndian(fat, 0xCAFEBABE);
        BinaryPrimitives.WriteUInt32BigEndian(fat.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32BigEndian(fat.AsSpan(8), 0x01000007);
        BinaryPrimitives.WriteUInt32BigEndian(fat.AsSpan(28), 0x0100000C);
        var path = workspace.WriteBytes("libuniversal.dylib", fat);

        var info = NativeBinary.Inspect(path);

        Assert.AreEqual(BinaryFormat.MachO, info.Format);
        CollectionAssert.AreEquivalent(new[] { Architecture.X64, Architecture.Arm64 }, info.Architectures.ToArray());
    }

    [TestMethod]
    public void Current_MatchesProcessArchitecture()
    {
        Assert.AreEqual(RuntimeInformation.ProcessArchitecture, RuntimeTarget.Current.Architecture);
        Assert.AreEqual(RuntimeInformation.RuntimeIdentifier, RuntimeTarget.Current.Rid);
    }

    [TestMethod]
    [DataRow("osx")]
    [DataRow("osx-sparc")]
    public void Parse_MalformedOrUnsupportedRid_IsRejected(string rid)
    {
        Assert.ThrowsExactly<ArgumentException>(() => RuntimeTarget.Parse(rid));
    }
}
