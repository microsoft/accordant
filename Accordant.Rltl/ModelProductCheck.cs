namespace Microsoft.Accordant.ModelChecking.Symbolic;

using System;
using System.Collections.Generic;

/// <summary>
/// On-demand nested-DFS emptiness for a transition system and a symbolic NBW.
/// The caller supplies observation semantics and any terminal completion.
/// This prototype caches expansions and product successors and does not apply
/// a separate fairness filter or introduce stuttering.
/// </summary>
public static class ModelProductCheck
{
    public static ModelProductResult<TConfiguration, TLetter, TEdge> FindAcceptingRun<
        TConfiguration, TLetter, TEdge, TPredicate, TAutomatonState>(
        ITransitionSystem<TConfiguration, TLetter, TEdge> system,
        SymbolicNBW<TPredicate, TLetter, TAutomatonState> automaton,
        IEqualityComparer<TAutomatonState> automatonComparer = null)
    {
        if (system == null) throw new ArgumentNullException(nameof(system));
        if (automaton == null) throw new ArgumentNullException(nameof(automaton));
        var configurationComparer = system.ConfigurationComparer ??
            throw new ArgumentException("A configuration comparer is required.", nameof(system));
        automatonComparer ??= EqualityComparer<TAutomatonState>.Default;

        var nodes = new Dictionary<TConfiguration,
            Dictionary<TAutomatonState, Node<TConfiguration, TLetter, TEdge, TAutomatonState>>>(
                configurationComparer);
        var expansions = new Dictionary<TConfiguration,
            TransitionExpansion<TConfiguration, TLetter, TEdge>>(configurationComparer);
        var reachedFrontier = false;

        Node<TConfiguration, TLetter, TEdge, TAutomatonState> Intern(
            TConfiguration configuration, TAutomatonState state)
        {
            if (!nodes.TryGetValue(configuration, out var byAutomatonState))
            {
                byAutomatonState = new(automatonComparer);
                nodes.Add(configuration, byAutomatonState);
            }

            if (!byAutomatonState.TryGetValue(state, out var node))
            {
                node = new(configuration, state);
                byAutomatonState.Add(state, node);
            }

            return node;
        }

        List<Link<TConfiguration, TLetter, TEdge, TAutomatonState>> Successors(
            Node<TConfiguration, TLetter, TEdge, TAutomatonState> node)
        {
            if (node.Successors != null) return node.Successors;
            node.Successors = new();
            var terms = automaton.GetTransition(node.AutomatonState);
            if (terms.Count == 0) return node.Successors;

            if (!expansions.TryGetValue(node.Configuration, out var expansion))
            {
                expansion = system.Expand(node.Configuration) ??
                    throw new InvalidOperationException("Expansion cannot be null.");
                expansions.Add(node.Configuration, expansion);
            }

            if (!expansion.IsComplete)
            {
                reachedFrontier = true;
                return node.Successors;
            }

            foreach (var transition in expansion.Transitions)
            {
                var seen = new HashSet<TAutomatonState>(automatonComparer);
                foreach (var term in terms)
                {
                    var targets = term.Evaluate(
                        transition.Letter, automaton.Registry, automaton.Eba);
                    foreach (var target in targets)
                        if (seen.Add(target))
                            node.Successors.Add(new(Intern(transition.Target, target), transition));
                }
            }

            return node.Successors;
        }

        List<LassoStep<TConfiguration, TLetter, TEdge>> FindCycle(
            Node<TConfiguration, TLetter, TEdge, TAutomatonState> seed)
        {
            if (seed.InnerVisited) return null;
            seed.InnerVisited = true;
            seed.InnerParent = null;
            var stack = new Stack<Frame<TConfiguration, TLetter, TEdge, TAutomatonState>>();
            stack.Push(new(seed, Successors(seed)));

            while (stack.Count > 0)
            {
                var frame = stack.Peek();
                if (frame.Index == frame.Successors.Count)
                {
                    stack.Pop();
                    continue;
                }

                var link = frame.Successors[frame.Index++];
                if (ReferenceEquals(link.Target, seed))
                {
                    var cycle = new List<LassoStep<TConfiguration, TLetter, TEdge>>();
                    for (var node = frame.Node; !ReferenceEquals(node, seed); node = node.InnerParent)
                        cycle.Add(new(node.InnerParent.Configuration, node.InnerIncoming));
                    cycle.Reverse();
                    cycle.Add(new(frame.Node.Configuration, link.Transition));
                    return cycle;
                }

                if (!link.Target.InnerVisited)
                {
                    link.Target.InnerVisited = true;
                    link.Target.InnerParent = frame.Node;
                    link.Target.InnerIncoming = link.Transition;
                    stack.Push(new(link.Target, Successors(link.Target)));
                }
            }

            return null;
        }

        foreach (var configuration in system.InitialConfigurations)
        {
            foreach (var initialState in automaton.InitialStates)
            {
                var root = Intern(configuration, initialState);
                if (root.OuterVisited) continue;
                root.OuterVisited = true;
                var stack = new Stack<Frame<TConfiguration, TLetter, TEdge, TAutomatonState>>();
                stack.Push(new(root, Successors(root)));

                while (stack.Count > 0)
                {
                    var frame = stack.Peek();
                    if (frame.Index < frame.Successors.Count)
                    {
                        var link = frame.Successors[frame.Index++];
                        if (!link.Target.OuterVisited)
                        {
                            link.Target.OuterVisited = true;
                            link.Target.OuterParent = frame.Node;
                            link.Target.OuterIncoming = link.Transition;
                            stack.Push(new(link.Target, Successors(link.Target)));
                        }
                        continue;
                    }

                    stack.Pop();
                    if (!automaton.IsAccepting(frame.Node.AutomatonState)) continue;
                    var cycle = FindCycle(frame.Node);
                    if (cycle == null) continue;

                    var prefix = new List<LassoStep<TConfiguration, TLetter, TEdge>>();
                    var start = frame.Node;
                    while (start.OuterParent != null)
                    {
                        prefix.Add(new(start.OuterParent.Configuration, start.OuterIncoming));
                        start = start.OuterParent;
                    }
                    prefix.Reverse();
                    var witness = new LassoWitness<TConfiguration, TLetter, TEdge>(
                        start.Configuration, prefix, cycle);
                    return new(ModelProductStatus.NonEmpty, witness);
                }
            }
        }

        return new(reachedFrontier ? ModelProductStatus.Inconclusive : ModelProductStatus.Empty);
    }

    private sealed class Node<TConfiguration, TLetter, TEdge, TAutomatonState>
    {
        internal TConfiguration Configuration { get; }
        internal TAutomatonState AutomatonState { get; }
        internal bool OuterVisited { get; set; }
        internal bool InnerVisited { get; set; }
        internal Node<TConfiguration, TLetter, TEdge, TAutomatonState> OuterParent { get; set; }
        internal Node<TConfiguration, TLetter, TEdge, TAutomatonState> InnerParent { get; set; }
        internal ModelTransition<TConfiguration, TLetter, TEdge> OuterIncoming { get; set; }
        internal ModelTransition<TConfiguration, TLetter, TEdge> InnerIncoming { get; set; }
        internal List<Link<TConfiguration, TLetter, TEdge, TAutomatonState>> Successors { get; set; }

        internal Node(TConfiguration configuration, TAutomatonState state)
        {
            Configuration = configuration;
            AutomatonState = state;
        }
    }

    private sealed record Link<TConfiguration, TLetter, TEdge, TAutomatonState>(
        Node<TConfiguration, TLetter, TEdge, TAutomatonState> Target,
        ModelTransition<TConfiguration, TLetter, TEdge> Transition);

    private sealed class Frame<TConfiguration, TLetter, TEdge, TAutomatonState>
    {
        internal Node<TConfiguration, TLetter, TEdge, TAutomatonState> Node { get; }
        internal List<Link<TConfiguration, TLetter, TEdge, TAutomatonState>> Successors { get; }
        internal int Index { get; set; }

        internal Frame(
            Node<TConfiguration, TLetter, TEdge, TAutomatonState> node,
            List<Link<TConfiguration, TLetter, TEdge, TAutomatonState>> successors)
        {
            Node = node;
            Successors = successors;
        }
    }
}
