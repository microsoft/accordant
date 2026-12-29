// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;

/// <summary>Tracks a synchronous concrete execution without changing ordinary exploration or clone-map semantics.</summary>
public static class TrackedTransition
{
    [ThreadStatic]
    private static Func<IState, IState> fork;

    internal static IState Clone(IState state) => fork == null ? state.Clone() : fork(state);

    /// <summary>
    /// Runs a synchronous next-state generator. The matching branch is returned
    /// only when the selected result is the exact fork of the supplied parent.
    /// For custom generators and map-based clones use structural capture instead.
    /// </summary>
    public static TState Generate<TState>(TState parent, Func<TState> generate, out TrackedStateClone<TState> branch)
        where TState : State
    {
        if (parent == null) throw new ArgumentNullException(nameof(parent));
        if (generate == null) throw new ArgumentNullException(nameof(generate));
        var previous = fork;
        TrackedStateClone<TState> candidate = null;
        try
        {
            fork = current =>
            {
                if (!ReferenceEquals(current, parent)) return current.Clone();
                candidate = new TrackedStateClone<TState>(parent);
                return candidate.Value;
            };
            var selected = generate();
            branch = ReferenceEquals(candidate?.Value, selected) ? candidate : null;
            return selected;
        }
        finally
        {
            fork = previous;
        }
    }
}
