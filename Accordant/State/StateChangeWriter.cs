// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

internal sealed class StateChangeWriter
{
    private readonly List<StateEdit> edits = new();
    private readonly List<string> path = new();
    private readonly Dictionary<object, (object Parent, string[] Path)> visited = new(BranchIdentityComparer.Instance);
    private HashSet<object> claimed = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, object> clones;
    private BranchMap treeBranch;
    private BranchMap projection;

    internal StateChangeWriter(Dictionary<object, object> clones) => this.clones = clones;

    internal List<StateEdit> Compare(State parent, State successor)
    {
        treeBranch = parent.FrozenTree ? clones as BranchMap : null;
        CompareState(parent.GetType(), parent, successor);
        return edits;
    }

    private void Emit(string op, JsonElement value = default) =>
        edits.Add(new StateEdit { Op = op, Path = path.ToArray(), Value = value });

    private void CompareValue(string key, Type type, object before, object after, bool missing, bool shared = false)
    {
        path.Add(key);
        if (projection != null && after is State inherited)
        {
            after = projection.Peek(inherited);
        }

        if (after == null)
        {
            if (missing || before != null)
            {
                Emit("set", JsonSerializer.SerializeToElement<object>(null));
            }
        }
        else if ((shared && type == typeof(List<byte>)) || type == typeof(byte[]))
        {
            if (!ReferenceEquals(before, after) &&
                (before == null || !((IEnumerable<byte>)before).SequenceEqual((IEnumerable<byte>)after)))
            {
                Emit("set", JsonSerializer.SerializeToElement(after is List<byte> bytes ? bytes.ToArray() : (byte[])after));
            }
        }
        else if (IsScalar(type))
        {
            if (!SameScalar(before, after))
            {
                Emit("set", JsonSerializer.SerializeToElement(after, type));
            }
        }
        else if (shared)
        {
            throw new NotSupportedException($"Unsupported shared value: {type}.");
        }
        else if (after is InheritedState entry)
        {
            CompareState(type, before as State, entry.Source, entry);
        }
        else if (after is State state)
        {
            CompareState(type, before as State, state);
        }
        else if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(Dictionary<,>)
            || type.GetGenericTypeDefinition() == typeof(StateDictionary<,>))
            && type.GetGenericArguments()[0] == typeof(string))
        {
            CompareDictionary(type, (IDictionary)before, (IDictionary)after);
        }
        else if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(List<>)
            || type.GetGenericTypeDefinition() == typeof(StateList<>)))
        {
            CompareList(type, (IList)before, (IList)after);
        }
        else
        {
            throw new NotSupportedException($"Unsupported state change type: {type}.");
        }

        path.RemoveAt(path.Count - 1);
    }

    private void CompareState(Type declared, State before, State after, object identity = null)
    {
        before = before?.SnapshotIdentity ?? before;
        identity ??= after.SnapshotIdentity ?? after;
        // A parent node can back just one successor node. If an alias splits,
        // materialize the second node; if nodes merge, link to the first path.
        if (visited.TryGetValue(identity, out var first))
        {
            if (before == null || !ReferenceEquals(first.Parent, before))
            {
                Emit("link", JsonSerializer.SerializeToElement(first.Path));
            }

            return;
        }

        Type type = after.GetType();
        if (before == null || before.GetType() != type || !claimed.Add(before))
        {
            before = null;
            string name = State.GetStableTypeName(type);
            StateEdit.ResolveType(declared, name);
            Emit("new", JsonSerializer.SerializeToElement(name));
        }

        visited.Add(identity, (before, path.ToArray()));
        // An untouched inherited leaf is the original frozen object. Register
        // its identity above for later links, but don't inspect its payload.
        if (ReferenceEquals(before, after) && after.IsFrozen && BranchMap.IsLeaf(after))
        {
            return;
        }

        var previous = projection;
        var previousClaims = claimed;
        if (before is { IsPrivateTree: true }) claimed = new(ReferenceEqualityComparer.Instance);
        projection = after.IsPrivateTree ? new BranchMap() : (identity as InheritedState)?.Branch;
        foreach (var (member, shared) in StateEdit.Members(type))
        {
            var oldValue = before == null ? null : member.GetValue(before);
            var newValue = member.GetValue(after);
            if (before != null && ReferenceEquals(oldValue, newValue) && (newValue == null || newValue is string || shared))
            {
                continue;
            }

            CompareValue(member.Name, member.PropertyType, oldValue, newValue, before == null, shared);
        }
        projection = previous;
        claimed = previousClaims;
    }

    private void CompareDictionary(Type type, IDictionary before, IDictionary after)
    {
        object Original(string key) => before is IBranchCollection { Owner: null } branch ? branch.Peek(key) : before[key];
        if (after is Dictionary<string, string> strings && before is Dictionary<string, string> oldStrings)
        {
            CompareStrings(oldStrings, strings);
            return;
        }

        var comparer = type.GetProperty("Comparer");
        CheckComparer(comparer.GetValue(after));
        Type element = type.GetGenericArguments()[1];
        if (before == null)
        {
            Emit("new", JsonSerializer.SerializeToElement(State.GetStableTypeName(type)));
        }
        else
        {
            CheckComparer(comparer.GetValue(before));
            if ((IsScalar(element) || IsTreeBranch(after)) && after is ITrackedCollection tracked &&
                tracked.TryGetChanges(before, out var keys))
            {
                foreach (string key in keys.Cast<string>().OrderBy(k => after.Contains(k)).ThenBy(k => k, StringComparer.Ordinal))
                {
                    bool missing = !before.Contains(key);
                    if (after.Contains(key))
                    {
                        var value = after is IBranchCollection collection ? collection.Peek(key) : after[key];
                        CompareValue(key, element, missing ? null : Original(key), value, missing);
                    }
                    else if (!missing)
                    {
                        path.Add(key);
                        Emit("remove");
                        path.RemoveAt(path.Count - 1);
                    }
                }

                return;
            }

            foreach (string key in before.Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!after.Contains(key))
                {
                    path.Add(key);
                    Emit("remove");
                    path.RemoveAt(path.Count - 1);
                }
            }
        }

        foreach (string key in after.Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal))
        {
            bool missing = before == null || !before.Contains(key);
            var value = after is IBranchCollection branch ? branch.Peek(key) : after[key];
            CompareValue(key, element, missing ? null : Original(key), value, missing);
        }
    }

    // Metadata maps are common on every node. Sort only the changed keys,
    // not every key of every unchanged map.
    private void CompareStrings(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        CheckComparer(before.Comparer);
        CheckComparer(after.Comparer);
        List<string> changed = null;
        foreach (var pair in before)
        {
            if (!after.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                (changed ??= new()).Add(pair.Key);
            }
        }

        foreach (var key in after.Keys)
        {
            if (!before.ContainsKey(key))
            {
                (changed ??= new()).Add(key);
            }
        }

        if (changed == null)
        {
            return;
        }

        changed.Sort(StringComparer.Ordinal);
        foreach (var key in changed)
        {
            path.Add(key);
            if (after.TryGetValue(key, out var value))
            {
                Emit("set", JsonSerializer.SerializeToElement(value));
            }
            else
            {
                Emit("remove");
            }

            path.RemoveAt(path.Count - 1);
        }
    }

    private static void CheckComparer(object comparer)
    {
        if (!Equals(comparer, EqualityComparer<string>.Default) && !Equals(comparer, StringComparer.Ordinal))
        {
            throw new NotSupportedException("State changes require ordinal string keys.");
        }
    }

    private void CompareList(Type type, IList before, IList after)
    {
        object Original(int index) => before is IBranchCollection { Owner: null } branch ? branch.Peek(index) : before[index];
        object Read(int index) => after is IBranchCollection branch ? branch.Peek(index) : after[index];

        if (before == null)
        {
            if (IsScalar(type.GetGenericArguments()[0]))
            {
                Emit("set", JsonSerializer.SerializeToElement(after, type));
                return;
            }

            Emit("new", JsonSerializer.SerializeToElement(State.GetStableTypeName(type)));
        }

        Type element = type.GetGenericArguments()[0];
        int oldCount = before?.Count ?? 0;
        int common = Math.Min(oldCount, after.Count);
        int suffix = 0;
        bool scalar = IsScalar(element);
        if (oldCount != after.Count && (scalar || clones != null))
        {
            while (suffix < common)
            {
                object original = Original(oldCount - suffix - 1);
                if (original is State { SnapshotIdentity: { } identity }) original = identity;
                object current = Read(after.Count - suffix - 1);
                bool matched = scalar ? SameScalar(original, current) :
                    original == null ? current == null :
                    current is InheritedState leaf && ReferenceEquals(original, leaf.Source) ||
                    clones.TryGetValue(original, out var clone) && ReferenceEquals(clone, current);
                if (!matched)
                {
                    break;
                }

                suffix++;
            }

            common -= suffix;
        }

        int start = 0;
        if ((scalar || IsTreeBranch(after)) && after is ITrackedList tracked && tracked.TryGetChanges(before, out var indices))
        {
            // Align the suffix first: a rewrite followed by an append can
            // represent one insertion before the first recorded shift.
            start = Math.Min(common, tracked.FirstShift);
            foreach (int index in indices.Cast<int>().Where(i => i < start).OrderBy(i => i))
            {
                CompareValue(index.ToString(CultureInfo.InvariantCulture), element, Original(index), Read(index), false);
            }
        }

        for (int i = start; i < common; i++)
        {
            CompareValue(i.ToString(CultureInfo.InvariantCulture), element, Original(i), Read(i), false);
        }

        for (int i = oldCount - after.Count; i > 0; i--)
        {
            path.Add((common + i - 1).ToString(CultureInfo.InvariantCulture));
            Emit("remove");
            path.RemoveAt(path.Count - 1);
        }

        for (int i = 0; i < after.Count - oldCount; i++)
        {
            string key = (common + i).ToString(CultureInfo.InvariantCulture);
            path.Add(key);
            Emit("insert");
            path.RemoveAt(path.Count - 1);
            CompareValue(key, element, null, Read(common + i), true);
        }

        // Identity only establishes alignment: surviving nodes can themselves
        // have edits, and links must address their final indices.
        if (!scalar)
        {
            for (int i = suffix; i > 0; i--)
            {
                CompareValue((after.Count - i).ToString(CultureInfo.InvariantCulture), element,
                    Original(oldCount - i), Read(after.Count - i), false);
            }
        }
    }

    private bool IsTreeBranch(object collection) =>
        treeBranch != null && collection is IBranchCollection { Owner: { } owner } &&
        ReferenceEquals(owner.Origin, treeBranch);

    private static bool IsScalar(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(Guid) || type == typeof(TimeSpan);
    }

    private static bool SameScalar(object before, object after) => before switch
    {
        DateTime a when after is DateTime b => a == b && a.Kind == b.Kind,
        DateTimeOffset a when after is DateTimeOffset b => a.EqualsExact(b),
        double a when after is double b => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b),
        float a when after is float b => BitConverter.GetBytes(a).SequenceEqual(BitConverter.GetBytes(b)),
        decimal a when after is decimal b => decimal.GetBits(a).SequenceEqual(decimal.GetBits(b)),
        _ => Equals(before, after)
    };
}
