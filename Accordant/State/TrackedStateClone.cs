// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System.Collections.Generic;

/// <summary>
/// A mutable branch with the original-to-clone correspondence retained for
/// identifying shifted list elements. Keep the parent stable until capture.
/// Discard the tracker after capture to release the parent and clone map.
/// </summary>
public sealed class TrackedStateClone<TState> where TState : State
{
    private readonly TState parent;
    private readonly Dictionary<object, object> clones;

    /// <summary>Clones the parent using Accordant's normal graph clone.</summary>
    public TrackedStateClone(TState parent)
    {
        StateChangeSet<TState>.CheckRoot(parent, nameof(parent));
        this.parent = parent;
        (Value, clones) = parent.CloneWithMap<TState>();
    }

    /// <summary>The mutable successor. Use normal property and collection operations.</summary>
    public TState Value { get; }

    /// <summary>Captures the current net changes, without consuming the branch.</summary>
    public StateChangeSet<TState> Capture() => StateChangeSet<TState>.Capture(parent, Value, clones);
}
