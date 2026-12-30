// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

[State]
public partial class NestedRow : State
{
    [ThreadStatic]
    public static int Created;
    public NestedRow() => Created++;
    public int Value { get; set; }
    public NestedRow Next { get; set; }
    public BranchRow Detail { get; set; }
    public StateList<NestedRow> Children { get; set; } = new();
    public StateDictionary<string, NestedRow> Links { get; set; } = new();
    public List<NestedRow> Ordinary { get; set; } = new();
}

[State]
public partial class NestedRoot : State
{
    public StateList<BranchRow> Details { get; set; } = new();
    public StateDictionary<string, NestedRow> Rows { get; set; } = new();
    public StateList<NestedRow> Queue { get; set; } = new();
    public NestedRow Selected { get; set; }
}

[TestFixture]
public class NestedBranchTests
{
    private static NestedRoot Graph()
    {
        var root = new NestedRoot();
        var a = new NestedRow { Value = 1, Detail = new() };
        var b = new NestedRow { Value = 2, Detail = a.Detail };
        root.Details.Add(a.Detail);
        root.Rows["a"] = a;
        root.Queue.Add(b);
        a.Children.Add(b);
        b.Links["a"] = a;
        b.Next = b;
        a.Ordinary.Add(a);
        for (int i = 0; i < 12; i++)
        {
            var node = new NestedRow { Value = i };
            node.Next = node;
            root.Rows[i.ToString()] = node;
        }
        return root;
    }

    [Test]
    public void ForkAndInspectionDoNotCopyUnvisitedCyclicEntries()
    {
        var parent = Graph();
        parent.Freeze();
        var expected = (NestedRoot)parent.Clone();
        expected.Queue[0].Value++;
        NestedRow.Created = 0;
        var fork = new TrackedStateClone<NestedRoot>(parent);
        Assert.That(fork.Capture().Count, Is.Zero);
        Assert.That(fork.Value.GetStateHash(), Is.EqualTo(parent.GetStateHash()));
        Assert.That(NestedRow.Created, Is.Zero);
        var b = fork.Value.Queue[0];
        Assert.That(NestedRow.Created, Is.EqualTo(1), "read");
        Assert.That(ReferenceEquals(b.Next, b), Is.True);
        b.Value++;
        var delta = fork.Capture();
        Assert.That(NestedRow.Created, Is.EqualTo(1), "capture");
        Assert.That(fork.Value.StringRepresentation(), Is.EqualTo(expected.StringRepresentation()));
        Assert.That(fork.Value.GetStateHash(), Is.EqualTo(expected.GetStateHash()));
        Assert.That(NestedRow.Created, Is.EqualTo(1));
        var replay = StateChangeSet<NestedRoot>.FromJson(delta.ToJson()).Apply(parent);
        Assert.That(NestedRow.Created, Is.EqualTo(2));
        Assert.That(replay.Rows["a"].Children[0], Is.SameAs(replay.Queue[0]));
        Assert.That(replay.Queue[0].Links["a"], Is.SameAs(replay.Rows["a"]));
        Assert.That(replay.Rows["a"].Ordinary[0], Is.SameAs(replay.Rows["a"]));
        Assert.That(replay.Rows["a"].Detail, Is.SameAs(replay.Details[0]));
        parent.ValidateNotMutated();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FreezePreservesAliasesInEitherTraversalOrder(bool transition)
    {
        var parent = Graph();
        parent.Freeze();
        var fork = new TrackedStateClone<NestedRoot>(parent);
        if (transition) fork.Value.FreezeForTransition();
        else fork.Value.Freeze();
        Assert.That(fork.Value.Details[0], Is.SameAs(fork.Value.Rows["a"].Detail));
        Assert.That(fork.Value.Queue[0].Detail, Is.SameAs(fork.Value.Details[0]));
        Assert.That(fork.Value.GetStateHash(), Is.EqualTo(parent.GetStateHash()));
        Assert.That(fork.Value.StringRepresentation(), Is.EqualTo(parent.StringRepresentation()));
    }

    [Test]
    public void JoinedSiblingSubtreesHaveDisjointDescendantsAndPreservePublicAliases()
    {
        var root = new NestedRoot();
        root.Rows["a"] = new NestedRow { Next = new NestedRow { Detail = new() } };
        root.Freeze();
        NestedRoot Fork()
        {
            var fork = new TrackedStateClone<NestedRoot>(root).Value;
            fork.FreezeForTransition();
            return fork;
        }
        var left = Fork();
        var right = Fork();
        var joined = new NestedRoot { Rows = left.Rows, Selected = right.Rows["a"] };
        joined.Queue.Add(left.Rows["a"].Next);
        joined.Freeze();
        var eager = (NestedRoot)joined.Clone();
        var child = new TrackedStateClone<NestedRoot>(joined);
        Assert.That(child.Value.Rows["a"].Next, Is.SameAs(child.Value.Queue[0]));
        Assert.That(child.Value.Selected.Next, Is.Not.SameAs(child.Value.Queue[0]));
        child.Value.Queue[0].Value++;
        eager.Queue[0].Value++;
        Assert.That(child.Value.GetStateHash(), Is.EqualTo(eager.GetStateHash()));
        Assert.That(child.Capture().Apply(joined).StringRepresentation(), Is.EqualTo(eager.StringRepresentation()));
        joined.ValidateNotMutated();
    }

    [TestCase(173)]
    [TestCase(7219)]
    public void NestedTransitionsMatchEagerOracle(int seed)
    {
        var rng = new Random(seed);
        var expected = Graph();
        var parent = Graph();
        var replica = Graph();
        parent.Freeze();
        replica.FreezeForTransition();
        for (int step = 0; step < 96; step++)
        {
            var branch = new TrackedStateClone<NestedRoot>(parent);
            var operations = Enumerable.Range(0, 4).Select(_ => (rng.Next(13), rng.Next(12).ToString(), rng.Next(12).ToString())).ToArray();
            void Modify(NestedRoot root)
            {
                foreach (var (op, key, other) in operations)
                {
                    var row = root.Rows[key];
                    switch (op)
                    {
                        case 0: row.Next = root.Rows[other]; break;
                        case 1: row.Next = null; break;
                        case 2: row.Children.Add(root.Queue[0]); break;
                        case 3: row.Links[key] = root.Rows[other]; break;
                        case 4: root.Queue.Insert(0, row); break;
                        case 5 when root.Queue.Count > 1: root.Queue.RemoveAt(0); break;
                        case 6: root.Selected = row; break;
                        case 7: root.Rows[key] = new NestedRow { Detail = root.Details[0] }; break;
                        case 8: root.Rows[key] = root.Rows[other]; break;
                        case 9: row.Ordinary.Add(root.Queue[0]); break;
                        case 10: root.Queue[0].Value++; break;
                        case 11: row.Detail = new BranchRow(); break;
                        case 12: root.Details[0].Properties[key] = other; break;
                    }
                }
            }
            Modify(expected);
            Modify(branch.Value);
            string where = $"seed {seed} step {step}";
            var hash = ((NestedRoot)expected.Clone()).GetStateHash();
            Assert.That(branch.Value.StringRepresentation(true), Is.EqualTo(expected.StringRepresentation(true)), where);
            Assert.That(branch.Value.GetStateHash(), Is.EqualTo(hash), where);
            var delta = branch.CaptureForTransition();
            if (delta.Count > 0) parent = branch.Value;
            Assert.That(parent.GetStateHash(), Is.EqualTo(hash), where);
            replica = StateChangeSet<NestedRoot>.FromJson(delta.ToJson()).ApplyForTransition(replica);
            Assert.That(replica.StringRepresentation(true), Is.EqualTo(expected.StringRepresentation(true)), where);
            Assert.That(parent.StringRepresentation(true), Is.EqualTo(expected.StringRepresentation(true)), where);
        }
    }

    [Test, Explicit("Differential fuzzing of nested graphs with direct and collection back edges")]
    public void ExtendedNestedBranchFuzz()
    {
        for (int seed = 0; seed < 64; seed++) NestedTransitionsMatchEagerOracle(seed);
    }

    [Test]
    public void EditsOnlyReplayKeepsAliasesAndRejectsCheckedPayloads()
    {
        var parent = Graph();
        parent.FreezeForTransition();
        var replica = (NestedRoot)parent.Clone();
        replica.FreezeForTransition();
        var random = new Random(734);
        for (int i = 0; i < 128; i++)
        {
            var fork = new TrackedStateClone<NestedRoot>(parent);
            var row = fork.Value.Rows[random.Next(12).ToString()];
            row.Next = fork.Value.Queue[0];
            row.Value++;
            fork.Value.Queue.Insert(0, row);
            if (i % 2 == 0) fork.Value.Queue.RemoveAt(1);
            var batch = fork.CaptureEditsOnly();
            var json = batch.ToJson();
            Assert.That(json, Does.Not.Contain("\"Before\"").And.Not.Contain("\"After\""));
            if (i == 0)
            {
                Assert.Throws<System.Text.Json.JsonException>(() => StateChangeSet<NestedRoot>.FromJson(json));
                var checkedJson = StateChangeSet<NestedRoot>.Capture(parent, fork.Value).ToJson();
                Assert.Throws<System.Text.Json.JsonException>(() => StateEditBatch<NestedRoot>.Replay(parent, checkedJson));
            }
            replica = StateEditBatch<NestedRoot>.Replay(replica, json);
            parent = fork.Value;
            Assert.That(replica.GetStateHash(), Is.EqualTo(parent.GetStateHash()));
            Assert.That(replica.StringRepresentation(true), Is.EqualTo(parent.StringRepresentation(true)));
        }
    }

    [Test]
    public void DescendantFrozenOnlyByItsOwnerRetainsCrossSlotAliases()
    {
        var shared = new NestedRow();
        var row = new NestedRow { Next = shared, Children = { new NestedRow { Next = shared } } };
        new NestedRoot { Selected = row }.Freeze();
        var fork = new TrackedStateClone<NestedRow>(row);
        fork.Value.Next.Value = 99;
        var delta = fork.CaptureForTransition();
        var replay = delta.ApplyForTransition(row);
        foreach (var result in new[] { fork.Value, replay })
        {
            Assert.That(result.Children[0].Next, Is.SameAs(result.Next));
            Assert.That(result.Next.Value, Is.EqualTo(99));
        }
        Assert.That(shared.Value, Is.Zero);
    }

    [Test]
    public void ReadingParentAfterForkDoesNotReplaceTheChildsCopy()
    {
        var initial = new NestedRoot();
        initial.Rows["row"] = new NestedRow { Next = new NestedRow { Value = 10 } };
        initial.Freeze();
        var parent = new TrackedStateClone<NestedRoot>(initial).Value;
        parent.Freeze();
        var fork = new TrackedStateClone<NestedRoot>(parent);
        var child = fork.Value.Rows["row"];
        child.Next.Value = 42;
        Assert.That(parent.Rows["row"].Next.Value, Is.EqualTo(10));
        Assert.That(fork.Value.Rows["row"], Is.SameAs(child));
        Assert.That(fork.Capture().Apply(parent).Rows["row"].Next.Value, Is.EqualTo(42));
        parent.ValidateNotMutated();
    }

    [Test]
    public void SiblingPrivateTreesNeverMergeHiddenGrandchildren()
    {
        var root = new NestedRoot();
        root.Rows["r"] = new NestedRow { Next = new NestedRow { Value = 5 } };
        root.Freeze();
        NestedRoot Sibling()
        {
            var copy = new TrackedStateClone<NestedRoot>(root).Value;
            copy.FreezeForTransition();
            return copy;
        }
        var joined = new NestedRow { Links = Sibling().Rows, Children = { new NestedRow { Links = Sibling().Rows } } };
        joined.FreezeForTransition();
        var expected = (NestedRow)joined.Clone();
        Assert.That(joined.GetStateHash(), Is.EqualTo(expected.GetStateHash()));
        Assert.That(joined.StringRepresentation(), Is.EqualTo(expected.StringRepresentation()));
        var fork = new TrackedStateClone<NestedRow>(joined);
        fork.Value.Links["r"].Next.Value = 11;
        Assert.That(fork.Value.Children[0].Links["r"].Next.Value, Is.EqualTo(5));
        expected.Links["r"].Next.Value = 11;
        Assert.That(fork.Capture().Apply(joined).GetStateHash(), Is.EqualTo(expected.GetStateHash()));
    }

    [Test]
    public void WarmTreeCopiesOnlyEditedPathsAcrossRepeatedPublications()
    {
        var parent = new NestedRoot();
        var folder = new NestedRow();
        for (int i = 0; i < 256; i++) folder.Children.Add(new NestedRow { Next = new NestedRow() });
        parent.Rows["folder"] = folder;
        var expected = (NestedRoot)parent.Clone();
        parent.FreezeForTransition();
        for (int i = 0; i < 20; i++)
        {
            expected.Rows["folder"].Children[i].Next.Value++;
            NestedRow.Created = 0;
            var branch = new TrackedStateClone<NestedRoot>(parent);
            branch.Value.Rows["folder"].Children[i].Next.Value++;
            var delta = branch.CaptureForTransition();
            if (i > 0) Assert.That(NestedRow.Created, Is.LessThan(10), $"generation {i}");
            Assert.That(delta.Count, Is.EqualTo(1));
            Assert.That(branch.Value.GetStateHash(), Is.EqualTo(expected.GetStateHash()));
            parent = branch.Value;
        }
    }

    [Test]
    public void ParallelForksDoNotPublishMutationsIntoTheSharedBacking()
    {
        var root = new NestedRoot();
        root.Rows["r"] = new NestedRow { Children = { new NestedRow { Detail = new() } } };
        root.Freeze();
        System.Threading.Tasks.Parallel.For(0, 32, i =>
        {
            var frozen = new TrackedStateClone<NestedRoot>(root).Value;
            frozen.Freeze();
            var branch = new TrackedStateClone<NestedRoot>(frozen);
            branch.Value.Rows["r"].Children[0].Detail.Properties["fork"] = i.ToString();
            var copy = branch.CaptureForTransition().ApplyForTransition(frozen);
            Assert.That(copy.Rows["r"].Children[0].Detail.Properties["fork"], Is.EqualTo(i.ToString()));
            frozen.Rows["r"].Children[0].Detail.Properties["bad"] = "write";
            Assert.Throws<StateFrozenException>(frozen.ValidateNotMutated);
        });
        root.ValidateNotMutated();
    }
}
