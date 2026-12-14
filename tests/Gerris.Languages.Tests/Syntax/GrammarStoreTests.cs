using System.Runtime.InteropServices;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Syntax;
using Gerris.Platform.Native;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>G-099: grammars load on first use, leases share one handle, and the last release frees the native library.</summary>
[TestClass]
public sealed class GrammarStoreTests
{
    [TestMethod]
    public void Acquire_OneGrammar_LoadsOnlyThatGrammar()
    {
        var store = new GrammarStore();
        var registry = LanguageRegistry.Load(LanguageRegistry.BuiltInDirectory);

        Assert.IsGreaterThan(5, registry.Languages.Count(l => l.Grammar is not null));
        Assert.IsEmpty(store.Loaded, "Knowing about languages must not load any grammar.");

        using var lease = store.Acquire(registry.Detect("data.json").Grammar!).Value;

        CollectionAssert.AreEqual(new[] { "json" }, store.Loaded.ToList());
        Assert.IsGreaterThan(0, lease.Language.Symbols.Count);
    }

    [TestMethod]
    public void Acquire_SameGrammarRepeatedly_SharesOneHandleUntilTheLastLeaseIsDisposed()
    {
        var store = new GrammarStore();
        var first = store.Acquire("python").Value;
        var second = store.Acquire("python").Value;
        var language = first.Language;

        Assert.AreSame(language, second.Language);
        CollectionAssert.AreEqual(new[] { "python" }, store.Loaded.ToList());

        first.Dispose();
        first.Dispose();

        CollectionAssert.AreEqual(new[] { "python" }, store.Loaded.ToList(), "A grammar still in use must stay loaded.");
        Assert.IsGreaterThan(0, second.Language.Symbols.Count);
        Assert.ThrowsExactly<ObjectDisposedException>(() => first.Language);

        second.Dispose();

        Assert.IsEmpty(store.Loaded);
        Assert.ThrowsExactly<ObjectDisposedException>(() => language.AbiVersion, "The shared language handle must be disposed with the last lease.");

        using var again = store.Acquire("python").Value;
        Assert.AreNotSame(language, again.Language);
        Assert.AreEqual("python", again.Language.Name);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX)]
    public void Dispose_LastLease_UnloadsTheNativeLibraryFromTheProcess()
    {
        // A private copy of a grammar: no other test can hold this image, so its load state is this test's alone.
        using var directory = TempWorkspace.Create();
        var bundled = NativeLibraryLocator.ForApplication.Resolve("tree-sitter-json").Value;
        var library = Path.Combine(directory.Root, Path.GetFileName(bundled));
        File.Copy(bundled, library);
        var store = new GrammarStore(new NativeLibraryLocator([directory.Root]));

        Assert.IsFalse(IsLoadedInProcess(library), "Nothing may be loaded before the first request.");

        var first = store.Acquire("json").Value;
        var second = store.Acquire("json").Value;
        Assert.IsTrue(IsLoadedInProcess(library));

        first.Dispose();
        Assert.IsTrue(IsLoadedInProcess(library));

        second.Dispose();
        Assert.IsFalse(IsLoadedInProcess(library), "The native library is still mapped after the last lease was released.");
    }

    [TestMethod]
    public void Acquire_FromManyThreads_KeepsTheCountExact()
    {
        var store = new GrammarStore();

        Parallel.For(0, 400, _ =>
        {
            using var lease = store.Acquire("css").Value;
            Assert.AreEqual("css", lease.Language.Name);
        });

        Assert.IsEmpty(store.Loaded);
    }

    [TestMethod]
    [DataRow("verilog", DisplayName = "shipped by the package, not bundled by Gerris")]
    [DataRow("no-such-grammar", DisplayName = "unknown")]
    public void Acquire_GrammarThatIsNotBundled_ReportsGrammarUnavailable(string grammar)
    {
        var store = new GrammarStore();

        var result = store.Acquire(grammar);

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        Assert.AreEqual(GrammarStore.GrammarUnavailable, result.Error.Details!["reason"]);
        Assert.AreEqual(grammar, result.Error.Details["grammar"]);
        Assert.Contains(grammar, result.Error.Message);
        Assert.IsEmpty(store.Loaded);
    }

    [TestMethod]
    [DataRow("../tree-sitter-json")]
    [DataRow("/tmp/evil")]
    [DataRow("C-Sharp")]
    [DataRow("")]
    public void Acquire_IdThatIsNotAGrammarId_IsRejectedWithoutTouchingTheFileSystem(string grammar)
    {
        var result = new GrammarStore().Acquire(grammar);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Acquire_LibraryWithoutTheGrammarEntryPoint_ReportsUnavailableAndKeepsNothingLoaded()
    {
        using var directory = TempWorkspace.Create();
        var bundled = NativeLibraryLocator.ForApplication.Resolve("tree-sitter-json").Value;
        File.Copy(bundled, Path.Combine(directory.Root, RuntimeTarget.Current.FileName("tree-sitter-renamed")));
        var store = new GrammarStore(new NativeLibraryLocator([directory.Root]));

        var result = store.Acquire("renamed");

        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        Assert.Contains("tree_sitter_renamed", result.Error.Message);
        Assert.IsEmpty(store.Loaded);
    }

    private const int RtldNoLoad = 0x10;

    /// <summary>macOS: asks dyld whether the image is mapped, without loading it (RTLD_NOLOAD).</summary>
    private static bool IsLoadedInProcess(string library)
    {
        var handle = dlopen(library, RtldNoLoad);
        if (handle == 0)
        {
            return false;
        }

        _ = dlclose(handle);
        return true;
    }

    [DllImport("libSystem.B.dylib")]
    private static extern nint dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [DllImport("libSystem.B.dylib")]
    private static extern int dlclose(nint handle);
}
