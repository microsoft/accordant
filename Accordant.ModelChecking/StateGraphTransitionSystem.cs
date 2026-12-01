namespace Microsoft.Accordant.ModelChecking;

using System;
using System.Collections.Generic;
using Microsoft.Accordant.ModelChecking.Symbolic;

/// <summary>
/// Opt-in experimental adapter for the generic transition-system boundary.
/// Existing checking entry points are unchanged. This adapter supplies terminal
/// stuttering and full transition observations but applies no fairness filter.
/// </summary>
public sealed class StateGraphTransitionSystem
    : ITransitionSystem<StateGraphNode, TransitionContext, StateGraphEdge>
{
    public IReadOnlyList<StateGraphNode> InitialConfigurations { get; }

    public IEqualityComparer<StateGraphNode> ConfigurationComparer
        => ReferenceEqualityComparer.Instance;

    public IEffectiveBooleanAlgebra<IStatePredicate, TransitionContext> Alphabet { get; }

    public StateGraphTransitionSystem(StateGraphNode root)
    {
        if (root == null) throw new ArgumentNullException(nameof(root));
        InitialConfigurations = Array.AsReadOnly(new[] { root });
        Alphabet = new TransitionAlphabet(StatePropEbaProvider.Default);
    }

    public TransitionExpansion<StateGraphNode, TransitionContext, StateGraphEdge> Expand(
        StateGraphNode configuration)
    {
        if (configuration == null) throw new ArgumentNullException(nameof(configuration));
        var edges = configuration.Edges;
        var transitions = new List<ModelTransition<StateGraphNode, TransitionContext, StateGraphEdge>>();
        if (configuration.IsDepthFrontier)
            return new(transitions, isComplete: false);

        if (edges == null || edges.Count == 0)
        {
            transitions.Add(new(
                configuration,
                TransitionContext.Stutter(configuration.State, configuration),
                null));
        }
        else
        {
            foreach (var edge in edges)
                transitions.Add(new(
                    edge.Target,
                    TransitionContext.Edge(
                        configuration.State, edge.StepFunction, edge.Metadata,
                        edge.Target.State, configuration),
                    edge));
        }

        return new(transitions, isComplete: true);
    }

    /// <summary>
    /// Compiles the already-lowered negated property and searches for an
    /// accepting run through the generic backend. NonEmpty means violated.
    /// Frontier handling is conservative, without the existing checker's
    /// state-only pruning or finite-invariant fallback.
    /// </summary>
    public ModelProductResult<StateGraphNode, TransitionContext, StateGraphEdge> FindCounterexample(
        TemporalFormula property)
    {
        if (property == null) throw new ArgumentNullException(nameof(property));
        var algebra = new RltlAlgebra<IStatePredicate>(Alphabet);
        var registry = new ConditionRegistry<IStatePredicate>();
        var derivative = new RltlDerivative<IStatePredicate, TransitionContext>(Alphabet, registry);
        var abw = derivative.ToABW(algebra.Not(property.Core));
        var automaton = new IncrementalAE<IStatePredicate, TransitionContext, Rltl<IStatePredicate>>(abw)
            .ToNBW();
        return ModelProductCheck.FindAcceptingRun(
            this, automaton, BreakpointState<Rltl<IStatePredicate>>.GetEqualityComparer());
    }

    private sealed class TransitionAlphabet : IEffectiveBooleanAlgebra<IStatePredicate, TransitionContext>
    {
        private readonly IEffectiveBooleanAlgebra<IStatePredicate, State> theory;

        internal TransitionAlphabet(IEffectiveBooleanAlgebra<IStatePredicate, State> theory)
            => this.theory = theory;

        public IStatePredicate Top => theory.Top;
        public IStatePredicate Bottom => theory.Bottom;
        public IStatePredicate And(IStatePredicate a, IStatePredicate b) => theory.And(a, b);
        public IStatePredicate Or(IStatePredicate a, IStatePredicate b) => theory.Or(a, b);
        public IStatePredicate Not(IStatePredicate predicate) => theory.Not(predicate);
        public bool IsSatisfiable(IStatePredicate predicate) => theory.IsSatisfiable(predicate);
        public bool Models(TransitionContext letter, IStatePredicate predicate) => predicate.Eval(in letter);
    }
}
