using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Gerris.Languages.Syntax;

/// <summary>
/// The query functions of the Tree-sitter C API (core 0.26, <c>api.h</c>) that <see cref="SyntaxQuery"/> needs beyond
/// TreeSitter.DotNet: the binding reports a rejected query only as an exception message whose index is the UTF-8 byte
/// offset halved, and keeps the error kind internal, so a rejected query is compiled once more here to read
/// <c>error_offset</c> and <c>error_type</c>. Same <c>tree-sitter</c> library as the binding and <see cref="TreeSitterNative"/>.
/// </summary>
internal static unsafe partial class TreeSitterQueryNative
{
    private const string Library = "tree-sitter";

    // TSQueryError
    internal const int ErrorNone = 0;
    internal const int ErrorSyntax = 1;
    internal const int ErrorNodeType = 2;
    internal const int ErrorField = 3;
    internal const int ErrorCapture = 4;
    internal const int ErrorStructure = 5;
    internal const int ErrorLanguage = 6;

    /// <param name="language">The <c>TSLanguage*</c> the query is for.</param>
    /// <param name="source">The query text as UTF-8.</param>
    /// <param name="sourceLength">Length of <paramref name="source"/> in bytes.</param>
    /// <param name="errorOffset">Receives the UTF-8 byte offset of the error when the result is 0.</param>
    /// <param name="errorType">Receives the <c>TSQueryError</c> when the result is 0.</param>
    /// <returns>The new <c>TSQuery*</c> (delete it with <see cref="ts_query_delete"/>), or 0 when the query is invalid.</returns>
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nint ts_query_new(nint language, byte* source, uint sourceLength, uint* errorOffset, int* errorType);

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void ts_query_delete(nint query);
}
