// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Generic;

/// <summary>
/// An opt-in state dictionary. Clones record touched keys, not values or
/// intermediate writes. Nested mutable values still require graph comparison.
/// </summary>
public sealed class StateDictionary<TKey, TValue> : IDictionary<TKey, TValue>,
    IReadOnlyDictionary<TKey, TValue>, IDictionary, ITrackedCollection
{
    private readonly Dictionary<TKey, TValue> items;
    private readonly CollectionChanges changes;
    private View<TKey> keys;
    private View<TValue> values;

    public StateDictionary() : this(EqualityComparer<TKey>.Default) { }

    public StateDictionary(IEqualityComparer<TKey> comparer)
    {
        items = new(comparer);
        changes = new();
    }

    public StateDictionary(IDictionary<TKey, TValue> source, IEqualityComparer<TKey> comparer)
    {
        items = new(source, comparer);
        changes = new(source);
    }

    public IEqualityComparer<TKey> Comparer => items.Comparer;
    public int Count => items.Count;
    public ICollection<TKey> Keys => keys ??= new(items.Keys, this);
    public ICollection<TValue> Values => values ??= new(items.Values, this);
    public bool IsReadOnly => false;

    public TValue this[TKey key]
    {
        get => items[key];
        set
        {
            items[key] = value;
            changes.Record(key);
        }
    }

    public void Add(TKey key, TValue value)
    {
        items.Add(key, value);
        changes.Record(key);
    }

    public bool Remove(TKey key)
    {
        if (!items.Remove(key))
        {
            return false;
        }

        changes.Record(key);
        return true;
    }

    public void Clear()
    {
        items.Clear();
        changes.Invalidate();
    }

    public bool ContainsKey(TKey key) => items.ContainsKey(key);
    public bool TryGetValue(TKey key, out TValue value) => items.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => items.GetEnumerator();

    object ITrackedCollection.Revision => changes.Revision;
    bool ITrackedCollection.TryGetChanges(object parent, out IEnumerable<object> keys) =>
        changes.TryGetChanges(parent, out keys);

    IEnumerable<TKey> IReadOnlyDictionary<TKey, TValue>.Keys => Keys;
    IEnumerable<TValue> IReadOnlyDictionary<TKey, TValue>.Values => Values;

    private ICollection<KeyValuePair<TKey, TValue>> Pairs => items;
    void ICollection<KeyValuePair<TKey, TValue>>.Add(KeyValuePair<TKey, TValue> pair) => Add(pair.Key, pair.Value);
    bool ICollection<KeyValuePair<TKey, TValue>>.Contains(KeyValuePair<TKey, TValue> pair) => Pairs.Contains(pair);
    void ICollection<KeyValuePair<TKey, TValue>>.CopyTo(KeyValuePair<TKey, TValue>[] array, int index) => Pairs.CopyTo(array, index);
    bool ICollection<KeyValuePair<TKey, TValue>>.Remove(KeyValuePair<TKey, TValue> pair) =>
        Pairs.Contains(pair) && Remove(pair.Key);

    private IDictionary Dictionary => items;
    ICollection IDictionary.Keys => (ICollection)Keys;
    ICollection IDictionary.Values => (ICollection)Values;
    bool IDictionary.IsFixedSize => false;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    void ICollection.CopyTo(Array array, int index) => Dictionary.CopyTo(array, index);
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    IDictionaryEnumerator IDictionary.GetEnumerator() => Dictionary.GetEnumerator();
    bool IDictionary.Contains(object key) => Dictionary.Contains(key);

    object IDictionary.this[object key]
    {
        get => Dictionary[key];
        set
        {
            Dictionary[key] = value;
            changes.Record(key);
        }
    }

    void IDictionary.Add(object key, object value)
    {
        Dictionary.Add(key, value);
        changes.Record(key);
    }

    void IDictionary.Remove(object key)
    {
        if (Dictionary.Contains(key))
        {
            Remove((TKey)key);
        }
    }

    // Dictionary's key/value views can expose the backing dictionary through
    // ICollection.SyncRoot, allowing mutations to bypass the journal.
    private sealed class View<T> : ICollection<T>, ICollection
    {
        private readonly ICollection<T> source;
        private readonly object owner;

        internal View(ICollection<T> source, object owner)
        {
            this.source = source;
            this.owner = owner;
        }

        public int Count => source.Count;
        public bool IsReadOnly => true;
        public bool Contains(T value) => source.Contains(value);
        public void CopyTo(T[] array, int index) => source.CopyTo(array, index);
        public IEnumerator<T> GetEnumerator() => source.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        object ICollection.SyncRoot => owner;
        bool ICollection.IsSynchronized => false;
        void ICollection.CopyTo(Array array, int index) => ((ICollection)source).CopyTo(array, index);
        void ICollection<T>.Add(T item) => throw new NotSupportedException();
        void ICollection<T>.Clear() => throw new NotSupportedException();
        bool ICollection<T>.Remove(T item) => throw new NotSupportedException();
    }
}
