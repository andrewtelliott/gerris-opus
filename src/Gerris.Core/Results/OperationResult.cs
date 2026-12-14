using System.Diagnostics.CodeAnalysis;

namespace Gerris.Core.Results;

/// <summary>The value of operations that succeed without producing data.</summary>
public readonly record struct Unit
{
    public static Unit Value => default;
}

/// <summary>Outcome of a shared service operation: either a value or an <see cref="OperationError"/>.</summary>
public readonly struct OperationResult<T>
{
    private readonly T? _value;

    private OperationResult(T? value, OperationError? error)
    {
        _value = value;
        Error = error;
    }

    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsSuccess => Error is null;

    public OperationError? Error { get; }

    /// <exception cref="InvalidOperationException">The result is a failure.</exception>
    public T Value => IsSuccess ? _value! : throw new InvalidOperationException($"Operation failed: {Error}");

    public static OperationResult<T> Success(T value) => new(value, null);

    public static OperationResult<T> Failure(OperationError error) => new(default, error ?? throw new ArgumentNullException(nameof(error)));

    public static OperationResult<T> Failure(string code, string message, IReadOnlyDictionary<string, string>? details = null) =>
        Failure(new OperationError(code, message, details));

    public static implicit operator OperationResult<T>(OperationError error) => Failure(error);

    public OperationResult<TOut> Map<TOut>(Func<T, TOut> map) =>
        IsSuccess ? OperationResult<TOut>.Success(map(_value!)) : OperationResult<TOut>.Failure(Error);

    public override string ToString() => IsSuccess ? $"ok: {_value}" : $"error: {Error}";
}

public static class OperationResult
{
    public static OperationResult<Unit> Success() => OperationResult<Unit>.Success(Unit.Value);

    public static OperationResult<T> Success<T>(T value) => OperationResult<T>.Success(value);
}
