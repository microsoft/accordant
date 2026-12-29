// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

// Only the private map of a tracked, frozen-parent fork may be incomplete.
// CloneWithMap callers must still get every correspondence immediately.
internal sealed class BranchMap : Dictionary<object, object>
{
    private static readonly ConcurrentDictionary<Type, bool> Leaves = new();

    internal BranchMap() : base(ReferenceEqualityComparer.Instance) { }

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
        return TryGetValue(original, out var clone) ? clone : new InheritedLeaf(this, (State)original);
    }

    internal T Resolve<T>(T original) => original == null ? original : (T)(object)((State)(object)original).Clone(this);
}

// An unresolved slot represents a future clone, not the parent object.
// Different forks may both appear in a single successor graph.
internal sealed class InheritedLeaf
{
    internal readonly BranchMap Branch;
    internal readonly State Source;

    internal InheritedLeaf(BranchMap branch, State source)
    {
        Branch = branch;
        Source = source;
    }
}

internal sealed class BranchIdentityComparer : IEqualityComparer<object>
{
    internal static readonly BranchIdentityComparer Instance = new();

    public new bool Equals(object x, object y) => ReferenceEquals(x, y) ||
        x is InheritedLeaf a && y is InheritedLeaf b &&
        ReferenceEquals(a.Branch, b.Branch) && ReferenceEquals(a.Source, b.Source);

    public int GetHashCode(object obj) => obj is InheritedLeaf leaf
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
    internal FreezeVisits() : base(ReferenceEqualityComparer.Instance) { }
    internal bool Repeated { get; set; }
    internal bool HasDeferredCollections { get; set; }
}
