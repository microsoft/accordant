// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System.Collections.Generic;

/// <summary>
/// A mutable branch with the original-to-clone correspondence retained for
/// identifying shifted list elements. With a frozen parent, tracked collections
/// can defer cloning leaf state objects until exposed to the model. The parent
/// must remain frozen for the lifetime of such a branch.
/// </summary>
public sealed class TrackedStateClone<TState> where TState : State
{
    private readonly TState parent;
    private readonly Dictionary<object, object> clones;

    /// <summary>Forks the parent. An unfrozen parent uses the ordinary eager graph clone.</summary>
    public TrackedStateClone(TState parent)
    {
        StateChangeSet<TState>.CheckRoot(parent, nameof(parent));
        this.parent = parent;
        if (parent.IsFrozen)
        {
            clones = new BranchMap();
            Value = (TState)parent.Clone(clones);
        }
        else
        {
            (Value, clones) = parent.CloneWithMap<TState>();
        }
    }

    /// <summary>The mutable successor. Use normal property and collection operations.</summary>
    public TState Value { get; }

    /// <summary>Captures the current net changes, without consuming the branch.</summary>
    public StateChangeSet<TState> Capture() => StateChangeSet<TState>.Capture(parent, Value, clones);

    /// <summary>
    /// Finalizes a private branch. A changed value is frozen for transition use;
    /// discard the branch on failure or when no edits were produced.
    /// </summary>
    public StateChangeSet<TState> CaptureForTransition() => StateChangeSet<TState>.Capture(parent, Value, clones, true);
}
