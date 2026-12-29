// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;

// Collection<T> routes reads (including its explicit IList members) through
// its backing IList<T>. Keep inherited slots distinct from explicit writes:
// assigning a branch-local object must not clone it a second time.
internal sealed class BranchList<T> : IList<T>
{
    private readonly ImmutableList<T>.Builder items;
    private BranchMap branch;
    internal FrozenReads Reads { get; private set; }
    private HashSet<int> assigned = new();

    internal BranchList(IList<T> items, BranchMap branch)
    {
        this.items = (ImmutableList<T>.Builder)items;
        this.branch = branch;
    }

    internal bool IsDetached => branch == null;
    internal BranchMap Owner => branch;
    internal CollectionChanges Changes { private get; set; }

    internal IList<T> Copy()
    {
        lock (items)
        {
            return items.ToImmutable().ToBuilder();
        }
    }

    internal void Detach(FreezeVisits scope)
    {
        if (branch == null)
        {
            return;
        }

        // Do not retain a journal entry for every slot materialized by Freeze.
        Changes.Invalidate();
        for (int i = 0; i < Count; i++)
        {
            items[i] = scope == null ? this[i] : (T)(object)scope.FreezeSlot(Peek(i));
        }

        branch = null;
        Reads = scope?.Reads;
        assigned = null;
    }

    internal object Peek(int index) =>
        Reads != null ? Reads.Read(items[index], false) :
        branch == null || assigned.Contains(index) ? items[index] : branch.Peek(items[index]);

    private T Resolve(int index, T value)
    {
        if (Reads != null) return Reads.Read(value, true);
        if (branch == null || assigned.Contains(index))
        {
            return value;
        }

        Changes.Record(index);
        return branch.Resolve(value);
    }

    public T this[int index]
    {
        get => Resolve(index, items[index]);
        set
        {
            items[index] = value;
            assigned?.Add(index);
        }
    }

    public bool IsReadOnly => false;
    public int Count => items.Count;
    public void Add(T item) => Insert(Count, item);

    public void Insert(int index, T item)
    {
        items.Insert(index, item);
        Shift(index, 1);
        assigned?.Add(index);
    }

    public void RemoveAt(int index)
    {
        items.RemoveAt(index);
        assigned?.Remove(index);
        Shift(index, -1);
    }

    private void Shift(int index, int by)
    {
        if (assigned == null || assigned.Count == 0 || index >= Count - (by > 0 ? 1 : 0))
        {
            return;
        }

        var shifted = new HashSet<int>();
        foreach (var slot in assigned)
        {
            shifted.Add(slot < index ? slot : slot + by);
        }

        assigned = shifted;
    }

    public void Clear()
    {
        items.Clear();
        Reads = null;
        branch = null;
        assigned = null;
    }

    public bool Contains(T item) => IndexOf(item) >= 0;

    public int IndexOf(T item)
    {
        int index = 0;
        foreach (var value in this)
        {
            if (EqualityComparer<T>.Default.Equals(value, item)) return index;
            index++;
        }

        return -1;
    }

    public bool Remove(T item)
    {
        int index = IndexOf(item);
        if (index < 0) return false;
        RemoveAt(index);
        return true;
    }

    public void CopyTo(T[] array, int arrayIndex)
    {
        if (array == null) throw new ArgumentNullException(nameof(array));
        if (arrayIndex < 0) throw new ArgumentOutOfRangeException(nameof(arrayIndex));
        if (array.Length - arrayIndex < Count) throw new ArgumentException("Insufficient space.", nameof(array));
        foreach (var value in this) array[arrayIndex++] = value;
    }

    public IEnumerator<T> GetEnumerator()
    {
        int index = 0;
        foreach (var value in items)
        {
            yield return Resolve(index, value);
            index++;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
