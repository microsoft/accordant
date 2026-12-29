// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

/// <summary>
/// An opt-in state dictionary. Clones record touched keys, not values or
/// intermediate writes. Tracked forks can defer copying frozen leaf states.
/// </summary>
public sealed class StateDictionary<TKey, TValue> : IDictionary<TKey, TValue>,
    IReadOnlyDictionary<TKey, TValue>, IDictionary, ITrackedCollection, IBranchCollection
{
    // Keep lookup and enumeration order separate: hash-tree traversal order
    // would change the behavior of models that enumerate a dictionary.
    private readonly ImmutableDictionary<TKey, int>.Builder indices;
    private readonly ImmutableList<KeyValuePair<TKey, TValue>?>.Builder entries;
    private ImmutableStack<int> free = ImmutableStack<int>.Empty;
    private readonly CollectionChanges changes;
    // Populated only by generated ordinal map hash paths. Never substitute
    // hash order for the order seen by the model.
    internal ImmutableSortedDictionary<TKey, TValue> HashOrder;
    private View<TKey> keys;
    private View<TValue> values;
    private BranchMap branch;
    private FrozenReads reads;
    private FrozenReads parentReads;
    private HashSet<TKey> assigned;
    // Frozen: public slots requiring isolation at the next fork. Mutable:
    // those slots plus inherited rows exposed to the model.
    private HashSet<TKey> pending;
    internal bool CanDefer { get; set; }

    public StateDictionary() : this(EqualityComparer<TKey>.Default) { }

    public StateDictionary(IEqualityComparer<TKey> comparer)
    {
        indices = ImmutableDictionary.CreateBuilder<TKey, int>(comparer ?? EqualityComparer<TKey>.Default);
        entries = ImmutableList.CreateBuilder<KeyValuePair<TKey, TValue>?>();
        changes = new();
    }

    public StateDictionary(IDictionary<TKey, TValue> source, IEqualityComparer<TKey> comparer)
        : this(source, comparer, false) { }

    internal StateDictionary(IDictionary<TKey, TValue> source, IEqualityComparer<TKey> comparer, bool fork)
    {
        if (source == null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        changes = new(source);
        comparer ??= EqualityComparer<TKey>.Default;
        if (source is StateDictionary<TKey, TValue> original && original.branch == null &&
            (fork || original.reads == null) && ReferenceEquals(comparer, original.Comparer))
        {
            // Snapshot publication can be concurrent on a stable parent.
            // Each branch gets its own mutable builders over immutable nodes.
            lock (original.indices)
            {
                indices = original.indices.ToImmutable().ToBuilder();
                entries = original.entries.ToImmutable().ToBuilder();
                free = original.free;
                HashOrder = original.HashOrder;
                if (fork)
                {
                    parentReads = original.reads?.SharedSlots;
                    if (original.pending != null) pending = new(original.pending, comparer);
                }
            }
        }
        else
        {
            indices = ImmutableDictionary.CreateBuilder<TKey, int>(comparer);
            entries = ImmutableList.CreateBuilder<KeyValuePair<TKey, TValue>?>();
            foreach (var pair in source)
            {
                Insert(pair.Key, pair.Value);
            }
        }
    }

    public IEqualityComparer<TKey> Comparer => indices.KeyComparer;
    public int Count => indices.Count;
    public ICollection<TKey> Keys => keys ??= new(this, pair => pair.Key, ContainsKey);
    public ICollection<TValue> Values => values ??= new(this, pair => pair.Value, null);
    public bool IsReadOnly => false;

    public TValue this[TKey key]
    {
        get => Read(entries[indices[key]].Value);
        set
        {
            if (indices.TryGetValue(key, out int index))
            {
                // Retain the original key even when an equal spelling is used.
                entries[index] = new KeyValuePair<TKey, TValue>(entries[index].Value.Key, value);
                HashOrder = HashOrder?.SetItem(key, value);
                assigned?.Add(key);
                CanDefer = false;
            }
            else
            {
                Insert(key, value);
            }

            changes.Record(key);
        }
    }

    public void Add(TKey key, TValue value)
    {
        Insert(key, value);
        changes.Record(key);
    }

    private void Insert(TKey key, TValue value)
    {
        var pair = new KeyValuePair<TKey, TValue>(key, value);
        if (free.IsEmpty)
        {
            indices.Add(key, entries.Count);
            entries.Add(pair);
        }
        else
        {
            int slot = free.Peek();
            indices.Add(key, slot);
            entries[slot] = pair;
            free = free.Pop();
        }

        HashOrder = HashOrder?.Add(key, value);
        assigned?.Add(key);
        CanDefer = false;
    }

    public bool Remove(TKey key)
    {
        if (!indices.TryGetValue(key, out int index))
        {
            return false;
        }

        assigned?.Remove(key);
        pending?.Remove(key);
        if (indices.Count == 1)
        {
            HashOrder = null;
            indices.Clear();
            entries.Clear();
            free = ImmutableStack<int>.Empty;
            changes.Record(key);
            return true;
        }

        indices.Remove(key);
        HashOrder = HashOrder?.Remove(key);
        entries[index] = null;
        free = free.Push(index);
        changes.Record(key);
        return true;
    }

    public void Clear()
    {
        reads = null;
        parentReads = null;
        pending = null;
        branch = null;
        assigned = null;
        HashOrder = null;
        indices.Clear();
        entries.Clear();
        free = ImmutableStack<int>.Empty;
        changes.Invalidate();
    }

    public bool ContainsKey(TKey key) => indices.ContainsKey(key);

    public bool TryGetValue(TKey key, out TValue value)
    {
        if (indices.TryGetValue(key, out int index))
        {
            value = Read(entries[index].Value);
            return true;
        }

        value = default;
        return false;
    }

    internal void Defer(BranchMap map)
    {
        branch = map;
        assigned = new(Comparer);
        if (!map.Tree) pending = null;
    }

    internal IEnumerable<TValue> Detach(FreezeVisits scope)
    {
        if (branch == null)
        {
            if (scope?.Transition != true) reads?.EnableValidation();
            return null;
        }

        // Detached state collections use graph comparison, not the exposure journal.
        changes.Invalidate();
        bool sparse = scope is { Transition: true } && pending != null;
        var exposed = scope is { Transition: true } ? new HashSet<TKey>(Comparer) : null;
        void DetachSlot(int i)
        {
            if (entries[i] is KeyValuePair<TKey, TValue> pair)
            {
                var value = scope == null ? Read(pair) : (TValue)(object)scope.FreezeSlot(Peek(pair));
                if (value is State { IsSnapshot: false }) exposed?.Add(pair.Key);
                if (!ReferenceEquals(value, pair.Value))
                {
                    entries[i] = new KeyValuePair<TKey, TValue>(pair.Key, value);
                    HashOrder = HashOrder?.SetItem(pair.Key, value);
                }
            }
        }

        if (sparse)
        {
            pending.UnionWith(assigned);
            foreach (var key in pending) DetachSlot(indices[key]);
        }
        else
        {
            for (int i = 0; i < entries.Count; i++) DetachSlot(i);
        }

        branch = null;
        reads = sparse ? new FrozenReads(true, sharedSlots: true) : scope?.Reads;
        parentReads = null;
        pending = exposed;
        assigned = null;
        return sparse ? exposed.Select(key => entries[indices[key]].Value.Value) : null;
    }

    private TValue Read(KeyValuePair<TKey, TValue> pair)
    {
        if (reads != null) return reads.Read(pair.Value, true);
        if (branch == null || assigned.Contains(pair.Key))
        {
            return pair.Value;
        }

        changes.Record(pair.Key);
        pending?.Add(pair.Key);
        return branch.Resolve(Inherited(pair.Value));
    }

    private TValue Inherited(TValue value) => parentReads == null ? value : parentReads.Read(value, false);

    BranchMap IBranchCollection.Owner => branch;
    internal TValue HashValue(TValue value) => reads == null ? value : reads.Read(value, false);
    object IBranchCollection.Peek(object key) => Peek(entries[indices[(TKey)key]].Value);

    private object Peek(KeyValuePair<TKey, TValue> pair)
    {
        if (reads != null) return reads.Read(pair.Value, false);
        return branch == null || assigned.Contains(pair.Key) ? pair.Value : branch.Peek(Inherited(pair.Value));
    }

    internal IEnumerable<KeyValuePair<TKey, TValue>> RawEntries()
    {
        foreach (var entry in entries)
        {
            if (entry.HasValue)
            {
                yield return entry.Value;
            }
        }
    }

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
    {
        foreach (var pair in RawEntries())
        {
            yield return branch == null && reads == null ? pair : new KeyValuePair<TKey, TValue>(pair.Key, Read(pair));
        }
    }

    object ITrackedCollection.Revision => changes.Revision;
    bool ITrackedCollection.TryGetChanges(object parent, out IEnumerable<object> keys) =>
        changes.TryGetChanges(parent, out keys);

    IEnumerable<TKey> IReadOnlyDictionary<TKey, TValue>.Keys => Keys;
    IEnumerable<TValue> IReadOnlyDictionary<TKey, TValue>.Values => Values;

    void ICollection<KeyValuePair<TKey, TValue>>.Add(KeyValuePair<TKey, TValue> pair) => Add(pair.Key, pair.Value);
    private bool Contains(KeyValuePair<TKey, TValue> pair) =>
        TryGetValue(pair.Key, out var value) && EqualityComparer<TValue>.Default.Equals(value, pair.Value);
    bool ICollection<KeyValuePair<TKey, TValue>>.Contains(KeyValuePair<TKey, TValue> pair) => Contains(pair);
    void ICollection<KeyValuePair<TKey, TValue>>.CopyTo(KeyValuePair<TKey, TValue>[] array, int index) =>
        CopyTo(this, Count, array, index);
    bool ICollection<KeyValuePair<TKey, TValue>>.Remove(KeyValuePair<TKey, TValue> pair) =>
        Contains(pair) && Remove(pair.Key);

    ICollection IDictionary.Keys => (ICollection)Keys;
    ICollection IDictionary.Values => (ICollection)Values;
    bool IDictionary.IsFixedSize => false;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    void ICollection.CopyTo(Array array, int index)
    {
        if (array is DictionaryEntry[] pairs)
        {
            CopyTo(this.Select(p => new DictionaryEntry(p.Key, p.Value)), Count, pairs, index);
        }
        else
        {
            CopyTo(this, Count, array, index);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    IDictionaryEnumerator IDictionary.GetEnumerator() => new EntryEnumerator(this);
    bool IDictionary.Contains(object key) => IsKey(key) && ContainsKey((TKey)key);

    object IDictionary.this[object key]
    {
        get => IsKey(key) && TryGetValue((TKey)key, out var value) ? (object)value : null;
        set => this[Cast<TKey>(key, nameof(key))] = Cast<TValue>(value, nameof(value));
    }

    void IDictionary.Add(object key, object value)
    {
        Add(Cast<TKey>(key, nameof(key)), Cast<TValue>(value, nameof(value)));
    }

    void IDictionary.Remove(object key)
    {
        if (IsKey(key))
        {
            Remove((TKey)key);
        }
    }

    private static bool IsKey(object key) =>
        key == null ? throw new ArgumentNullException(nameof(key)) : key is TKey;

    private static T Cast<T>(object item, string name)
    {
        if (item == null && (name == "key" || default(T) != null))
        {
            throw new ArgumentNullException(name);
        }

        return item == null || item is T ? (T)item : throw new ArgumentException($"Expected {typeof(T)}.", name);
    }

    private static void CopyTo<T>(IEnumerable<T> source, int count, Array array, int index)
    {
        if (array == null) throw new ArgumentNullException(nameof(array));
        if (index < 0 || index > array.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (array.Rank != 1 || array.GetLowerBound(0) != 0 || array.Length - index < count)
        {
            throw new ArgumentException("Invalid destination array.", nameof(array));
        }

        if (array is T[] typed)
        {
            foreach (var item in source) typed[index++] = item;
        }
        else if (array is object[] objects)
        {
            foreach (var item in source) objects[index++] = item;
        }
        else
        {
            throw new ArgumentException("Invalid destination array type.", nameof(array));
        }
    }

    private sealed class EntryEnumerator : IDictionaryEnumerator, IDisposable
    {
        private readonly StateDictionary<TKey, TValue> owner;
        private IEnumerator<KeyValuePair<TKey, TValue>> iterator;
        private bool valid;

        internal EntryEnumerator(StateDictionary<TKey, TValue> owner)
        {
            this.owner = owner;
            iterator = owner.GetEnumerator();
        }

        public bool MoveNext() => valid = iterator.MoveNext();
        public DictionaryEntry Entry => valid ? new DictionaryEntry(iterator.Current.Key, iterator.Current.Value)
            : throw new InvalidOperationException();
        public object Current => Entry;
        public object Key => Entry.Key;
        public object Value => Entry.Value;
        public void Dispose() => iterator.Dispose();

        public void Reset()
        {
            iterator.Dispose();
            iterator = owner.GetEnumerator();
            valid = false;
        }
    }

    private sealed class View<T> : ICollection<T>, ICollection
    {
        private readonly StateDictionary<TKey, TValue> owner;
        private readonly Func<KeyValuePair<TKey, TValue>, T> select;
        private readonly Func<T, bool> contains;

        internal View(StateDictionary<TKey, TValue> owner, Func<KeyValuePair<TKey, TValue>, T> select, Func<T, bool> contains)
        {
            this.owner = owner;
            this.select = select;
            this.contains = contains;
        }

        public int Count => owner.Count;
        public bool IsReadOnly => true;
        public bool Contains(T value) => contains?.Invoke(value) ?? owner.Select(select).Contains(value);
        public void CopyTo(T[] array, int index) => StateDictionary<TKey, TValue>.CopyTo(this, Count, array, index);
        public IEnumerator<T> GetEnumerator() => (contains != null ? owner.RawEntries() : owner).Select(select).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        object ICollection.SyncRoot => owner;
        bool ICollection.IsSynchronized => false;
        void ICollection.CopyTo(Array array, int index) => StateDictionary<TKey, TValue>.CopyTo(this, Count, array, index);
        void ICollection<T>.Add(T item) => throw new NotSupportedException();
        void ICollection<T>.Clear() => throw new NotSupportedException();
        bool ICollection<T>.Remove(T item) => throw new NotSupportedException();
    }
}
