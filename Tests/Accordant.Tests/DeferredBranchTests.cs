// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant.Tests;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

[State]
public partial class BranchRow : State
{
    [ThreadStatic]
    public static int Created;

    public BranchRow() => Created++;
    public Dictionary<string, string> Properties { get; set; } = new();
}

[State]
public partial class EncodingProbe : State
{
    [ThreadStatic]
    public static int Reads;
    public int Probe { get { Reads++; return 0; } set { } }
    public string Value { get; set; }
}

[State]
public partial class BranchTable : State
{
    public StateDictionary<string, BranchRow> Rows { get; set; } = new();
    public StateList<BranchRow> Queue { get; set; } = new();
    public BranchRow Selected { get; set; }
}

[State]
public partial class TrackedTable<T> : State where T : State
{
    public StateDictionary<string, T> Entities { get; set; } = new();
}

[State]
public partial class CyclicTable : State
{
    public StateDictionary<string, ChangeNode> Nodes { get; set; } = new();
}

[TestFixture]
public class DeferredBranchTests
{
    private static BranchTable Create(int count)
    {
        var table = new BranchTable();
        for (int i = 0; i < count; i++)
        {
            var row = new BranchRow { Properties = { ["id"] = i.ToString() } };
            table.Rows.Add(i.ToString(), row);
            table.Queue.Add(row);
        }

        table.Freeze();
        return table;
    }

    [Test]
    public void TransitionFreezeDoesNotFingerprintEvenOnPrivateSnapshotReads()
    {
        var parent = new TrackedTable<EncodingProbe>();
        for (int i = 0; i < 64; i++) parent.Entities[i.ToString()] = new EncodingProbe();
        EncodingProbe.Reads = 0;
        parent.FreezeForTransition();
        Assert.That(EncodingProbe.Reads, Is.Zero);
        Assert.Throws<InvalidOperationException>(parent.ValidateNotMutated);
        Assert.Throws<InvalidOperationException>(parent.Entities["0"].ValidateNotMutated);

        var first = new TrackedStateClone<TrackedTable<EncodingProbe>>(parent).Value;
        first.FreezeForTransition();
        Assert.That(EncodingProbe.Reads, Is.EqualTo(64)); // one private copy per leaf
        var second = new TrackedStateClone<TrackedTable<EncodingProbe>>(first).Value;
        EncodingProbe.Reads = 0;
        second.FreezeForTransition();
        Assert.That(EncodingProbe.Reads, Is.Zero);
        var row = second.Entities["1"];
        Assert.That(EncodingProbe.Reads, Is.EqualTo(1));
        Assert.Throws<InvalidOperationException>(row.ValidateNotMutated);
        Assert.That(second.StringRepresentation(), Is.EqualTo(parent.StringRepresentation()));
        second.Freeze();
        second.ValidateNotMutated();
        row.ValidateNotMutated();
        second.Entities["2"].ValidateNotMutated();
        row.Value = "bad";
        Assert.Throws<StateFrozenException>(second.ValidateNotMutated);
        Assert.Throws<StateFrozenException>(row.ValidateNotMutated);
    }

    [Test]
    public void WarmTransitionTreesTrackShiftedExposuresAndReusedDictionarySlots()
    {
        var parent = new BranchTable();
        for (int i = 0; i < 32; i++)
        {
            parent.Rows.Add(i.ToString(), new BranchRow());
            parent.Queue.Add(new BranchRow());
        }

        var eager = (BranchTable)parent.Clone();
        parent.FreezeForTransition();
        for (int generation = 0; generation < 40; generation++)
        {
            var branch = new TrackedStateClone<BranchTable>(parent);
            var key = (generation % 32).ToString();
            void Edit(BranchTable table)
            {
                var row = table.Queue[10];
                table.Queue.Insert(0, new BranchRow());
                table.Queue.RemoveAt(20);
                row.Properties[key] = "shifted";
                table.Rows[key].Properties[key] = "edited";
                string replaced = ((generation + 5) % 32).ToString();
                table.Rows.Remove(replaced);
                table.Rows.Add(replaced, new BranchRow());
            }

            Edit(eager);
            BranchRow.Created = 0;
            Edit(branch.Value);
            var delta = branch.Capture();
            branch.Value.FreezeForTransition();
            if (generation > 0)
            {
                // Four new or exposed rows and at most four public rows
                // from the previous generation requiring private copies.
                Assert.That(BranchRow.Created, Is.LessThanOrEqualTo(8));
            }

            var replica = delta.Apply(parent);
            replica.FreezeForTransition();
            Assert.That(replica.GetStateHash(), Is.EqualTo(eager.GetStateHash()));
            Assert.That(branch.Value.StringRepresentation(), Is.EqualTo(eager.StringRepresentation()));
            Assert.That(branch.Value.Queue[11].IsFrozen, Is.True);
            Assert.That(branch.Value.Rows[key].IsFrozen, Is.True);
            parent = branch.Value;
        }
    }

    [Test]
    public void PersistentSlotsHaveDistinctIdentitiesWhenFrozenSiblingsAreComposed()
    {
        var root = new BranchTable();
        for (int i = 0; i < 12; i++) root.Queue.Add(new BranchRow());
        root.FreezeForTransition();
        BranchTable Fork(BranchTable parent)
        {
            var child = new TrackedStateClone<BranchTable>(parent).Value;
            child.FreezeForTransition();
            return child;
        }

        var warm = Fork(root);
        var left = Fork(warm);
        var right = Fork(warm);
        var joined = new BranchTable { Selected = left.Queue[1], Queue = right.Queue };
        joined.Rows.Add("right", right.Queue[1]);
        joined.FreezeForTransition();
        var (eager, map) = joined.CloneWithMap<BranchTable>();
        Assert.That(map[left.Queue[1]], Is.SameAs(eager.Selected));
        Assert.That(map[right.Queue[1]], Is.SameAs(eager.Rows["right"]));
        Assert.That(eager.Selected, Is.Not.SameAs(eager.Queue[1]));
        Assert.That(joined.GetStateHash(), Is.EqualTo(eager.GetStateHash()));
        var child = new TrackedStateClone<BranchTable>(joined);
        child.Value.Queue[1].Properties.Add("edit", "1");
        var replay = child.Capture().Apply(joined);
        replay.FreezeForTransition();
        Assert.That(replay.Rows["right"], Is.SameAs(replay.Queue[1]));
        Assert.That(replay.Selected.Properties, Is.Empty);
        left.Queue[1].Properties["bad"] = "2";
        Assert.That(right.Queue[1].Properties, Is.Empty);
        Assert.That(warm.Queue[1].Properties, Is.Empty);
    }

    [Test]
    public void WarmForkOnlyEncodesExposedRows()
    {
        var parent = new TrackedTable<EncodingProbe>();
        for (int i = 0; i < 32; i++) parent.Entities[i.ToString()] = new EncodingProbe();
        parent.Freeze();
        var first = new TrackedStateClone<TrackedTable<EncodingProbe>>(parent).Value;
        var baseline = first.GetStateHash();
        var second = new TrackedStateClone<TrackedTable<EncodingProbe>>(parent).Value;
        EncodingProbe.Reads = 0;
        Assert.That(second.GetStateHash(), Is.EqualTo(baseline));
        Assert.That(EncodingProbe.Reads, Is.Zero);
        second.Entities["0"].Value = "changed";
        EncodingProbe.Reads = 0;
        var changed = second.GetStateHash();
        Assert.That(EncodingProbe.Reads, Is.EqualTo(1));
        Assert.That(changed, Is.Not.EqualTo(baseline));
        second.Entities["0"].Value = null;
        Assert.That(second.GetStateHash(), Is.EqualTo(baseline));
    }

    [Test]
    public void FrozenForksReusePrivatePayloadsButNeverExposeThem()
    {
        var parent = Create(64);
        var first = new TrackedStateClone<BranchTable>(parent).Value;
        first.Freeze();
        var second = new TrackedStateClone<BranchTable>(parent).Value;
        BranchRow.Created = 0;
        second.Freeze();
        var branch = new TrackedStateClone<BranchTable>(second);
        Assert.That(branch.Capture().Count, Is.Zero);
        branch.Value.Freeze();
        Assert.That(branch.Value.GetStateHash(), Is.EqualTo(parent.GetStateHash()));
        Assert.That(branch.Value.StringRepresentation(), Is.EqualTo(parent.StringRepresentation()));
        Assert.That(BranchRow.Created, Is.Zero);

        var row = second.Queue[1];
        Assert.That(row.IsFrozen, Is.True);
        Assert.That(second.Rows["1"], Is.SameAs(row));
        Assert.That(BranchRow.Created, Is.EqualTo(1));
        Assert.That(new StateList<BranchRow>(second.Queue)[1], Is.SameAs(row));
        Assert.That(new StateDictionary<string, BranchRow>(second.Rows, second.Rows.Comparer)["1"], Is.SameAs(row));
        Assert.That(first.Queue[1], Is.Not.SameAs(row));
        Assert.That(branch.Value.Queue[1], Is.Not.SameAs(row));
        row.Properties.Clear();
        Assert.Throws<StateFrozenException>(() => second.ValidateNotMutated());
        parent.ValidateNotMutated();
        first.ValidateNotMutated();
        branch.Value.ValidateNotMutated();
    }

    [Test]
    public void ExposedFrozenCopiesKeepIdentityAcrossComposedGraphsAndConcurrentReads()
    {
        var parent = Create(8);
        var fork = new TrackedStateClone<BranchTable>(parent).Value;
        fork.Freeze();
        var values = new BranchRow[64];
        System.Threading.Tasks.Parallel.For(0, values.Length, i =>
            values[i] = i % 2 == 0 ? fork.Queue[0] : fork.Rows["0"]);
        Assert.That(values.All(v => ReferenceEquals(v, values[0])), Is.True);
        var composed = new BranchTable { Rows = fork.Rows, Queue = fork.Queue, Selected = values[0] };
        composed.Freeze();
        var child = new TrackedStateClone<BranchTable>(composed);
        Assert.That(child.Value.Queue[0], Is.SameAs(child.Value.Selected));
        child.Value.Selected.Properties.Clear();
        var copy = child.Capture().Apply(composed);
        Assert.That(copy.Selected, Is.SameAs(copy.Rows["0"]));
        Assert.That(copy.GetStateHash(), Is.EqualTo(child.Value.GetStateHash()));
        var (eager, map) = composed.CloneWithMap<BranchTable>();
        Assert.That(map[values[0]], Is.SameAs(eager.Rows["0"]));
    }

    [Test]
    public void CachedLeafEncodingMatchesStreamingAcrossShiftsEditsAndBackReferences()
    {
        var parent = new BranchTable();
        var row = new BranchRow { Properties = { ["α"] = new string('β', 9000), ["n"] = null } };
        parent.Rows["\"\\"] = row;
        parent.Queue.Add(row);
        parent.Queue.Add(null);
        parent.Freeze();
        var eager = (BranchTable)parent.Clone();
        for (int i = 0; i < 5; i++)
        {
            var child = new TrackedStateClone<BranchTable>(parent).Value;
            Assert.That(child.GetStateHash(), Is.EqualTo(eager.GetStateHash()));
            child.Queue.Insert(0, new BranchRow());
            eager.Queue.Insert(0, new BranchRow());
            Assert.That(child.GetStateHash(), Is.EqualTo(eager.GetStateHash()));
            if (i == 3)
            {
                child.Rows["\"\\"].Properties.Remove("n");
                eager.Rows["\"\\"].Properties.Remove("n");
                Assert.That(child.GetStateHash(), Is.EqualTo(eager.GetStateHash()));
            }

            child.Freeze();
            Assert.That(child.StringRepresentation(), Is.EqualTo(eager.StringRepresentation()));
            Assert.That(child.GetStateHash(), Is.EqualTo(eager.GetStateHash()));
            parent = child;
        }
    }

    [Test]
    public void ReplayIntoFrozenGenericTableMaterializesOnlyModifiedRows()
    {
        var parent = new TrackedTable<BranchRow>();
        for (int i = 0; i < 256; i++)
        {
            parent.Entities[i.ToString()] = new BranchRow();
        }

        parent.Freeze();
        var branch = new TrackedStateClone<TrackedTable<BranchRow>>(parent);
        branch.Value.Entities["12"].Properties["changed"] = "value";
        branch.Value.Entities.Remove("50");
        var delta = branch.Capture();
        BranchRow.Created = 0;
        var replay = StateChangeSet<TrackedTable<BranchRow>>.FromJson(delta.ToJson()).Apply(parent);
        Assert.That(BranchRow.Created, Is.EqualTo(1));
        Assert.That(replay.Entities.ContainsKey("50"), Is.False);
        Assert.That(replay.Entities["12"].Properties["changed"], Is.EqualTo("value"));
        replay.Entities["13"].Properties["changed"] = "later";
        Assert.That(parent.Entities["13"].Properties, Is.Empty);
        Assert.That(branch.Value.Entities["13"].Properties, Is.Empty);
        Assert.That(BranchRow.Created, Is.EqualTo(3));
    }

    [Test]
    public void SparseCaptureClonesOnlyTheRowExposedToTheModel()
    {
        var parent = Create(2048);
        BranchRow.Created = 0;
        var branch = new TrackedStateClone<BranchTable>(parent);
        Assert.That(branch.Value.Rows.Keys.Count(), Is.EqualTo(2048));
        Assert.That(branch.Capture().Count, Is.Zero);
        Assert.That(BranchRow.Created, Is.Zero);
        branch.Value.Rows["900"].Properties["id"] = "edited";
        Assert.That(branch.Value.Queue[900].Properties["id"], Is.EqualTo("edited"));
        Assert.That(branch.Value.Queue[900], Is.SameAs(branch.Value.Rows["900"]));
        branch.Value.Queue.RemoveAt(0);
        branch.Value.Rows.Remove("0");
        var delta = branch.Capture();
        Assert.That(BranchRow.Created, Is.EqualTo(1));
        Assert.That(delta.Count, Is.EqualTo(3));
        Assert.That(parent.Rows["900"].Properties["id"], Is.EqualTo("900"));
        var copy = StateChangeSet<BranchTable>.FromJson(delta.ToJson()).Apply(parent);
        Assert.That(copy.Queue[899], Is.SameAs(copy.Rows["900"]));
        Assert.That(copy.StringRepresentation(), Is.EqualTo(branch.Value.StringRepresentation()));
    }

    [Test]
    public void UniqueLeavesCanBecomeAliasedWithoutLosingUnrecordedNestedChanges()
    {
        var parent = new BranchTable();
        for (int i = 0; i < 128; i++)
        {
            parent.Rows[i.ToString()] = new BranchRow();
            parent.Queue.Add(new BranchRow());
        }

        parent.Freeze();
        BranchRow.Created = 0;
        var branch = new TrackedStateClone<BranchTable>(parent);
        var child = branch.Value;
        child.Selected = child.Rows["4"];
        child.Selected.Properties["color"] = "red";
        child.Queue[3] = child.Selected;
        child.Rows["7"] = child.Queue[9];
        child.Queue[9].Properties.Add("color", "blue");
        child.Queue.RemoveAt(64);
        var delta = branch.Capture();
        Assert.That(BranchRow.Created, Is.EqualTo(2));
        var copy = delta.Apply(parent);
        Assert.That(copy.Selected, Is.SameAs(copy.Rows["4"]));
        Assert.That(copy.Selected, Is.SameAs(copy.Queue[3]));
        Assert.That(copy.Rows["7"], Is.SameAs(copy.Queue[9]));
        Assert.That(copy.StringRepresentation(), Is.EqualTo(child.StringRepresentation()));
    }

    [TestCase(71)]
    [TestCase(271)]
    public void SparseTreeJournalsMatchEagerGraphComparison(int seed)
    {
        var parent = new BranchTable();
        for (int i = 0; i < 24; i++)
        {
            parent.Rows[i.ToString()] = new BranchRow { Properties = { ["k"] = $"row-{i}" } };
            parent.Queue.Add(new BranchRow { Properties = { ["k"] = $"item-{i}" } });
        }

        parent.Freeze();
        var random = new Random(seed);
        for (int round = 0; round < 256; round++)
        {
            var branch = new TrackedStateClone<BranchTable>(parent);
            var eager = (BranchTable)parent.Clone();
            for (int i = 0; i < 12; i++)
            {
                string key = random.Next(26).ToString();
                int index = random.Next(eager.Queue.Count);
                int operation = random.Next(10);
                void Edit(BranchTable table)
                {
                    switch (operation)
                    {
                        case 0: table.Rows.Remove(key); break;
                        case 1: table.Rows[key] = table.Queue[index]; break;
                        case 2: table.Queue[index].Properties[key] = "changed"; break;
                        case 3: table.Queue.Insert(index, new BranchRow()); break;
                        case 4: table.Queue.RemoveAt(index); break;
                        case 5: table.Selected = table.Queue[index]; break;
                        case 6: table.Rows[key] = new BranchRow(); break;
                        case 7: table.Queue[index] = table.Queue[0]; break;
                        case 8 when table.Rows.TryGetValue(key, out var value): value.Properties.Clear(); break;
                        case 9: table.Queue[index] = new BranchRow(); break;
                    }
                }

                Edit(branch.Value);
                Edit(eager);
            }

            var copy = branch.Capture().Apply(parent);
            Assert.That(copy.StringRepresentation(), Is.EqualTo(eager.StringRepresentation()), $"seed {seed} round {round}");
        }
    }

    [Test]
    public void EagerPropertyAndDeferredCollectionsUseOneIdentityMap()
    {
        var parent = new BranchTable { Selected = new() };
        parent.Rows.Add("x", parent.Selected);
        parent.Queue.Add(parent.Selected);
        parent.Freeze();
        var branch = new TrackedStateClone<BranchTable>(parent);
        branch.Value.Selected.Properties["touched"] = "yes";
        var copy = branch.Capture().Apply(parent);
        Assert.That(copy.Rows["x"], Is.SameAs(copy.Selected));
        Assert.That(copy.Queue[0], Is.SameAs(copy.Selected));
        Assert.That(copy.Rows["x"].Properties["touched"], Is.EqualTo("yes"));
        Assert.That(parent.Selected.Properties, Is.Empty);
    }

    [Test]
    public void PublicReadPathsCannotExposeAnInheritedParentNode()
    {
        var parent = Create(4);
        var branch = new TrackedStateClone<BranchTable>(parent).Value;
        var values = new BranchRow[4];
        branch.Rows.Values.CopyTo(values, 0);
        var list = new BranchRow[4];
        branch.Queue.CopyTo(list, 0);
        var pairs = new DictionaryEntry[4];
        ((ICollection)branch.Rows).CopyTo(pairs, 0);
        var entries = ((IDictionary)branch.Rows).GetEnumerator();
        Assert.That(entries.MoveNext(), Is.True);
        Assert.That(entries.Value, Is.SameAs(values[0]));
        for (int i = 0; i < 4; i++)
        {
            Assert.That(branch.Rows.TryGetValue(i.ToString(), out var value), Is.True);
            Assert.That(value, Is.Not.SameAs(parent.Queue[i]));
            Assert.That(value, Is.SameAs(values[i]));
            Assert.That(value, Is.SameAs(pairs[i].Value));
            Assert.That(value, Is.SameAs(list[i]));
            Assert.That(value, Is.SameAs(((IList)branch.Queue)[i]));
            Assert.That(value, Is.SameAs(((IDictionary)branch.Rows)[i.ToString()]));
            Assert.That(branch.Queue.IndexOf(value), Is.EqualTo(i));
        }

        Assert.That(branch.Queue.Contains(parent.Queue[0]), Is.False);
        Assert.That(new StateList<BranchRow>(branch.Queue)[2], Is.SameAs(values[2]));
        Assert.That(new StateDictionary<string, BranchRow>(branch.Rows, branch.Rows.Comparer)["1"], Is.SameAs(values[1]));
    }

    [Test]
    public void OrdinaryCloneMapRemainsCompleteAndUnfrozenParentsStayEager()
    {
        var parent = Create(8);
        var (clone, map) = parent.CloneWithMap<BranchTable>();
        Assert.That(map.Count, Is.EqualTo(9));
        Assert.That(map[parent.Queue[3]], Is.SameAs(clone.Rows["3"]));
        var branch = new TrackedStateClone<BranchTable>(clone);
        clone.Queue[4].Properties.Clear();
        Assert.That(branch.Value.Rows["4"].Properties["id"], Is.EqualTo("4"));
        var cyclic = new CyclicTable();
        var node = new ChangeNode();
        node.Next = node;
        cyclic.Nodes["self"] = node;
        cyclic.Freeze();
        var successor = new TrackedStateClone<CyclicTable>(cyclic);
        successor.Value.Nodes["self"].Name = "new";
        var copy = successor.Capture().Apply(cyclic);
        Assert.That(copy.Nodes["self"].Next, Is.SameAs(copy.Nodes["self"]));
        Assert.That(node.Name, Is.Null);
    }

    [Test]
    public void ExplicitParentAndSiblingAssignmentsRemainDistinctFromInheritedSlots()
    {
        var parent = Create(2);
        var first = new TrackedStateClone<BranchTable>(parent);
        var second = new TrackedStateClone<BranchTable>(parent);
        first.Value.Selected = parent.Queue[0];
        first.Value.Queue = second.Value.Queue;
        var delta = first.Capture();
        var hash = first.Value.GetStateHash();
        var copy = delta.Apply(parent);
        Assert.That(first.Value.Queue[0], Is.Not.SameAs(first.Value.Rows["0"]));
        Assert.That(first.Value.Selected, Is.Not.SameAs(first.Value.Queue[0]));
        Assert.That(first.Value.GetStateHash(), Is.EqualTo(hash));
        Assert.That(copy.StringRepresentation(), Is.EqualTo(first.Value.StringRepresentation()));
    }

    [Test]
    public void ConcurrentFrozenForksResolveTheSameParentIndependently()
    {
        var parent = Create(16);
        System.Threading.Tasks.Parallel.For(0, 64, i =>
        {
            var branch = new TrackedStateClone<BranchTable>(parent);
            branch.Value.Queue[0].Properties["id"] = i.ToString();
            var copy = branch.Capture().Apply(parent);
            Assert.That(copy.Rows["0"].Properties["id"], Is.EqualTo(i.ToString()));
        });
        parent.ValidateNotMutated();
    }

    [TestCase(171)]
    [TestCase(2049)]
    [TestCase(65737)]
    [TestCase(171, true)]
    [TestCase(2049, true)]
    [TestCase(65737, true)]
    public void RandomFrozenForksMatchEagerBranches(int seed, bool transition = false)
    {
        var random = new Random(seed);
        var parent = Create(12);
        var replica = Create(12);
        for (int step = 0; step < 128; step++)
        {
            var branch = new TrackedStateClone<BranchTable>(parent);
            var eager = (BranchTable)parent.Clone();
            for (int i = 0; i < 8; i++)
            {
                int op = random.Next(12);
                int index = random.Next(eager.Queue.Count + 1);
                string key = random.Next(12).ToString();
                void Edit(BranchTable table)
                {
                    var queue = table.Queue;
                    table.Rows.TryGetValue(key, out var row);
                    switch (op)
                    {
                        case 0: queue.Insert(index, new BranchRow()); break;
                        case 1: queue.Insert(index, row); break;
                        case 2 when index < queue.Count: queue.RemoveAt(index); break;
                        case 3 when index < queue.Count: queue[index] = row; break;
                        case 4 when index < queue.Count: table.Rows[key] = queue[index]; break;
                        case 5: table.Rows.Remove(key); break;
                        case 6: table.Rows[key] = new BranchRow(); break;
                        case 7: table.Selected = row; break;
                        case 8 when row != null: row.Properties["x"] = step.ToString(); break;
                        case 9 when index < queue.Count: queue[index]?.Properties.Clear(); break;
                        case 10 when queue.Count > 20: queue.Clear(); break;
                        case 11: table.Rows[key] = table.Selected; break;
                    }
                }

                Edit(eager);
                Edit(branch.Value);
            }

            string position = $"seed {seed}, step {step}";
            var delta = branch.Capture();
            Assert.That(branch.Value.GetStateHash(), Is.EqualTo(eager.GetStateHash()), position);
            var copy = StateChangeSet<BranchTable>.FromJson(delta.ToJson()).Apply(replica);
            if (transition)
            {
                copy.FreezeForTransition();
                branch.Value.FreezeForTransition();
            }
            else
            {
                copy.Freeze();
                branch.Value.Freeze();
            }
            Assert.That(copy.StringRepresentation(), Is.EqualTo(eager.StringRepresentation()), position);
            Assert.That(copy.GetStateHash(), Is.EqualTo(eager.GetStateHash()), position);
            Assert.That(branch.Value.StringRepresentation(), Is.EqualTo(eager.StringRepresentation()), position);
            if (!transition)
            {
                parent.ValidateNotMutated();
                replica.ValidateNotMutated();
            }
            replica = copy;
            parent = branch.Value;
        }
    }

    [Test, Explicit("Differential fuzzing of frozen trees and graphs with aliases")]
    public void ExtendedFrozenBranchFuzz()
    {
        for (int seed = 0; seed < 64; seed++)
        {
            TestContext.Progress.WriteLine($"Frozen branch seed: {seed}");
            SparseTreeJournalsMatchEagerGraphComparison(seed);
            RandomFrozenForksMatchEagerBranches(seed);
            RandomFrozenForksMatchEagerBranches(seed, transition: true);
        }
    }
}
