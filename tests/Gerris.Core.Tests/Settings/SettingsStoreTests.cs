using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Gerris.Core.Results;
using Gerris.Core.Settings;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Settings;

/// <summary>G-083: settings persistence with defaults, per-field validation, preserved unknown fields and atomic save.</summary>
[TestClass]
public sealed class SettingsStoreTests
{
    private const string FileName = "settings.json";

    [TestMethod]
    public void Load_MissingFileAndDirectory_ReturnsDefaultsAndCreatesNothing()
    {
        using var workspace = TempWorkspace.Create();
        var store = new SettingsStore(workspace.PathOf("absent/settings.json"));

        var load = store.Load();

        Assert.AreEqual(EditorSettings.Default, load.Settings);
        Assert.IsEmpty(load.Diagnostics);
        Assert.IsFalse(Directory.Exists(workspace.PathOf("absent")));
    }

    [TestMethod]
    public void Load_ValidFile_ReadsEveryBuiltInField()
    {
        var load = LoadText("""
            {
              "fontFamily": "Fira Code, monospace",
              "fontSize": 14.5,
              "theme": "Dark",
              "syntaxColors": { "Keyword": "#ff0000", "comment": "#00FF7f" }
            }
            """);

        Assert.IsEmpty(load.Diagnostics);
        Assert.AreEqual("Fira Code, monospace", load.Settings.FontFamily);
        Assert.AreEqual(14.5, load.Settings.FontSize);
        Assert.AreEqual(ThemePreference.Dark, load.Settings.Theme);
        Assert.HasCount(2, load.Settings.SyntaxColors);
        Assert.AreEqual("#ff0000", load.Settings.SyntaxColors["keyword"], "Category lookup ignores case.");
        Assert.AreEqual("#00FF7f", load.Settings.SyntaxColors["Comment"]);
        Assert.IsEmpty(load.Settings.Extra);
    }

    [TestMethod]
    public void Load_LanguageServerIdleTimeout_ReadsMinutesAndZeroMeansNever()
    {
        var load = LoadText("""{ "languageServer": { "idleTimeoutMinutes": 0 } }""");

        Assert.AreEqual(0, load.Settings.LanguageServerIdleTimeoutMinutes);
        Assert.IsEmpty(load.Diagnostics);
    }

    [TestMethod]
    public void Load_InvalidValues_AreReplacedByDefaultsWhileValidOnesSurvive()
    {
        var load = LoadText("""
            {
              "fontFamily": "Menlo",
              "fontSize": 500,
              "theme": "neon",
              "syntaxColors": { "Keyword": "red", "String": "#00ff00", "Number": 5 },
              "later": true
            }
            """);

        Assert.AreEqual("Menlo", load.Settings.FontFamily);
        Assert.AreEqual(EditorSettings.DefaultFontSize, load.Settings.FontSize);
        Assert.AreEqual(ThemePreference.System, load.Settings.Theme);
        CollectionAssert.AreEqual(new[] { "String" }, load.Settings.SyntaxColors.Keys.ToArray());
        Assert.AreEqual(JsonValueKind.True, load.Settings.Extra["later"].ValueKind);
        CollectionAssert.AreEquivalent(
            new[] { "fontSize", "theme", "syntaxColors.Keyword", "syntaxColors.Number" },
            load.Diagnostics.Select(d => d.Field).ToArray());
    }

    [TestMethod]
    [DataRow("""{"fontSize": 5.99}""", "fontSize", DisplayName = "font size just below the range")]
    [DataRow("""{"fontSize": 72.5}""", "fontSize", DisplayName = "font size above the range")]
    [DataRow("""{"fontSize": 1e999}""", "fontSize", DisplayName = "font size overflowing a double")]
    [DataRow("""{"fontSize": "12"}""", "fontSize", DisplayName = "font size as a string")]
    [DataRow("""{"languageServer": {"idleTimeoutMinutes": -1}}""", "languageServer.idleTimeoutMinutes", DisplayName = "idle timeout below zero")]
    [DataRow("""{"languageServer": {"idleTimeoutMinutes": 1441}}""", "languageServer.idleTimeoutMinutes", DisplayName = "idle timeout above one day")]
    [DataRow("""{"languageServer": {"idleTimeoutMinutes": 1.5}}""", "languageServer.idleTimeoutMinutes", DisplayName = "idle timeout fractional")]
    [DataRow("""{"languageServer": 5}""", "languageServer", DisplayName = "language server section not an object")]
    [DataRow("""{"fontSize": null}""", "fontSize", DisplayName = "font size null")]
    [DataRow("""{"fontFamily": 12}""", "fontFamily", DisplayName = "font family as a number")]
    [DataRow("""{"fontFamily": "  "}""", "fontFamily", DisplayName = "blank font family")]
    [DataRow("""{"fontFamily": "a\u0007b"}""", "fontFamily", DisplayName = "font family with a control character")]
    [DataRow("""{"theme": "blue"}""", "theme", DisplayName = "unknown theme")]
    [DataRow("""{"theme": 1}""", "theme", DisplayName = "theme as a number")]
    [DataRow("""{"syntaxColors": ["#ff0000"]}""", "syntaxColors", DisplayName = "palette as an array")]
    [DataRow("""{"syntaxColors": {"Keyword": "#12345"}}""", "syntaxColors.Keyword", DisplayName = "color too short")]
    [DataRow("""{"syntaxColors": {"Keyword": "#1234567"}}""", "syntaxColors.Keyword", DisplayName = "color too long")]
    [DataRow("""{"syntaxColors": {"Keyword": "#12345G"}}""", "syntaxColors.Keyword", DisplayName = "color with a non-hex digit")]
    [DataRow("""{"syntaxColors": {"Keyword": "ff0000"}}""", "syntaxColors.Keyword", DisplayName = "color without '#'")]
    [DataRow("""{"syntaxColors": {"Keyword": null}}""", "syntaxColors.Keyword", DisplayName = "color null")]
    public void Load_InvalidValue_IsRejectedWithOneDiagnosticNamingTheField(string json, string field)
    {
        var load = LoadText(json);

        Assert.AreEqual(EditorSettings.Default, load.Settings);
        Assert.HasCount(1, load.Diagnostics);
        Assert.AreEqual(field, load.Diagnostics[0].Field);
    }

    [TestMethod]
    [DataRow("6", 6d, DisplayName = "minimum")]
    [DataRow("72", 72d, DisplayName = "maximum")]
    public void Load_FontSizeAtRangeLimit_IsAccepted(string literal, double expected)
    {
        var load = LoadText("{\"fontSize\": " + literal + "}");

        Assert.IsEmpty(load.Diagnostics);
        Assert.AreEqual(expected, load.Settings.FontSize);
    }

    [TestMethod]
    [DataRow("", DisplayName = "zero bytes")]
    [DataRow(" \r\n\t", DisplayName = "whitespace only")]
    [DataRow("\uFEFF", DisplayName = "byte order mark only")]
    [DataRow("{}", DisplayName = "empty object")]
    public void Load_EmptyFile_ReturnsDefaultsWithoutDiagnostics(string content)
    {
        var load = LoadText(content);

        Assert.AreEqual(EditorSettings.Default, load.Settings);
        Assert.IsEmpty(load.Diagnostics);
    }

    [TestMethod]
    [DataRow("""{"fontSize": 14""", DisplayName = "truncated object")]
    [DataRow("not json at all", DisplayName = "plain text")]
    [DataRow("[1, 2]", DisplayName = "array root")]
    [DataRow("\"text\"", DisplayName = "string root")]
    [DataRow("""{"fontSize": 14} {"fontSize": 15}""", DisplayName = "two documents")]
    [DataRow("""{"a\uD800b": 1}""", DisplayName = "unpaired surrogate escape in a name")]
    [DataRow("""{"fontFamily": "\uDC00"}""", DisplayName = "unpaired surrogate escape in a value")]
    public void Load_CorruptFile_ReturnsDefaultsWithOneFileDiagnosticAndKeepsTheFile(string content)
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText(FileName, content);
        var before = File.ReadAllBytes(path);

        var load = new SettingsStore(path).Load();

        Assert.AreEqual(EditorSettings.Default, load.Settings);
        Assert.HasCount(1, load.Diagnostics);
        Assert.IsNull(load.Diagnostics[0].Field);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
    }

    [TestMethod]
    public void Load_FileThatIsNotUtf8_ReturnsDefaultsWithOneFileDiagnostic()
    {
        using var workspace = TempWorkspace.Create();
        var latin1 = workspace.WriteBytes("latin1.json", [.. Encoding.ASCII.GetBytes("{\"note\": \"caf"), 0xE9, .. Encoding.ASCII.GetBytes("\"}")]);
        var utf16 = workspace.WriteBytes("utf16.json", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("{\"fontSize\": 20}")]);

        foreach (var path in new[] { latin1, utf16 })
        {
            var load = new SettingsStore(path).Load();

            Assert.AreEqual(EditorSettings.Default, load.Settings, path);
            Assert.HasCount(1, load.Diagnostics);
            Assert.IsNull(load.Diagnostics[0].Field);
        }
    }

    [TestMethod]
    public void Load_Utf8ByteOrderMark_IsSkipped()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteBytes(FileName, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("{\"fontSize\": 20, \"theme\": \"light\"}")]);

        var load = new SettingsStore(path).Load();

        Assert.IsEmpty(load.Diagnostics);
        Assert.AreEqual(20d, load.Settings.FontSize);
        Assert.AreEqual(ThemePreference.Light, load.Settings.Theme);
    }

    [TestMethod]
    public void Load_CommentsAndTrailingCommas_AreTolerated()
    {
        var load = LoadText("""
            {
              // edited by hand
              "fontSize": 18, /* bigger */
              "theme": "light",
            }
            """);

        Assert.IsEmpty(load.Diagnostics);
        Assert.AreEqual(18d, load.Settings.FontSize);
        Assert.AreEqual(ThemePreference.Light, load.Settings.Theme);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Load_UnreadableFile_ReturnsDefaultsWithOneFileDiagnostic()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText(FileName, "{\"fontSize\": 20}");
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            var load = new SettingsStore(path).Load();

            Assert.AreEqual(EditorSettings.Default, load.Settings);
            Assert.HasCount(1, load.Diagnostics);
            Assert.IsNull(load.Diagnostics[0].Field);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void SaveAfterLoad_UnknownFields_ArePreservedWhileABuiltInFieldChanges()
    {
        const string original = """
            {
              "fontSize": 15,
              "session": { "workspace": "/w/proj", "tabs": ["a.cs", "b/ü.cs"], "active": 1, "cursor": { "line": 3, "column": 7 } },
              "zoom": 1.25,
              "telemetry": false,
              "nothing": null,
              "futureList": [1, "two", null, { "deep": [] }],
              "FontSize": "a differently cased name is not the built-in setting"
            }
            """;
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText(FileName, original);
        var store = new SettingsStore(path);
        var loaded = store.Load();
        Assert.IsEmpty(loaded.Diagnostics);
        var changed = loaded.Settings with { FontSize = 16 };

        var saved = store.Save(changed);

        Assert.IsTrue(saved.IsSuccess, saved.Error?.ToString());
        using var before = JsonDocument.Parse(original);
        using var after = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var property in before.RootElement.EnumerateObject().Where(p => p.Name != "fontSize"))
        {
            Assert.IsTrue(after.RootElement.TryGetProperty(property.Name, out var kept), $"'{property.Name}' was dropped.");
            Assert.IsTrue(JsonElement.DeepEquals(property.Value, kept), $"'{property.Name}' changed to {kept.GetRawText()}.");
        }

        Assert.AreEqual(16d, after.RootElement.GetProperty("fontSize").GetDouble());
        Assert.AreEqual(changed, new SettingsStore(path).Load().Settings);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Save_AllFieldsAndAHostSection_RoundTripThroughANewStore()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.PathOf(FileName);
        var settings = new EditorSettings
        {
            FontFamily = "游ゴシック + 'Symbols'",
            FontSize = 11.5,
            Theme = ThemePreference.Light,
            SyntaxColors = EditorSettings.Default.SyntaxColors.Add("Keyword", "#C586C0").Add("String", "#ce9178"),
            Extra = EditorSettings.Default.Extra.Add("session", Json("""{"activeFile": "src/Program.cs", "cursor": {"line": 41, "column": 9}}""")),
        };

        var saved = new SettingsStore(path).Save(settings);

        Assert.IsTrue(saved.IsSuccess, saved.Error?.ToString());
        var reloaded = new SettingsStore(path).Load();
        Assert.IsEmpty(reloaded.Diagnostics);
        Assert.AreEqual(settings, reloaded.Settings);
        Assert.AreEqual("游ゴシック + 'Symbols'", reloaded.Settings.FontFamily);
        Assert.AreEqual("#C586C0", reloaded.Settings.SyntaxColors["Keyword"]);
        Assert.AreEqual(41, reloaded.Settings.Extra["session"].GetProperty("cursor").GetProperty("line").GetInt32());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Save_FirstSaveIntoMissingDirectory_CreatesItAndRoundTripsDefaults()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.PathOf("new/nested/settings.json");

        var saved = new SettingsStore(path).Save(EditorSettings.Default);

        Assert.IsTrue(saved.IsSuccess, saved.Error?.ToString());
        var reloaded = new SettingsStore(path).Load();
        Assert.IsEmpty(reloaded.Diagnostics);
        Assert.AreEqual(EditorSettings.Default, reloaded.Settings);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Save_InvalidSettings_AreRefusedAndThePreviousFileIsKept()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.PathOf(FileName);
        var store = new SettingsStore(path);
        Assert.IsTrue(store.Save(EditorSettings.Default with { FontSize = 20 }).IsSuccess);
        var before = File.ReadAllBytes(path);
        var valid = EditorSettings.Default;
        (string Field, EditorSettings Candidate)[] invalid =
        [
            ("fontSize", valid with { FontSize = 5.5 }),
            ("fontSize", valid with { FontSize = 72.5 }),
            ("fontSize", valid with { FontSize = double.NaN }),
            ("fontFamily", valid with { FontFamily = " " }),
            ("fontFamily", valid with { FontFamily = new string('f', EditorSettings.MaxFontFamilyLength + 1) }),
            ("theme", valid with { Theme = (ThemePreference)42 }),
            ("syntaxColors.Keyword", valid with { SyntaxColors = valid.SyntaxColors.Add("Keyword", "#12345") }),
            ("theme", valid with { Extra = valid.Extra.Add("theme", Json("\"dark\"")) }),
        ];

        foreach (var (field, candidate) in invalid)
        {
            var result = store.Save(candidate);

            Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error?.Code, field);
            StringAssert.Contains(result.Error!.Message, field);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path), field);
        }

        var undefined = store.Save(valid with { Extra = valid.Extra.Add("section", default) });
        Assert.AreEqual(ErrorCodes.InvalidArgument, undefined.Error?.Code);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        CollectionAssert.AreEqual(new[] { path }, Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [DataRow(false, DisplayName = "the device fills up halfway through the temporary file")]
    [DataRow(true, DisplayName = "flushing the complete temporary file to disk fails")]
    public void Save_WriteFault_LeavesThePreviousFileIntactAndRemovesTheTemporaryFile(bool failOnFlush)
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.PathOf("config/settings.json");
        var previous = EditorSettings.Default with
        {
            FontSize = 20,
            Extra = EditorSettings.Default.Extra.Add("session", Json("""{"tabs": ["a.cs"]}""")),
        };
        Assert.IsTrue(new SettingsStore(path).Save(previous).IsSuccess);
        var before = File.ReadAllBytes(path);
        FaultyFileStream? temporary = null;
        var store = new SettingsStore(path, temp => temporary = new FaultyFileStream(temp, failOnFlush));

        var result = store.Save(previous with { FontSize = 30 });

        Assert.IsFalse(result.IsSuccess);
        StringAssert.Contains(result.Error!.Message, "Simulated");
        Assert.IsNotNull(temporary, "The store did not open its temporary file through the injected boundary.");
        Assert.IsTrue(temporary.Faulted);
        Assert.AreEqual(Path.GetDirectoryName(path), Path.GetDirectoryName(temporary.Name), "The temporary file must share the target's directory.");
        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        CollectionAssert.AreEqual(new[] { path }, Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!));
        Assert.AreEqual(previous, store.Load().Settings);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Save_WriteFaultOnTheFirstSave_LeavesNoFileBehind()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.PathOf("config/settings.json");
        var store = new SettingsStore(path, static temp => new FaultyFileStream(temp, failOnFlush: false));

        var result = store.Save(EditorSettings.Default);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsEmpty(Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!));
        Assert.AreEqual(EditorSettings.Default, store.Load().Settings);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Save_ReadOnlyDirectory_FailsWithPermissionDeniedAndKeepsTheFile()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText("locked/settings.json", "{\"fontSize\": 20}");
        var directory = Path.GetDirectoryName(path)!;
        var store = new SettingsStore(path);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = store.Save(EditorSettings.Default with { FontSize = 30 });

            Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error?.Code);
            Assert.AreEqual("{\"fontSize\": 20}", File.ReadAllText(path));
            Assert.AreEqual(20d, store.Load().Settings.FontSize);
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Save_ExistingFile_KeepsItsUnixPermissions()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText(FileName, "{}");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var saved = new SettingsStore(path).Save(EditorSettings.Default with { FontSize = 30 });

        Assert.IsTrue(saved.IsSuccess, saved.Error?.ToString());
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Save_SettingsFileIsASymbolicLink_WritesTheTargetAndKeepsTheLink()
    {
        using var workspace = TempWorkspace.Create();
        var real = workspace.WriteText("dotfiles/gerris.json", "{\"fontSize\": 20, \"kept\": true}");
        var link = Path.Combine(workspace.CreateDirectory("config"), FileName);
        File.CreateSymbolicLink(link, real);
        var store = new SettingsStore(link);

        var saved = store.Save(store.Load().Settings with { FontSize = 30 });

        Assert.IsTrue(saved.IsSuccess, saved.Error?.ToString());
        Assert.AreEqual(real, new FileInfo(link).LinkTarget, "The link itself must survive the save.");
        using var written = JsonDocument.Parse(File.ReadAllText(real));
        Assert.AreEqual(30d, written.RootElement.GetProperty("fontSize").GetDouble());
        Assert.AreEqual(JsonValueKind.True, written.RootElement.GetProperty("kept").ValueKind);
        CollectionAssert.AreEqual(new[] { real }, Directory.GetFileSystemEntries(Path.GetDirectoryName(real)!));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void SaveAndLoad_Concurrently_NeverExposeATornOrMixedFile()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.PathOf(FileName);
        var store = new SettingsStore(path);
        var variants = Enumerable.Range(0, 32).Select(Variant).ToArray();
        Assert.IsTrue(store.Save(variants[0]).IsSuccess);
        var saves = new OperationResult<Unit>[variants.Length];
        var loads = new SettingsLoad[variants.Length];

        Parallel.For(0, variants.Length, i =>
        {
            saves[i] = store.Save(variants[i]);
            loads[i] = store.Load();
        });

        Assert.IsTrue(saves.All(s => s.IsSuccess), string.Join(" | ", saves.Where(s => !s.IsSuccess).Select(s => s.Error!.ToString())));
        foreach (var load in loads.Append(new SettingsStore(path).Load()))
        {
            Assert.IsEmpty(load.Diagnostics);
            Assert.IsTrue(variants.Any(v => v.Equals(load.Settings)), "A load saw settings that no single save wrote.");
        }

        CollectionAssert.AreEqual(new[] { path }, Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!));

        // Font size and payload change together, so a file mixing two saves matches no variant.
        static EditorSettings Variant(int i) => EditorSettings.Default with
        {
            FontSize = 10 + i,
            Extra = EditorSettings.Default.Extra.Add("payload", Json($"\"{new string((char)('a' + (i % 26)), 20_000)}\"")),
        };
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void OversizedSettings_AreNeitherReadNorWritten()
    {
        using var workspace = TempWorkspace.Create();
        var huge = workspace.WriteText("huge.json", "{\"fontSize\": 20}" + new string(' ', SettingsStore.MaxFileBytes));

        var load = new SettingsStore(huge).Load();

        Assert.AreEqual(EditorSettings.Default, load.Settings);
        Assert.HasCount(1, load.Diagnostics);
        Assert.IsNull(load.Diagnostics[0].Field);

        var path = workspace.PathOf(FileName);
        var store = new SettingsStore(path);
        Assert.IsTrue(store.Save(EditorSettings.Default).IsSuccess);
        var before = File.ReadAllBytes(path);

        var result = store.Save(EditorSettings.Default with
        {
            Extra = EditorSettings.Default.Extra.Add("blob", Json($"\"{new string('x', SettingsStore.MaxFileBytes)}\"")),
        });

        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error?.Code);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
    }

    [TestMethod]
    public void Equality_ComparesDictionaryContentsNotInstances()
    {
        var one = EditorSettings.Default with
        {
            SyntaxColors = EditorSettings.Default.SyntaxColors.Add("Keyword", "#112233"),
            Extra = EditorSettings.Default.Extra.Add("section", Json("[1,{\"a\":null}]")),
        };
        var same = EditorSettings.Default with
        {
            SyntaxColors = EditorSettings.Default.SyntaxColors.Add("Keyword", "#112233"),
            Extra = EditorSettings.Default.Extra.Add("section", Json("[ 1, { \"a\": null } ]")),
        };

        Assert.AreEqual(one, same);
        Assert.AreEqual(one.GetHashCode(), same.GetHashCode());
        Assert.AreNotEqual(one, one with { SyntaxColors = one.SyntaxColors.SetItem("Keyword", "#112234") });
        Assert.AreNotEqual(one, one with { Extra = one.Extra.SetItem("section", Json("[1,{\"a\":0}]")) });
    }

    private static SettingsLoad LoadText(string content)
    {
        using var workspace = TempWorkspace.Create();
        return new SettingsStore(workspace.WriteText(FileName, content)).Load();
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// A real temporary file whose write or flush fails the way a full or failing device does: the bytes written
    /// before the fault are on disk when the store has to clean up.
    /// </summary>
    private sealed class FaultyFileStream(string path, bool failOnFlush) : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
    {
        public bool Faulted { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (failOnFlush)
            {
                base.Write(buffer, offset, count);
                return;
            }

            base.Write(buffer, offset, count / 2);
            base.Flush(flushToDisk: true);
            Faulted = true;
            throw new IOException("Simulated: no space left on device.");
        }

        public override void Flush(bool flushToDisk)
        {
            if (failOnFlush && flushToDisk)
            {
                Faulted = true;
                throw new IOException("Simulated: flush to disk failed.");
            }

            base.Flush(flushToDisk);
        }
    }
}
