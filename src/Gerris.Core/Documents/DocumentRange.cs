using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Documents;

/// <summary>Bounded reads of a document snapshot by UTF-16 offset and length.</summary>
public static class DocumentRange
{
    /// <summary>Longest range one read returns, in UTF-16 code units.</summary>
    public const int MaxLength = 1024 * 1024;

    /// <summary>
    /// The text of <paramref name="length"/> code units at <paramref name="offset"/>. Fails with
    /// <c>invalid_argument</c> when the range is out of bounds, longer than <see cref="MaxLength"/>, or cuts a
    /// surrogate pair at either end, since such text cannot be returned as a valid string.
    /// </summary>
    public static OperationResult<string> Read(TextSnapshot text, int offset, int length)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (offset < 0 || offset > text.Length)
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, $"offset must be between 0 and {text.Length}.");
        }

        if (length < 0 || length > MaxLength)
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, $"length must be between 0 and {MaxLength}.");
        }

        var end = (long)offset + length;
        if (end > text.Length)
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, $"The range ends past the document length of {text.Length}.");
        }

        if (SplitsSurrogatePair(text, offset) || SplitsSurrogatePair(text, (int)end))
        {
            return OperationResult<string>.Failure(ErrorCodes.InvalidArgument, "The range boundary splits a surrogate pair.");
        }

        return OperationResult.Success(text.GetText(offset, length));
    }

    // A boundary at `at` splits a pair when the code unit before it is a high surrogate and the one at it is a low one.
    private static bool SplitsSurrogatePair(TextSnapshot text, int at) =>
        at > 0 && at < text.Length && char.IsLowSurrogate(text[at]) && char.IsHighSurrogate(text[at - 1]);
}
