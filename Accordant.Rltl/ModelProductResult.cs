namespace Microsoft.Accordant.ModelChecking.Symbolic;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>The emptiness outcome for a model and an accepting automaton.</summary>
public enum ModelProductStatus
{
    Empty,
    NonEmpty,
    Inconclusive
}

/// <summary>
/// An accepting run, if one exists, or an inconclusive result when an unknown
/// continuation could affect emptiness. When the automaton recognizes the
/// negated property, NonEmpty means the property is violated.
/// </summary>
public sealed class ModelProductResult<TConfiguration, TLetter, TEdge>
{
    public ModelProductStatus Status { get; }
    public LassoWitness<TConfiguration, TLetter, TEdge> Witness { get; }

    internal ModelProductResult(
        ModelProductStatus status,
        LassoWitness<TConfiguration, TLetter, TEdge> witness = null)
    {
        Status = status;
        Witness = witness;
    }
}

/// <summary>A witnessed edge with its exact source configuration.</summary>
public readonly struct LassoStep<TConfiguration, TLetter, TEdge>
{
    public TConfiguration Source { get; }
    public ModelTransition<TConfiguration, TLetter, TEdge> Transition { get; }

    internal LassoStep(
        TConfiguration source,
        ModelTransition<TConfiguration, TLetter, TEdge> transition)
    {
        Source = source;
        Transition = transition;
    }
}

/// <summary>
/// A finite prefix followed by a nonempty repeating cycle. Every consumed
/// letter and edge payload is preserved, including the closing cycle edge.
/// The prefix starts at InitialConfiguration; the cycle returns to its source
/// under the transition system's configuration comparer.
/// </summary>
public sealed class LassoWitness<TConfiguration, TLetter, TEdge>
{
    public TConfiguration InitialConfiguration { get; }
    public IReadOnlyList<LassoStep<TConfiguration, TLetter, TEdge>> Prefix { get; }
    public IReadOnlyList<LassoStep<TConfiguration, TLetter, TEdge>> Cycle { get; }

    internal LassoWitness(
        TConfiguration initialConfiguration,
        IEnumerable<LassoStep<TConfiguration, TLetter, TEdge>> prefix,
        IEnumerable<LassoStep<TConfiguration, TLetter, TEdge>> cycle)
    {
        InitialConfiguration = initialConfiguration;
        Prefix = Array.AsReadOnly(prefix.ToArray());
        Cycle = Array.AsReadOnly(cycle.ToArray());
        if (Cycle.Count == 0)
            throw new ArgumentException("An accepting lasso must have a nonempty cycle.", nameof(cycle));
    }
}
