// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading;

/// <summary>Support for generated clones, freezing and hashes of tracked state collections.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class StateCollection
{
    // A digest cannot be substituted into a streaming XxHash64. Cache the
    // original bytes of context-free leaves, never reference IDs or paths.
    public readonly struct LeafWriter
    {
        private readonly XxHash64 destination;
        private readonly State cache;
        private readonly MemoryStream buffer;

        internal LeafWriter(XxHash64 destination, State cache)
        {
            this.destination = destination;
            this.cache = cache;
            buffer = cache == null ? null : new MemoryStream();
        }

        public void Append(byte[] bytes)
        {
            if (buffer == null) destination.Append(bytes);
            else buffer.Write(bytes, 0, bytes.Length);
        }

        public void Complete()
        {
            if (buffer == null) return;
            var bytes = buffer.ToArray();
            Interlocked.CompareExchange(ref cache.EncodedFields, bytes, null);
            destination.Append(bytes);
        }
    }

    public static bool BeginLeaf(State leaf, XxHash64 destination, Dictionary<object, int> visited, out LeafWriter writer)
    {
        var cache = visited is HashVisits scope && ReferenceEquals(scope.CacheTarget, leaf) && leaf.IsFrozen
            ? leaf.EncodingOwner : null;
        if (cache != null && Volatile.Read(ref cache.EncodedFields) is byte[] bytes)
        {
            destination.Append(bytes);
            writer = default;
            return false;
        }

        writer = new LeafWriter(destination, cache);
        return true;
    }

    public static void AppendString(LeafWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Append(BitConverter.GetBytes(bytes.Length));
        writer.Append(bytes);
    }

    public static void AppendString(XxHash64 writer, string value) => State.AppendLengthPrefixedString(writer, value);

    public static StateDictionary<string, T> Clone<T>(StateDictionary<string, T> source, Dictionary<object, object> map)
        where T : State
    {
        if (source == null) return null;
        if (source.CanDefer && map is BranchMap branch)
        {
            var result = new StateDictionary<string, T>(source, source.Comparer, true);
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
        if (visited is FreezeVisits { Transition: true } scope && source.Count != 0 && !scope.Add(source))
            scope.Repeated = true;
        var pending = source.Detach(visited as FreezeVisits);
        source.CanDefer = FreezeElements(pending ?? (visited is FreezeVisits
            ? source.Keys.Select(k => (T)((IBranchCollection)source).Peek(k)) : source.Values), visited);
    }

    public static void Freeze<T>(StateList<T> source, HashSet<object> visited) where T : State
    {
        if (source == null) return;
        if (visited is FreezeVisits { Transition: true } scope && source.Count != 0 && !scope.Add(source))
            scope.Repeated = true;
        var pending = source.Detach(visited as FreezeVisits);
        source.CanDefer = FreezeElements(pending ?? (visited is FreezeVisits
            ? Enumerable.Range(0, source.Count).Select(i => (T)((IBranchCollection)source).Peek(i)) : source), visited);
    }

    private static bool FreezeElements<T>(IEnumerable<T> values, HashSet<object> visited) where T : State
    {
        bool frozen = true;
        foreach (var value in values)
        {
            if (visited is FreezeVisits graph && !BranchMap.IsLeaf(value)) graph.HasNestedEntries = true;
            if (value is { IsSnapshot: true } && visited is FreezeVisits traversal)
            {
                if (!visited.Add(value)) traversal.Repeated = true;
            }
            else
            {
                value?.Freeze(visited);
            }
            // A back edge reaches an ancestor before its Freeze call returns.
            // The owning traversal will freeze it before publishing the root.
            frozen = frozen && (value == null || value.IsFrozen || visited is FreezeVisits && visited.Contains(value));
        }

        if (frozen && visited is FreezeVisits scope)
        {
            scope.HasDeferredCollections = true;
        }

        return frozen;
    }

    public static string Fingerprint<T>(StateDictionary<string, T> map, Dictionary<object, string> paths,
        string path, bool forceRecompute) where T : State
    {
        if (map == null) return "null";
        return "{" + string.Join(", ", map.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(key =>
        {
            var escaped = "\"" + key.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            var value = paths is FingerprintVisits ? ((IBranchCollection)map).Peek(key) : map[key];
            return escaped + "=" + Render(value, paths, path + "[" + escaped + "]", forceRecompute);
        })) + "}";
    }

    public static string Fingerprint<T>(StateList<T> list, Dictionary<object, string> paths,
        string path, bool forceRecompute) where T : State
    {
        if (list == null) return "null";
        return "[" + string.Join(", ", Enumerable.Range(0, list.Count).Select(i =>
        {
            var value = paths is FingerprintVisits ? ((IBranchCollection)list).Peek(i) : list[i];
            return Render(value, paths, path + "[" + i + "]", forceRecompute);
        })) + "]";
    }

    private static string Render(object value, Dictionary<object, string> paths, string path, bool forceRecompute)
    {
        if (value is InheritedState entry)
        {
            var visits = (FingerprintVisits)paths;
            var previous = visits.Projection;
            visits.Projection = entry.Branch;
            var result = entry.Source.StringRepresentation(paths, path, forceRecompute);
            visits.Projection = previous;
            return result;
        }

        return ((State)value)?.StringRepresentation(paths, path, forceRecompute) ?? "null";
    }

    public static void AppendEntries<T>(XxHash64 hasher, Dictionary<object, int> visited, StateDictionary<string, T> map)
        where T : State
    {
        if (visited is HashVisits && map.CanDefer && map.Count != 0 &&
            (ReferenceEquals(map.Comparer, StringComparer.Ordinal) ||
             ReferenceEquals(map.Comparer, EqualityComparer<string>.Default)))
        {
            var ordered = Volatile.Read(ref map.HashOrder);
            if (ordered == null)
            {
                ordered = map.RawEntries().ToImmutableSortedDictionary(StringComparer.Ordinal, ReferenceEqualityComparer.Instance);
                Interlocked.CompareExchange(ref map.HashOrder, ordered, null);
            }

            foreach (var pair in ordered)
            {
                hasher.Append(NonNull);
                State.AppendLengthPrefixedString(hasher, pair.Key);
                // Persistent slots may be shared across sibling graphs. Resolve
                // the graph-local identity without a second key lookup.
                Append(hasher, visited, map.HashValue(pair.Value));
            }

            return;
        }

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
        var state = value is InheritedState entry ? entry.Source : (State)value;
        state?.AppendWithIdentity(hasher, visited, value);
    }
}

// A caller-provided visited map can escape. Only expose unresolved parent
// identities to a map owned by GetStateHash itself.
internal sealed class HashVisits : Dictionary<object, int>
{
    internal State CacheTarget;
    internal BranchMap Projection;
    internal HashVisits() : base(BranchIdentityComparer.Instance) { }
}
