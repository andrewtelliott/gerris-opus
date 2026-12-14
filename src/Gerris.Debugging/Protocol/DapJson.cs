using System.Text.Encodings.Web;
using System.Text.Json;

namespace Gerris.Debugging.Protocol;

internal static class DapJson
{
    /// <summary>
    /// DAP content is UTF-8 JSON that is never embedded in HTML, so only the escapes JSON itself requires are
    /// written: non-ASCII text and quotes stay readable and compact.
    /// </summary>
    public static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
