// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO.Hashing;
using System.Linq;

/// <summary>Support for generated clones, freezing and hashes of tracked state collections.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class StateCollection
{
    public static StateDictionary<string, T> Clone<T>(StateDictionary<string, T> source, Dictionary<object, object> map)
        where T : State
    {
        if (source == null) return null;
        if (source.CanDefer && map is BranchMap branch)
        {
            var result = new StateDictionary<string, T>(source, source.Comparer);
            result.Defer(branch);
            return result;
        }

        var copy = new StateDictionary<string, T>(source.Comparer);
        foreach (var pair in source)
        {
            copy.Add(pair.Key, (T)pair.Value?.Clone(map));
        }

        return copy;
    }

    public static StateList<T> Clone<T>(StateList<T> source, Dictionary<object, object> map)
        where T : State
    {
        if (source == null) return null;
        return source.CanDefer && map is BranchMap branch
            ? new StateList<T>(source, branch)
            : new StateList<T>(source.Select(item => (T)item?.Clone(map)));
    }

    public static void Freeze<T>(StateDictionary<string, T> source, HashSet<object> visited)
        where T : State
    {
        if (source == null) return;
        source.Detach();
        source.CanDefer = FreezeElements(source.Values, visited);
    }

    public static void Freeze<T>(StateList<T> source, HashSet<object> visited) where T : State
    {
        if (source == null) return;
        source.Detach();
        source.CanDefer = FreezeElements(source, visited);
    }

    private static bool FreezeElements<T>(IEnumerable<T> values, HashSet<object> visited) where T : State
    {
        bool leaves = true;
        foreach (var value in values)
        {
            value?.Freeze(visited);
            leaves = leaves && (value == null || value.IsFrozen && BranchMap.IsLeaf(value));
        }

        if (leaves && visited is FreezeVisits scope)
        {
            scope.HasDeferredCollections = true;
        }

        return leaves;
    }

    public static void AppendEntries<T>(XxHash64 hasher, Dictionary<object, int> visited, StateDictionary<string, T> map)
        where T : State
    {
        foreach (string key in map.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            hasher.Append(NonNull);
            State.AppendLengthPrefixedString(hasher, key);
            var value = visited is HashVisits ? ((IBranchCollection)map).Peek(key) : map[key];
            Append(hasher, visited, value);
        }
    }

    public static void AppendEntries<T>(XxHash64 hasher, Dictionary<object, int> visited, StateList<T> list)
        where T : State
    {
        for (int i = 0; i < list.Count; i++)
        {
            var value = visited is HashVisits ? ((IBranchCollection)list).Peek(i) : list[i];
            Append(hasher, visited, value);
        }
    }

    private static readonly byte[] NonNull = { 1 };
    private static readonly byte[] Null = { 0 };

    private static void Append(XxHash64 hasher, Dictionary<object, int> visited, object value)
    {
        hasher.Append(value == null ? Null : NonNull);
        var state = value is InheritedLeaf leaf ? leaf.Source : (State)value;
        state?.AppendWithIdentity(hasher, visited, value);
    }
}

// A caller-provided visited map can escape. Only expose unresolved parent
// identities to a map owned by GetStateHash itself.
internal sealed class HashVisits : Dictionary<object, int>
{
    internal HashVisits() : base(BranchIdentityComparer.Instance) { }
}
