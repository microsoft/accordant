// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

// Collection<T> routes reads (including its explicit IList members) through
// its backing IList<T>. Keep inherited slots distinct from explicit writes:
// assigning a branch-local object must not clone it a second time.
internal sealed class BranchList<T> : IList<T>
{
    private readonly ImmutableList<T>.Builder items;
    private BranchMap branch;
    private FrozenReads parentReads;
    internal FrozenReads Reads { get; private set; }
    private HashSet<int> assigned = new();
    private HashSet<int> pending;

    internal BranchList(IList<T> items, BranchMap branch, BranchList<T> parent)
    {
        this.items = (ImmutableList<T>.Builder)items;
        this.branch = branch;
        parentReads = parent?.Reads?.SharedSlots;
        if (branch.Tree && parent?.pending != null) pending = new(parent.pending);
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

    internal IEnumerable<T> Detach(FreezeVisits scope)
    {
        if (branch == null)
        {
            if (scope?.Transition != true) Reads?.EnableValidation();
            return null;
        }

        // Do not retain a journal entry for every slot materialized by Freeze.
        Changes.Invalidate();
        bool sparse = scope is { Transition: true } && pending != null;
        var exposed = scope is { Transition: true } ? new HashSet<int>() : null;
        void DetachSlot(int i)
        {
            var value = scope == null ? this[i] : (T)(object)scope.FreezeSlot(Peek(i));
            if (value is State { IsSnapshot: false }) exposed?.Add(i);
            if (!ReferenceEquals(items[i], value)) items[i] = value;
        }

        if (sparse)
        {
            pending.UnionWith(assigned);
            foreach (var index in pending) DetachSlot(index);
        }
        else
        {
            for (int i = 0; i < Count; i++) DetachSlot(i);
        }

        branch = null;
        Reads = sparse ? new FrozenReads(true, sharedSlots: true) : scope?.Reads;
        parentReads = null;
        pending = exposed;
        assigned = null;
        return sparse ? exposed.Select(index => items[index]) : null;
    }

    private T Inherited(T value) => parentReads == null ? value : parentReads.Read(value, false);

    internal object Peek(int index) =>
        Reads != null ? Reads.Read(items[index], false) :
        branch == null || assigned.Contains(index) ? items[index] : branch.Peek(Inherited(items[index]));

    private T Resolve(int index, T value)
    {
        if (Reads != null) return Reads.Read(value, true);
        if (branch == null || assigned.Contains(index))
        {
            return value;
        }

        Changes.Record(index);
        pending?.Add(index);
        return branch.Resolve(Inherited(value));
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
        pending?.Remove(index);
        Shift(index, -1);
    }

    private void Shift(int index, int by)
    {
        if (index >= Count - (by > 0 ? 1 : 0))
        {
            return;
        }

        static HashSet<int> ShiftSlots(HashSet<int> slots, int index, int by) =>
            slots == null || slots.Count == 0 ? slots : new HashSet<int>(slots.Select(slot => slot < index ? slot : slot + by));

        assigned = ShiftSlots(assigned, index, by);
        pending = ShiftSlots(pending, index, by);
    }

    public void Clear()
    {
        items.Clear();
        Reads = null;
        parentReads = null;
        pending = null;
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
