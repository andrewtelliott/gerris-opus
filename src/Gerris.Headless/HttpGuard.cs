using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Gerris.Headless;

/// <summary>
/// Admission rules of the loopback HTTP host (G-239). A request is refused with 403 when its Host or Origin is not the
/// loopback name (DNS rebinding), and with 401 when its bearer credential is missing or wrong. The credential is compared
/// in constant time.
/// </summary>
public static class LoopbackHttpGuard
{
    /// <summary>The only host names a loopback client may address the server by.</summary>
    public static readonly string[] LoopbackHosts = ["127.0.0.1", "localhost"];

    /// <summary>The status code to refuse <paramref name="request"/> with, or null to admit it.</summary>
    public static int? Refuse(HttpRequest request, ReadOnlySpan<byte> expectedToken)
    {
        if (!LoopbackHosts.Contains(request.Host.Host, StringComparer.OrdinalIgnoreCase))
        {
            return StatusCodes.Status403Forbidden;
        }

        if (request.Headers.TryGetValue("Origin", out var origin) && !IsLoopbackOrigin(origin.ToString()))
        {
            return StatusCodes.Status403Forbidden;
        }

        return IsAuthorized(request, expectedToken) ? null : StatusCodes.Status401Unauthorized;
    }

    private static bool IsLoopbackOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && LoopbackHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    private const string BearerPrefix = "Bearer ";

    private static bool IsAuthorized(HttpRequest request, ReadOnlySpan<byte> expectedToken)
    {
        if (!request.Headers.TryGetValue("Authorization", out var header))
        {
            return false;
        }

        var value = header.ToString();
        if (!value.StartsWith(BearerPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var presented = Encoding.UTF8.GetBytes(value.AsSpan(BearerPrefix.Length).ToString());
        return CryptographicOperations.FixedTimeEquals(presented, expectedToken);
    }
}

/// <summary>The owner-only file the host hands its bearer credential to (G-239).</summary>
public static class OwnerOnlyTokenFile
{
    /// <summary>
    /// Creates a new file at <paramref name="path"/> (owner read and write only where the platform supports it) holding a
    /// random 256-bit credential, and returns that credential. Fails if the file already exists, so a credential file is
    /// never overwritten. The credential is never written anywhere else.
    /// </summary>
    public static string Create(string path)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(Encoding.UTF8.GetBytes(token));
        return token;
    }
}
