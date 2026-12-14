using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Gerris.Languages.Tests.Syntax;

/// <summary>Asks the operating system (not Gerris) whether a native library is mapped into this process.</summary>
internal static class LoadedImages
{
    private const int RtldNoLoad = 0x10;

    /// <summary>macOS: <c>dlopen(path, RTLD_NOLOAD)</c> returns a handle only when dyld already has the image.</summary>
    [SupportedOSPlatform("macos")]
    public static bool Contains(string library)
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
