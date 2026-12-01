namespace Accordant.Rltl.Tests;

using System.Collections.Generic;
using Microsoft.Accordant.ModelChecking.Symbolic;
using NUnit.Framework;

[TestFixture]
public class StandaloneAnalysisTests
{
    private sealed class ReplyAlphabet : IEffectiveBooleanAlgebra<int, bool>
    {
        internal const int Pending = 1;
        internal const int Completed = 2;

        public int Top => Pending | Completed;
        public int Bottom => 0;
        public int And(int a, int b) => a & b;
        public int Or(int a, int b) => a | b;
        public int Not(int predicate) => Top ^ predicate;
        public bool IsSatisfiable(int predicate) => predicate != Bottom;
        public bool Models(bool replied, int predicate)
            => (predicate & (replied ? Completed : Pending)) != 0;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ModelChecking_UsesOnlyGenericAutomata(bool canWaitForever)
    {
        var alphabet = new ReplyAlphabet();
        var algebra = new RltlAlgebra<int>(alphabet);
        var registry = new ConditionRegistry<int>();
        var property = algebra.Globally(algebra.Implies(
            algebra.Atom(ReplyAlphabet.Pending),
            algebra.Eventually(algebra.Atom(ReplyAlphabet.Completed))));

        Assert.That(
            HasCounterexample(alphabet, registry, algebra.Not(property), canWaitForever),
            Is.EqualTo(canWaitForever));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RegexPrefixObligation_CanBeCheckedAgainstAnIndependentModel(bool canWaitForever)
    {
        var alphabet = new ReplyAlphabet();
        var algebra = new RltlAlgebra<int>(alphabet);
        var registry = new ConditionRegistry<int>();
        var prefix = Ere<int>.Concat(
            Ere<int>.Star(Ere<int>.Atom(alphabet.Top)),
            Ere<int>.Atom(ReplyAlphabet.Pending));
        var property = algebra.Trigger(
            prefix,
            algebra.Eventually(algebra.Atom(ReplyAlphabet.Completed)));

        Assert.That(
            HasCounterexample(alphabet, registry, algebra.Not(property), canWaitForever),
            Is.EqualTo(canWaitForever));
    }

    [Test]
    public void FormulaAnalysis_UsesTheSuppliedPredicateTheory()
    {
        var alphabet = new ReplyAlphabet();
        var algebra = new RltlAlgebra<int>(alphabet);
        var pending = algebra.Atom(ReplyAlphabet.Pending);
        var completed = algebra.Atom(ReplyAlphabet.Completed);

        Assert.That(
            RltlLanguageEquivalence.AreEquivalent(
                alphabet, algebra, algebra.Not(pending), completed),
            Is.True);
        Assert.That(
            RltlLanguageEquivalence.IsLanguageEmpty(
                alphabet,
                algebra.And(algebra.Eventually(completed), algebra.Globally(pending))),
            Is.True);
    }

    private static bool HasCounterexample(
        ReplyAlphabet alphabet,
        ConditionRegistry<int> registry,
        Rltl<int> negatedProperty,
        bool canWaitForever)
    {
        var derivative = new RltlDerivative<int, bool>(alphabet, registry);
        var abw = derivative.ToABW(negatedProperty);
        var propertyAutomaton = new IncrementalAE<int, bool, Rltl<int>>(abw).ToNBW();
        var model = BuildReplyModel(alphabet, registry, canWaitForever);
        var product = NbwProduct.Intersect(
            model,
            propertyAutomaton,
            comparer2: BreakpointState<Rltl<int>>.GetComparer(Comparer<Rltl<int>>.Default));

        return !SymbolicNbwEmptiness.IsEmpty(product, alphabet);
    }

    private static SymbolicNBW<int, bool, int> BuildReplyModel(
        ReplyAlphabet alphabet,
        ConditionRegistry<int> registry,
        bool canWaitForever)
    {
        var comparer = Comparer<int>.Default;
        var empty = TransitionTerm<StateSet<int>>.Leaf(StateSet<int>.Empty(comparer));
        var pendingTargets = canWaitForever ? new[] { 0, 1 } : new[] { 1 };
        var transitions = new Dictionary<int, IReadOnlyList<TransitionTerm<StateSet<int>>>>
        {
            [0] = new[]
            {
                TransitionTerm<StateSet<int>>.Ite(
                    registry.Register(ReplyAlphabet.Pending),
                    TransitionTerm<StateSet<int>>.Leaf(new StateSet<int>(pendingTargets, comparer)),
                    empty)
            },
            [1] = new[]
            {
                TransitionTerm<StateSet<int>>.Ite(
                    registry.Register(ReplyAlphabet.Completed),
                    TransitionTerm<StateSet<int>>.Leaf(StateSet<int>.Singleton(1, comparer)),
                    empty)
            }
        };

        return new SymbolicNBW<int, bool, int>(
            alphabet, registry, new[] { 0 }, _ => true, transitions);
    }
}
