namespace Gerris.Debugging.Protocol;

/// <summary>
/// DAP <c>VariablePresentationHint</c> (Debug Adapter Protocol 1.71, captured 2026-12-14): how to render a variable
/// or an evaluation result. Every property is optional and its value set is open ("before introducing additional
/// values, try to use the listed values").
/// </summary>
public sealed record VariablePresentationHint
{
    /// <summary>
    /// <c>property</c>, <c>method</c>, <c>class</c>, <c>data</c>, <c>event</c>, <c>baseClass</c>, <c>innerClass</c>,
    /// <c>interface</c>, <c>mostDerivedClass</c>, <c>virtual</c> (a synthetic object such as an index range of a
    /// large array), <c>dataBreakpoint</c> (deprecated) or an adapter-specific value.
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>
    /// <c>static</c>, <c>constant</c>, <c>readOnly</c>, <c>rawString</c>, <c>hasObjectId</c>, <c>canHaveObjectId</c>,
    /// <c>hasSideEffects</c>, <c>hasDataBreakpoint</c> or adapter-specific values.
    /// </summary>
    public string[]? Attributes { get; init; }

    /// <summary><c>public</c>, <c>private</c>, <c>protected</c>, <c>internal</c>, <c>final</c> or an adapter-specific value.</summary>
    public string? Visibility { get; init; }

    /// <summary>
    /// True when retrieving the value runs code (a getter): the value is then obtained with another
    /// <c>variables</c> request for the variable's reference, on a specific gesture of the user.
    /// </summary>
    public bool? Lazy { get; init; }
}
