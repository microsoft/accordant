namespace Accordant.Rltl.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Accordant.ModelChecking.Symbolic;
using NUnit.Framework;

[TestFixture]
public class TransitionSystemScenarioTests
{
    private sealed record Configuration(int Value, string Control)
    {
        public override int GetHashCode() => 0;
        public override string ToString() => "configuration";
    }

    private sealed record Edge(string Name);
    private sealed record Letter(Configuration From, Configuration To, Edge Action, bool Synthetic);

    private sealed class Alphabet : IEffectiveBooleanAlgebra<Func<Letter, bool>, Letter>
    {
        public Func<Letter, bool> Top { get; } = _ => true;
        public Func<Letter, bool> Bottom { get; } = _ => false;
        public Func<Letter, bool> And(Func<Letter, bool> a, Func<Letter, bool> b) => x => a(x) && b(x);
        public Func<Letter, bool> Or(Func<Letter, bool> a, Func<Letter, bool> b) => x => a(x) || b(x);
        public Func<Letter, bool> Not(Func<Letter, bool> predicate) => x => !predicate(x);
        public bool IsSatisfiable(Func<Letter, bool> predicate) => !ReferenceEquals(predicate, Bottom);
        public bool Models(Letter letter, Func<Letter, bool> predicate) => predicate(letter);
    }

    private sealed class TestSystem : ITransitionSystem<Configuration, Letter, Edge>
    {
        internal Dictionary<Configuration, TransitionExpansion<Configuration, Letter, Edge>> Expansions
        { get; } = new();
        internal Dictionary<Configuration, int> ExpansionCalls { get; } = new();
        public IReadOnlyList<Configuration> InitialConfigurations { get; }
        public IEqualityComparer<Configuration> ConfigurationComparer => EqualityComparer<Configuration>.Default;

        internal TestSystem(params Configuration[] initial) => InitialConfigurations = initial;

        public TransitionExpansion<Configuration, Letter, Edge> Expand(Configuration configuration)
        {
            ExpansionCalls.TryGetValue(configuration, out var count);
            ExpansionCalls[configuration] = count + 1;
            return Expansions[configuration];
        }

        internal void Set(Configuration configuration, bool complete = true)
            => Expansions[configuration] = new(
                Array.Empty<ModelTransition<Configuration, Letter, Edge>>(), complete);

        internal Edge Add(Configuration from, Configuration to, string name, bool synthetic = false)
        {
            if (!Expansions.ContainsKey(from)) Set(from);
            var edge = new Edge(name);
            var transition = new ModelTransition<Configuration, Letter, Edge>(
                to, new Letter(from, to, edge, synthetic), edge);
            var previous = Expansions[from];
            Expansions[from] = new(previous.Transitions.Append(transition), previous.IsComplete);
            return edge;
        }

        internal void CompleteTerminal(Configuration terminal)
            => Add(terminal, terminal, "terminal", synthetic: true);
    }

    private readonly Alphabet alphabet = new();

    [TestCase(false)]
    [TestCase(true)]
    public void RequestEventuallyGetsAReply_UnlessRetriesCanStarveIt(bool retries)
    {
        var pending = new Configuration(0, "waiting");
        var replied = new Configuration(1, "replied");
        var system = new TestSystem(pending);
        var retry = retries ? system.Add(pending, pending, "retry") : null;
        system.Add(pending, replied, "reply");
        system.CompleteTerminal(replied);

        var result = Check(system, Eventually(letter => letter.From.Value == 1));

        Assert.That(result.Status, Is.EqualTo(retries ? ModelProductStatus.NonEmpty : ModelProductStatus.Empty));
        if (retries)
        {
            Replay(system, result.Witness);
            Assert.That(result.Witness.Cycle.Select(step => step.Transition.Edge), Has.All.SameAs(retry));
        }
    }

    [Test]
    public void AlreadyResolvedIsAStateFact_NotANewResolutionEvent()
    {
        var resolved = new Configuration(1, "resolved");
        var system = new TestSystem(resolved);
        system.CompleteTerminal(resolved);

        Assert.That(
            Check(system, Eventually(letter => letter.From.Value == 1)).Status,
            Is.EqualTo(ModelProductStatus.Empty));
        var occurrence = Check(system, Eventually(
            letter => letter.From.Value == 0 && letter.To.Value == 1));

        Assert.That(occurrence.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, occurrence.Witness);
        Assert.That(occurrence.Witness.Cycle.Select(step => step.Transition.Letter.Synthetic), Has.All.True);
    }

    [Test]
    public void AReplyThatPersists_IsNotAnInfinitelyRecurringReplyEvent()
    {
        var pending = new Configuration(0, "waiting");
        var replied = new Configuration(1, "replied");
        var system = new TestSystem(pending);
        system.Add(pending, replied, "reply");
        system.CompleteTerminal(replied);
        var algebra = new RltlAlgebra<Func<Letter, bool>>(alphabet);
        var persistent = algebra.Globally(Eventually(letter => letter.From.Value == 1));
        var recurring = algebra.Globally(Eventually(
            letter => letter.From.Value == 0 && letter.To.Value == 1));

        Assert.That(Check(system, persistent).Status, Is.EqualTo(ModelProductStatus.Empty));
        var result = Check(system, recurring);

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, result.Witness);
        Assert.That(result.Witness.Cycle.Select(step => step.Transition.Letter.Synthetic), Has.All.True);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void WalCommitMustPrecedeAcknowledgement_IgnoringNeutralControl(
        bool acknowledgeBeforeCommit, bool neutralControl)
    {
        var initial = new Configuration(0, "initial");
        var submitted = new Configuration(1, "submitted");
        var ready = neutralControl ? new Configuration(1, "handler-ready") : submitted;
        var committed = new Configuration(2, "committed");
        var acknowledged = new Configuration(3, "acknowledged");
        var system = new TestSystem(initial);
        system.Add(initial, submitted, "submit");
        if (neutralControl) system.Add(submitted, ready, "launch-handler");
        if (acknowledgeBeforeCommit)
        {
            system.Add(ready, acknowledged, "ack");
        }
        else
        {
            system.Add(ready, committed, "commit");
            system.Add(committed, acknowledged, "ack");
        }
        system.CompleteTerminal(acknowledged);

        var any = Ere<Func<Letter, bool>>.Star(Ere<Func<Letter, bool>>.Atom(alphabet.Top));
        var submit = Ere<Func<Letter, bool>>.Atom(letter => letter.From.Value == 0 && letter.To.Value == 1);
        var withoutCommit = Ere<Func<Letter, bool>>.Star(
            Ere<Func<Letter, bool>>.Atom(letter => !(letter.From.Value == 1 && letter.To.Value == 2)));
        var ack = Ere<Func<Letter, bool>>.Atom(letter => letter.From.Value != 3 && letter.To.Value == 3);
        var forbidden = Ere<Func<Letter, bool>>.Concat(
            any, Ere<Func<Letter, bool>>.Concat(
                submit, Ere<Func<Letter, bool>>.Concat(withoutCommit, ack)));
        var algebra = new RltlAlgebra<Func<Letter, bool>>(alphabet);
        var result = Check(system, algebra.Trigger(forbidden, algebra.False));

        Assert.That(result.Status, Is.EqualTo(
            acknowledgeBeforeCommit ? ModelProductStatus.NonEmpty : ModelProductStatus.Empty));
        if (acknowledgeBeforeCommit) Replay(system, result.Witness);
    }

    [Test]
    public void EqualDomainStatesWithDifferentControl_AreDistinctDespiteHashAndDisplayCollisions()
    {
        var blocked = new Configuration(0, "blocked");
        var ready = new Configuration(0, "ready");
        var replied = new Configuration(1, "replied");
        var system = new TestSystem(blocked);
        system.Add(blocked, ready, "choose");
        system.Add(ready, replied, "reply");
        system.CompleteTerminal(replied);

        var enabled = Check(system, Eventually(letter =>
            system.Expansions[letter.From].Transitions.Any(transition => transition.Edge.Name == "reply")));
        var completion = Check(system, Eventually(letter => letter.From.Value == 1));

        Assert.That(enabled.Status, Is.EqualTo(ModelProductStatus.Empty));
        Assert.That(completion.Status, Is.EqualTo(ModelProductStatus.Empty));
    }

    [Test]
    public void ParallelEdgesWithIdenticalStateEffects_RetainTheSelectedAction()
    {
        var initial = new Configuration(0, "initial");
        var done = new Configuration(1, "done");
        var system = new TestSystem(initial);
        system.Add(initial, done, "accepted");
        var duplicate = system.Add(initial, done, "double-charge");
        system.CompleteTerminal(done);
        var algebra = new RltlAlgebra<Func<Letter, bool>>(alphabet);
        var property = algebra.Globally(algebra.Atom(letter => letter.Action.Name != "double-charge"));

        var result = Check(system, property);

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, result.Witness);
        Assert.That(
            result.Witness.Prefix.Select(step => step.Transition.Edge),
            Has.Some.SameAs(duplicate));
    }

    [Test]
    public void TerminalCompletionIsExplicit_AnEmptyExpansionDoesNotInventStuttering()
    {
        var pending = new Configuration(0, "waiting");
        var system = new TestSystem(pending);
        system.Set(pending);
        var property = Eventually(letter => letter.From.Value == 1);

        Assert.That(Check(system, property).Status, Is.EqualTo(ModelProductStatus.Empty));
        system.CompleteTerminal(pending);
        var completed = Check(system, property);

        Assert.That(completed.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, completed.Witness);
    }

    [Test]
    public void IncompleteExpansions_AreNotTerminals_AndTheirLettersAreNotGuessed()
    {
        var frontier = new Configuration(0, "unknown");
        var system = new TestSystem(frontier);
        system.Set(frontier, complete: false);
        system.Add(frontier, frontier, "known-but-partial");

        var result = Check(system, Eventually(
            _ => throw new InvalidOperationException("An incomplete observation was evaluated.")));

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.Inconclusive));
        Assert.That(result.Witness, Is.Null);
    }

    [Test]
    public void ADefiniteRetryCycle_OutranksAnUnrelatedUnknownBranch()
    {
        var initial = new Configuration(0, "initial");
        var frontier = new Configuration(0, "unknown");
        var retrying = new Configuration(0, "retrying");
        var system = new TestSystem(initial);
        system.Add(initial, frontier, "unknown-branch");
        system.Add(initial, retrying, "start-worker");
        system.Set(frontier, complete: false);
        system.Add(retrying, retrying, "retry");

        var result = Check(system, Eventually(letter => letter.From.Value == 1));

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, result.Witness);
    }

    [Test]
    public void APropertyAlreadyEstablishedOnTheKnownPrefix_PrunesTheUnknownContinuation()
    {
        var initial = new Configuration(0, "initial");
        var frontier = new Configuration(1, "unknown");
        var system = new TestSystem(initial);
        system.Add(initial, frontier, "advance");
        system.Set(frontier, complete: false);

        var result = Check(system, Eventually(letter => letter.From.Value == 0));

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.Empty));
        Assert.That(system.ExpansionCalls.ContainsKey(frontier), Is.False);
    }

    [Test]
    public void WitnessesPreserveEveryCycleEdge_IncludingTheClosingEdge()
    {
        var initial = new Configuration(0, "initial");
        var queued = new Configuration(0, "queued");
        var running = new Configuration(0, "running");
        var system = new TestSystem(initial);
        var submit = system.Add(initial, queued, "submit");
        var claim = system.Add(queued, running, "claim");
        var retry = system.Add(running, queued, "retry");

        var result = Check(system, Eventually(letter => letter.From.Value == 1));

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, result.Witness);
        Assert.That(result.Witness.Prefix.Select(step => step.Transition.Edge), Has.Some.SameAs(submit));
        Assert.That(result.Witness.Cycle.Select(step => step.Transition.Edge), Has.Some.SameAs(claim));
        Assert.That(result.Witness.Cycle.Select(step => step.Transition.Edge), Has.Some.SameAs(retry));
    }

    [Test]
    public void ExpansionIsCached_AndStopsBeforeAnUnneededBranch()
    {
        var initial = new Configuration(0, "initial");
        var retrying = new Configuration(0, "retrying");
        var unneeded = new Configuration(0, "unneeded");
        var system = new TestSystem(initial);
        system.Add(initial, retrying, "start");
        system.Add(initial, unneeded, "unneeded");
        system.Add(retrying, retrying, "retry");

        var result = Check(system, Eventually(letter => letter.From.Value == 1));

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, result.Witness);
        Assert.That(system.ExpansionCalls.Values, Has.All.EqualTo(1));
        Assert.That(system.ExpansionCalls.ContainsKey(unneeded), Is.False);
    }

    [Test]
    public void AllInitialConfigurationsAreChecked()
    {
        var replied = new Configuration(1, "replied");
        var waiting = new Configuration(0, "waiting");
        var system = new TestSystem(replied, waiting);
        system.CompleteTerminal(replied);
        system.Add(waiting, waiting, "retry");

        var result = Check(system, Eventually(letter => letter.From.Value == 1));

        Assert.That(result.Status, Is.EqualTo(ModelProductStatus.NonEmpty));
        Replay(system, result.Witness);
        Assert.That(result.Witness.InitialConfiguration, Is.EqualTo(waiting));
    }

    private static Rltl<Func<Letter, bool>> Eventually(Func<Letter, bool> predicate)
        => Rltl<Func<Letter, bool>>.Eventually(Rltl<Func<Letter, bool>>.Atom(predicate));

    private ModelProductResult<Configuration, Letter, Edge> Check(
        TestSystem system, Rltl<Func<Letter, bool>> property)
    {
        var algebra = new RltlAlgebra<Func<Letter, bool>>(alphabet);
        var registry = new ConditionRegistry<Func<Letter, bool>>();
        var derivative = new RltlDerivative<Func<Letter, bool>, Letter>(alphabet, registry);
        var abw = derivative.ToABW(algebra.Not(property));
        var automaton = new IncrementalAE<Func<Letter, bool>, Letter, Rltl<Func<Letter, bool>>>(abw).ToNBW();
        return ModelProductCheck.FindAcceptingRun(
            system, automaton, BreakpointState<Rltl<Func<Letter, bool>>>.GetEqualityComparer());
    }

    private static void Replay(TestSystem system, LassoWitness<Configuration, Letter, Edge> witness)
    {
        Assert.That(witness, Is.Not.Null);
        Assert.That(witness.Cycle, Is.Not.Empty);
        Assert.That(system.InitialConfigurations, Does.Contain(witness.InitialConfiguration));
        var current = witness.InitialConfiguration;
        foreach (var step in witness.Prefix)
        {
            AssertStep(system, current, step);
            current = step.Transition.Target;
        }
        var cycleStart = current;
        foreach (var step in witness.Cycle)
        {
            AssertStep(system, current, step);
            current = step.Transition.Target;
        }
        Assert.That(system.ConfigurationComparer.Equals(current, cycleStart), Is.True);
    }

    private static void AssertStep(TestSystem system, Configuration current, LassoStep<Configuration, Letter, Edge> step)
    {
        Assert.That(system.ConfigurationComparer.Equals(current, step.Source), Is.True);
        Assert.That(system.Expansions[current].Transitions, Does.Contain(step.Transition));
        Assert.That(step.Transition.Letter.From, Is.EqualTo(current));
        Assert.That(step.Transition.Letter.To, Is.EqualTo(step.Transition.Target));
        Assert.That(step.Transition.Letter.Action, Is.SameAs(step.Transition.Edge));
    }
}
