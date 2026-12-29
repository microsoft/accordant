// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;

/// <summary>
/// An opt-in state list. Clones track indexed writes and the earliest index
/// affected by structural edits across both generic and non-generic list APIs.
/// </summary>
public sealed class StateList<T> : Collection<T>, ITrackedList, ICollection
{
    private readonly CollectionChanges changes;
    private int firstShift = int.MaxValue;

    public StateList() => changes = new();

    public StateList(IEnumerable<T> items) : base(new List<T>(items)) => changes = new(items);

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
