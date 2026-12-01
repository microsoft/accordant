namespace Microsoft.Accordant.ModelChecking.Symbolic;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// A transition system observed through a caller-defined alphabet.
/// Configurations include all control needed to determine successors, not
/// merely the domain state. Equal configurations must have the same expansion.
/// Configurations, letters, and expansions must remain stable during a check.
/// </summary>
public interface ITransitionSystem<TConfiguration, TLetter, TEdge>
{
    IReadOnlyList<TConfiguration> InitialConfigurations { get; }

    IEqualityComparer<TConfiguration> ConfigurationComparer { get; }

    /// <summary>
    /// Expands one exact configuration. The caller supplies terminal completion
    /// as explicit transitions if finite paths should denote infinite behaviors.
    /// An empty complete expansion alone admits no infinite continuation.
    /// </summary>
    TransitionExpansion<TConfiguration, TLetter, TEdge> Expand(TConfiguration configuration);
}

/// <summary>
/// One observed edge. The letter determines predicate truth; the edge payload
/// preserves model identity for witnesses, including parallel edges.
/// Neither state equality nor synthetic completion is inferred by the backend.
/// </summary>
public sealed class ModelTransition<TConfiguration, TLetter, TEdge>
{
    public TConfiguration Target { get; }
    public TLetter Letter { get; }
    public TEdge Edge { get; }

    public ModelTransition(TConfiguration target, TLetter letter, TEdge edge)
    {
        if (target == null) throw new ArgumentNullException(nameof(target));
        Target = target;
        Letter = letter;
        Edge = edge;
    }
}

/// <summary>
/// A snapshot of outgoing transitions and whether that set is complete.
/// Incomplete expansions are frontiers, never terminals or evidence of
/// disabledness. The initial product checker conservatively stops at them,
/// without evaluating their letters, even if some edges are already known.
/// </summary>
public sealed class TransitionExpansion<TConfiguration, TLetter, TEdge>
{
    public IReadOnlyList<ModelTransition<TConfiguration, TLetter, TEdge>> Transitions { get; }
    public bool IsComplete { get; }

    public TransitionExpansion(
        IEnumerable<ModelTransition<TConfiguration, TLetter, TEdge>> transitions,
        bool isComplete)
    {
        if (transitions == null) throw new ArgumentNullException(nameof(transitions));
        var snapshot = transitions.ToArray();
        if (snapshot.Any(transition => transition == null))
            throw new ArgumentException("Transitions cannot contain null.", nameof(transitions));
        Transitions = Array.AsReadOnly(snapshot);
        IsComplete = isComplete;
    }
}
