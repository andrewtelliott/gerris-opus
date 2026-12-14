using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// P/Invokes of this assembly pass blittable structs and raw pointers only (required for by-value structs in LibraryImport).
[assembly: DisableRuntimeMarshalling]

namespace Gerris.Languages.Syntax;

/// <summary>
/// The few Tree-sitter C functions (core 0.26, <c>api.h</c>) that TreeSitter.DotNet does not expose: the binding's
/// <c>Parser.Parse</c> cannot be interrupted, so cancellable parsing calls <c>ts_parser_parse_with_options</c>
/// directly. Both this class and the binding bind the same <c>tree-sitter</c> library, so trees created here are
/// ordinary trees for the binding. Struct layouts mirror <c>api.h</c> field for field.
/// </summary>
internal static unsafe partial class TreeSitterNative
{
    private const string Library = "tree-sitter";

    /// <summary><c>TSInputEncodingUTF16LE</c>: byte offsets are UTF-16 code units times two.</summary>
    internal const int EncodingUtf16LittleEndian = 1;

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nint ts_parser_new();

    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void ts_parser_delete(nint parser);

    /// <returns>0 when the language's ABI version is not supported by this core.</returns>
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial byte ts_parser_set_language(nint parser, nint language);

    /// <returns>The new <c>TSTree*</c>, or 0 when the progress callback stopped the parse.</returns>
    [LibraryImport(Library)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nint ts_parser_parse_with_options(nint parser, nint oldTree, TSInput input, TSParseOptions options);

    [StructLayout(LayoutKind.Sequential)]
    internal struct TSPoint
    {
        public uint Row;
        public uint Column;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TSInput
    {
        public void* Payload;
        public delegate* unmanaged[Cdecl]<void*, uint, TSPoint, uint*, byte*> Read;
        public int Encoding;
        public void* Decode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TSParseState
    {
        public void* Payload;
        public uint CurrentByteOffset;
        public byte HasError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TSParseOptions
    {
        public void* Payload;
        public delegate* unmanaged[Cdecl]<TSParseState*, byte> ProgressCallback;
    }
}
