// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;

/// <summary>
/// An opt-in state list. Clones track indexed writes and the earliest index
/// affected by structural edits across both generic and non-generic list APIs.
/// </summary>
public sealed class StateList<T> : Collection<T>, ITrackedList, ICollection
{
    private readonly CollectionChanges changes;
    private int firstShift = int.MaxValue;

    public StateList() : base(ImmutableList.CreateBuilder<T>()) => changes = new();

    public StateList(IEnumerable<T> items) : base(Copy(items)) => changes = new(items);

    private static IList<T> Copy(IEnumerable<T> items)
    {
        if (items is StateList<T> source)
        {
            // ToImmutable freezes the builder's current nodes. Concurrent
            // branches must not race while publishing the first snapshot.
            var builder = (ImmutableList<T>.Builder)source.Items;
            lock (builder)
            {
                return builder.ToImmutable().ToBuilder();
            }
        }

        return ImmutableList.CreateRange(items).ToBuilder();
    }

    object ITrackedCollection.Revision => changes.Revision;
    object ICollection.SyncRoot => this;
    int ITrackedList.FirstShift => firstShift;

    bool ITrackedCollection.TryGetChanges(object parent, out IEnumerable<object> indices) =>
        changes.TryGetChanges(parent, out indices);

    protected override void SetItem(int index, T item)
    {
        base.SetItem(index, item);
        changes.Record(index);
    }

    protected override void InsertItem(int index, T item)
    {
        base.InsertItem(index, item);
        RecordShift(index);
    }

    protected override void RemoveItem(int index)
    {
        base.RemoveItem(index);
        RecordShift(index);
    }

    protected override void ClearItems()
    {
        base.ClearItems();
        RecordShift(0);
    }

    private void RecordShift(int index)
    {
        firstShift = Math.Min(firstShift, index);
        changes.Record(index);
    }
}
