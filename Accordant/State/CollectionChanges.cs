// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections.Generic;
using System.Threading;

internal interface ITrackedCollection
{
    object Revision { get; }
    bool TryGetChanges(object parent, out IEnumerable<object> changes);
}

internal interface ITrackedList : ITrackedCollection
{
    int FirstShift { get; }
}

// A revision token identifies a particular collection at a particular point
// in time without keeping the parent (or earlier generations) alive.
internal sealed class CollectionChanges
{
    private object revision;
    private object origin;
    private HashSet<object> touched;

    internal CollectionChanges(object source = null) => origin = (source as ITrackedCollection)?.Revision;

    internal object Revision => LazyInitializer.EnsureInitialized(ref revision);

    internal void Record(object key)
    {
        revision = null;
        if (origin != null)
        {
            (touched ??= new()).Add(key);
        }
    }

    internal void Invalidate()
    {
        revision = null;
        origin = null;
        touched = null;
    }

    internal bool TryGetChanges(object parent, out IEnumerable<object> changes)
    {
        changes = touched ?? (IEnumerable<object>)Array.Empty<object>();
        return origin != null && parent is ITrackedCollection tracked && ReferenceEquals(tracked.Revision, origin);
    }
}
