using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Desktop.Navigation;

/// <summary>A caret position in a workspace file: the file and the 1-based line and column.</summary>
internal readonly record struct NavigationPosition(WorkspacePath Path, int Line, int Column);

/// <summary>The position a back or forward step lands on, and the files passed over on the way because they no longer exist.</summary>
internal sealed record NavigationStep(NavigationPosition Target, IReadOnlyList<WorkspacePath> Skipped);

/// <summary>
/// Back and forward stacks of positions the user has been at. <see cref="Record"/> is a new navigation: it clears the forward
/// stack. <see cref="Back"/> and <see cref="Forward"/> move between the stacks and never record. Both stacks are bounded: the
/// oldest entry is dropped first. A position in the same line of the same file as the newest entry replaces it instead of
/// adding a second one.
/// </summary>
internal sealed class NavigationHistory(int capacity = NavigationHistory.DefaultCapacity)
{
    /// <summary>The default bound on each stack.</summary>
    public const int DefaultCapacity = 100;

    private readonly List<NavigationPosition> _back = [];
    private readonly List<NavigationPosition> _forward = [];

    /// <summary>Entries available to <see cref="Back"/>.</summary>
    public int BackCount => _back.Count;

    /// <summary>Entries available to <see cref="Forward"/>.</summary>
    public int ForwardCount => _forward.Count;

    /// <summary>Records <paramref name="left"/>, the position the user is leaving for a new location, and clears the forward stack.</summary>
    public void Record(NavigationPosition left)
    {
        _forward.Clear();
        Push(_back, left);
    }

    /// <summary>
    /// Steps to the newest earlier position whose file still exists, pushing <paramref name="current"/> onto the forward stack.
    /// Files that no longer exist are dropped and listed in <see cref="NavigationStep.Skipped"/>.
    /// </summary>
    public OperationResult<NavigationStep> Back(NavigationPosition current, Func<WorkspacePath, bool> exists) =>
        Step(_back, _forward, current, exists);

    /// <summary>The mirror of <see cref="Back"/> over the forward stack.</summary>
    public OperationResult<NavigationStep> Forward(NavigationPosition current, Func<WorkspacePath, bool> exists) =>
        Step(_forward, _back, current, exists);

    private OperationResult<NavigationStep> Step(
        List<NavigationPosition> from,
        List<NavigationPosition> to,
        NavigationPosition current,
        Func<WorkspacePath, bool> exists)
    {
        var skipped = new List<WorkspacePath>();
        while (from.Count > 0)
        {
            var target = from[^1];
            from.RemoveAt(from.Count - 1);
            if (!exists(target.Path))
            {
                if (!skipped.Contains(target.Path))
                {
                    skipped.Add(target.Path);
                }
                continue;
            }

            Push(to, current);
            return OperationResult<NavigationStep>.Success(new NavigationStep(target, skipped));
        }

        if (skipped.Count == 0)
        {
            return OperationResult<NavigationStep>.Failure(ErrorCodes.NotFound, "There is no position to return to.");
        }

        return OperationResult<NavigationStep>.Failure(
            ErrorCodes.NotFound,
            $"No earlier position is left: {string.Join(", ", skipped.Select(path => path.Value))} no longer exists.");
    }

    private void Push(List<NavigationPosition> stack, NavigationPosition position)
    {
        if (stack.Count > 0 && stack[^1].Path == position.Path && stack[^1].Line == position.Line)
        {
            stack[^1] = position;
            return;
        }

        stack.Add(position);
        if (stack.Count > capacity)
        {
            stack.RemoveAt(0);
        }
    }
}
