namespace Accordant.ModelChecking.Tests;

using System.Collections.Generic;
using System.Linq;
using Microsoft.Accordant;
using Microsoft.Accordant.ModelChecking;
using Microsoft.Accordant.ModelChecking.Symbolic;
using NUnit.Framework;

[TestFixture]
public class TransitionSystemAdapterTests
{
    private sealed class CounterState : State
    {
        internal int Value { get; }
        internal CounterState(int value) => Value = value;

        protected override void CloneInternal(Dictionary<object, object> map)
            => map[this] = new CounterState(Value);
        protected override void FreezeComponents(HashSet<object> visited) { }
        protected override string StringRepresentationInternal(
            Dictionary<object, string> paths, string path, bool forceRecompute)
            => $"Value={Value}";
    }

    private sealed class ReplyStep : IStepFunction
    {
        public string StepFunctionId => "reply";

        public IList<StepResult> Apply(
            IState state, IReadOnlyList<(IStepFunction, StateGraphNode)> path)
            => ((CounterState)state).Value == 0
                ? new[]
                {
                    new StepResult
                    {
                        State = new CounterState(1),
                        StepFunctions = new IStepFunction[] { this },
                        EdgeMetadata = "reply"
                    }
                }
                : null;
    }

    private sealed class NamedStep : IStepFunction
    {
        public string StepFunctionId { get; }
        internal NamedStep(string name) => StepFunctionId = name;
        public IList<StepResult> Apply(
            IState state, IReadOnlyList<(IStepFunction, StateGraphNode)> path) => null;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CompleteEagerAndLazyGraphs_PreserveStateAndTransitionProperties(bool lazy)
    {
        var root = Graph(lazy);
        var formula = Formula.For<CounterState>();
        var properties = new TemporalFormula[]
        {
            formula.Eventually(formula.Observe(state => state.Value == 1)),
            formula.Eventually(formula.ObserveTransition((from, to) => to.Value > from.Value)),
            formula.Always(formula.ObserveTransition((from, to) => to.Value >= from.Value))
        };
        var adapter = new StateGraphTransitionSystem(root);

        foreach (var property in properties)
        {
            Assert.That(adapter.FindCounterexample(property).Status, Is.EqualTo(ModelProductStatus.Empty));
            Assert.That(root.Check(property).Status, Is.EqualTo(PropertyCheckingStatus.Holds));
        }
    }

    [Test]
    public void TerminalStatePersists_WithoutInventingAChangingOccurrence()
    {
        var root = Node(1);
        var adapter = new StateGraphTransitionSystem(root);
        var formula = Formula.For<CounterState>();
        var stateFact = formula.Eventually(formula.Observe(state => state.Value == 1));
        var occurrence = formula.Eventually(formula.ObserveTransition((_, _) => true));

        Assert.That(adapter.FindCounterexample(stateFact).Status, Is.EqualTo(ModelProductStatus.Empty));
        var result = adapter.FindCounterexample(occurrence);

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Assert.That(root.Check(occurrence).Status, Is.EqualTo(PropertyCheckingStatus.Violated));
        Assert.That(result.Witness.Cycle.Select(step => step.Transition.Edge), Has.All.Null);
        Assert.That(
            result.Witness.Cycle.Select(step => step.Transition.Letter.Action),
            Has.All.InstanceOf<StutterAction>());
        Assert.That(
            result.Witness.Cycle.Select(step => step.Transition.Letter.SourceNode),
            Has.All.SameAs(root));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void IncompleteEagerAndLazyGraphs_DoNotInventDisabledness(bool lazy)
    {
        var root = Graph(lazy, maxDepth: 1);
        var exact = Formula.For<CounterState>().AllowStutterSensitiveFormulas();
        var property = exact.Eventually(exact.Not(exact.Enabled<ReplyStep>()));

        var result = new StateGraphTransitionSystem(root).FindCounterexample(property);

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.Inconclusive));
        Assert.That(root.Check(property).Status, Is.EqualTo(PropertyCheckingStatus.InconclusiveBound));
        Assert.That(result.Witness, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SafePatternsIgnoreNeutralControl_WhileNextCountsPhysicalSteps(bool neutral)
    {
        var root = Node(0);
        var ready = neutral ? Node(0) : root;
        var replied = Node(1);
        if (neutral) Add(root, ready, "choose");
        Add(ready, replied, "reply");
        var formula = Formula.For<CounterState>();
        var exact = formula.AllowStutterSensitiveFormulas();
        var goal = formula.Observe(state => state.Value == 1);
        var pattern = formula.ChangingStep(formula.ObserveTransition(
            (from, to) => from.Value == 0 && to.Value == 1));
        var safe = formula.After(pattern, goal);
        var next = exact.Next(goal);
        var adapter = new StateGraphTransitionSystem(root);

        Assert.That(adapter.FindCounterexample(safe).Status, Is.EqualTo(ModelProductStatus.Empty));
        Assert.That(root.Check(safe).Status, Is.EqualTo(PropertyCheckingStatus.Holds));
        Assert.That(adapter.FindCounterexample(next).Status, Is.EqualTo(
            neutral ? ModelProductStatus.NonEmpty : ModelProductStatus.Empty));
        Assert.That(root.Check(next).Status, Is.EqualTo(
            neutral ? PropertyCheckingStatus.Violated : PropertyCheckingStatus.Holds));
    }

    [Test]
    public void ParallelEdgesPreserveTheActionMetadataAndOriginalGraphEdge()
    {
        var root = Node(0);
        var terminal = Node(1);
        Add(root, terminal, "accepted");
        var forbidden = Add(root, terminal, "double-charge");
        var exact = Formula.For<CounterState>().AllowStutterSensitiveFormulas();
        var property = exact.Always(exact.Not(exact.ObserveAction<string>(
            metadata => metadata == "double-charge")));

        var result = new StateGraphTransitionSystem(root).FindCounterexample(property);

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Assert.That(root.Check(property).Status, Is.EqualTo(PropertyCheckingStatus.Violated));
        var step = result.Witness.Prefix.Single(item => ReferenceEquals(item.Transition.Edge, forbidden));
        Assert.That(step.Source, Is.SameAs(root));
        Assert.That(step.Transition.Letter.From, Is.SameAs(root.State));
        Assert.That(step.Transition.Letter.To, Is.SameAs(terminal.State));
        Assert.That(step.Transition.Letter.Action, Is.SameAs(forbidden.StepFunction));
        Assert.That(step.Transition.Letter.Metadata, Is.SameAs(forbidden.Metadata));
    }

    [Test]
    public void WeakFairnessCanBeLoweredIntoTheProperty_WithoutASeparateFilter()
    {
        var root = Node(0);
        var terminal = Node(1);
        Add(root, root, "retry");
        Add(root, terminal, "reply");
        var formula = Formula.For<CounterState>();
        var exact = formula.AllowStutterSensitiveFormulas();
        var progress = formula.Eventually(formula.Observe(state => state.Value == 1));
        var enabled = exact.EnabledAction<string>(metadata => metadata == "reply");
        var taken = exact.ObserveAction<string>(metadata => metadata == "reply");
        var weak = exact.Implies(exact.Stabilizes(enabled), exact.InfinitelyOften(taken));
        var property = exact.Implies(weak, progress);
        var adapter = new StateGraphTransitionSystem(root);

        Assert.That(adapter.FindCounterexample(progress).Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Assert.That(adapter.FindCounterexample(property).Status, Is.EqualTo(ModelProductStatus.Empty));
        Assert.That(root.Check(property).Status, Is.EqualTo(PropertyCheckingStatus.Holds));
        Assert.That(
            root.Check(progress, fairness: Fairness.WeakAction<string>(metadata => metadata == "reply")).Status,
            Is.EqualTo(PropertyCheckingStatus.Holds));
    }

    [Test]
    public void ARealNeutralActionCanRecur_WithoutMakingDomainProgress()
    {
        var root = Node(0);
        Add(root, root, "publish");
        var formula = Formula.For<CounterState>();
        var exact = formula.AllowStutterSensitiveFormulas();
        var activity = exact.InfinitelyOften(exact.ObserveAction<string>(metadata => metadata == "publish"));
        var progress = formula.Eventually(formula.ObserveTransition((_, _) => true));
        var adapter = new StateGraphTransitionSystem(root);

        Assert.That(adapter.FindCounterexample(activity).Status, Is.EqualTo(ModelProductStatus.Empty));
        Assert.That(adapter.FindCounterexample(progress).Status, Is.EqualTo(ModelProductStatus.NonEmpty));
    }

    [Test]
    public void AnIntermittentlyEnabledReplyNeedsStrongRatherThanWeakFairness()
    {
        var waiting = Node(0);
        var calling = Node(0);
        var terminal = Node(1);
        Add(waiting, calling, "call-gateway");
        Add(calling, waiting, "transient-failure");
        Add(calling, terminal, "reply");
        var formula = Formula.For<CounterState>();
        var exact = formula.AllowStutterSensitiveFormulas();
        var progress = formula.Eventually(formula.Observe(state => state.Value == 1));
        var enabled = exact.EnabledAction<string>(metadata => metadata == "reply");
        var taken = exact.ObserveAction<string>(metadata => metadata == "reply");
        var weak = exact.Implies(exact.Stabilizes(enabled), exact.InfinitelyOften(taken));
        var strong = exact.Implies(exact.InfinitelyOften(enabled), exact.InfinitelyOften(taken));
        var adapter = new StateGraphTransitionSystem(waiting);

        Assert.That(
            adapter.FindCounterexample(exact.Implies(weak, progress)).Status,
            Is.EqualTo(ModelProductStatus.NonEmpty));
        Assert.That(
            adapter.FindCounterexample(exact.Implies(strong, progress)).Status,
            Is.EqualTo(ModelProductStatus.Empty));
        Assert.That(
            waiting.Check(progress, fairness: Fairness.StrongAction<string>(metadata => metadata == "reply")).Status,
            Is.EqualTo(PropertyCheckingStatus.Holds));
    }

    private static StateGraphNode Graph(bool lazy, int maxDepth = -1)
        => StateGraph.ExploreStateGraph(
            new IStepFunction[] { new ReplyStep() }, new CounterState(0),
            maxDepth: maxDepth, lazy: lazy);

    private static StateGraphNode Node(int value)
    {
        var state = new CounterState(value);
        state.Freeze();
        return new StateGraphNode
        {
            State = state,
            StepFunctions = new List<IStepFunction>(),
            Edges = new List<StateGraphEdge>()
        };
    }

    private static StateGraphEdge Add(StateGraphNode from, StateGraphNode to, string name)
    {
        var step = new NamedStep(name);
        from.StepFunctions.Add(step);
        var edge = new StateGraphEdge { Target = to, StepFunction = step, Metadata = name };
        from.Edges.Add(edge);
        return edge;
    }
}
