// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;

// Only the private map of a tracked, frozen-parent fork may be incomplete.
// CloneWithMap callers must still get every correspondence immediately.
internal sealed class BranchMap : Dictionary<object, object>
{
    private static readonly ConcurrentDictionary<Type, bool> Leaves = new();

    internal BranchMap(State parent = null) : base(ReferenceEqualityComparer.Instance)
    {
        Origin = this;
        Tree = parent == null || parent.FrozenTree;
        CanIsolateSlots = parent?.CanIsolateSlots == true;
    }

    internal BranchMap Origin { get; private set; }
    internal bool Tree { get; }
    internal bool CanIsolateSlots { get; }

    internal static bool IsLeaf(State value) => value == null || Leaves.GetOrAdd(value.GetType(), type =>
        type.IsDefined(typeof(StateAttribute), false) &&
        StateEdit.Members(type).All(m => IsValue(m.Property.PropertyType)));

    private static bool IsValue(Type type)
    {
        if (type == typeof(string) || type.IsPrimitive || type.IsEnum || type == typeof(decimal) ||
            type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid))
        {
            return true;
        }

        if (type.IsArray)
        {
            return IsValue(type.GetElementType());
        }

        if (!type.IsGenericType)
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();
        return (definition == typeof(Nullable<>) || definition == typeof(List<>) ||
            definition == typeof(StateList<>) || definition == typeof(Dictionary<,>) ||
            definition == typeof(StateDictionary<,>)) && type.GetGenericArguments().All(IsValue);
    }

    internal object Peek(object original)
    {
        if (original == null) return null;
        if (original is State { SnapshotIdentity: { } identity }) original = identity;
        return TryGetValue(original, out var clone) ? clone : new InheritedState(this, (State)original);
    }

    internal T Resolve<T>(T original)
    {
        if (original == null) return original;
        var source = (State)(object)original;
        if (source.IsPrivateTree && !ContainsKey(source))
        {
            // Independent shells can share backing descendants. The private
            // tree has no outgoing aliases, so give its children a local map.
            this[source] = source.Clone(new BranchMap { Origin = Origin });
        }

        return (T)(object)source.Clone(this);
    }
}

// An unresolved slot represents a future clone, not the parent object.
// Different forks may both appear in a single successor graph.
internal sealed class InheritedState
{
    internal readonly BranchMap Branch;
    internal readonly State Source;

    internal InheritedState(BranchMap branch, State source)
    {
        Branch = branch;
        Source = source;
    }
}

internal sealed class BranchIdentityComparer : IEqualityComparer<object>
{
    internal static readonly BranchIdentityComparer Instance = new();

    public new bool Equals(object x, object y) => ReferenceEquals(x, y) ||
        x is InheritedState a && y is InheritedState b &&
        ReferenceEquals(a.Branch, b.Branch) && ReferenceEquals(a.Source, b.Source);

    public int GetHashCode(object obj) => obj is InheritedState leaf
        ? RuntimeHelpers.GetHashCode(leaf.Source) ^ RuntimeHelpers.GetHashCode(leaf.Branch)
        : RuntimeHelpers.GetHashCode(obj);
}

internal interface IBranchCollection
{
    BranchMap Owner { get; }
    object Peek(object key);
}

// A repeated node can be edited through a different collection or a direct
// property. Only a tree makes the exposed slots a complete candidate set.
internal sealed class FreezeVisits : HashSet<object>
{
    internal FreezeVisits(bool transition) : base(ReferenceEqualityComparer.Instance)
    {
        Transition = transition;
        Reads = new FrozenReads(transition);
    }

    internal bool Transition { get; }
    internal bool Repeated { get; set; }
    internal bool HasDeferredCollections { get; set; }
    internal bool HasNestedEntries { get; set; }
    internal readonly FrozenReads Reads;

    private readonly Dictionary<object, State> snapshots = new(BranchIdentityComparer.Instance);

    internal State FreezeSlot(object slot)
    {
        if (slot is not InheritedState entry)
        {
            return (State)slot;
        }

        // Detachment is a publication boundary, not another fork. A slot
        // may point back into the successor or into a different collection.
        // Bind those references via the original map before releasing it.
        if (!entry.Branch.Tree && !entry.Branch.CanIsolateSlots)
        {
            return entry.Branch.Resolve(entry.Source);
        }

        if (!snapshots.TryGetValue(entry, out var snapshot))
        {
            snapshot = entry.Source.PrivateSnapshot(Transition);
            snapshots.Add(entry, snapshot);
        }

        return snapshot;
    }
}

// The backing snapshot is never returned to a model. Even a frozen model can
// mutate an ordinary dictionary, so each graph needs its own public instance.
internal sealed class FrozenReads
{
    private ImmutableDictionary<object, object> copies =
        ImmutableDictionary.Create<object, object>(ReferenceEqualityComparer.Instance);
    private readonly object gate = new();
    private bool transition;
    private readonly Dictionary<object, State> identities;

    internal FrozenReads(bool transition, bool sharedSlots = false)
    {
        this.transition = transition;
        if (sharedSlots) identities = new(ReferenceEqualityComparer.Instance);
    }

    internal void EnableValidation() => transition = false;

    // A parent read after a fork must not change the identity used by that
    // fork. Pin the exposed copies, but share the per-graph shell registry.
    internal FrozenReads Fork()
    {
        lock (gate) return (FrozenReads)MemberwiseClone();
    }

    internal T Read<T>(T item, bool expose)
    {
        if (item is not State { IsSnapshot: true } snapshot) return item;
        lock (gate)
        {
            // A persistent tree slot may also occur in a sibling graph. Assign
            // its graph-local identity lazily, before any caller sees the slot.
            if (identities != null)
            {
                if (!identities.TryGetValue(snapshot, out var identity))
                {
                    identity = snapshot.PrivateSnapshot(transition);
                    identities.Add(snapshot, identity);
                }

                snapshot = identity;
            }

            if (copies.TryGetValue(snapshot, out var copy)) return (T)copy;
            if (!expose) return (T)(object)snapshot;
            var result = snapshot.Clone(new BranchMap());
            if (transition) result.FreezeForTransition();
            else result.Freeze();
            if (BranchMap.IsLeaf(snapshot)) result.SnapshotIdentity = snapshot;
            copies = copies.Add(snapshot, result);
            return (T)(object)result;
        }
    }
}

internal sealed class FingerprintVisits : Dictionary<object, string>
{
    internal BranchMap Projection;
    internal FingerprintVisits() : base(BranchIdentityComparer.Instance) { }
}
