// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Detached edits from one concrete state to another. Capture after choosing a
/// successor, not before resolving nondeterminism. Neither input is retained.
/// </summary>
/// <typeparam name="TState">The concrete root state type.</typeparam>
public sealed class StateChangeSet<TState> where TState : State
{
    private readonly Document document;

    private StateChangeSet(Document document) => this.document = document;

    /// <summary>Number of edits, not the number of mutations made during the transition.</summary>
    public int Count => document.Edits.Count;

    /// <summary>
    /// Compares two stable graphs. The parent need not be frozen but must not
    /// have been mutated while constructing the successor.
    /// </summary>
    public static StateChangeSet<TState> Capture(TState parent, TState successor) =>
        Capture(parent, successor, null);

    internal static StateChangeSet<TState> Capture(TState parent, TState successor, Dictionary<object, object> clones)
    {
        CheckRoot(parent, nameof(parent));
        CheckRoot(successor, nameof(successor));
        return new StateChangeSet<TState>(new Document
        {
            Version = 1,
            Root = State.GetStableTypeName(typeof(TState)),
            Before = parent.GetStateHash(),
            After = successor.GetStateHash(),
            Edits = new StateChangeWriter(clones).Compare(parent, successor)
        });
    }

    /// <summary>
    /// Applies the edits to a fresh, unfrozen clone. An incompatible base or
    /// result throws without modifying the parent. Hashes are consistency
    /// checks, not authentication; only read trusted change sets. A frozen
    /// parent must remain frozen while the result can defer leaf copies.
    /// </summary>
    public TState Apply(TState parent)
    {
        CheckRoot(parent, nameof(parent));
        if (parent.GetStateHash() != document.Before)
        {
            throw new InvalidOperationException("The state does not match the change set's parent.");
        }

        var result = ApplyEdits(parent);
        if (result.GetStateHash() != document.After)
        {
            throw new InvalidOperationException("The reconstructed state does not match the captured successor.");
        }

        return result;
    }

    /// <summary>
    /// Rebinds trusted edits after an additive schema change. The caller must
    /// independently verify the old journal chain and schema compatibility:
    /// hashes computed with the old fields cannot validate the new graph.
    /// Use Apply for normal replay.
    /// </summary>
    public StateChangeSet<TState> RebaseForSchemaMigration(TState upgradedParent)
    {
        CheckRoot(upgradedParent, nameof(upgradedParent));
        var successor = ApplyEdits(upgradedParent);
        return Capture(upgradedParent, successor);
    }

    private TState ApplyEdits(TState parent)
    {
        var result = parent.IsFrozen && parent.HasDeferredCollections
            ? (TState)parent.Clone(new BranchMap())
            : (TState)parent.Clone();
        foreach (var edit in document.Edits)
        {
            edit.Apply(result);
        }

        return result;
    }

    /// <summary>Serializes just the edits and their version and consistency checks.</summary>
    public string ToJson() => JsonSerializer.Serialize(document);

    /// <summary>Reads a trusted change set. Paths and values are resolved during Apply.</summary>
    public static StateChangeSet<TState> FromJson(string json)
    {
        var value = JsonSerializer.Deserialize<Document>(json);
        if (value == null || value.Version != 1 || value.Root != State.GetStableTypeName(typeof(TState))
            || value.Edits == null || value.Edits.Exists(e => e == null || !e.IsValid()))
        {
            throw new JsonException("Invalid or incompatible Accordant change set.");
        }

        return new StateChangeSet<TState>(value);
    }

    internal static void CheckRoot(TState state, string name)
    {
        if (state == null)
        {
            throw new ArgumentNullException(name);
        }

        if (state.GetType() != typeof(TState))
        {
            throw new ArgumentException("Use the concrete root state type.", name);
        }
    }

    private sealed class Document
    {
        public int Version { get; set; }
        public string Root { get; set; }
        [JsonRequired] public ulong Before { get; set; }
        [JsonRequired] public ulong After { get; set; }
        public List<StateEdit> Edits { get; set; }
    }
}
