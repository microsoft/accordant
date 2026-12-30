// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Experimental ordered journal payload. Unlike StateChangeSet, this cannot detect a
/// wrong parent or a divergent successor. Only use with a trusted, sequenced journal.
/// </summary>
public sealed class StateEditBatch<TState> where TState : State
{
    private readonly Document document;

    private StateEditBatch(Document document) => this.document = document;

    public int Count => document.Edits.Count;

    /// <summary>Freeze a changed private successor; discard a zero-edit candidate.</summary>
    public static StateEditBatch<TState> Capture(TState parent, TState successor) => Capture(parent, successor, null);

    internal static StateEditBatch<TState> Capture(TState parent, TState successor, Dictionary<object, object> clones)
    {
        StateChangeSet<TState>.CheckRoot(parent, nameof(parent));
        StateChangeSet<TState>.CheckRoot(successor, nameof(successor));
        return new StateEditBatch<TState>(new Document
        {
            Format = "edits-only-v1",
            Root = State.GetStableTypeName(typeof(TState)),
            Edits = StateChangeSet<TState>.Compare(parent, successor, clones, true)
        });
    }

    public string ToJson() => JsonSerializer.Serialize(document);

    /// <summary>Apply a trusted edit batch to the next parent in order. No state hashes are checked.</summary>
    public static TState Replay(TState parent, string payload)
    {
        StateChangeSet<TState>.CheckRoot(parent, nameof(parent));
        var batch = JsonSerializer.Deserialize<Document>(payload);
        if (batch == null || batch.Format != "edits-only-v1" || batch.Root != State.GetStableTypeName(typeof(TState))
            || batch.Edits == null || batch.Edits.Exists(edit => edit == null || !edit.IsValid()))
        {
            throw new JsonException("Invalid or incompatible edits-only payload.");
        }

        var result = StateChangeSet<TState>.ApplyEdits(parent, batch.Edits);
        result.FreezeForTransition();
        return result;
    }

    private sealed class Document
    {
        [JsonRequired] public string Format { get; set; }
        [JsonRequired] public string Root { get; set; }
        [JsonRequired] public List<StateEdit> Edits { get; set; }
    }
}
