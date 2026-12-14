using System.Runtime.InteropServices;
using Gerris.Core.Results;
using Gerris.Platform.Native;
using TreeSitter;

namespace Gerris.Languages.Syntax;

/// <summary>
/// Loads Tree-sitter grammars on first use and unloads them when nothing uses them any more. A grammar is a native
/// library (<c>tree-sitter-&lt;id&gt;</c>, entry point <c>tree_sitter_&lt;id&gt;</c>) found by the
/// <see cref="NativeLibraryLocator"/>: only its probe directories are searched (the application directory by
/// default), never the workspace, and the id's character set rules out paths.
/// Every user holds a <see cref="GrammarLease"/>; all leases of one grammar share one handle, and disposing the last
/// one disposes the language and frees the library. Thread-safe.
/// </summary>
public sealed class GrammarStore(NativeLibraryLocator libraries)
{
    public const string GrammarUnavailable = "grammar_unavailable";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LoadedGrammar> _loaded = new(StringComparer.Ordinal);

    public GrammarStore()
        : this(NativeLibraryLocator.ForApplication)
    {
    }

    /// <summary>Ids of the grammars whose native library is loaded right now, sorted.</summary>
    public IReadOnlyList<string> Loaded
    {
        get
        {
            lock (_gate)
            {
                var ids = _loaded.Keys.ToArray();
                Array.Sort(ids, StringComparer.Ordinal);
                return ids;
            }
        }
    }

    /// <summary>
    /// Takes a lease on a grammar, loading it when it is not loaded. A grammar that is not installed (or was built
    /// for another platform) is <see cref="ErrorCodes.ProviderUnavailable"/> with
    /// <c>reason = grammar_unavailable</c>; callers fall back to plain text.
    /// </summary>
    public OperationResult<GrammarLease> Acquire(string grammarId)
    {
        if (!IsGrammarId(grammarId))
        {
            return OperationResult<GrammarLease>.Failure(ErrorCodes.InvalidArgument, $"'{grammarId}' is not a grammar id.");
        }

        lock (_gate)
        {
            if (!_loaded.TryGetValue(grammarId, out var grammar))
            {
                var loaded = Load(grammarId);
                if (!loaded.IsSuccess)
                {
                    return OperationResult<GrammarLease>.Failure(loaded.Error);
                }

                grammar = loaded.Value;
                _loaded.Add(grammarId, grammar);
            }

            grammar.Leases++;
            return OperationResult.Success(new GrammarLease(this, grammar));
        }
    }

    internal void Release(LoadedGrammar grammar)
    {
        lock (_gate)
        {
            if (--grammar.Leases > 0)
            {
                return;
            }

            _loaded.Remove(grammar.Id);
            grammar.Language.Dispose();
            NativeLibrary.Free(grammar.Library);
        }
    }

    private unsafe OperationResult<LoadedGrammar> Load(string grammarId)
    {
        var path = libraries.Resolve("tree-sitter-" + grammarId);
        if (!path.IsSuccess)
        {
            return Unavailable(grammarId, $"Grammar '{grammarId}' is not available: {path.Error.Message}");
        }

        if (!NativeLibrary.TryLoad(path.Value, out var library))
        {
            return Unavailable(grammarId, $"Grammar '{grammarId}' is not available: '{path.Value}' could not be loaded.");
        }

        var entryPoint = "tree_sitter_" + grammarId.Replace('-', '_');
        if (!NativeLibrary.TryGetExport(library, entryPoint, out var function))
        {
            NativeLibrary.Free(library);
            return Unavailable(grammarId, $"Grammar '{grammarId}' is not available: '{path.Value}' does not export '{entryPoint}'.");
        }

        var pointer = ((delegate* unmanaged[Cdecl]<nint>)function)();
        if (pointer == 0)
        {
            NativeLibrary.Free(library);
            return Unavailable(grammarId, $"Grammar '{grammarId}' is not available: '{entryPoint}' returned no language.");
        }

        return OperationResult.Success(new LoadedGrammar(grammarId, library, pointer, new Language(pointer)));
    }

    private static OperationResult<LoadedGrammar> Unavailable(string grammarId, string message) =>
        OperationResult<LoadedGrammar>.Failure(ErrorCodes.ProviderUnavailable, message,
            new Dictionary<string, string> { ["reason"] = GrammarUnavailable, ["grammar"] = grammarId });

    private static bool IsGrammarId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64 || id[0] is '-' or '_')
        {
            return false;
        }

        foreach (var c in id)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    internal sealed class LoadedGrammar(string id, nint library, nint pointer, Language language)
    {
        public string Id => id;

        public nint Library => library;

        /// <summary>The native <c>TSLanguage*</c>; valid while the library is loaded.</summary>
        public nint Pointer => pointer;

        public Language Language => language;

        public int Leases { get; set; }
    }
}

/// <summary>Keeps one grammar loaded. Dispose it when the tree, query or parser using the grammar is gone.</summary>
public sealed class GrammarLease : IDisposable
{
    private readonly GrammarStore _store;
    private GrammarStore.LoadedGrammar? _grammar;

    internal GrammarLease(GrammarStore store, GrammarStore.LoadedGrammar grammar)
    {
        _store = store;
        _grammar = grammar;
        GrammarId = grammar.Id;
    }

    public string GrammarId { get; }

    /// <summary>The shared language handle (the same instance for every lease of this grammar).</summary>
    /// <exception cref="ObjectDisposedException">The lease was disposed.</exception>
    public Language Language => Grammar.Language;

    internal nint Pointer => Grammar.Pointer;

    private GrammarStore.LoadedGrammar Grammar => _grammar ?? throw new ObjectDisposedException(nameof(GrammarLease), $"The lease on grammar '{GrammarId}' was released.");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _grammar, null) is { } grammar)
        {
            _store.Release(grammar);
        }
    }
}
